using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Communication;
using EpsilonCore.Machines;
using EpsilonCore.Planning;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Tests.Planning;

/// <summary>
/// Tests for <see cref="MoveEncoder"/>, through <see cref="MotionPlanner"/> as the engine uses it.
/// </summary>
public class MoveEncoderTests
{
    /// <summary>
    /// Each move sends valid MOVE messages to the board: each stepper's segments add up to the message's duration, the
    /// messages add up to the move's duration, and each stepper moves exactly from its rounded start to its rounded
    /// end in microsteps.
    /// </summary>
    [Fact]
    public void MovesSendCurvesThatEndOnTheRoundedTarget()
    {
        MotionPlanner planner = new(TestMachines.ScaraWithDrivers(40, 10));
        MachineStatePredicted start = planner.State;
        IReadOnlyList<QueuedCommand> released = PlanAll(planner, [Move(30, 20), Move(-10, 45), Move(25, -30)]);

        Dictionary<int, long> moved = [];
        foreach (QueuedCommand move in released)
        {
            Assert.NotEmpty(move.Messages);
            ulong ticks = 0;
            foreach (BoardMessage message in move.Messages)
            {
                Assert.Equal(nameof(CommandCode.MOVE), message.Definition.Name);
                Assert.True(message.Bytes.Length <= CommandTiming.MAX_QUEUED_MESSAGE_LENGTH);
                DecodedMessage decoded = CommunicationSchema.Decode(message.Bytes.AsSpan()).Value!;
                ticks += decoded["duration"].Bits;
                foreach ((int stepper, long position) in Positions(decoded))
                    moved[stepper] = moved.GetValueOrDefault(stepper) + position;
            }

            Assert.Equal(Math.Round(move.ExpectedDuration.Seconds * TestMachines.Identity().ClockFrequency.Hertz), ticks);
        }

        (long proximalStart, long distalStart) = TestMachines.ScaraStepperSubsteps(start);
        (long proximalEnd, long distalEnd) = TestMachines.ScaraStepperSubsteps(planner.State);
        Assert.Equal(proximalEnd - proximalStart, moved[0]);
        Assert.Equal(distalEnd - distalStart, moved[1]);
    }

    /// <summary>
    /// A long move is sent as several MOVE messages for the same board, each one holding as much as fits.
    /// </summary>
    [Fact]
    public void LongMovesAreSplitIntoSeveralMessages()
    {
        MotionPlanner planner = new(TestMachines.ScaraWithDrivers(55, 0));
        QueuedCommand move = Assert.Single(PlanAll(planner, [Move(-55, 0.5, speedMmPerSecond: 5)]));

        Assert.True(move.Messages.Count > 1, $"{move.Messages.Count} messages");
        Assert.All(move.Messages, message => Assert.Equal(TestMachines.COMMUNICATOR_ID, message.CommunicatorId));
    }

    /// <summary>
    /// Without drivers, moves send nothing, and run-time previews never build curves.
    /// </summary>
    [Fact]
    public void NoCurvesWithoutDriversOrInPreviews()
    {
        Assert.All(PlanAll(new MotionPlanner(TestMachines.Scara()), [Move(30, 20)]), move => Assert.Empty(move.Messages));
        Assert.All(PlanAll(new MotionPlanner(TestMachines.ScaraWithDrivers()) { EncodeMoves = false }, [Move(30, 20)]),
            move => Assert.Empty(move.Messages));
    }

    /// <summary>
    /// Plans commands and flushes the planner.
    /// </summary>
    /// <param name="planner">The planner.</param>
    /// <param name="commands">The commands.</param>
    /// <returns>Every released command, in order.</returns>
    private static IReadOnlyList<QueuedCommand> PlanAll(MotionPlanner planner, IEnumerable<ICommand> commands)
    {
        List<QueuedCommand> released = [];
        foreach (ICommand command in commands)
        {
            PlanStep step = planner.Plan(command);
            Assert.Equal(PlanStepKind.Planned, step.Kind);
            released.AddRange(step.ReadyToSend);
        }
        released.AddRange(planner.Flush());
        return released;
    }

    /// <summary>
    /// Adds up each stepper's position changes in a MOVE, walking its segments the way the board does.
    /// </summary>
    /// <param name="move">The decoded MOVE.</param>
    /// <returns>Each listed stepper's change in substeps.</returns>
    private static IEnumerable<(int Stepper, long Position)> Positions(DecodedMessage move)
    {
        ulong duration = move["duration"].Bits;
        ulong mask = move["steppers"].Bits;
        IReadOnlyList<ImmutableArray<RawValue>> segments = move.Entries("segments");
        int next = 0;
        for (int stepper = 0; stepper < 8; stepper++)
        {
            if ((mask & (1ul << stepper)) == 0)
                continue;
            ulong ticks = 0;
            long position = 0;
            do
            {
                ticks += segments[next][0].Bits;
                position += (long)segments[next][1].Bits;
                next++;
            }
            while (ticks < duration);
            Assert.Equal(duration, ticks);
            yield return (stepper, position);
        }
        Assert.Equal(segments.Count, next);
    }

    /// <summary>
    /// A move of the SCARA arm's X and Y axes.
    /// </summary>
    /// <param name="x">Target X in mm.</param>
    /// <param name="y">Target Y in mm.</param>
    /// <param name="speedMmPerSecond">Requested speed.</param>
    /// <returns>The command.</returns>
    private static MoveCommand Move(double x, double y, double speedMmPerSecond = 50) =>
        MoveCommand.New(
            ImmutableDictionary<uint, Length>.Empty.Add(0, Length.FromMillimeters(x)).Add(1, Length.FromMillimeters(y)),
            Speed.FromMillimetersPerSecond(speedMmPerSecond)).Value!;
}
