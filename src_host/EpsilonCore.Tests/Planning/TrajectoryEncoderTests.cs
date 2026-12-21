using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Commands.TestCommands;
using EpsilonCore.Machines;
using EpsilonCore.Planning;
using System.Collections.Immutable;
using EpsilonMotion;
using EpsilonProtocol;
using UnitsNet;

namespace EpsilonCore.Tests.Planning;

/// <summary>
/// Tests for <see cref="TrajectoryEncoder"/> and its <see cref="TrajectorySlice"/>s, through
/// <see cref="MotionPlanner"/> as the engine uses it.
/// </summary>
public class TrajectoryEncoderTests
{
    /// <summary>
    /// The board's clock rate in the test machines.
    /// </summary>
    private static readonly double TicksPerSecond = TestMachines.Identity().ClockFrequency.Hertz;

    /// <summary>
    /// The default smoothing window, in seconds.
    /// </summary>
    private static readonly double Window = EpsilonCore.Motion.MotionSystem.DefaultSmoothTime.Seconds;

    /// <summary>
    /// Move commands send nothing and take no time; slices send one valid MOVE per board, last as long as their
    /// messages (to a tick) and at most <see cref="TrajectoryEncoder.MAX_SLICE_SECONDS"/>, and from rest to rest each
    /// stepper moves exactly from its rounded start to its rounded end in microsteps.
    /// </summary>
    [Fact]
    public void SlicesCarryTheMotion()
    {
        MotionPlanner planner = new(TestMachines.ScaraWithDrivers(40, 10));
        MachineStatePredicted start = planner.State;
        IReadOnlyList<QueuedCommand> stream = PlanAll(planner, [Move(30, 20), Move(-10, 45), Move(25, -30)]);

        Assert.All(stream.Where(entry => entry.Command is MoveCommand), move =>
        {
            Assert.Empty(move.Messages);
            Assert.Equal(Duration.Zero, move.ExpectedDuration);
        });
        foreach (QueuedCommand slice in Slices(stream))
        {
            BoardMessage message = Assert.Single(slice.Messages);
            Assert.Equal(nameof(CommandCode.MOVE), message.Definition.Name);
            Assert.True(message.Bytes.Length <= CommandTiming.MAX_QUEUED_MESSAGE_LENGTH);
            DecodedMessage decoded = CommunicationSchema.Decode(message.Bytes.AsSpan()).Value!;
            Assert.InRange((double)decoded["duration"].Bits - (slice.ExpectedDuration.Seconds * TicksPerSecond), -1, 1);
            Assert.True(slice.ExpectedDuration.Seconds <= TrajectoryEncoder.MAX_SLICE_SECONDS + 1e-9);
            Assert.False(slice.IsStreamBoundary);
        }

        (long proximalStart, long distalStart) = TestMachines.ScaraStepperSubsteps(start);
        (long proximalEnd, long distalEnd) = TestMachines.ScaraStepperSubsteps(planner.State);
        Assert.Equal(proximalEnd - proximalStart, stream.Sum(entry => Moved(entry, 0)));
        Assert.Equal(distalEnd - distalStart, stream.Sum(entry => Moved(entry, 1)));
    }

    /// <summary>
    /// Many short moves share slices, instead of costing a MOVE each.
    /// </summary>
    [Fact]
    public void ShortMovesShareSlices()
    {
        MotionPlanner planner = new(TestMachines.ScaraWithDrivers(40, 10));
        IReadOnlyList<QueuedCommand> stream = PlanAll(planner, [.. Enumerable.Range(1, 40).Select(i => Move(40, 10 + (i * 0.5)))]);

        int slices = Slices(stream).Count();
        Assert.True(slices < 20, $"{slices} slices for 40 moves");
    }

