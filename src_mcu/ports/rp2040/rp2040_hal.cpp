/// @file
/// The Hal for RP2040 boards (BTT SKR Pico), on the Pico SDK.

#include "epsilon/hal.hpp"

#include <array>

#include "rp2040_steppers.hpp"

#include "hardware/gpio.h"
#include "pico/bootrom.h"
#include "pico/rand.h"
#include "pico/time.h"
#include "pico/unique_id.h"
#include "tusb.h"

namespace
{
    using epsilon::hal::PinInfo;
    using enum epsilon::hal::PinCapability;

    /// Every GPIO can be a digital input or output and drive a PWM slice; GPIO26 to GPIO29 also reach the ADC.
    constexpr std::uint8_t DIGITAL = DIGITAL_INPUT | DIGITAL_OUTPUT | PWM;

    /// The RP2040's pins, by GPIO number. Which of them the SKR Pico wires to its connectors is in the board's
    /// schematic (and the Obsidian notes); the host's scripts name them.
    constexpr std::array<PinInfo, 30> PINS{{
        {"GPIO0", DIGITAL}, {"GPIO1", DIGITAL}, {"GPIO2", DIGITAL}, {"GPIO3", DIGITAL}, {"GPIO4", DIGITAL},
        {"GPIO5", DIGITAL}, {"GPIO6", DIGITAL}, {"GPIO7", DIGITAL}, {"GPIO8", DIGITAL}, {"GPIO9", DIGITAL},
        {"GPIO10", DIGITAL}, {"GPIO11", DIGITAL}, {"GPIO12", DIGITAL}, {"GPIO13", DIGITAL}, {"GPIO14", DIGITAL},
        {"GPIO15", DIGITAL}, {"GPIO16", DIGITAL}, {"GPIO17", DIGITAL}, {"GPIO18", DIGITAL}, {"GPIO19", DIGITAL},
        {"GPIO20", DIGITAL}, {"GPIO21", DIGITAL}, {"GPIO22", DIGITAL}, {"GPIO23", DIGITAL}, {"GPIO24", DIGITAL},
        {"GPIO25", DIGITAL}, {"GPIO26", DIGITAL | ANALOG_INPUT}, {"GPIO27", DIGITAL | ANALOG_INPUT},
        {"GPIO28", DIGITAL | ANALOG_INPUT}, {"GPIO29", DIGITAL | ANALOG_INPUT},
    }};

    /// The baud rate a host sets to reboot the board into its USB bootloader (BOOTSEL), so it can be flashed without
    /// pressing the button: the Arduino and Pico SDK convention, which picotool and many uploaders use.
    constexpr std::uint32_t BOOTLOADER_BAUD_RATE = 1200;

    /// GPIOs set up as outputs (bit n is GPIOn).
    std::uint32_t output_pins = 0;

    /// GPIOs set up as inputs.
    std::uint32_t input_pins = 0;
}

extern "C"
{
    /// TinyUSB: the host changed the serial port's settings. 1200 baud reboots into the USB bootloader.
    /// @param itf The CDC interface.
    /// @param line_coding The new settings.
    void tud_cdc_line_coding_cb(std::uint8_t itf, const cdc_line_coding_t* line_coding)
    {
        (void)itf;
        if (line_coding->bit_rate == BOOTLOADER_BAUD_RATE)
        {
            reset_usb_boot(0, 0);
        }
    }

    /// TinyUSB: the host opened or closed the serial port (DTR). Bytes left over from an earlier connection are
    /// dropped, so a new host starts from a clean stream; the link resends anything that mattered.
    /// @param itf The CDC interface.
    /// @param dtr True if the host opened the port.
    /// @param rts The RTS line (unused).
    void tud_cdc_line_state_cb(std::uint8_t itf, bool dtr, bool rts)
    {
        (void)itf;
        (void)rts;
        if (dtr)
        {
            tud_cdc_read_flush();
            tud_cdc_write_clear();
        }
    }
}

