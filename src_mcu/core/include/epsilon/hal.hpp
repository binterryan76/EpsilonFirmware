#pragma once

/// @file
/// The hardware abstraction layer (Hal): everything the core needs from a board.
///
/// The core only declares these functions. Each port (ports/rp2040, ports/desktop, ...) defines them, and the
/// linker joins the two, so a call into the Hal costs no more than any other function call. A port must define
/// every function here, otherwise linking fails.
///
/// Rules for every Hal function: no heap allocation after epsilon::hal::init(), no exceptions, never block.

#include <cstddef>
#include <cstdint>
#include <span>

namespace epsilon::hal
{
    /// Prepares the hardware (clocks, timers, the host connection). Called once, before epsilon::setup().
    void init();

    /// The board clock: ticks since the board started. Monotonic, 64 bits so it never wraps in practice.
    /// @return The current tick.
    std::uint64_t ticks();

    /// The rate of epsilon::hal::ticks().
    /// @return Ticks per second.
    std::uint32_t ticks_per_second();

    /// Reads bytes received from the host, without blocking.
    /// @param buffer Where to put the bytes.
    /// @return The number of bytes written to the start of @p buffer; 0 if nothing has arrived.
    std::size_t read_from_host(std::span<std::uint8_t> buffer);

    /// Queues bytes to send to the host, without blocking.
    /// @param bytes The bytes to send.
    /// @return The number of bytes accepted from the start of @p bytes; fewer than requested if the transmit
    /// buffer is full.
    std::size_t write_to_host(std::span<const std::uint8_t> bytes);

    /// A random number, used for the restart id that tells the host the board rebooted. Called once in setup(), so it
    /// should differ between power-ups (for example from a hardware random source or uninitialized RAM).
    /// @return The number.
    std::uint32_t random_u32();

    /// Reads a digital input, such as an endstop.
    /// @param pin The board's pin id.
    /// @return True if the pin reads high.
    bool read_digital(std::uint8_t pin);

    /// Reads a thermometer.
    /// @param pin The thermometer's pin id.
    /// @return The temperature in millikelvin, or 0 if the pin can't be read.
    std::uint64_t read_temperature(std::uint8_t pin);

    /// Called with every message the core accepts from the host (after the link and decoding), so a test port can
    /// record them. Real boards do nothing.
    /// @param message The message's bytes, starting with its code (for a queued command, without its timing).
    /// @param queued True for a queued command, false for an immediate one.
    void trace_message(std::span<const std::uint8_t> message, bool queued);
}
