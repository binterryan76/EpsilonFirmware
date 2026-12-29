#pragma once

/// @file
/// Temperatures: reading a thermistor and holding a heater at a target with a PID loop, checking that the heater
/// heats as it should. Pure calculations; the core samples the pins, switches the heaters and reports faults.

#include <cstddef>
#include <cstdint>

namespace epsilon::thermal
{
    /// The most thermistors a board reads (CONFIG_THERMISTOR).
    inline constexpr std::size_t MAX_THERMOMETERS = 8;

    /// The most temperature controllers a board runs (CONFIG_HEATER).
    inline constexpr std::size_t MAX_HEATERS = 8;

    /// The most temperature controlled fans a board runs (CONFIG_TEMPERATURE_FAN).
    inline constexpr std::size_t MAX_TEMPERATURE_FANS = 8;

    /// An NTC thermistor from an analog input to ground, with a pull-up resistor from the input to the ADC's reference.
    struct Thermistor
    {
        double pullup = 4700; ///< The pull-up resistor, in ohms.
        double a = 0;         ///< Steinhart-Hart coefficients: 1/T = a + b ln(R) + c ln(R)^3, T in kelvin, R in ohms.
        double b = 0;
        double c = 0;
    };

    /// Works out a thermistor's temperature from what the ADC reads.
    /// @param thermistor The thermistor.
    /// @param fraction The reading as a fraction of the ADC's reference (0 to 1).
    /// @return The temperature in kelvin, or 0 if the reading means the thermistor is disconnected or shorted (a
    /// reading of 0 or 1, or coefficients that give no temperature).
    double temperature(const Thermistor& thermistor, double fraction);

    /// What the ADC reads for a temperature: the inverse of temperature(), used to simulate thermistors.
    /// @param thermistor The thermistor.
    /// @param kelvin The temperature (above 0).
    /// @return The reading as a fraction of the ADC's reference (0 to 1).
    double fraction(const Thermistor& thermistor, double kelvin);

    /// Decides whether a temperature controlled fan (CONFIG_TEMPERATURE_FAN) runs: on from on_temp up, off below
    /// on_temp - hysteresis, as it was in between, and on for a reading that means the thermistor is disconnected or
    /// shorted, so a fan that cools something hot fails safe.
    /// @param was_on Whether the fan runs now.
    /// @param kelvin The thermistor's temperature, 0 for a disconnected or shorted thermistor (as temperature() gives).
    /// @param on_temp The temperature it switches on at, in kelvin.
    /// @param hysteresis How far below on_temp it switches off, in kelvin.
    /// @return Whether the fan should run.
    bool fan_on(bool was_on, double kelvin, double on_temp, double hysteresis);

    /// How a temperature controller (CONFIG_HEATER) controls its heater and checks it. Temperatures in kelvin, times in
    /// seconds, power from 0 to 1.
    struct ControllerConfig
    {
        double kp = 0;           ///< Power per kelvin of error.
        double ki = 0;           ///< Power per kelvin second of error.
        double kd = 0;           ///< Power per kelvin per second the temperature rises.
        double max_power = 1;    ///< The most power the heater is given.
        double min_temp = 0;     ///< Below this while heating, the thermistor is taken as disconnected.
        double max_temp = 0;     ///< Above this, the heater is running away.
        double max_target = 0;   ///< Targets (with offsets) are clamped to this.
        double hysteresis = 5;   ///< How far below its target the heater may be without being checked.
        double max_error = 120;  ///< Kelvin seconds below target - hysteresis before the heater faults.
        double gain_time = 20;   ///< How long the heater may take to gain heating_gain while approaching its target.
        double heating_gain = 2; ///< How much it must gain in that time.
    };

    /// What Controller::update() found.
    enum class Verdict : std::uint8_t
    {
        OK,          ///< The heater behaves.
        RUNAWAY,     ///< It reached its target, then fell too far below it for too long.
        UNREACHABLE, ///< It stopped approaching its target.
    };

    /// A temperature controller's PID loop and heater check, run at a regular interval on a filtered temperature.
    /// The check is Klipper's verify_heater: while the heater is more than hysteresis below its target it must gain
    /// heating_gain every gain_time, and once it stops gaining the error below the target can only add up to max_error.
    class Controller
    {
    public:
        /// Sets the controller up, off.
        /// @param config Its gains and limits.
        void configure(const ControllerConfig& config);

        /// @return Its gains and limits.
        const ControllerConfig& config() const
        {
            return config_;
        }

        /// Sets the temperature to hold. A new target restarts the heater check.
        /// @param kelvin The target, or 0 to turn the heater off.
        void set_target(double kelvin);

        /// @return The target, 0 if the heater is off.
        double target() const
        {
            return target_;
        }

        /// Runs the PID loop and the check once.
        /// @param kelvin The temperature now (above 0).
        /// @param dt Seconds since the previous update (above 0).
        /// @param verdict Receives what the check found.
        /// @return The power to give the heater until the next update, 0 to max_power.
        double update(double kelvin, double dt, Verdict& verdict);

    private:
        /// Seconds over which the temperature's rate of rise is smoothed for the derivative term.
        static constexpr double MIN_DERIVATIVE_TIME = 2.0;

        Verdict check(double kelvin, double dt);

        ControllerConfig config_{};
        double target_ = 0;
        double clock_ = 0;            ///< Seconds of updates since it was configured.
        bool has_previous_ = false;   ///< prev_temp_ holds a temperature.
        double prev_temp_ = 0;
        double prev_derivative_ = 0;  ///< Kelvin per second.
        double prev_integral_ = 0;    ///< Kelvin seconds.
        double last_target_ = 0;      ///< The target the check last saw.
        bool approaching_ = false;    ///< The heater is heating toward its target.
        bool starting_ = false;       ///< It hasn't gained heating_gain since the target was set.
        bool gave_up_ = false;        ///< It stopped approaching before it reached the target.
        double goal_temp_ = 0;        ///< What it must reach by goal_time_.
        double goal_time_ = 0;
        double error_ = 0;            ///< Kelvin seconds below target - hysteresis.
    };
}
