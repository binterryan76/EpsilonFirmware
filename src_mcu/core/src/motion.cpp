#include "epsilon/motion.hpp"

#include <algorithm>
#include <cmath>
#include <utility>

namespace epsilon::motion
{
    namespace
    {
        /// Newton's method stops once the step's time is known to within this many ticks.
        constexpr Real TICK_PRECISION = 0.25;

        /// Newton's method gives up after this many iterations (it needs a handful).
        constexpr int MAX_ITERATIONS = 60;
    }

    void StepGenerator::reset(std::int64_t microstep)
    {
        active_ = false;
        started_ = false;
        microstep_ = microstep;
        last_tick_ = 0;
        piece_loaded_ = false;
        pending_ = false;
    }

    void StepGenerator::start(const Segment& segment)
    {
        segment_ = segment;
        active_ = true;
        started_ = true;
        piece_ = 0;
        u_ = 0;
        piece_loaded_ = false;
        pending_ = false;
        slope_ = 0;

        // Hermite in u = time / duration: the end tangents are the velocities times the duration.
        const Real duration = static_cast<Real>(segment.ticks);
        const Real distance = static_cast<Real>(segment.end_position - segment.start_position);
        const Real m0 = segment.start_velocity * duration;
        const Real m1 = segment.end_velocity * duration;
        a_ = m0 + m1 - 2 * distance;
        b_ = 3 * distance - 2 * m0 - m1;
        c_ = m0;

        // Split it where the curve turns, so each piece only rises or only falls.
        break_count_ = 0;
        breaks_[break_count_++] = 0;
        std::array<Real, 2> roots{};
        std::size_t root_count = 0;
        const Real qa = 3 * a_;
        const Real qb = 2 * b_;
        if (std::fabs(qa) < 1e-12 * (std::fabs(qb) + std::fabs(c_) + 1))
        {
            if (qb != 0)
            {
                roots[root_count++] = -c_ / qb;
            }
        }
        else
        {
            const Real discriminant = qb * qb - 4 * qa * c_;
            if (discriminant > 0)
            {
                const Real root = std::sqrt(discriminant);
                roots[root_count++] = (-qb - root) / (2 * qa);
                roots[root_count++] = (-qb + root) / (2 * qa);
            }
        }
        if (root_count == 2 && roots[1] < roots[0])
        {
            std::swap(roots[0], roots[1]);
        }
        for (std::size_t i = 0; i < root_count; ++i)
        {
            if (roots[i] > 0 && roots[i] < 1)
            {
                breaks_[break_count_++] = roots[i];
            }
        }
        breaks_[break_count_++] = 1;
    }

    bool StepGenerator::fill(StepQueue& queue, std::uint64_t until)
    {
        if (!active_)
        {
            return true;
        }

        constexpr Real half = static_cast<Real>(SUBSTEPS_PER_MICROSTEP) / 2;
        const Real base = static_cast<Real>(segment_.start_position);
        while (segment_.ticks > 0 && piece_ + 1 < break_count_)
        {
            const Real high = breaks_[piece_ + 1];
            if (!piece_loaded_)
            {
                if (u_ < breaks_[piece_])
                {
                    u_ = breaks_[piece_];
                    low_position_ = position(u_);
                }
                else if (piece_ == 0 && u_ == 0)
                {
                    low_position_ = 0;
                }
                high_position_ = position(high);
                slope_ = 0;
                piece_loaded_ = true;
            }
            if (high_position_ != low_position_)
            {
                const bool rising = high_position_ > low_position_;
                while (true)
                {
                    // The next crossing halfway to the neighbouring microstep, relative to the segment's start.
                    const Real centre = static_cast<Real>(microstep_ * SUBSTEPS_PER_MICROSTEP) - base;
                    const Real target = rising ? centre + half : centre - half;
                    if (rising ? high_position_ < target : high_position_ >= target)
                    {
                        break;
                    }
                    if (!pending_)
                    {
                        // Guessed from the last step along its slope: usually right to well within a tick.
                        const Real guess = slope_ != 0 ? u_ + (target - low_position_) / slope_ : -1;
                        pending_u_ = solve(u_, high, low_position_ - target, high_position_ - target, target, guess,
                            pending_position_, pending_slope_);
                        pending_tick_ = tick_at(pending_u_);
                        pending_ = true;
                    }
                    if (pending_tick_ > until || queue.full())
                    {
                        // Kept, so the next call doesn't solve it again.
                        return false;
                    }
                    queue.push(Step{pending_tick_, rising});
                    last_tick_ = pending_tick_;
                    microstep_ += rising ? 1 : -1;
                    u_ = pending_u_;
                    low_position_ = pending_position_;
                    slope_ = pending_slope_;
                    pending_ = false;
                }
            }
            ++piece_;
            u_ = high;
            low_position_ = high_position_;
            piece_loaded_ = false;
        }

        // The segment ends on the microstep of its end position, whatever rounding did on the way.
        const std::uint64_t end_tick = std::max(segment_.start_tick + segment_.ticks, last_tick_);
        if (end_tick > until)
        {
            return false;
        }
        const std::int64_t target = microstep_of(segment_.end_position);
        while (microstep_ != target)
        {
            if (queue.full())
            {
                return false;
            }
            const bool forward = target > microstep_;
            queue.push(Step{end_tick, forward});
            last_tick_ = end_tick;
            microstep_ += forward ? 1 : -1;
        }
        active_ = false;
        return true;
    }

