using EpsilonCore.Commands;
using EpsilonCore.Machines;
using EpsilonCore.Planning;
using EpsilonCore.Tests.Fakes;
using EpsilonProtocol;
using System.Collections.Immutable;

namespace EpsilonCore.Tests.Planning;

/// <summary>
/// One cubic Hermite segment of a board stepper's curve, as a <c>MOVE</c> sends it.
/// </summary>
/// <param name="Start">When it starts, in seconds on the encoder's clock.</param>
/// <param name="Duration">How long it lasts, in seconds.</param>
/// <param name="StartPosition">Where it starts, in substeps from where the stepper started.</param>
/// <param name="StartVelocity">Its starting speed, in substeps per second.</param>
/// <param name="EndPosition">Where it ends, in substeps from where the stepper started.</param>
/// <param name="EndVelocity">Its end speed, in substeps per second.</param>
public sealed record StepperSegment(double Start, double Duration, double StartPosition, double StartVelocity,
    double EndPosition, double EndVelocity)
{
    /// <summary>
    /// The acceleration at its start, in substeps per second squared (a cubic's acceleration is linear in time).
    /// </summary>
    public double StartAcceleration => Math.Abs(
        ((6 * (EndPosition - StartPosition)) - (4 * StartVelocity * Duration) - (2 * EndVelocity * Duration)) / (Duration * Duration));

    /// <summary>
    /// The acceleration at its end, in substeps per second squared.
    /// </summary>
    public double EndAcceleration => Math.Abs(
        ((-6 * (EndPosition - StartPosition)) + (2 * StartVelocity * Duration) + (4 * EndVelocity * Duration)) / (Duration * Duration));

    /// <summary>
    /// The most acceleration anywhere in it: at one of its ends.
    /// </summary>
    public double PeakAcceleration => Math.Max(StartAcceleration, EndAcceleration);

    /// <summary>
    /// Where the curve is at a time within the segment.
    /// </summary>
    /// <param name="time">The time, in seconds on the encoder's clock; clamped to the segment.</param>
    /// <returns>The position, in substeps from where the stepper started.</returns>
    public double PositionAt(double time)
    {
        double u = Math.Clamp((time - Start) / Duration, 0, 1);
        double u2 = u * u, u3 = u2 * u;
        return ((2 * u3) - (3 * u2) + 1) * StartPosition + ((u3 - (2 * u2) + u) * Duration * StartVelocity) +
            (((-2 * u3) + (3 * u2)) * EndPosition) + ((u3 - u2) * Duration * EndVelocity);
    }
}

/// <summary>
/// Plans commands with an encoding <see cref="MotionPlanner"/> and reads a board stepper's curve back from the
/// <see cref="TrajectorySlice"/>s' <c>MOVE</c> messages, for tests of what the steppers are sent.
/// </summary>
public static class StepperCurves
{
    /// <summary>
    /// Plans commands from a machine and reads a board stepper's curve from the slices sent: its position (in substeps
    /// from where it started) at the end of each of its segments.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <param name="commands">The commands.</param>
    /// <param name="boardStepper">The board stepper.</param>
    /// <returns>The points of the curve, in time order (seconds on the encoder's clock); not empty.</returns>
    public static List<(double Time, double Position)> Curve(MachineStatePredicted machine, IEnumerable<ICommand> commands, byte boardStepper)
    {
        MotionPlanner planner = new(machine);
        List<QueuedCommand> released = [];
        foreach (ICommand command in commands)
        {
            PlanStep step = planner.Plan(command);
            Assert.True(step.Kind == PlanStepKind.Planned, step.Error);
            released.AddRange(step.ReadyToSend);
        }
        released.AddRange(planner.Flush());

        List<(double, double)> curve = [];
        double position = 0;
        foreach (QueuedCommand command in released)
        {
            if (command.Command is not TrajectorySlice slice)
                continue;
            foreach (BoardMessage message in command.Messages)
            {
                DecodedMessage move = CommunicationSchema.Decode(message.Bytes.AsSpan()).Value!;
                ulong duration = move["duration"].Bits;
                ulong steppers = move["steppers"].Bits;
                IReadOnlyList<ImmutableArray<RawValue>> segments = move.Entries("segments");
                int next = 0;
                for (int stepper = 0; stepper < 8; stepper++)
                {
                    if ((steppers & (1ul << stepper)) == 0)
                        continue;
                    ulong elapsed = 0;
                    while (elapsed < duration && next < segments.Count)
                    {
                        elapsed += segments[next][0].Bits;
                        if (stepper == boardStepper)
                        {
                            position += (long)segments[next][1].Bits;
                            curve.Add((slice.Start + ((double)elapsed / FakeBoard.CLOCK_HZ), position));
                        }
                        next++;
                    }
                }
            }
        }

        Assert.NotEmpty(curve);
        return curve;
    }

