using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Communication;
using EpsilonCore.Machines;
using EpsilonCore.Planning;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Tests.Planning;

/// <summary>
/// Tests for <see cref="TrajectoryEncoder"/>, through <see cref="MotionPlanner"/> as the engine uses it.
/// </summary>
public class TrajectoryEncoderTests
{
    /// <summary>
    /// The board's clock rate in the test machines.
    /// </summary>
    private static readonly double TicksPerSecond = TestMachines.Identity().ClockFrequency.Hertz;

    /// <summary>
    /// Blended moves send valid MOVE messages: each stepper's segments add up to the message's duration, each command's
    /// messages last as long as the command (to a tick), and from rest to rest each stepper moves exactly from its
    /// rounded start to its rounded end in microsteps.
    /// </summary>
    [Fact]
    public void CurvesAddUpAcrossBlendedMoves()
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
                foreach ((int stepper, IReadOnlyList<CurveSegment> segments) in Segments(decoded))
                    moved[stepper] = moved.GetValueOrDefault(stepper) + segments.Sum(segment => segment.Position);
            }

            Assert.InRange((double)ticks - Math.Round(move.ExpectedDuration.Seconds * TicksPerSecond), -1, 1);
        }

        (long proximalStart, long distalStart) = TestMachines.ScaraStepperSubsteps(start);
        (long proximalEnd, long distalEnd) = TestMachines.ScaraStepperSubsteps(planner.State);
        Assert.Equal(proximalEnd - proximalStart, moved[0]);
        Assert.Equal(distalEnd - distalStart, moved[1]);
    }

    /// <summary>
    /// Moves in a straight line don't stop between them: the first command ends with its steppers moving. Only the
    /// last move before rest carries the smoothing tail, so it ends at rest.
    /// </summary>
    [Fact]
    public void StraightMovesDontStopBetweenThem()
    {
        MotionPlanner planner = new(TestMachines.ScaraWithDrivers(40, 10));
        IReadOnlyList<QueuedCommand> released = PlanAll(planner, [Move(40, 20), Move(40, 30)]);

        Assert.Contains(EndVelocities(released[0]), velocity => velocity != 0);
        Assert.All(EndVelocities(released[1]), velocity => Assert.Equal(0, velocity));
    }

    /// <summary>
    /// The last move before rest takes the machine's smoothing window longer, so the smoothed motion settles.
    /// </summary>
    [Fact]
    public void TheLastMoveBeforeRestCarriesTheSmoothingTail()
    {
        MachineStatePredicted machine = TestMachines.ScaraWithDrivers(40, 10);
        MachineStatePredicted slower = machine with
        {
            MotionSystem = machine.MotionSystem with { SmoothTime = Duration.FromMilliseconds(50) },
        };

        QueuedCommand normal = Assert.Single(PlanAll(new MotionPlanner(machine), [Move(30, 20)]));
        QueuedCommand longer = Assert.Single(PlanAll(new MotionPlanner(slower), [Move(30, 20)]));

        Assert.Equal(0.03, longer.ExpectedDuration.Seconds - normal.ExpectedDuration.Seconds, 9);
    }

    /// <summary>
    /// Carrying on after a released move (as a speed factor replan does) keeps the motion going: the next move starts
    /// at the released move's speed, so it is quicker than from rest, and the steppers' curves join up so they still
    /// end exactly on the rounded target.
    /// </summary>
    [Fact]
    public void ContinuingAfterAReleasedMoveKeepsTheMotionGoing()
    {
        MachineStatePredicted start = TestMachines.ScaraWithDrivers(40, 10);
        List<MoveCommand> moves = [.. Enumerable.Range(1, 30).Select(i => Move(40, 10 + i))];
        MotionPlanner planner = new(start);
        List<QueuedCommand> released = [];
        int planned = 0;
        while (released.Count(command => command.Command is MoveCommand) == 0)
            released.AddRange(planner.Plan(moves[planned++]).ReadyToSend);
        QueuedCommand kept = released[^1];
        Assert.Contains(EndVelocities(kept), velocity => velocity != 0);
        int keptIndex = moves.IndexOf((MoveCommand)kept.Command);

        planner.ContinueAfter(kept, kept.ResultantMachine!);
        IReadOnlyList<QueuedCommand> continued = PlanAll(planner, moves.Skip(keptIndex + 1));
        MotionPlanner fromRest = new(kept.ResultantMachine!);
        IReadOnlyList<QueuedCommand> restarted = PlanAll(fromRest, moves.Skip(keptIndex + 1));
        Assert.True(continued[0].ExpectedDuration < restarted[0].ExpectedDuration,
            $"{continued[0].ExpectedDuration} isn't quicker than {restarted[0].ExpectedDuration}");

        (long proximalStart, long distalStart) = TestMachines.ScaraStepperSubsteps(start);
        (long proximalEnd, long distalEnd) = TestMachines.ScaraStepperSubsteps(planner.State);
        long proximal = released.Concat(continued).Sum(command => Moved(command, 0));
        long distal = released.Concat(continued).Sum(command => Moved(command, 1));
        Assert.Equal(proximalEnd - proximalStart, proximal);
        Assert.Equal(distalEnd - distalStart, distal);
    }

    /// <summary>
    /// Each move command records where its steppers end, and successive commands' records follow their curves.
    /// </summary>
    [Fact]
    public void MovesRecordWhereTheirSteppersEnd()
    {
        MotionPlanner planner = new(TestMachines.ScaraWithDrivers(40, 10));
        IReadOnlyList<QueuedCommand> released = PlanAll(planner, [Move(40, 20), Move(40, 30), Move(30, 30)]);

        (uint, byte) proximal = (TestMachines.COMMUNICATOR_ID, 0);
        for (int i = 1; i < released.Count; i++)
            Assert.Equal(released[i].StepperSubstepsAtEnd![proximal] - released[i - 1].StepperSubstepsAtEnd![proximal], Moved(released[i], 0));
        Assert.Equal(TestMachines.ScaraStepperSubsteps(planner.State).Proximal, released[^1].StepperSubstepsAtEnd![proximal]);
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
    /// How far a command moves a board stepper, in substeps.
    /// </summary>
    /// <param name="command">The command.</param>
    /// <param name="stepper">The board stepper.</param>
    /// <returns>The sum of its segments' positions.</returns>
    private static long Moved(QueuedCommand command, int stepper) => command.Messages
        .Select(message => CommunicationSchema.Decode(message.Bytes.AsSpan()).Value!)
        .SelectMany(Segments)
        .Where(entry => entry.Stepper == stepper)
        .Sum(entry => entry.Segments.Sum(segment => segment.Position));

    /// <summary>
    /// The velocity each stepper ends a command with: its last segment's end velocity.
    /// </summary>
    /// <param name="command">The command.</param>
    /// <returns>Each listed stepper's end velocity in substeps per second.</returns>
    private static IEnumerable<long> EndVelocities(QueuedCommand command) =>
        Segments(CommunicationSchema.Decode(command.Messages[^1].Bytes.AsSpan()).Value!)
            .Select(entry => entry.Segments[^1].Velocity);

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