    Real StepGenerator::velocity_at(std::uint64_t tick) const
    {
        if (!started_)
        {
            return 0;
        }
        if (tick <= segment_.start_tick || segment_.ticks == 0)
        {
            return tick <= segment_.start_tick ? segment_.start_velocity : segment_.end_velocity;
        }
        const Real u = static_cast<Real>(tick - segment_.start_tick) / static_cast<Real>(segment_.ticks);
        return u >= 1 ? segment_.end_velocity : slope(u) / static_cast<Real>(segment_.ticks);
    }

    Real StepGenerator::position_at(std::uint64_t tick) const
    {
        if (!started_)
        {
            return static_cast<Real>(microstep_ * SUBSTEPS_PER_MICROSTEP);
        }
        const auto start = static_cast<Real>(segment_.start_position);
        if (tick <= segment_.start_tick)
        {
            return start - segment_.start_velocity * static_cast<Real>(segment_.start_tick - tick);
        }
        const std::uint64_t end_tick = segment_.start_tick + segment_.ticks;
        if (tick >= end_tick)
        {
            return static_cast<Real>(segment_.end_position) + segment_.end_velocity * static_cast<Real>(tick - end_tick);
        }
        return start + position(static_cast<Real>(tick - segment_.start_tick) / static_cast<Real>(segment_.ticks));
    }

    std::size_t plan_ramp(std::uint64_t start_tick, std::int64_t start_position, std::int64_t microsteps, Real speed,
        Real acceleration, std::span<Segment, MAX_RAMP_SEGMENTS> segments)
    {
        // Whole ticks for each phase, then the speed that covers the distance exactly in them: d = v (Ta + Tc).
        const Real sign = microsteps > 0 ? 1 : -1;
        const std::int64_t distance = (microsteps > 0 ? microsteps : -microsteps) * SUBSTEPS_PER_MICROSTEP;
        const Real length = static_cast<Real>(distance);
        Real accelerating = speed / acceleration;
        Real cruising = (length - speed * accelerating) / speed;
        if (cruising <= 0)
        {
            accelerating = std::sqrt(length / acceleration);
            cruising = 0;
        }
        const auto ramp_ticks = static_cast<std::uint64_t>(std::max<Real>(1, std::ceil(accelerating)));
        const auto cruise_ticks = static_cast<std::uint64_t>(std::ceil(cruising));
        const Real top = length / static_cast<Real>(ramp_ticks + cruise_ticks);
        const std::int64_t ramp = cruise_ticks == 0
            ? distance / 2
            : std::min<std::int64_t>(distance / 2, std::llround(top * static_cast<Real>(ramp_ticks) / 2));
        const Real ramp_top = cruise_ticks == 0 ? 2 * static_cast<Real>(ramp) / static_cast<Real>(ramp_ticks) : top;
        const auto direction = static_cast<std::int64_t>(sign);

        std::size_t count = 0;
        std::uint64_t tick = start_tick;
        std::int64_t position = start_position;
        const auto add = [&](std::uint64_t ticks, std::int64_t change, Real from, Real to)
        {
            segments[count++] = Segment{tick, ticks, position, position + direction * change, sign * from, sign * to};
            tick += ticks;
            position += direction * change;
        };
        add(ramp_ticks, ramp, 0, ramp_top);
        if (cruise_ticks > 0)
        {
            add(cruise_ticks, distance - 2 * ramp, ramp_top, ramp_top);
        }
        add(ramp_ticks, cruise_ticks > 0 ? ramp : distance - ramp, ramp_top, 0);
        return count;
    }

    Real StepGenerator::position(Real u) const
    {
        return ((a_ * u + b_) * u + c_) * u;
    }

    Real StepGenerator::slope(Real u) const
    {
        return (3 * a_ * u + 2 * b_) * u + c_;
    }

    Real StepGenerator::solve(Real low, Real high, Real low_error, Real high_error, Real target, Real guess, Real& at,
        Real& rate) const
    {
        // Newton's method, kept inside [low, high] where the curve crosses the target once, from the guess if it is
        // inside, otherwise from where the chord crosses.
        if ((low_error > 0) == (high_error > 0))
        {
            const Real u = std::fabs(low_error) <= std::fabs(high_error) ? low : high;
            at = position(u);
            rate = 0;
            return u;
        }
        const Real duration = static_cast<Real>(segment_.ticks);
        Real u = guess > low && guess < high ? guess : low + (high - low) * (low_error / (low_error - high_error));
        for (int i = 0; i < MAX_ITERATIONS; ++i)
        {
            const Real error = position(u) - target;
            if (error == 0)
            {
                at = target;
                rate = slope(u);
                return u;
            }
            if ((error > 0) == (low_error > 0))
            {
                low = u;
                low_error = error;
            }
            else
            {
                high = u;
                high_error = error;
            }
            if ((high - low) * duration < TICK_PRECISION)
            {
                break;
            }
            const Real derivative = slope(u);
            Real next = derivative != 0 ? u - error / derivative : low;
            if (!(next > low && next < high))
            {
                next = (low + high) / 2;
            }
            if (std::fabs(next - u) * duration < TICK_PRECISION)
            {
                // Newton's error shrinks as the square of its correction, so a correction this small leaves next far
                // closer than a tick to the step. Its position comes from the tangent at u.
                at = target + error + derivative * (next - u);
                rate = derivative;
                return next;
            }
            u = next;
        }
        const Real middle = (low + high) / 2;
        at = position(middle);
        rate = slope(middle);
        return middle;
    }

    std::uint64_t StepGenerator::tick_at(Real u) const
    {
        const auto offset = static_cast<std::uint64_t>(std::llround(u * static_cast<Real>(segment_.ticks)));
        return std::max(segment_.start_tick + offset, last_tick_);
    }
}
