#pragma once

/// @file
/// Packing: how messages share a link frame's payload, the same rules as the host's Packing class.
///
/// A payload is one or more entries. Each entry is a header byte followed by a part:
/// - bits 0-5 of the header: the part's length (1 to 63, and never past the end of the payload);
/// - bit 6: reserved, always 0;
/// - bit 7 (MORE_PARTS): more parts of the same queued command follow, in this frame or the next ones.
///
/// An immediate message, and a message from the board, is always one whole part. A queued command (its timing and
/// message) is usually one part too, but one too long for the space left in a frame is split; its parts are
/// consecutive, and the board starts it only once it holds every part.

#include <array>
#include <cstddef>
#include <cstdint>
#include <span>

#include "epsilon/link.hpp"

namespace epsilon::packing
{
    /// Bytes in front of each part.
    inline constexpr std::size_t HEADER_LENGTH = 1;

    /// Header bit: more parts of this command follow.
    inline constexpr std::uint8_t MORE_PARTS = 0x80;

    /// Header bit that must be 0.
    inline constexpr std::uint8_t RESERVED = 0x40;

    /// Header bits that give the part's length.
    inline constexpr std::uint8_t LENGTH_MASK = 0x3F;

    /// The longest queued command (timing and message), whatever the number of parts.
    inline constexpr std::size_t MAX_COMMAND_LENGTH = 256;

    /// The longest single-part message (an immediate message or a message from the board).
    inline constexpr std::size_t MAX_MESSAGE_LENGTH = link::MAX_PAYLOAD - HEADER_LENGTH;

    /// One part of an entry.
    struct Part
    {
        std::span<const std::uint8_t> bytes; ///< The part, without its header.
        bool last = true;                    ///< False if more parts of the same command follow.
    };

    /// Checks that a payload is a well-formed list of entries.
    /// @param payload The frame's payload.
    /// @return True if every header is valid and the parts exactly fill the payload.
    constexpr bool is_valid(std::span<const std::uint8_t> payload)
    {
        std::size_t position = 0;
        if (payload.empty())
        {
            return false;
        }
        while (position < payload.size())
        {
            const std::uint8_t header = payload[position];
            const std::size_t length = header & LENGTH_MASK;
            if ((header & RESERVED) != 0 || length == 0 || position + HEADER_LENGTH + length > payload.size())
            {
                return false;
            }
            position += HEADER_LENGTH + length;
        }
        return true;
    }

    /// Calls @p visit for each part of a payload, in order. Check is_valid() first.
    /// @param payload The frame's payload.
    /// @param visit Called with each Part.
    template <typename Visit>
    constexpr void for_each_part(std::span<const std::uint8_t> payload, Visit&& visit)
    {
        std::size_t position = 0;
        while (position < payload.size())
        {
            const std::uint8_t header = payload[position];
            const std::size_t length = header & LENGTH_MASK;
            visit(Part{payload.subspan(position + HEADER_LENGTH, length), (header & MORE_PARTS) == 0});
            position += HEADER_LENGTH + length;
        }
    }

    /// A frame payload being filled with whole messages (the board's replies).
    class Packer
    {
    public:
        /// @return True if nothing has been added since the last take().
        bool empty() const
        {
            return length_ == 0;
        }

        /// @param message_length A message's length.
        /// @return True if the message fits in what's left of the payload.
        bool fits(std::size_t message_length) const
        {
            return length_ + HEADER_LENGTH + message_length <= link::MAX_PAYLOAD;
        }

        /// Adds a whole message as one entry.
        /// @param message The message (1 to MAX_MESSAGE_LENGTH bytes).
        /// @return False if it doesn't fit (see fits()).
        bool add(std::span<const std::uint8_t> message)
        {
            if (message.empty() || message.size() > MAX_MESSAGE_LENGTH || !fits(message.size()))
            {
                return false;
            }
            bytes_[length_++] = static_cast<std::uint8_t>(message.size());
            for (const std::uint8_t byte : message)
            {
                bytes_[length_++] = byte;
            }
            return true;
        }

        /// @return The payload so far. Call clear() once it has been handed to the link.
        std::span<const std::uint8_t> payload() const
        {
            return std::span<const std::uint8_t>(bytes_.data(), length_);
        }

        /// Starts a new, empty payload.
        void clear()
        {
            length_ = 0;
        }

    private:
        std::array<std::uint8_t, link::MAX_PAYLOAD> bytes_{};
        std::size_t length_ = 0;
    };
}