    /// <summary>
    /// The stream lasts as long as the solved moves plus the smoothing window (the time the smoothed motion takes to
    /// settle, included in the last solved move), and each move command is placed at the first cut at or after half a
    /// window past its planned end, where the steppers are.
    /// </summary>
    [Fact]
    public void MoveCommandsFollowTheSlicesThatPassTheirEnd()
    {
        List<ICommand> program = [Move(30, 20), Move(-10, 45), Move(25, -30)];
        IReadOnlyList<QueuedCommand> solved = PlanAll(new MotionPlanner(TestMachines.ScaraWithDrivers(40, 10)) { EncodeMoves = false }, program);
        IReadOnlyList<QueuedCommand> stream = PlanAll(new MotionPlanner(TestMachines.ScaraWithDrivers(40, 10)), program);

        double solvedSeconds = solved.Sum(move => move.ExpectedDuration.Seconds);
        Assert.Equal(solvedSeconds, Slices(stream).Sum(slice => slice.ExpectedDuration.Seconds), 9);

        double plannedEnd = 0;
        double streamTime = 0;
        int move = 0;
        foreach (QueuedCommand entry in stream)
        {
            if (entry.Command is TrajectorySlice)
            {
                streamTime += entry.ExpectedDuration.Seconds;
                continue;
            }
            plannedEnd += solved[move++].ExpectedDuration.Seconds;
            double placed = plannedEnd - (move == solved.Count ? Window : 0) + (Window / 2);
            Assert.True(streamTime >= placed - 1e-9, $"Move {move} at {streamTime} s, before {placed} s");
            Assert.True(streamTime - placed < TrajectoryEncoder.MAX_SLICE_SECONDS, $"Move {move} at {streamTime} s, long after {placed} s");
        }
    }

    /// <summary>
    /// Moves in a straight line don't stop between them, and an instant command between them cuts the stream without
    /// stopping it: the slice before it ends moving, the move before it sits at the same cut, and both are stream
    /// boundaries.
    /// </summary>
    [Fact]
    public void InstantCommandsCutTheStreamWithoutStoppingIt()
    {
        MotionPlanner planner = new(TestMachines.ScaraWithDrivers(40, 10));
        List<QueuedCommand> stream = [.. PlanAll(planner, [Move(40, 20), new RestoreTimeScaleCommand(), Move(40, 30)])];

        int restore = stream.FindIndex(entry => entry.Command is RestoreTimeScaleCommand);
        Assert.True(stream[restore].IsStreamBoundary);
        Assert.IsType<MoveCommand>(stream[restore - 1].Command);
        Assert.True(stream[restore - 1].IsStreamBoundary);
        Assert.IsType<TrajectorySlice>(stream[restore - 2].Command);
        Assert.Contains(EndVelocities(stream[restore - 2]), velocity => velocity != 0);
        Assert.IsType<TrajectorySlice>(stream[restore + 1].Command);
        Assert.All(EndVelocities(Slices(stream).Last()), velocity => Assert.Equal(0, velocity));
    }

    /// <summary>
    /// A command that takes time waits until the smoothed motion has settled, at rest.
    /// </summary>
    [Fact]
    public void CommandsThatTakeTimeWaitForTheMotionToSettle()
    {
        MachineStatePredicted machine = TestMachines.Build([.. TestMachines.ScaraWithDriversSetupCommands(
            Length.FromMillimeters(40), Length.FromMillimeters(10)), new AddPinCommand(TestMachines.OutputPin(5))]);
        uint pin = machine.Entities.Pins.Single(entry => entry.Value.Name == "Output 5").Key;
        BlinkPinCommand blink = new(pin, 2, Duration.FromMilliseconds(50), Duration.FromMilliseconds(50));

        MotionPlanner planner = new(machine);
        List<QueuedCommand> stream = [.. PlanAll(planner, [Move(40, 20), blink, Move(40, 30)])];

        int index = stream.FindIndex(entry => entry.Command is BlinkPinCommand);
        Assert.True(stream[index].IsStreamBoundary);
        Assert.All(EndVelocities(stream.Take(index).Last(entry => entry.Command is TrajectorySlice)), velocity => Assert.Equal(0, velocity));

        // Up to the blink: the first move's solved time plus the window it takes to settle.
        IReadOnlyList<QueuedCommand> solved = PlanAll(new MotionPlanner(machine) { EncodeMoves = false }, [Move(40, 20)]);
        Assert.Equal(solved.Sum(move => move.ExpectedDuration.Seconds),
            Slices(stream.Take(index)).Sum(slice => slice.ExpectedDuration.Seconds), 9);
    }

