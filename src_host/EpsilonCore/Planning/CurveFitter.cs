namespace EpsilonCore.Planning;

/// <summary>
/// One sample of an actuator's planned motion, in the units curves are sent in.
/// </summary>
/// <param name="Time">Seconds from the start of the move.</param>
/// <param name="Position">Substeps (see <see cref="CurveFitter.SUBSTEPS_PER_MICROSTEP"/>) from the move's start.</param>
/// <param name="Velocity">Substeps per second.</param>
public readonly record struct CurveSample(double Time, double Position, double Velocity);

/// <summary>
/// One cubic Hermite segment of an actuator's curve, as <c>MOVE</c> sends it. It starts where the previous segment
/// ended (position and velocity) and ends at its own.
/// </summary>
/// <param name="Ticks">Its duration in board clock ticks.</param>
/// <param name="Position">Its end position, in substeps from its start.</param>
/// <param name="Velocity">Its end velocity, in substeps per second.</param>
public readonly record struct CurveSegment(ulong Ticks, long Position, long Velocity);

/// <summary>
/// Fits cubic Hermite segments to an actuator's planned motion, within a tolerance. Each segment ends at a sample
/// (its knot), with the knot's position and velocity rounded to the integers sent on the wire and its time rounded to
/// a board tick, so the board's curve passes exactly through every knot and the rounding never adds up. Segments are
/// made as long as the tolerance allows, checked against every sample they span. Pure and thread safe.
/// </summary>
public static class CurveFitter
{
    /// <summary>
    /// Curves are sent in substeps, this many to a microstep, so knots inside a move don't have to fall on whole
    /// microsteps. Moves still start and end on whole microsteps.
    /// </summary>
    public const int SUBSTEPS_PER_MICROSTEP = 256;

    /// <summary>
    /// The longest segment, in seconds, so the board's arithmetic stays in range.
    /// </summary>
    public const double MAX_SEGMENT_SECONDS = 1.0;

    /// <summary>
    /// Rounds the samples to knots: positions and velocities to integers, times to board ticks from the first
    /// sample.
    /// </summary>
    /// <param name="samples">The samples, in time order.</param>
    /// <param name="ticksPerSecond">The board's clock rate.</param>
    /// <returns>Each sample's tick, position and velocity as sent.</returns>
    public static (ulong[] Ticks, long[] Positions, long[] Velocities) Knots(IReadOnlyList<CurveSample> samples,
        double ticksPerSecond)
    {
        ulong[] ticks = new ulong[samples.Count];
        long[] positions = new long[samples.Count];
        long[] velocities = new long[samples.Count];
        for (int i = 0; i < samples.Count; i++)
        {
            ticks[i] = (ulong)Math.Round(Math.Max(0, samples[i].Time - samples[0].Time) * ticksPerSecond);
            positions[i] = (long)Math.Round(samples[i].Position);
            velocities[i] = (long)Math.Round(samples[i].Velocity);
        }

        return (ticks, positions, velocities);
    }

    /// <summary>
    /// Fits segments from sample <paramref name="first"/> to sample <paramref name="last"/>.
    /// </summary>
    /// <param name="samples">The samples, in time order.</param>
    /// <param name="first">The sample the curve starts at.</param>
    /// <param name="last">The sample the curve ends at; greater than <paramref name="first"/>.</param>
    /// <param name="tolerance">How far, in substeps, the curve may be from any sample.</param>
    /// <param name="ticksPerSecond">The board's clock rate.</param>
    /// <returns>The segments in order. Their ticks add up to the ticks between the two samples' knots.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown if the range is empty or outside the samples.</exception>
    public static IReadOnlyList<CurveSegment> Fit(IReadOnlyList<CurveSample> samples, int first, int last,
        double tolerance, double ticksPerSecond)
    {
        (ulong[] ticks, long[] positions, long[] velocities) = Knots(samples, ticksPerSecond);
        return Fit(samples, ticks, positions, velocities, first, last, tolerance, ticksPerSecond);
    }

    /// <summary>
    /// Fits segments from sample <paramref name="first"/> to sample <paramref name="last"/>, given the knots from
    /// <see cref="Knots"/>.
    /// </summary>
    /// <param name="samples">The samples, in time order.</param>
    /// <param name="ticks">Each sample's knot tick.</param>
    /// <param name="positions">Each sample's knot position.</param>
    /// <param name="velocities">Each sample's knot velocity.</param>
    /// <param name="first">The sample the curve starts at.</param>
    /// <param name="last">The sample the curve ends at; greater than <paramref name="first"/>.</param>
    /// <param name="tolerance">How far, in substeps, the curve may be from any sample.</param>
    /// <param name="ticksPerSecond">The board's clock rate.</param>
    /// <returns>The segments in order. Their ticks add up to the ticks between the two knots.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown if the range is empty or outside the samples.</exception>
    public static IReadOnlyList<CurveSegment> Fit(IReadOnlyList<CurveSample> samples, ulong[] ticks, long[] positions,
        long[] velocities, int first, int last, double tolerance, double ticksPerSecond)
    {
        if (first < 0 || last >= samples.Count || last <= first)
            throw new ArgumentOutOfRangeException(nameof(last), $"Can't fit samples {first} to {last} of {samples.Count}.");

        ulong maxTicks = (ulong)(MAX_SEGMENT_SECONDS * ticksPerSecond);
        List<CurveSegment> segments = [];
        int start = first;
        while (start < last)
        {
            int end = LongestSegment(samples, ticks, positions, velocities, start, last, tolerance, ticksPerSecond, maxTicks);
            segments.Add(new CurveSegment(ticks[end] - ticks[start], positions[end] - positions[start], velocities[end]));
            start = end;
        }

        return segments;
    }

