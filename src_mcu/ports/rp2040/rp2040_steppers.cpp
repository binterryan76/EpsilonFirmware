/// @file
/// Step output on the RP2040 (see rp2040_steppers.hpp). Each driver's steps go through a single-producer,
/// single-consumer ring: core 0 adds steps, core 1 takes them and gives its state machine the delay before each one.
///
/// Delays chain: back to back, a state machine keeps exact time from one step to the next, so each delay is counted
/// from the previous step's rising edge, on an ideal timeline in clock cycles. When the state machine has run out of
/// steps (its TX FIFO is empty and it has stalled on its pull), the next delay is counted from now instead.

#include "rp2040_steppers.hpp"

#include <algorithm>
#include <array>
#include <atomic>

#include "epsilon/hal.hpp"
#include "hardware/clocks.h"
#include "hardware/gpio.h"
#include "hardware/pio.h"
#include "pico/flash.h"
#include "pico/multicore.h"
#include "pico/time.h"
#include "stepper.pio.h"

namespace
{
    /// Steps a driver's ring holds: enough for 170 000 steps per second over the step lead.
    constexpr std::uint32_t RING_LENGTH = 512;

    /// The most drivers: the RP2040 has two PIO blocks of 4 state machines each.
    constexpr std::size_t MAX_CHANNELS = 8;

    /// The bit of a ring entry that holds the direction; the rest is the tick.
    constexpr std::uint64_t DIRECTION_BIT = std::uint64_t{1} << 63;

    /// The largest delay a word can carry (31 bits of cycles, about 17 s at 125 MHz).
    constexpr std::uint64_t MAX_DELAY = 0x7FFF'FFFF;

    /// One driver's state machine and the steps waiting for it.
    struct Channel
    {
        PIO pio = nullptr;                                ///< The PIO block.
        std::uint32_t sm = 0;                             ///< The state machine in it.
        std::uint8_t step_pin = 0;                        ///< The driver's step pin.
        std::uint8_t dir_pin = 0;                         ///< The driver's direction pin.
        std::array<std::uint64_t, RING_LENGTH> ring{};    ///< Steps: the tick, with DIRECTION_BIT for the direction.
        std::atomic<std::uint32_t> head{0};               ///< Steps added (written by core 0).
        std::atomic<std::uint32_t> tail{0};               ///< Steps taken (written by core 1).
        std::uint64_t last_edge = 0;                      ///< Core 1: the last step's rising edge, in cycles since boot.
        bool last_dir = false;                            ///< Core 1: the direction pin's level for the last step.
    };

    /// The drivers' channels; the first channel_count are in use.
    std::array<Channel, MAX_CHANNELS> channels;

    /// Channels in use. Core 0 sets a channel up, then publishes it by raising the count.
    std::atomic<std::uint32_t> channel_count{0};

    /// Where the stepper program sits in each PIO block's instruction memory, or -1 if it isn't loaded there.
    std::array<int, 2> program_offsets{-1, -1};

    /// GPIOs owned by state machines (bit n is GPIOn). Core 0 only.
    std::uint32_t owned_pins = 0;

    /// Clock cycles per microsecond (the timer's tick).
    std::uint32_t cycles_per_us = 125;

    /// Gives a state machine its next step.
    /// @param channel The driver.
    /// @param entry The step: its tick, with DIRECTION_BIT for the direction.
    void __not_in_flash_func(push_step)(Channel& channel, std::uint64_t entry)
    {
        const bool dir_high = (entry & DIRECTION_BIT) != 0;
        const std::uint64_t target = (entry & ~DIRECTION_BIT) * cycles_per_us;
        const std::uint32_t stall_bit = 1u << (PIO_FDEBUG_TXSTALL_LSB + channel.sm);
        const bool stalled = pio_sm_is_tx_fifo_empty(channel.pio, channel.sm) && (channel.pio->fdebug & stall_bit) != 0;

        // The delay to the rising edge, from the previous edge if the state machine is still busy, otherwise from now.
        // A step whose time has passed is made as soon as it can be.
        std::uint64_t start = channel.last_edge + epsilon_stepper_PERIOD_OVERHEAD;
        if (stalled)
        {
            start = time_us_64() * cycles_per_us + epsilon_stepper_IDLE_OVERHEAD;
        }
        std::uint64_t delay = target > start ? target - start : 0;
        // Drivers want the direction set a little before the step (up to about 1 us for some).
        if (dir_high != channel.last_dir)
        {
            delay = std::max<std::uint64_t>(delay, cycles_per_us);
        }
        delay = std::min(delay, MAX_DELAY);

        pio_sm_put(channel.pio, channel.sm, static_cast<std::uint32_t>(delay << 1) | (dir_high ? 1u : 0u));
        // Cleared after the push, so a set flag always means the state machine stalled since this step.
        channel.pio->fdebug = stall_bit;
        channel.last_edge = start + delay;
        channel.last_dir = dir_high;
    }

