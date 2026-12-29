#pragma once

/// @file
/// Step generation: turns a stepper's cubic Hermite curve (from MOVE) into exact step times. Portable: the core fills
/// one StepQueue per stepper, and the port drains them (the desktop port records each step, the RP2040 port drives the
/// step and direction pins).

#include <array>
#include <cstddef>
#include <cstdint>
#include <span>

namespace epsilon::motion
{
    /// Curve positions are in substeps, this many to a microstep (CurveFitter.SUBSTEPS_PER_MICROSTEP on the host).
    inline constexpr std::int64_t SUBSTEPS_PER_MICROSTEP = 256;

    /// Steps each stepper's queue holds between the evaluator and the port.
    inline constexpr std::size_t STEP_QUEUE_LENGTH = 256;

    /// Steps each stepper's babystep queue holds: babysteps are slow, so a few milliseconds of them are few.
    inline constexpr std::size_t BABYSTEP_QUEUE_LENGTH = 32;

    /// Segments of one babystep ramp: speeding up, cruising, slowing down.
    inline constexpr std::size_t MAX_RAMP_SEGMENTS = 3;

    /// The arithmetic of the evaluator. Double for now; the RP2040 has no FPU, so stage 5 part 4 measures it there.
    using Real = double;

    /// The microstep a curve position is on: the nearest one, halfway rounding up. A stepper steps when its curve
    /// crosses halfway between two microsteps.
    /// @param substeps A position in substeps.
    /// @return The microstep.
    constexpr std::int64_t microstep_of(std::int64_t substeps)
    {
        const std::int64_t shifted = substeps + SUBSTEPS_PER_MICROSTEP / 2;
        return shifted >= 0 ? shifted / SUBSTEPS_PER_MICROSTEP : -((-shifted + SUBSTEPS_PER_MICROSTEP - 1) / SUBSTEPS_PER_MICROSTEP);
    }

    /// One step: when, and which way.
    struct Step
    {
        std::uint64_t tick = 0; ///< Board clock tick of the step.
        bool forward = false;   ///< True for a step in the positive direction.
    };

    /// A ring buffer of steps for one stepper, filled by the evaluator and drained by the port. It works on storage
    /// it doesn't own, so queues of different lengths share the generator's code; StepBuffer gives it its storage.
    class StepQueue
    {
    public:
        /// Makes an empty queue over storage.
        /// @param storage Where the steps go; it must outlive the queue.
        explicit StepQueue(std::span<Step> storage) : steps_(storage)
        {
        }

        StepQueue(const StepQueue&) = delete;
        StepQueue& operator=(const StepQueue&) = delete;

        /// @return True if no more steps fit.
        bool full() const
        {
            return count_ == steps_.size();
        }

        /// @return True if it holds no steps.
        bool empty() const
        {
            return count_ == 0;
        }

        /// @return The oldest step. Only valid if not empty().
        const Step& front() const
        {
            return steps_[head_];
        }

        /// Adds a step after the others. Only valid if not full().
        /// @param step The step.
        void push(const Step& step)
        {
            steps_[(head_ + count_) % steps_.size()] = step;
            ++count_;
        }

        /// Removes the oldest step. Only valid if not empty().
        void pop()
        {
            head_ = (head_ + 1) % steps_.size();
            --count_;
        }

        /// Removes every step.
        void clear()
        {
            head_ = 0;
            count_ = 0;
        }

    private:
        std::span<Step> steps_;
        std::size_t head_ = 0;
        std::size_t count_ = 0;
    };

    /// The storage of a StepBuffer, a base so it is built before the queue that uses it.
    /// @tparam LENGTH Steps it holds.
    template <std::size_t LENGTH>
    struct StepStorage
    {
        std::array<Step, LENGTH> steps{}; ///< The steps.
    };

    /// A StepQueue with its own storage.
    /// @tparam LENGTH Steps it holds.
    template <std::size_t LENGTH>
    class StepBuffer : private StepStorage<LENGTH>, public StepQueue
    {
    public:
        /// Makes an empty queue.
        StepBuffer() : StepQueue(StepStorage<LENGTH>::steps)
        {
        }
    };

    /// One cubic Hermite segment of a stepper's curve, in board units.
    struct Segment
    {
        std::uint64_t start_tick = 0;    ///< Board tick it starts at.
        std::uint64_t ticks = 0;         ///< Its duration.
        std::int64_t start_position = 0; ///< Substeps at its start.
        std::int64_t end_position = 0;   ///< Substeps at its end.
        Real start_velocity = 0;         ///< Substeps per tick at its start.
        Real end_velocity = 0;           ///< Substeps per tick at its end.
    };