    /// <summary>
    /// While the motion goes on, the planner holds back its last part (and the move commands in it) until the next
    /// moves are known; flushing releases everything.
    /// </summary>
    [Fact]
    public void TheEndOfMotionThatGoesOnIsHeldBack()
    {
        MotionPlanner planner = new(TestMachines.ScaraWithDrivers(40, 10));
        List<QueuedCommand> released = [];
        int planned = 0;
        while (!released.Any(entry => entry.Command is MoveCommand))
        {
            released.AddRange(planner.Plan(Move(40, 10 + (++planned * 0.5))).ReadyToSend);
            Assert.True(planned < 100);
        }

        Assert.Equal(planned, released.Count(entry => entry.Command is MoveCommand) + planner.Queued.Count);
        released.AddRange(planner.Flush());
        Assert.Empty(planner.Queued);
        Assert.Equal(planned, released.Count(entry => entry.Command is MoveCommand));
    }

    /// <summary>
    /// Carrying on after a move command at a stream boundary (as a speed factor replan does) keeps the motion going
    /// from where the kept slices left it, so it is quicker than starting again from rest, and the steppers' curves
    /// join up so they still end exactly on the rounded target.
    /// </summary>
    [Fact]
    public void ContinuingAfterABoundaryKeepsTheMotionGoing()
    {
        MachineStatePredicted start = TestMachines.ScaraWithDrivers(40, 10);
        List<MoveCommand> moves = [.. Enumerable.Range(1, 60).Select(i => Move(40, 10 + (i * 0.5), speedMmPerSecond: 10))];
        MotionPlanner planner = new(start);
        List<QueuedCommand> released = [];
        int planned = 0;
        while (!released.Any(entry => entry.Command is MoveCommand && entry.IsStreamBoundary))
            released.AddRange(planner.Plan(moves[planned++]).ReadyToSend);

        int boundary = released.FindIndex(entry => entry.Command is MoveCommand && entry.IsStreamBoundary);
        List<QueuedCommand> kept = released[..(boundary + 1)];
        Assert.Contains(EndVelocities(kept.Last(entry => entry.Command is TrajectorySlice)), velocity => velocity != 0);
        int keptMoves = moves.IndexOf((MoveCommand)kept[^1].Command) + 1;

        planner.ContinueAfter(kept[^1], kept[^1].ResultantMachine!);
        IReadOnlyList<QueuedCommand> continued = PlanAll(planner, moves.Skip(keptMoves));
        IReadOnlyList<QueuedCommand> restarted = PlanAll(new MotionPlanner(kept[^1].ResultantMachine!), moves.Skip(keptMoves));
        Assert.True(Slices(continued).Sum(slice => slice.ExpectedDuration.Seconds) < Slices(restarted).Sum(slice => slice.ExpectedDuration.Seconds));

        (long proximalStart, long distalStart) = TestMachines.ScaraStepperSubsteps(start);
        (long proximalEnd, long distalEnd) = TestMachines.ScaraStepperSubsteps(planner.State);
        Assert.Equal(proximalEnd - proximalStart, kept.Concat(continued).Sum(entry => Moved(entry, 0)));
        Assert.Equal(distalEnd - distalStart, kept.Concat(continued).Sum(entry => Moved(entry, 1)));
        Assert.Equal(moves.Count, kept.Concat(continued).Count(entry => entry.Command is MoveCommand));
    }

    /// <summary>
    /// Each slice records where its steppers end, and successive slices' records follow their curves.
    /// </summary>
    [Fact]
    public void SlicesRecordWhereTheirSteppersEnd()
    {
        MotionPlanner planner = new(TestMachines.ScaraWithDrivers(40, 10));
        List<QueuedCommand> slices = [.. Slices(PlanAll(planner, [Move(40, 20), Move(40, 30), Move(30, 30)]))];

        (uint, byte) proximal = (TestMachines.COMMUNICATOR_ID, 0);
        for (int i = 1; i < slices.Count; i++)
            Assert.Equal(slices[i].StepperSubstepsAtEnd![proximal] - slices[i - 1].StepperSubstepsAtEnd![proximal], Moved(slices[i], 0));
        Assert.Equal(TestMachines.ScaraStepperSubsteps(planner.State).Proximal, slices[^1].StepperSubstepsAtEnd![proximal]);
    }

