using EpsilonCore.Planning;
using EpsilonMotion;

namespace EpsilonCore.Tests.Planning;

/// <summary>
/// Tests for <see cref="CurveFitter"/>.
/// </summary>
public class CurveFitterTests
{
    /// <summary>
    /// The clock rate the curves are fitted for.
    /// </summary>
    private const double TICKS_PER_SECOND = 1_000_000;

    /// <summary>
    /// A curve that is a cubic in time is fitted exactly by one segment.
    /// </summary>
    [Fact]
    public void CubicNeedsOneSegment()
    {
        CurveSample[] samples = Sample(time => (3000 * time * time) - (2000 * time * time * time),
            time => (6000 * time) - (6000 * time * time), seconds: 0.5);

        IReadOnlyList<CurveSegment> segments = CurveFitter.Fit(samples, 0, samples.Length - 1, tolerance: 1, TICKS_PER_SECOND);

        CurveSegment segment = Assert.Single(segments);
        Assert.Equal(500_000ul, segment.Ticks);
        Assert.Equal((long)Math.Round(samples[^1].Position), segment.Position);
    }

    /// <summary>
    /// A curve that isn't a cubic is split into segments that each stay within the tolerance of every sample, start
    /// where the previous one ended and add up to the whole time and distance.
    /// </summary>
    [Theory]
    [InlineData(0.5)]
    [InlineData(5)]
    [InlineData(64)]
    public void SegmentsStayWithinTheTolerance(double tolerance)
    {
        CurveSample[] samples = Sample(time => 40_000 * Math.Sin(7 * time), time => 280_000 * Math.Cos(7 * time), seconds: 2);

        IReadOnlyList<CurveSegment> segments = CurveFitter.Fit(samples, 0, samples.Length - 1, tolerance, TICKS_PER_SECOND);

        Assert.True(segments.Count > 1);
        Assert.Equal((ulong)Math.Round(samples[^1].Time * TICKS_PER_SECOND), segments.Aggregate(0ul, (sum, segment) => sum + segment.Ticks));
        Assert.Equal((long)Math.Round(samples[^1].Position), segments.Sum(segment => segment.Position));
        Assert.All(samples, sample => Assert.InRange(Evaluate(segments, sample.Time, Math.Round(samples[0].Velocity)) - sample.Position, -tolerance - 0.5, tolerance + 0.5));
    }

    /// <summary>
    /// A looser tolerance never needs more segments.
    /// </summary>
    [Fact]
    public void LooserToleranceNeedsFewerSegments()
    {
        CurveSample[] samples = Sample(time => 40_000 * Math.Sin(7 * time), time => 280_000 * Math.Cos(7 * time), seconds: 2);

        int tight = CurveFitter.Fit(samples, 0, samples.Length - 1, 0.5, TICKS_PER_SECOND).Count;
        int loose = CurveFitter.Fit(samples, 0, samples.Length - 1, 64, TICKS_PER_SECOND).Count;

        Assert.True(loose < tight, $"{loose} segments at 64, {tight} at 0.5");
    }

    /// <summary>
    /// No segment is longer than <see cref="CurveFitter.MAX_SEGMENT_SECONDS"/>, even at a constant velocity.
    /// </summary>
    [Fact]
    public void SegmentsAreNeverTooLong()
    {
        CurveSample[] samples = Sample(time => 1000 * time, _ => 1000, seconds: 3.5);

        IReadOnlyList<CurveSegment> segments = CurveFitter.Fit(samples, 0, samples.Length - 1, tolerance: 1, TICKS_PER_SECOND);

        Assert.All(segments, segment => Assert.True(segment.Ticks <= CurveFitter.MAX_SEGMENT_SECONDS * TICKS_PER_SECOND));
        Assert.Equal(4, segments.Count);
    }

    /// <summary>
    /// Samples a curve every millisecond.
    /// </summary>
    /// <param name="position">Position in substeps at a time in seconds.</param>
    /// <param name="velocity">Its derivative.</param>
    /// <param name="seconds">How long the curve lasts.</param>
    /// <returns>The samples.</returns>
    private static CurveSample[] Sample(Func<double, double> position, Func<double, double> velocity, double seconds)
    {
        int count = (int)Math.Round(seconds * 1000) + 1;
        return [.. Enumerable.Range(0, count).Select(i => i / 1000.0).Select(time => new CurveSample(time, position(time), velocity(time)))];
    }

    /// <summary>
    /// Evaluates fitted segments the way a board does, from position 0.
    /// </summary>
    /// <param name="segments">The segments.</param>
    /// <param name="time">Seconds from the start.</param>
    /// <param name="startVelocity">The velocity at the start, in substeps per second.</param>
    /// <returns>The position in substeps.</returns>
    private static double Evaluate(IReadOnlyList<CurveSegment> segments, double time, double startVelocity)
    {
        double start = 0;
        double position = 0;
        double velocity = startVelocity;
        foreach (CurveSegment segment in segments)
        {
            double duration = segment.Ticks / TICKS_PER_SECOND;
            if (time <= start + duration)
                return CurveFitter.Evaluate(position, velocity, position + segment.Position, segment.Velocity, duration, time - start);
            start += duration;
            position += segment.Position;
            velocity = segment.Velocity;
        }

        return position;
    }
}
