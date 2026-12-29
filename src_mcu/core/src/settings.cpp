#include "epsilon/settings.hpp"

#include <bit>

#include "epsilon/framing.hpp"

namespace epsilon::settings
{
    namespace
    {
        /// The bytes every saved settings block starts with, before FORMAT_VERSION.
        constexpr std::array<std::uint8_t, 3> MAGIC{'E', 'P', 'S'};

        /// Bytes per saved thermistor and per saved fan.
        constexpr std::size_t THERMISTOR_BYTES = 1 + 4 * 4;
        constexpr std::size_t FAN_BYTES = 3 + 2 * 4;

        /// Writes bytes in order into a span, remembering whether everything fit.
        class Writer
        {
        public:
            explicit Writer(std::span<std::uint8_t> out) : out_(out)
            {
            }

            void u8(std::uint8_t value)
            {
                if (length_ < out_.size())
                {
                    out_[length_] = value;
                }
                else
                {
                    overflow_ = true;
                }
                ++length_;
            }

            void u32(std::uint32_t value)
            {
                for (int shift = 0; shift < 32; shift += 8)
                {
                    u8(static_cast<std::uint8_t>(value >> shift));
                }
            }

            void f32(double value)
            {
                u32(std::bit_cast<std::uint32_t>(static_cast<float>(value)));
            }

            std::size_t length() const
            {
                return length_;
            }

            bool overflow() const
            {
                return overflow_;
            }

        private:
            std::span<std::uint8_t> out_;
            std::size_t length_ = 0;
            bool overflow_ = false;
        };

        /// Reads bytes in order from a span, remembering whether it ran past the end.
        class Reader
        {
        public:
            explicit Reader(std::span<const std::uint8_t> bytes) : bytes_(bytes)
            {
            }

            std::uint8_t u8()
            {
                if (position_ >= bytes_.size())
                {
                    underflow_ = true;
                    return 0;
                }
                return bytes_[position_++];
            }

            std::uint32_t u32()
            {
                std::uint32_t value = 0;
                for (int shift = 0; shift < 32; shift += 8)
                {
                    value |= static_cast<std::uint32_t>(u8()) << shift;
                }
                return value;
            }

            double f32()
            {
                return static_cast<double>(std::bit_cast<float>(u32()));
            }

            std::size_t position() const
            {
                return position_;
            }

            bool underflow() const
            {
                return underflow_;
            }

        private:
            std::span<const std::uint8_t> bytes_;
            std::size_t position_ = 0;
            bool underflow_ = false;
        };
    }

    std::size_t encode(const Settings& settings, std::span<std::uint8_t> out)
    {
        if (settings.thermistor_count > settings.thermistors.size() || settings.fan_count > settings.fans.size())
        {
            return 0;
        }
        Writer writer(out);
        for (const std::uint8_t byte : MAGIC)
        {
            writer.u8(byte);
        }
        writer.u8(FORMAT_VERSION);
        writer.u8(static_cast<std::uint8_t>(settings.thermistor_count));
        for (std::size_t index = 0; index < settings.thermistor_count; ++index)
        {
            const SavedThermistor& thermistor = settings.thermistors[index];
            writer.u8(thermistor.pin);
            writer.f32(thermistor.model.pullup);
            writer.f32(thermistor.model.a);
            writer.f32(thermistor.model.b);
            writer.f32(thermistor.model.c);
        }
        writer.u8(static_cast<std::uint8_t>(settings.fan_count));
        for (std::size_t index = 0; index < settings.fan_count; ++index)
        {
            const SavedFan& fan = settings.fans[index];
            writer.u8(fan.pin);
            writer.u8(fan.thermometer_pin);
            writer.u8(fan.inverted ? 1 : 0);
            writer.u32(fan.on_millikelvin);
            writer.u32(fan.hysteresis_millikelvin);
        }
        if (writer.overflow() || writer.length() + 2 > out.size())
        {
            return 0;
        }
        const std::uint16_t crc = framing::crc16(out.first(writer.length()));
        writer.u8(static_cast<std::uint8_t>(crc));
        writer.u8(static_cast<std::uint8_t>(crc >> 8));
        return writer.length();
    }

    bool decode(std::span<const std::uint8_t> bytes, Settings& settings)
    {
        settings = Settings{};
        Reader reader(bytes);
        for (const std::uint8_t byte : MAGIC)
        {
            if (reader.u8() != byte)
            {
                return false;
            }
        }
        if (reader.u8() != FORMAT_VERSION)
        {
            return false;
        }

        Settings decoded{};
        decoded.thermistor_count = reader.u8();
        if (decoded.thermistor_count > decoded.thermistors.size() ||
            bytes.size() < reader.position() + decoded.thermistor_count * THERMISTOR_BYTES)
        {
            return false;
        }
        for (std::size_t index = 0; index < decoded.thermistor_count; ++index)
        {
            SavedThermistor& thermistor = decoded.thermistors[index];
            thermistor.pin = reader.u8();
            thermistor.model.pullup = reader.f32();
            thermistor.model.a = reader.f32();
            thermistor.model.b = reader.f32();
            thermistor.model.c = reader.f32();
        }
        decoded.fan_count = reader.u8();
        if (decoded.fan_count > decoded.fans.size() || bytes.size() < reader.position() + decoded.fan_count * FAN_BYTES)
        {
            return false;
        }
        for (std::size_t index = 0; index < decoded.fan_count; ++index)
        {
            SavedFan& fan = decoded.fans[index];
            fan.pin = reader.u8();
            fan.thermometer_pin = reader.u8();
            fan.inverted = reader.u8() != 0;
            fan.on_millikelvin = reader.u32();
            fan.hysteresis_millikelvin = reader.u32();
        }

        const std::size_t length = reader.position();
        const std::uint16_t crc = static_cast<std::uint16_t>(reader.u8() | (reader.u8() << 8));
        if (reader.underflow() || crc != framing::crc16(bytes.first(length)))
        {
            return false;
        }
        settings = decoded;
        return true;
    }
}