    /// <summary>
    /// A curve's position at a time, linear between its points and constant outside them.
    /// </summary>
    /// <param name="curve">The curve's points, in time order.</param>
    /// <param name="time">The time.</param>
    /// <returns>The position.</returns>
    public static double At(List<(double Time, double Position)> curve, double time)
    {
        if (time <= curve[0].Time)
            return curve[0].Position;
        for (int i = 1; i < curve.Count; i++)
            if (time <= curve[i].Time)
            {
                (double t0, double p0) = curve[i - 1];
                (double t1, double p1) = curve[i];
                return p0 + ((p1 - p0) * (time - t0) / (t1 - t0));
            }
        return curve[^1].Position;
    }

    /// <summary>
    /// Plans commands from a machine and reads a board stepper's segments from the slices sent, as the board follows
    /// them: each from the previous one's end (from rest at the start, and again after a gap).
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <param name="commands">The commands, which must all plan.</param>
    /// <param name="boardStepper">The board stepper.</param>
    /// <returns>Its segments in time order; not empty.</returns>
    public static List<StepperSegment> Segments(MachineStatePredicted machine, IEnumerable<ICommand> commands, byte boardStepper)
    {
        MotionPlanner planner = new(machine);
        List<QueuedCommand> released = [];
        foreach (ICommand command in commands)
        {
            PlanStep step = planner.Plan(command);
            Assert.True(step.Kind == PlanStepKind.Planned, step.Error);
            released.AddRange(step.ReadyToSend);
        }
        released.AddRange(planner.Flush());

        List<StepperSegment> result = [];
        double position = 0, velocity = 0, end = 0;
        foreach (QueuedCommand command in released)
        {
            if (command.Command is not TrajectorySlice slice)
                continue;
            foreach (BoardMessage message in command.Messages)
            {
                DecodedMessage move = CommunicationSchema.Decode(message.Bytes.AsSpan()).Value!;
                ulong duration = move["duration"].Bits;
                ulong steppers = move["steppers"].Bits;
                IReadOnlyList<ImmutableArray<RawValue>> segments = move.Entries("segments");
                int next = 0;
                for (int stepper = 0; stepper < 8; stepper++)
                {
                    if ((steppers & (1ul << stepper)) == 0)
                        continue;
                    ulong elapsed = 0;
                    while (elapsed < duration && next < segments.Count)
                    {
                        double start = slice.Start + ((double)elapsed / FakeBoard.CLOCK_HZ);
                        ulong ticks = segments[next][0].Bits;
                        elapsed += ticks;
                        if (stepper == boardStepper)
                        {
                            // A MOVE after a stop starts from rest.
                            if (start > end + 1e-6)
                                velocity = 0;
                            double seconds = (double)ticks / FakeBoard.CLOCK_HZ;
                            double endPosition = position + (long)segments[next][1].Bits;
                            double endVelocity = (long)segments[next][2].Bits;
                            result.Add(new StepperSegment(start, seconds, position, velocity, endPosition, endVelocity));
                            position = endPosition;
                            velocity = endVelocity;
                            end = start + seconds;
                        }
                        next++;
                    }
                }
            }
        }

        Assert.NotEmpty(result);
        return result;
    }

    /// <summary>
    /// A stepper's position at a time on its exact curve: the cubic of the segment the time falls in, its start before
    /// the first segment and its end after the last.
    /// </summary>
    /// <param name="segments">The segments, in time order.</param>
    /// <param name="time">The time, in seconds on the encoder's clock.</param>
    /// <returns>The position, in substeps.</returns>
    public static double ExactAt(List<StepperSegment> segments, double time)
    {
        foreach (StepperSegment segment in segments)
            if (time <= segment.Start + segment.Duration)
                return segment.PositionAt(time);
        return segments[^1].EndPosition;
    }
}
