/// @file
/// The Hal for RP2040 boards (BTT SKR Pico), on the Pico SDK.

#include "epsilon/hal.hpp"

#include <array>

#include "pico/rand.h"
#include "pico/time.h"
#include "pico/unique_id.h"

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
}

namespace epsilon::hal
{
    void init()
    {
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
        // USB CDC (TinyUSB) arrives in stage 3 of "Communication protocol v2".
        (void)buffer;
        return 0;
    }

    std::size_t write_to_host(std::span<const std::uint8_t> bytes)
    {
        // USB CDC (TinyUSB) arrives in stage 3 of "Communication protocol v2".
        (void)bytes;
        return 0;
    }

    std::uint32_t random_u32()
    {
        // The SDK mixes the ring oscillator, the timer and other entropy sources.
        return get_rand_32();
    }

    bool read_digital(std::uint8_t pin)
    {
        // GPIO arrives in stage 3 of "Communication protocol v2".
        (void)pin;
        return false;
    }

    std::uint64_t read_temperature(std::uint8_t pin)
    {
        // Thermometers arrive with heaters (stage 4 or later).
        (void)pin;
        return 0;
    }

    void trace_message(std::span<const std::uint8_t> message, bool queued)
    {
        // Only the desktop port records messages.
        (void)message;
        (void)queued;
    }
}
