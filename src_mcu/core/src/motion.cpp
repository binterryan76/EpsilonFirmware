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
        microstep_ = microstep;
        last_tick_ = 0;
    }

    void StepGenerator::start(const Segment& segment)
    {
        segment_ = segment;
        active_ = true;
        piece_ = 0;
        u_ = 0;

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
            Real low = std::max(u_, breaks_[piece_]);
            const Real high = breaks_[piece_ + 1];
            const Real low_position = position(low);
            const Real high_position = position(high);
            if (high_position != low_position)
            {
                const bool rising = high_position > low_position;
                while (true)
                {
                    // The next crossing halfway to the neighbouring microstep, relative to the segment's start.
                    const Real centre = static_cast<Real>(microstep_ * SUBSTEPS_PER_MICROSTEP) - base;
                    const Real target = rising ? centre + half : centre - half;
                    if (rising ? high_position < target : high_position >= target)
                    {
                        break;
                    }
                    const Real u = solve(low, high, target);
                    const std::uint64_t tick = tick_at(u);
                    if (tick > until || queue.full())
                    {
                        u_ = low;
                        return false;
                    }
                    queue.push(Step{tick, rising});
                    last_tick_ = tick;
                    microstep_ += rising ? 1 : -1;
                    low = u;
                    u_ = u;
                }
            }
            ++piece_;
            u_ = high;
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

    Real StepGenerator::position(Real u) const
    {
        return ((a_ * u + b_) * u + c_) * u;
    }

    Real StepGenerator::slope(Real u) const
    {
        return (3 * a_ * u + 2 * b_) * u + c_;
    }

    Real StepGenerator::solve(Real low, Real high, Real target) const
    {
        // Newton's method, kept inside [low, high] where the curve crosses the target once.
        Real low_error = position(low) - target;
        Real high_error = position(high) - target;
        if ((low_error > 0) == (high_error > 0))
        {
            return std::fabs(low_error) <= std::fabs(high_error) ? low : high;
        }
        const Real duration = static_cast<Real>(segment_.ticks);
        Real u = low + (high - low) * (low_error / (low_error - high_error));
        for (int i = 0; i < MAX_ITERATIONS; ++i)
        {
            const Real error = position(u) - target;
            if (error == 0)
            {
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
            if (std::fabs(next - u) * duration < TICK_PRECISION / 16)
            {
                return next;
            }
            u = next;
        }
        return (low + high) / 2;
    }

    std::uint64_t StepGenerator::tick_at(Real u) const
    {
        const auto offset = static_cast<std::uint64_t>(std::llround(u * static_cast<Real>(segment_.ticks)));
        return std::max(segment_.start_tick + offset, last_tick_);
    }
}