    /// Walks one segment at a time of a stepper's curve and turns it into steps, a few at a time so the queue never
    /// overflows and the steps are never calculated further ahead than needed. Within each stretch where the curve
    /// only rises or only falls, each step's time is where the curve crosses halfway between two microsteps, solved
    /// with Newton's method kept inside the stretch. Step counts are kept in integers: a segment always ends on the
    /// microstep of its end position, so floating point rounding can never add or lose a step.
    class StepGenerator
    {
    public:
        /// Forgets any segment and sets the microstep the stepper is on.
        /// @param microstep The microstep.
        void reset(std::int64_t microstep);

        /// Starts a segment. The previous one must be finished.
        /// @param segment The segment.
        void start(const Segment& segment);

        /// Calculates the segment's next steps, up to a tick, into a queue.
        /// @param queue Where the steps go; filling stops when it is full.
        /// @param until The last tick to calculate steps for.
        /// @return True once the segment is finished (every one of its steps is in the queue).
        bool fill(StepQueue& queue, std::uint64_t until);

        /// @return True if no segment is started or the started one is finished.
        bool idle() const
        {
            return !active_;
        }

        /// @return The microstep after the last step calculated.
        std::int64_t microstep() const
        {
            return microstep_;
        }

        /// The curve's velocity at a tick, from the segment started last: its start velocity before it, its end
        /// velocity after it. Steps are calculated a little ahead, so the segment started last is at most that far
        /// ahead of now; a stop uses this to know how fast a stepper is moving.
        /// @param tick A board tick.
        /// @return Substeps per tick, 0 if no segment was started since reset().
        Real velocity_at(std::uint64_t tick) const;

        /// The curve's position at a tick, from the segment started last: before it, its start extended back at its
        /// start velocity; after it, its end extended at its end velocity. Probing uses this to find where a stepper
        /// was, finer than a microstep, when the probe triggered.
        /// @param tick A board tick.
        /// @return Substeps, the generator's microstep in substeps if no segment was started since reset().
        Real position_at(std::uint64_t tick) const;

    private:
        bool started_ = false;            ///< A segment was started since reset().
        Real position(Real u) const;
        Real slope(Real u) const;
        Real solve(Real low, Real high, Real low_error, Real high_error, Real target, Real guess, Real& at,
            Real& rate) const;
        std::uint64_t tick_at(Real u) const;

        bool active_ = false;
        Segment segment_{};
        Real a_ = 0, b_ = 0, c_ = 0;      ///< position(u) = ((a u + b) u + c) u, in substeps from the start.
        std::array<Real, 4> breaks_{};    ///< 0, the turning points in (0, 1), then 1.
        std::size_t break_count_ = 0;
        std::size_t piece_ = 0;           ///< The stretch being walked: breaks_[piece_] to breaks_[piece_ + 1].
        Real u_ = 0;                      ///< How far the steps calculated so far go, from 0 to 1.
        std::int64_t microstep_ = 0;      ///< The microstep after the last step calculated.
        std::uint64_t last_tick_ = 0;     ///< The last step's tick, so steps never go back in time.

        // Kept between steps and calls, so each step costs about one evaluation of the curve: on boards without an
        // FPU (the RP2040) every operation on a Real is a call into software.
        bool piece_loaded_ = false;       ///< low_position_ and high_position_ are for piece_.
        Real low_position_ = 0;           ///< position(u_).
        Real high_position_ = 0;          ///< position(breaks_[piece_ + 1]).
        Real slope_ = 0;                  ///< slope() near u_, to guess the next step from; 0 if unknown.
        bool pending_ = false;            ///< The next step is solved but wasn't due (or the queue was full).
        Real pending_u_ = 0;              ///< Where it is, from 0 to 1.
        Real pending_position_ = 0;       ///< position(pending_u_).
        Real pending_slope_ = 0;          ///< slope() near pending_u_.
        std::uint64_t pending_tick_ = 0;  ///< Its tick.
    };

    /// Plans a babystep ramp: a move of whole microsteps from rest to rest, as at most MAX_RAMP_SEGMENTS segments
    /// that speed up at a constant acceleration, cruise and slow down (a trapezoid, or a triangle if it is short).
    /// @param start_tick Board tick it starts at.
    /// @param start_position Substeps it starts at (a whole microstep).
    /// @param microsteps How far it moves, either way; not 0.
    /// @param speed Its top speed in substeps per tick, above 0.
    /// @param acceleration Its acceleration in substeps per tick squared, above 0.
    /// @param segments Receives the segments, back to back.
    /// @return How many segments it took.
    std::size_t plan_ramp(std::uint64_t start_tick, std::int64_t start_position, std::int64_t microsteps, Real speed,
        Real acceleration, std::span<Segment, MAX_RAMP_SEGMENTS> segments);
}
