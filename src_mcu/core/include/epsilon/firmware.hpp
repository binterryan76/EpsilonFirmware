#pragma once

/// @file
/// The core's entry points, called by each port's main loop (or, on the desktop port, by the test host).

#include <cstdint>

namespace epsilon
{
    /// Version of the firmware core. Reported to the host once IDENTIFY exists (stage 3).
    inline constexpr std::uint32_t FIRMWARE_VERSION = 1;

    /// Sets up the core. Called once, after epsilon::hal::init(). The last point where the heap may be used.
    void setup();

    /// Does the core's pending work (reading from the host, running commands) and returns. Never blocks.
    /// Called repeatedly by the port.
    void poll();
}