    /// <summary>
    /// A long move is sent as several slices.
    /// </summary>
    [Fact]
    public void LongMovesSpanSeveralSlices()
    {
        MotionPlanner planner = new(TestMachines.ScaraWithDrivers(55, 0));
        int slices = Slices(PlanAll(planner, [Move(-55, 0.5, speedMmPerSecond: 5)])).Count();

        Assert.True(slices > 1, $"{slices} slices");
    }

    /// <summary>
    /// Without drivers slices send nothing, and run-time previews make no slices.
    /// </summary>
    [Fact]
    public void NoCurvesWithoutDriversOrInPreviews()
    {
        Assert.All(PlanAll(new MotionPlanner(TestMachines.Scara()), [Move(30, 20)]), entry => Assert.Empty(entry.Messages));
        IReadOnlyList<QueuedCommand> preview = PlanAll(new MotionPlanner(TestMachines.ScaraWithDrivers()) { EncodeMoves = false }, [Move(30, 20)]);
        Assert.Empty(Assert.Single(preview).Messages);
    }

    /// <summary>
    /// Plans commands and flushes the planner.
    /// </summary>
    /// <param name="planner">The planner.</param>
    /// <param name="commands">The commands.</param>
    /// <returns>Every released command and slice, in order.</returns>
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
    /// The slices of a stream.
    /// </summary>
    /// <param name="stream">The stream.</param>
    /// <returns>Its slices, in order.</returns>
    private static IEnumerable<QueuedCommand> Slices(IEnumerable<QueuedCommand> stream) =>
        stream.Where(entry => entry.Command is TrajectorySlice);

    /// <summary>
    /// How far an entry moves a board stepper, in substeps.
    /// </summary>
    /// <param name="entry">The entry.</param>
    /// <param name="stepper">The board stepper.</param>
    /// <returns>The sum of its segments' positions.</returns>
    private static long Moved(QueuedCommand entry, int stepper) => entry.Messages
        .Select(message => CommunicationSchema.Decode(message.Bytes.AsSpan()).Value!)
        .SelectMany(Segments)
        .Where(segments => segments.Stepper == stepper)
        .Sum(segments => segments.Segments.Sum(segment => segment.Position));

    /// <summary>
    /// The velocity each stepper of a slice ends with: its last segment's end velocity (0 for steppers that don't
    /// move).
    /// </summary>
    /// <param name="slice">The slice.</param>
    /// <returns>Each board stepper's end velocity in substeps per second.</returns>
    private static long[] EndVelocities(QueuedCommand slice)
    {
        long[] velocities = new long[8];
        foreach (DecodedMessage message in slice.Messages.Select(message => CommunicationSchema.Decode(message.Bytes.AsSpan()).Value!))
            foreach ((int stepper, IReadOnlyList<CurveSegment> segments) in Segments(message))
                velocities[stepper] = segments[^1].Velocity;
        return velocities;
    }

    /// <summary>
    /// Splits a MOVE's segments by stepper, walking them the way the board does.
    /// </summary>
    /// <param name="move">The decoded MOVE.</param>
    /// <returns>Each listed stepper and its segments.</returns>
    private static IEnumerable<(int Stepper, IReadOnlyList<CurveSegment> Segments)> Segments(DecodedMessage move)
    {
        ulong duration = move["duration"].Bits;
        ulong mask = move["steppers"].Bits;
        IReadOnlyList<ImmutableArray<RawValue>> segments = move.Entries("segments");
        int next = 0;
        List<(int, IReadOnlyList<CurveSegment>)> steppers = [];
        for (int stepper = 0; stepper < 8; stepper++)
        {
            if ((mask & (1ul << stepper)) == 0)
                continue;
            ulong ticks = 0;
            List<CurveSegment> stepperSegments = [];
            do
            {
                stepperSegments.Add(new CurveSegment(segments[next][0].Bits, (long)segments[next][1].Bits, (long)segments[next][2].Bits));
                ticks += segments[next][0].Bits;
                next++;
            }
            while (ticks < duration);
            Assert.Equal(duration, ticks);
            steppers.Add((stepper, stepperSegments));
        }
        Assert.Equal(segments.Count, next);
        return steppers;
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
