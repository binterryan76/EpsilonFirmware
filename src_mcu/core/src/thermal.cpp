#include "epsilon/thermal.hpp"

#include <algorithm>
#include <cmath>

namespace epsilon::thermal
{
    double temperature(const Thermistor& thermistor, double fraction)
    {
        // A reading at either end of the ADC's range is a disconnected (1) or shorted (0) thermistor.
        if (!(fraction > 0.0) || !(fraction < 1.0))
        {
            return 0.0;
        }
        const double resistance = thermistor.pullup * fraction / (1.0 - fraction);
        const double log_r = std::log(resistance);
        const double inverse = thermistor.a + thermistor.b * log_r + thermistor.c * log_r * log_r * log_r;
        if (!(inverse > 0.0) || !std::isfinite(inverse))
        {
            return 0.0;
        }
        return 1.0 / inverse;
    }

    double fraction(const Thermistor& thermistor, double kelvin)
    {
        if (!(kelvin > 0.0) || thermistor.b == 0.0)
        {
            return 1.0;
        }
        // Solves a + b x + c x^3 = 1/T for x = ln(R), by Newton's method from the solution without c.
        const double target = 1.0 / kelvin;
        double log_r = (target - thermistor.a) / thermistor.b;
        for (int i = 0; i < 20 && thermistor.c != 0.0; ++i)
        {
            const double value = thermistor.a + thermistor.b * log_r + thermistor.c * log_r * log_r * log_r - target;
            const double slope = thermistor.b + 3.0 * thermistor.c * log_r * log_r;
            if (slope == 0.0)
            {
                break;
            }
            log_r -= value / slope;
        }
        const double resistance = std::exp(log_r);
        return resistance / (resistance + thermistor.pullup);
    }

    bool fan_on(bool was_on, double kelvin, double on_temp, double hysteresis)
    {
        if (!(kelvin > 0.0) || kelvin >= on_temp)
        {
            return true;
        }
        return was_on && kelvin >= on_temp - hysteresis;
    }

    void Controller::configure(const ControllerConfig& config)
    {
        *this = Controller{};
        config_ = config;
    }

    void Controller::set_target(double kelvin)
    {
        if (kelvin <= 0.0)
        {
            kelvin = 0.0;
            prev_integral_ = 0.0;
        }
        target_ = kelvin;
    }

    double Controller::update(double kelvin, double dt, Verdict& verdict)
    {
        clock_ += dt;
        verdict = check(kelvin, dt);

        // Klipper's ControlPID: the derivative is smoothed over MIN_DERIVATIVE_TIME, and the integral is kept between
        // 0 and what gives max_power on its own, and only grows while the output isn't clamped.
        const double difference = has_previous_ ? kelvin - prev_temp_ : 0.0;
        const double derivative = dt >= MIN_DERIVATIVE_TIME
            ? difference / dt
            : (prev_derivative_ * (MIN_DERIVATIVE_TIME - dt) + difference) / MIN_DERIVATIVE_TIME;
        prev_temp_ = kelvin;
        prev_derivative_ = derivative;
        has_previous_ = true;
        if (target_ <= 0.0)
        {
            prev_integral_ = 0.0;
            return 0.0;
        }

        const double error = target_ - kelvin;
        double integral = prev_integral_ + error * dt;
        const double integral_max = config_.ki > 0.0 ? config_.max_power / config_.ki : 0.0;
        integral = std::clamp(integral, 0.0, integral_max);
        const double output = config_.kp * error + config_.ki * integral - config_.kd * derivative;
        const double bounded = std::clamp(output, 0.0, config_.max_power);
        if (output == bounded)
        {
            prev_integral_ = integral;
        }
        return bounded;
    }

    Verdict Controller::check(double kelvin, double dt)
    {
        // Klipper's verify_heater, with the error added up per second of updates.
        const double target = target_;
        if (target <= 0.0 || kelvin >= target - config_.hysteresis)
        {
            // Near the target (or off): nothing to check.
            approaching_ = false;
            starting_ = false;
            if (target > 0.0)
            {
                gave_up_ = false;
            }
            if (kelvin <= target + config_.hysteresis)
            {
                error_ = 0.0;
            }
            last_target_ = target;
            return Verdict::OK;
        }

        error_ += (target - config_.hysteresis - kelvin) * dt;
        if (!approaching_)
        {
            if (target != last_target_)
            {
                // A new target: it must start gaining.
                approaching_ = true;
                starting_ = true;
                gave_up_ = false;
                goal_temp_ = kelvin + config_.heating_gain;
                goal_time_ = clock_ + config_.gain_time;
            }
            else if (error_ >= config_.max_error)
            {
                last_target_ = target;
                return gave_up_ ? Verdict::UNREACHABLE : Verdict::RUNAWAY;
            }
        }
        else if (kelvin >= goal_temp_)
        {
            // Still gaining.
            starting_ = false;
            error_ = 0.0;
            goal_temp_ = kelvin + config_.heating_gain;
            goal_time_ = clock_ + config_.gain_time;
        }
        else if (clock_ >= goal_time_)
        {
            // It stopped gaining: from now on the error adds up.
            approaching_ = false;
            gave_up_ = true;
        }
        else if (starting_)
        {
            // A heater cooling after its target was raised gets its goal from its lowest temperature.
            goal_temp_ = std::min(goal_temp_, kelvin + config_.heating_gain);
        }
        last_target_ = target;
        return Verdict::OK;
    }
}
