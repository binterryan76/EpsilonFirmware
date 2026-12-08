#pragma once

/// @file
/// Framing: turns a frame's content into bytes for a byte stream and back.
///
/// The content (link header and messages) is followed by a CRC-16/CCITT-FALSE (polynomial 0x1021, initial value
/// 0xFFFF, not reflected, no final XOR) in little endian, COBS-encoded so it contains no 0x00, and ended with one
/// 0x00 delimiter. A receiver splits the stream at 0x00 and drops any frame whose COBS or CRC is wrong.

#include <cstddef>
#include <cstdint>
#include <span>

namespace epsilon::framing
{
    /// The most bytes of an encoded frame, delimiter included: one USB full-speed packet.
    inline constexpr std::size_t MAX_ENCODED_LENGTH = 64;

    /// The most content bytes in one frame: MAX_ENCODED_LENGTH less the delimiter, the COBS byte and the CRC.
    inline constexpr std::size_t MAX_CONTENT_LENGTH = MAX_ENCODED_LENGTH - 4;

    /// The frame delimiter.
    inline constexpr std::uint8_t DELIMITER = 0x00;

    /// Errors from decode().
    enum class Error : std::uint8_t
    {
        None = 0,       ///< Success.
        Empty,          ///< There were no bytes between delimiters.
        TooLong,        ///< The frame is longer than MAX_ENCODED_LENGTH, or the content longer than MAX_CONTENT_LENGTH.
        BadCobs,        ///< The COBS encoding is invalid (a 0x00 inside, or a code past the end).
        BadCrc,         ///< The CRC doesn't match.
        BufferTooSmall, ///< The output buffer is too small.
    };

    /// The outcome of encode() or decode().
    struct FramingResult
    {
        Error error = Error::None; ///< Error::None on success.
        std::size_t length = 0;    ///< Bytes written.
    };

    /// Calculates a CRC-16/CCITT-FALSE. The check value of "123456789" is 0x29B1.
    /// @param bytes The bytes.
    /// @return The CRC.
    std::uint16_t crc16(std::span<const std::uint8_t> bytes);

    /// Encodes a frame: content, CRC, COBS, delimiter.
    /// @param content The frame's content, at most MAX_CONTENT_LENGTH bytes.
    /// @param out Where to write the frame; MAX_ENCODED_LENGTH bytes are always enough.
    /// @return The bytes written, delimiter included, or an error.
    FramingResult encode(std::span<const std::uint8_t> content, std::span<std::uint8_t> out);

    /// Decodes a frame: undoes COBS and checks the CRC.
    /// @param encoded The frame's bytes without the delimiter.
    /// @param out Where to write the content; MAX_CONTENT_LENGTH bytes are always enough.
    /// @return The content length, or an error.
    FramingResult decode(std::span<const std::uint8_t> encoded, std::span<std::uint8_t> out);
}
