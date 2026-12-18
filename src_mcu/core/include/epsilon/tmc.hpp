#pragma once

/// @file
/// Talking to TMC2209 stepper drivers over their single-wire UART: datagrams, their CRC, and a verified register
/// write that runs without blocking, a little more on each poll.
///
/// The host works out every register value (see the host's Tmc2209); the board only moves them. Every driver on a
/// UART shares one line, and the board reads back each byte it sends before the driver's reply.

#include <array>
#include <cstddef>
#include <cstdint>
#include <span>

namespace epsilon::tmc
{
    /// The first byte of every datagram: the sync nibble 1010, sent least significant bit first, and 4 reserved bits.
    inline constexpr std::uint8_t SYNC = 0x05;

    /// The address a driver's replies come from.
    inline constexpr std::uint8_t REPLY_ADDRESS = 0xFF;

    /// The write counter register: the driver adds 1 (mod 256) for every write it accepts.
    inline constexpr std::uint8_t IFCNT = 0x02;

    /// Bytes in a write datagram and in a reply.
    inline constexpr std::size_t LONG_DATAGRAM = 8;

    /// Bytes in a read request.
    inline constexpr std::size_t SHORT_DATAGRAM = 4;

    /// Times a write is tried before it fails.
    inline constexpr int ATTEMPTS = 3;

    /// The CRC of a datagram (CRC-8, polynomial x^8 + x^2 + x + 1, each byte least significant bit first), as the
    /// TMC2209 datasheet computes it.
    /// @param bytes Every byte before the CRC.
    /// @return The CRC.
    std::uint8_t crc8(std::span<const std::uint8_t> bytes);

    /// Builds a write datagram.
    /// @param address The driver's address (0 to 3).
    /// @param reg The register (0 to 127).
    /// @param value The value.
    /// @return The datagram.
    std::array<std::uint8_t, LONG_DATAGRAM> write_datagram(std::uint8_t address, std::uint8_t reg, std::uint32_t value);

    /// Builds a read request.
    /// @param address The driver's address (0 to 3).
    /// @param reg The register (0 to 127).
    /// @return The datagram.
    std::array<std::uint8_t, SHORT_DATAGRAM> read_datagram(std::uint8_t address, std::uint8_t reg);

    /// Reads a reply to a read request.
    /// @param reply The 8 bytes received after the request's echo.
    /// @param reg The register that was asked for.
    /// @param value Receives the register's value.
    /// @return False if the reply is malformed, for another register or fails its CRC.
    bool parse_reply(std::span<const std::uint8_t> reply, std::uint8_t reg, std::uint32_t& value);

    /// One register write, checked against the driver's write counter: read IFCNT, write, read IFCNT again and expect
    /// it 1 higher. Tried up to ATTEMPTS times. Drives the Hal's driver UART; never blocks.
    class Write
    {
    public:
        /// How the write stands.
        enum class State : std::uint8_t
        {
            BUSY,   ///< Still going: call poll() again.
            DONE,   ///< The driver took the write.
            FAILED, ///< Every attempt failed.
        };

        /// Starts a write.
        /// @param tx_pin The driver UART's send pin (it was opened with hal::driver_uart_open()).
        /// @param address The driver's address.
        /// @param reg The register.
        /// @param value The value.
        /// @param baud_rate The UART's rate, for the timeouts.
        /// @param now The board's current tick.
        void start(std::uint8_t tx_pin, std::uint8_t address, std::uint8_t reg, std::uint32_t value,
            std::uint32_t baud_rate, std::uint64_t now);

        /// Moves the write on as far as it can without waiting.
        /// @param now The board's current tick.
        /// @return Its state.
        State poll(std::uint64_t now);

    private:
        /// The step of an attempt.
        enum class Phase : std::uint8_t
        {
            READ_BEFORE, ///< Reading IFCNT before the write.
            WRITE,       ///< Sending the write.
            READ_AFTER,  ///< Reading IFCNT after it.
        };

        /// Starts sending one datagram, after throwing away anything already received.
        /// @param bytes The datagram.
        /// @param expected How many bytes to receive for it: its echo and any reply.
        /// @param now The current tick.
        void send(std::span<const std::uint8_t> bytes, std::size_t expected, std::uint64_t now);

        /// Ends the current attempt as failed: starts the next one, or fails the write.
        /// @param now The current tick.
        /// @return The write's state.
        State retry(std::uint64_t now);

        /// Starts an attempt.
        /// @param now The current tick.
        void begin_attempt(std::uint64_t now);

        std::uint8_t tx_pin_ = 0;                          ///< The UART.
        std::uint8_t address_ = 0;                         ///< The driver.
        std::uint8_t reg_ = 0;                             ///< The register to write.
        std::uint32_t value_ = 0;                          ///< Its value.
        std::uint64_t byte_ticks_ = 0;                     ///< Ticks one byte takes on the line, rounded up.
        int attempt_ = 0;                                  ///< Attempts started.
        Phase phase_ = Phase::READ_BEFORE;                 ///< Where the attempt is.
        State state_ = State::DONE;                        ///< The write's state.
        std::uint8_t count_before_ = 0;                    ///< IFCNT before the write.
        std::array<std::uint8_t, LONG_DATAGRAM> out_{};    ///< The datagram being sent.
        std::size_t out_length_ = 0;                       ///< Its length.
        std::size_t out_sent_ = 0;                         ///< Its bytes the UART has accepted.
        std::array<std::uint8_t, SHORT_DATAGRAM + LONG_DATAGRAM> in_{}; ///< The bytes received for it.
        std::size_t in_expected_ = 0;                      ///< How many to receive.
        std::size_t in_received_ = 0;                      ///< How many have arrived.
        std::uint64_t deadline_ = 0;                       ///< When the datagram counts as unanswered.
    };
}
