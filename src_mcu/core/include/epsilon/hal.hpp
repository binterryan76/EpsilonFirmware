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
}