    /// <summary>
    /// Evaluates a Hermite segment's position.
    /// </summary>
    /// <param name="startPosition">Position at its start.</param>
    /// <param name="startVelocity">Velocity at its start, per second.</param>
    /// <param name="endPosition">Position at its end.</param>
    /// <param name="endVelocity">Velocity at its end, per second.</param>
    /// <param name="duration">Its duration in seconds.</param>
    /// <param name="time">Seconds from its start.</param>
    /// <returns>The position at <paramref name="time"/>.</returns>
    public static double Evaluate(double startPosition, double startVelocity, double endPosition, double endVelocity,
        double duration, double time)
    {
        if (duration <= 0)
            return endPosition;
        double u = time / duration;
        double u2 = u * u;
        double u3 = u2 * u;
        return ((2 * u3) - (3 * u2) + 1) * startPosition
            + (u3 - (2 * u2) + u) * duration * startVelocity
            + ((-2 * u3) + (3 * u2)) * endPosition
            + (u3 - u2) * duration * endVelocity;
    }

    /// <summary>
    /// Finds the furthest knot a segment from <paramref name="start"/> can reach within the tolerance: doubles the
    /// span while it fits, then halves the gap to the first span that didn't. The next knot is always reachable.
    /// </summary>
    /// <param name="samples">The samples.</param>
    /// <param name="ticks">Each sample's knot tick.</param>
    /// <param name="positions">Each sample's knot position.</param>
    /// <param name="velocities">Each sample's knot velocity.</param>
    /// <param name="start">The segment's first knot.</param>
    /// <param name="last">The last knot it may reach.</param>
    /// <param name="tolerance">How far, in substeps, the curve may be from any sample.</param>
    /// <param name="ticksPerSecond">The board's clock rate.</param>
    /// <param name="maxTicks">The longest segment in ticks.</param>
    /// <returns>The segment's end knot.</returns>
    private static int LongestSegment(IReadOnlyList<CurveSample> samples, ulong[] ticks, long[] positions,
        long[] velocities, int start, int last, double tolerance, double ticksPerSecond, ulong maxTicks)
    {
        int good = start + 1;
        int bad = -1;
        int span = 2;
        while (true)
        {
            int candidate = start + span;
            if (candidate > last)
            {
                if (Fits(samples, ticks, positions, velocities, start, last, tolerance, ticksPerSecond, maxTicks))
                    return last;
                bad = last;
                break;
            }
            if (!Fits(samples, ticks, positions, velocities, start, candidate, tolerance, ticksPerSecond, maxTicks))
            {
                bad = candidate;
                break;
            }
            good = candidate;
            span *= 2;
        }

        while (bad - good > 1)
        {
            int middle = good + ((bad - good) / 2);
            if (Fits(samples, ticks, positions, velocities, start, middle, tolerance, ticksPerSecond, maxTicks))
                good = middle;
            else
                bad = middle;
        }

        return good;
    }

    /// <summary>
    /// Checks whether one segment from knot <paramref name="start"/> to knot <paramref name="end"/> passes within the
    /// tolerance of every sample between them and isn't too long.
    /// </summary>
    /// <param name="samples">The samples.</param>
    /// <param name="ticks">Each sample's knot tick.</param>
    /// <param name="positions">Each sample's knot position.</param>
    /// <param name="velocities">Each sample's knot velocity.</param>
    /// <param name="start">The segment's first knot.</param>
    /// <param name="end">The segment's end knot.</param>
    /// <param name="tolerance">How far, in substeps, the curve may be from any sample.</param>
    /// <param name="ticksPerSecond">The board's clock rate.</param>
    /// <param name="maxTicks">The longest segment in ticks.</param>
    /// <returns>True if the segment fits.</returns>
    private static bool Fits(IReadOnlyList<CurveSample> samples, ulong[] ticks, long[] positions, long[] velocities,
        int start, int end, double tolerance, double ticksPerSecond, ulong maxTicks)
    {
        ulong segmentTicks = ticks[end] - ticks[start];
        if (segmentTicks > maxTicks)
            return false;

        double duration = segmentTicks / ticksPerSecond;
        double startTime = ticks[start] / ticksPerSecond;
        double offset = samples[0].Time;
        for (int i = start + 1; i < end; i++)
        {
            double time = samples[i].Time - offset - startTime;
            double position = Evaluate(positions[start], velocities[start], positions[end], velocities[end], duration,
                Math.Clamp(time, 0, duration));
            if (Math.Abs(position - samples[i].Position) > tolerance)
                return false;
        }

        return true;
    }
}
