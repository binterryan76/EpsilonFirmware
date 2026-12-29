#pragma once

/// @file
/// The board's saved settings: what it runs from power-up without the host. Today these are its temperature controlled
/// fans (CONFIG_TEMPERATURE_FAN) and the thermistors they read. Pure encoding and decoding; the core decides when to
/// save, and the port keeps the bytes across power cycles (hal::load_settings(), hal::save_settings()).
///
/// The bytes are: the magic "EPS" and FORMAT_VERSION, the thermistor count and each thermistor (pin, then pull-up and
/// a, b, c as little endian floats), the fan count and each fan (pin, thermometer pin, inverted, then on_temp and
/// hysteresis in millikelvin as little endian 32-bit numbers), and the CRC16 of everything before it (framing::crc16()),
/// little endian. Anything else (an erased flash sector, another version) decodes as nothing saved.

#include <array>
#include <cstddef>
#include <cstdint>
#include <span>

#include "epsilon/thermal.hpp"

namespace epsilon::settings
{
    /// The format's version, after the magic. Bump it whenever the format changes, so old bytes are ignored.
    inline constexpr std::uint8_t FORMAT_VERSION = 1;

    /// The most bytes the settings take: hal::save_settings() must keep at least this many.
    inline constexpr std::size_t MAX_BYTES = 256;

    /// A saved thermistor (CONFIG_THERMISTOR).
    struct SavedThermistor
    {
        std::uint8_t pin = 0;        ///< Its analog input.
        thermal::Thermistor model{}; ///< Its pull-up and coefficients (saved as floats, as they arrived).
    };

    /// A saved temperature controlled fan (CONFIG_TEMPERATURE_FAN).
    struct SavedFan
    {
        std::uint8_t pin = 0;             ///< Its digital output.
        std::uint8_t thermometer_pin = 0; ///< The pin of the thermistor it follows.
        bool inverted = false;            ///< The fan is on when its pin is low.
        std::uint32_t on_millikelvin = 0; ///< It switches on at this temperature or above.
        std::uint32_t hysteresis_millikelvin = 0; ///< And off below on_millikelvin minus this.
    };

    /// Everything saved.
    struct Settings
    {
        std::array<SavedThermistor, thermal::MAX_THERMOMETERS> thermistors{}; ///< The first thermistor_count are used.
        std::size_t thermistor_count = 0;
        std::array<SavedFan, thermal::MAX_TEMPERATURE_FANS> fans{}; ///< The first fan_count are used.
        std::size_t fan_count = 0;
    };

    /// Encodes settings.
    /// @param settings The settings (counts at most their arrays' sizes).
    /// @param out Where to put the bytes (MAX_BYTES is always enough).
    /// @return The number of bytes written to the start of @p out, or 0 if they don't fit.
    std::size_t encode(const Settings& settings, std::span<std::uint8_t> out);

    /// Decodes settings saved by encode().
    /// @param bytes The bytes, possibly followed by others (such as the rest of a flash page).
    /// @param settings Receives the settings; left empty if the bytes aren't valid settings.
    /// @return True if the bytes held valid settings of FORMAT_VERSION.
    bool decode(std::span<const std::uint8_t> bytes, Settings& settings);
}
