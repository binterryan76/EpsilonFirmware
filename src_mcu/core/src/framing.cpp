#include "epsilon/framing.hpp"

#include <array>

namespace epsilon::framing
{
    std::uint16_t crc16(std::span<const std::uint8_t> bytes)
    {
        std::uint16_t crc = 0xFFFF;
        for (std::uint8_t byte : bytes)
        {
            crc ^= static_cast<std::uint16_t>(byte << 8);
            for (int bit = 0; bit < 8; ++bit)
            {
                crc = (crc & 0x8000) != 0 ? static_cast<std::uint16_t>((crc << 1) ^ 0x1021)
                                          : static_cast<std::uint16_t>(crc << 1);
            }
        }
        return crc;
    }

    FramingResult encode(std::span<const std::uint8_t> content, std::span<std::uint8_t> out)
    {
        if (content.size() > MAX_CONTENT_LENGTH)
        {
            return {Error::TooLong, 0};
        }

        // Content plus CRC, then COBS: each block starts with a code byte giving the distance to the next zero.
        std::array<std::uint8_t, MAX_CONTENT_LENGTH + 2> raw{};
        std::size_t raw_length = content.size();
        for (std::size_t i = 0; i < content.size(); ++i)
        {
            raw[i] = content[i];
        }
        std::uint16_t crc = crc16(content);
        raw[raw_length++] = static_cast<std::uint8_t>(crc & 0xFF);
        raw[raw_length++] = static_cast<std::uint8_t>(crc >> 8);

        // Fewer than 254 bytes, so COBS adds exactly one code byte; plus the delimiter.
        if (out.size() < raw_length + 2)
        {
            return {Error::BufferTooSmall, 0};
        }
        std::size_t code_at = 0;
        std::size_t position = 1;
        std::uint8_t code = 1;
        for (std::size_t i = 0; i < raw_length; ++i)
        {
            if (raw[i] == 0)
            {
                out[code_at] = code;
                code_at = position++;
                code = 1;
            }
            else
            {
                out[position++] = raw[i];
                ++code;
            }
        }
        out[code_at] = code;
        out[position++] = DELIMITER;
        return {Error::None, position};
    }

    FramingResult decode(std::span<const std::uint8_t> encoded, std::span<std::uint8_t> out)
    {
        if (encoded.empty())
        {
            return {Error::Empty, 0};
        }
        if (encoded.size() > MAX_ENCODED_LENGTH - 1)
        {
            return {Error::TooLong, 0};
        }

        std::array<std::uint8_t, MAX_ENCODED_LENGTH> raw{};
        std::size_t raw_length = 0;
        std::size_t position = 0;
        while (position < encoded.size())
        {
            std::uint8_t code = encoded[position++];
            if (code == 0 || position + code - 1 > encoded.size())
            {
                return {Error::BadCobs, 0};
            }
            for (std::uint8_t i = 1; i < code; ++i)
            {
                std::uint8_t byte = encoded[position++];
                if (byte == 0)
                {
                    return {Error::BadCobs, 0};
                }
                raw[raw_length++] = byte;
            }
            // A code below 0xFF stands for a zero, except after the last block.
            if (code < 0xFF && position < encoded.size())
            {
                raw[raw_length++] = 0;
            }
        }

        if (raw_length < 2)
        {
            return {Error::BadCrc, 0};
        }
        std::size_t content_length = raw_length - 2;
        if (content_length > MAX_CONTENT_LENGTH)
        {
            return {Error::TooLong, 0};
        }
        std::uint16_t received = static_cast<std::uint16_t>(raw[content_length] | (raw[content_length + 1] << 8));
        if (crc16(std::span<const std::uint8_t>(raw.data(), content_length)) != received)
        {
            return {Error::BadCrc, 0};
        }
        if (out.size() < content_length)
        {
            return {Error::BufferTooSmall, 0};
        }
        for (std::size_t i = 0; i < content_length; ++i)
        {
            out[i] = raw[i];
        }
        return {Error::None, content_length};
    }
}