    /// Core 1: forever moves steps from the rings into the state machines' FIFOs as they have room.
    void __not_in_flash_func(feed_steppers)()
    {
        // Lets core 0 park this core in RAM while it writes the saved settings to flash (hal::save_settings()).
        flash_safe_execute_core_init();
        while (true)
        {
            const std::uint32_t count = channel_count.load(std::memory_order_acquire);
            for (std::uint32_t index = 0; index < count; ++index)
            {
                Channel& channel = channels[index];
                std::uint32_t tail = channel.tail.load(std::memory_order_relaxed);
                while (tail != channel.head.load(std::memory_order_acquire) &&
                       !pio_sm_is_tx_fifo_full(channel.pio, channel.sm))
                {
                    push_step(channel, channel.ring[tail % RING_LENGTH]);
                    ++tail;
                    channel.tail.store(tail, std::memory_order_release);
                }
            }
        }
    }

    /// Sets a state machine up to drive a pin pair. Core 0.
    /// @param step_pin The driver's step pin.
    /// @param dir_pin The driver's direction pin.
    /// @return The channel, or nullptr if no state machine is free.
    Channel* claim_channel(std::uint8_t step_pin, std::uint8_t dir_pin)
    {
        const std::uint32_t count = channel_count.load(std::memory_order_relaxed);
        if (count == MAX_CHANNELS)
        {
            return nullptr;
        }
        const std::array<PIO, 2> blocks{pio0, pio1};
        for (std::size_t block = 0; block < blocks.size(); ++block)
        {
            const PIO pio = blocks[block];
            const int sm = pio_claim_unused_sm(pio, false);
            if (sm < 0)
            {
                continue;
            }
            if (program_offsets[block] < 0)
            {
                if (!pio_can_add_program(pio, &epsilon_stepper_program))
                {
                    pio_sm_unclaim(pio, static_cast<std::uint32_t>(sm));
                    continue;
                }
                program_offsets[block] = static_cast<int>(pio_add_program(pio, &epsilon_stepper_program));
            }
            const auto machine = static_cast<std::uint32_t>(sm);
            const auto offset = static_cast<std::uint32_t>(program_offsets[block]);
            const std::uint32_t pins = (1u << step_pin) | (1u << dir_pin);

            // Both pins start low and pass to the PIO block.
            pio_sm_set_pins_with_mask(pio, machine, 0, pins);
            pio_sm_set_pindirs_with_mask(pio, machine, pins, pins);
            pio_gpio_init(pio, step_pin);
            pio_gpio_init(pio, dir_pin);

            pio_sm_config config = epsilon_stepper_program_get_default_config(offset);
            sm_config_set_sideset_pins(&config, step_pin);
            sm_config_set_out_pins(&config, dir_pin, 1);
            // Shift right without autopull: bit 0 (the direction) comes out first.
            sm_config_set_out_shift(&config, true, false, 32);
            // Only the TX FIFO is used, so it takes the RX FIFO's space too: 8 steps deep.
            sm_config_set_fifo_join(&config, PIO_FIFO_JOIN_TX);
            sm_config_set_clkdiv_int_frac(&config, 1, 0);
            pio_sm_init(pio, machine, offset, &config);
            pio_sm_set_enabled(pio, machine, true);
            // Once it has stalled on its first pull, core 1 times the first step from when it is pushed.
            const std::uint32_t stall_bit = 1u << (PIO_FDEBUG_TXSTALL_LSB + machine);
            while ((pio->fdebug & stall_bit) == 0)
            {
                tight_loop_contents();
            }

            Channel& channel = channels[count];
            channel.pio = pio;
            channel.sm = machine;
            channel.step_pin = step_pin;
            channel.dir_pin = dir_pin;
            channel.head.store(0, std::memory_order_relaxed);
            channel.tail.store(0, std::memory_order_relaxed);
            channel.last_edge = 0;
            channel.last_dir = false;
            owned_pins |= pins;
            channel_count.store(count + 1, std::memory_order_release);
            return &channel;
        }
        return nullptr;
    }
}

namespace epsilon::rp2040
{
    void start_steppers()
    {
        cycles_per_us = clock_get_hz(clk_sys) / 1'000'000;
        multicore_launch_core1(feed_steppers);
    }

    void queue_step(std::uint8_t step_pin, std::uint8_t dir_pin, bool dir_high, std::uint64_t tick)
    {
        Channel* channel = nullptr;
        const std::uint32_t count = channel_count.load(std::memory_order_relaxed);
        for (std::uint32_t index = 0; index < count && channel == nullptr; ++index)
        {
            if (channels[index].step_pin == step_pin && channels[index].dir_pin == dir_pin)
            {
                channel = &channels[index];
            }
        }
        if (channel == nullptr && !owned_by_steppers(step_pin) && !owned_by_steppers(dir_pin))
        {
            channel = claim_channel(step_pin, dir_pin);
        }
        if (channel == nullptr)
        {
            // No state machine for this pair: step at once from core 0, as early as the lead.
            hal::write_digital(dir_pin, dir_high);
            busy_wait_at_least_cycles(cycles_per_us);
            hal::write_digital(step_pin, true);
            busy_wait_at_least_cycles(2 * cycles_per_us);
            hal::write_digital(step_pin, false);
            return;
        }

        const std::uint32_t head = channel->head.load(std::memory_order_relaxed);
        while (head - channel->tail.load(std::memory_order_acquire) >= RING_LENGTH)
        {
            tight_loop_contents();
        }
        channel->ring[head % RING_LENGTH] = tick | (dir_high ? DIRECTION_BIT : 0);
        channel->head.store(head + 1, std::memory_order_release);
    }

    bool owned_by_steppers(std::uint8_t pin)
    {
        return pin < 32 && (owned_pins & (1u << pin)) != 0;
    }
}
