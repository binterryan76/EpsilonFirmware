/// @file
/// The Hal for RP2040 boards (BTT SKR Pico), on the Pico SDK.

#include "epsilon/hal.hpp"

#include "pico/rand.h"
#include "pico/time.h"

namespace epsilon::hal
{
    void init()
    {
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
