#include "epsilon/tmc.hpp"

#include "epsilon/hal.hpp"

#include <algorithm>

namespace epsilon::tmc
{
    namespace
    {
        /// Bits on the line per byte: a start bit, 8 data bits and a stop bit.
        constexpr std::uint64_t BITS_PER_BYTE = 10;

        /// Byte times allowed for a driver to start its reply (its SENDDELAY is 8 bit times by default) and for gaps.
        constexpr std::uint64_t SLACK_BYTES = 8;

        /// Extra time allowed for every datagram, in microseconds, for the port's buffering.
        constexpr std::uint64_t SLACK_MICROSECONDS = 2000;
    }

    std::uint8_t crc8(std::span<const std::uint8_t> bytes)
    {
        std::uint8_t crc = 0;
        for (std::uint8_t byte : bytes)
        {
            for (int bit = 0; bit < 8; ++bit)
            {
                const bool feedback = ((crc >> 7) ^ (byte & 0x01)) != 0;
                crc = static_cast<std::uint8_t>(crc << 1);
                if (feedback)
                {
                    crc ^= 0x07;
                }
                byte = static_cast<std::uint8_t>(byte >> 1);
            }
        }
        return crc;
    }

    std::array<std::uint8_t, LONG_DATAGRAM> write_datagram(std::uint8_t address, std::uint8_t reg, std::uint32_t value)
    {
        std::array<std::uint8_t, LONG_DATAGRAM> datagram{SYNC, address, static_cast<std::uint8_t>(reg | 0x80),
            static_cast<std::uint8_t>(value >> 24), static_cast<std::uint8_t>(value >> 16),
            static_cast<std::uint8_t>(value >> 8), static_cast<std::uint8_t>(value), 0};
        datagram[7] = crc8(std::span<const std::uint8_t>(datagram.data(), 7));
        return datagram;
    }

    std::array<std::uint8_t, SHORT_DATAGRAM> read_datagram(std::uint8_t address, std::uint8_t reg)
    {
        std::array<std::uint8_t, SHORT_DATAGRAM> datagram{SYNC, address, static_cast<std::uint8_t>(reg & 0x7F), 0};
        datagram[3] = crc8(std::span<const std::uint8_t>(datagram.data(), 3));
        return datagram;
    }

    bool parse_reply(std::span<const std::uint8_t> reply, std::uint8_t reg, std::uint32_t& value)
    {
        if (reply.size() != LONG_DATAGRAM || (reply[0] & 0x0F) != SYNC || reply[1] != REPLY_ADDRESS ||
            reply[2] != (reg & 0x7F) || reply[7] != crc8(reply.first(7)))
        {
            return false;
        }
        value = (std::uint32_t{reply[3]} << 24) | (std::uint32_t{reply[4]} << 16) | (std::uint32_t{reply[5]} << 8) |
            std::uint32_t{reply[6]};
        return true;
    }

    void Write::start(std::uint8_t tx_pin, std::uint8_t address, std::uint8_t reg, std::uint32_t value,
        std::uint32_t baud_rate, std::uint64_t now)
    {
        tx_pin_ = tx_pin;
        address_ = address;
        reg_ = reg;
        value_ = value;
        const std::uint64_t ticks_per_second = hal::ticks_per_second();
        const std::uint64_t baud = std::max<std::uint32_t>(baud_rate, 1);
        byte_ticks_ = (BITS_PER_BYTE * ticks_per_second + baud - 1) / baud;
        attempt_ = 0;
        state_ = State::BUSY;
        begin_attempt(now);
    }

    Write::State Write::poll(std::uint64_t now)
    {
        if (state_ != State::BUSY)
        {
            return state_;
        }

        if (out_sent_ < out_length_)
        {
            out_sent_ += hal::driver_uart_write(tx_pin_,
                std::span<const std::uint8_t>(out_.data() + out_sent_, out_length_ - out_sent_));
        }
        if (in_received_ < in_expected_)
        {
            in_received_ += hal::driver_uart_read(tx_pin_,
                std::span<std::uint8_t>(in_.data() + in_received_, in_expected_ - in_received_));
        }
        if (in_received_ < in_expected_)
        {
            return now >= deadline_ ? retry(now) : State::BUSY;
        }

        // The echo must be exactly what was sent; a reply follows it for a read.
        if (!std::equal(out_.begin(), out_.begin() + static_cast<std::ptrdiff_t>(out_length_), in_.begin()))
        {
            return retry(now);
        }
        const std::span<const std::uint8_t> reply(in_.data() + out_length_, in_expected_ - out_length_);
        std::uint32_t count = 0;
        switch (phase_)
        {
        case Phase::READ_BEFORE:
            if (!parse_reply(reply, IFCNT, count))
            {
                return retry(now);
            }
            count_before_ = static_cast<std::uint8_t>(count);
            phase_ = Phase::WRITE;
            out_ = write_datagram(address_, reg_, value_);
            send(std::span<const std::uint8_t>(out_.data(), LONG_DATAGRAM), LONG_DATAGRAM, now);
            return State::BUSY;
        case Phase::WRITE:
        {
            phase_ = Phase::READ_AFTER;
            const auto request = read_datagram(address_, IFCNT);
            send(request, SHORT_DATAGRAM + LONG_DATAGRAM, now);
            return State::BUSY;
        }
        case Phase::READ_AFTER:
            if (!parse_reply(reply, IFCNT, count))
            {
                return retry(now);
            }
            if (static_cast<std::uint8_t>(count) != static_cast<std::uint8_t>(count_before_ + 1))
            {
                return retry(now);
            }
            state_ = State::DONE;
            return state_;
        }
        return retry(now);
    }

    void Write::send(std::span<const std::uint8_t> bytes, std::size_t expected, std::uint64_t now)
    {
        // Anything left on the line from an earlier datagram (a late reply, noise) would shift this one's bytes.
        std::array<std::uint8_t, 16> discard{};
        while (hal::driver_uart_read(tx_pin_, discard) > 0)
        {
        }
        std::copy(bytes.begin(), bytes.end(), out_.begin());
        out_length_ = bytes.size();
        out_sent_ = 0;
        in_expected_ = expected;
        in_received_ = 0;
        const std::uint64_t slack = SLACK_MICROSECONDS * hal::ticks_per_second() / 1000000;
        deadline_ = now + (expected + SLACK_BYTES) * byte_ticks_ + slack;
        out_sent_ += hal::driver_uart_write(tx_pin_, std::span<const std::uint8_t>(out_.data(), out_length_));
    }

    Write::State Write::retry(std::uint64_t now)
    {
        if (attempt_ >= ATTEMPTS)
        {
            state_ = State::FAILED;
            return state_;
        }
        begin_attempt(now);
        return State::BUSY;
    }

    void Write::begin_attempt(std::uint64_t now)
    {
        ++attempt_;
        phase_ = Phase::READ_BEFORE;
        const auto request = read_datagram(address_, IFCNT);
        send(request, SHORT_DATAGRAM + LONG_DATAGRAM, now);
    }
}