namespace epsilon::hal
{
    void init()
    {
        // USB device mode on the RP2040's only USB port; enumeration happens in tud_task(), called from
        // read_from_host().
        tusb_init();
        // Core 1 feeds the steppers' PIO state machines.
        rp2040::start_steppers();
    }

    const char* board_name()
    {
        return "BTT SKR Pico";
    }

    std::size_t unique_id(std::span<std::uint8_t> buffer)
    {
        // The flash chip's 64-bit unique id.
        pico_unique_board_id_t id{};
        pico_get_unique_board_id(&id);
        const std::size_t count = buffer.size() < PICO_UNIQUE_BOARD_ID_SIZE_BYTES ? buffer.size() : PICO_UNIQUE_BOARD_ID_SIZE_BYTES;
        for (std::size_t i = 0; i < count; ++i)
        {
            buffer[i] = id.id[i];
        }
        return count;
    }

    std::span<const PinInfo> pins()
    {
        return PINS;
    }

    std::uint64_t ticks()
    {
        // The RP2040's 64-bit timer counts microseconds.
        return time_us_64();
    }

    std::uint32_t ticks_per_second()
    {
        return 1'000'000;
    }

    std::size_t read_from_host(std::span<std::uint8_t> buffer)
    {
        // The core calls this every poll, so TinyUSB's events (enumeration, transfers) are handled here too.
        tud_task();
        if (!tud_cdc_connected())
        {
            return 0;
        }
        return tud_cdc_read(buffer.data(), static_cast<std::uint32_t>(buffer.size()));
    }

    std::size_t write_to_host(std::span<const std::uint8_t> bytes)
    {
        // With no host listening the bytes are dropped, as a broken wire would; the link resends them later.
        if (!tud_cdc_connected())
        {
            return bytes.size();
        }
        const std::uint32_t written = tud_cdc_write(bytes.data(), static_cast<std::uint32_t>(bytes.size()));
        tud_cdc_write_flush();
        return written;
    }

    std::uint32_t random_u32()
    {
        // The SDK mixes the ring oscillator, the timer and other entropy sources.
        return get_rand_32();
    }

    bool read_digital(std::uint8_t pin)
    {
        if (pin >= PINS.size())
        {
            return false;
        }
        // A pin is set up as an input (no pull) the first time it is read, unless it is already an output, which
        // reads back its own level. Endstop connectors on the SKR Pico have their own pull-ups.
        const std::uint32_t mask = 1u << pin;
        if (((output_pins | input_pins) & mask) == 0 && !rp2040::owned_by_steppers(pin))
        {
            gpio_init(pin);
            gpio_set_dir(pin, GPIO_IN);
            input_pins |= mask;
        }
        return gpio_get(pin);
    }

    void write_digital(std::uint8_t pin, bool high)
    {
        // Step and direction pins that have stepped belong to their PIO state machine, which keeps the step pin low
        // between steps and sets the direction with each one.
        if (pin >= PINS.size() || rp2040::owned_by_steppers(pin))
        {
            return;
        }
        // A pin is set up as an output (starting low) the first time it is written.
        const std::uint32_t mask = 1u << pin;
        if ((output_pins & mask) == 0)
        {
            gpio_init(pin);
            gpio_put(pin, false);
            gpio_set_dir(pin, GPIO_OUT);
            output_pins |= mask;
            input_pins &= ~mask;
        }
        gpio_put(pin, high);
    }

    std::uint64_t read_temperature(std::uint8_t pin)
    {
        // Thermometers arrive with heaters (stage 4 or later).
        (void)pin;
        return 0;
    }

    void step(std::uint8_t step_pin, std::uint8_t dir_pin, bool dir_high, std::uint64_t tick)
    {
        // A PIO state machine makes the step at its tick (rp2040_steppers.cpp).
        rp2040::queue_step(step_pin, dir_pin, dir_high, tick);
    }

    std::uint32_t step_lead_us()
    {
        return rp2040::STEP_LEAD_US;
    }

    void trace_message(std::span<const std::uint8_t> message, bool queued)
    {
        // Only the desktop port records messages.
        (void)message;
        (void)queued;
    }
}
