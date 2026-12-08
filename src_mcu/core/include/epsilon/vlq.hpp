#pragma once

/// @file
/// VLQ integers: unsigned LEB128 (7 bits per byte, least significant group first, top bit set on every byte but
/// the last), and zigzag for signed values, so small magnitudes of either sign take 1 or 2 bytes.

#include <cstddef>
#include <cstdint>
#include <span>

namespace epsilon::vlq
{
    /// The most bytes a 64-bit VLQ takes.
    inline constexpr std::size_t MAX_LENGTH = 10;

    /// Maps a signed value to an unsigned one so small magnitudes stay small: 0, -1, 1, -2, ... become 0, 1, 2, 3, ...
    /// @param value The signed value.
    /// @return The zigzag-encoded value.
    constexpr std::uint64_t zigzag_encode(std::int64_t value)
    {
        return (static_cast<std::uint64_t>(value) << 1) ^ static_cast<std::uint64_t>(value >> 63);
    }

    /// Reverses zigzag_encode().
    /// @param value The zigzag-encoded value.
    /// @return The signed value.
    constexpr std::int64_t zigzag_decode(std::uint64_t value)
    {
        return static_cast<std::int64_t>(value >> 1) ^ -static_cast<std::int64_t>(value & 1);
    }

    /// Writes a VLQ.
    /// @param value The value to write.
    /// @param out The buffer to write into.
    /// @param position Where to write in @p out; advanced past the written bytes.
    /// @return False if @p out is too small, in which case @p position is unchanged.
    constexpr bool write(std::uint64_t value, std::span<std::uint8_t> out, std::size_t& position)
    {
        std::size_t at = position;
        do
        {
            if (at >= out.size())
            {
                return false;
            }
            std::uint8_t byte = static_cast<std::uint8_t>(value & 0x7F);
            value >>= 7;
            out[at++] = value != 0 ? static_cast<std::uint8_t>(byte | 0x80) : byte;
        } while (value != 0);
        position = at;
        return true;
    }

    /// Reads a VLQ.
    /// @param in The bytes to read from.
    /// @param position Where to read in @p in; advanced past the read bytes.
    /// @param value Receives the value.
    /// @return False if @p in ends first, or the VLQ is longer than MAX_LENGTH or doesn't fit 64 bits; @p position
    /// is then unchanged.
    constexpr bool read(std::span<const std::uint8_t> in, std::size_t& position, std::uint64_t& value)
    {
        std::uint64_t result = 0;
        std::size_t at = position;
        for (std::size_t i = 0; i < MAX_LENGTH; ++i)
        {
            if (at >= in.size())
            {
                return false;
            }
            std::uint8_t byte = in[at++];
            std::uint64_t bits = byte & 0x7F;
            // The 10th byte may only hold the 64th bit.
            if (i == MAX_LENGTH - 1 && bits > 1)
            {
                return false;
            }
            result |= bits << (7 * i);
            if ((byte & 0x80) == 0)
            {
                value = result;
                position = at;
                return true;
            }
        }
        return false;
    }
}
