using EpsilonCore.Commands;
using EpsilonCore.Communication;
using EpsilonCore.Machines;
using EpsilonCore.Planning;
using EpsilonCore.Tests.Fakes;
using System.Collections.Immutable;

namespace EpsilonCore.Tests.Planning;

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
}
