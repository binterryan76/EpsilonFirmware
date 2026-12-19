using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Machines;
using EpsilonCore.Planning;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Tests.Planning;

/// <summary>
/// Tests for <see cref="MotionPlanner"/> and <see cref="RunTimePreview"/>.
/// </summary>
public class MotionPlannerTests
{
    /// <summary>
    /// Every planned command is released by <see cref="MotionPlanner.Flush"/>, in order, and (planned without slices)
    /// moves carry a positive solved duration.
    /// </summary>
    [Fact]
    public void FlushReleasesEveryCommandInOrderWithDurations()
    {
        MotionPlanner planner = new(TestMachines.Scara()) { EncodeMoves = false };
        List<ICommand> moves = [Move(30, 20), Move(20, 30), Move(10, 40)];

        List<QueuedCommand> released = [];
        foreach (ICommand move in moves)
        {
            PlanStep step = planner.Plan(move);
            Assert.Equal(PlanStepKind.Planned, step.Kind);
            released.AddRange(step.ReadyToSend);
        }
        released.AddRange(planner.Flush());

        Assert.Equal(moves, released.Select(queued => queued.Command));
        Assert.All(released, queued => Assert.True(queued.ExpectedDuration > Duration.Zero));
        Assert.Empty(planner.Queued);
    }

    /// <summary>
    /// The planner's state is the machine after the last planned move.
    /// </summary>
    [Fact]
    public void StateFollowsPlannedMoves()
    {
        MotionPlanner planner = new(TestMachines.Scara());
        planner.Plan(Move(30, 20));
        planner.Plan(Move(20, 30));

        Assert.Equal(20, planner.State.Entities.AxesLinear[0].Pos!.Value.Millimeters, 1e-9);
        Assert.Equal(30, planner.State.Entities.AxesLinear[1].Pos!.Value.Millimeters, 1e-9);
    }

    /// <summary>
    /// A move to the far side of the workspace takes at least as long as its distance at the requested speed.
    /// </summary>
    [Fact]
    public void MoveTakesAtLeastDistanceOverSpeed()
    {
        MotionPlanner planner = new(TestMachines.Scara(40, 10)) { EncodeMoves = false };
        planner.Plan(Move(10, 40, speedMmPerSecond: 20));
        QueuedCommand solved = Assert.Single(planner.Flush());

        double distance = Math.Sqrt((30 * 30) + (30 * 30));
        Assert.True(solved.ExpectedDuration.Seconds >= distance / 20,
            $"Expected at least {distance / 20} s but got {solved.ExpectedDuration.Seconds} s.");
    }

    /// <summary>
    /// Halving the speed factor makes moves take longer.
    /// </summary>
    [Fact]
    public void LowerSpeedFactorTakesLonger()
    {
        List<ICommand> program = [Move(30, 20), Move(20, 30), Move(10, 40)];
        Duration full = Estimate(program, speedFactor: 1.0);
        Duration half = Estimate(program, speedFactor: 0.5);

        Assert.True(half > full, $"At half speed: {half}, at full speed: {full}.");
    }

    /// <summary>
    /// An invalid command stops planning, but the commands before it are released.
    /// </summary>
    [Fact]
    public void InvalidCommandReleasesTheCommandsBeforeIt()
    {
        MotionPlanner planner = new(TestMachines.Scara()) { EncodeMoves = false };
        ICommand valid = Move(30, 20);
        ICommand outOfRange = Move(90, 20);

        Assert.Equal(PlanStepKind.Planned, planner.Plan(valid).Kind);
        PlanStep step = planner.Plan(outOfRange);

        Assert.Equal(PlanStepKind.Invalid, step.Kind);
        Assert.NotNull(step.Error);
        QueuedCommand released = Assert.Single(step.ReadyToSend);
        Assert.Same(valid, released.Command);
        Assert.Equal(30, planner.State.Entities.AxesLinear[0].Pos!.Value.Millimeters, 1e-9);
    }

    /// <summary>
    /// A move to a point inside the axes' limits but outside the SCARA arm's reach is refused as invalid, with the
    /// kinematics' reason, instead of throwing.
    /// </summary>
    [Fact]
    public void UnreachableMoveIsInvalid()
    {
        MotionPlanner planner = new(TestMachines.Scara()) { EncodeMoves = false };

        PlanStep step = planner.Plan(Move(50, 50));

        Assert.Equal(PlanStepKind.Invalid, step.Kind);
        Assert.Contains("outside the workspace", step.Error);
        Assert.Equal(40, planner.State.Entities.AxesLinear[0].Pos!.Value.Millimeters, 1e-9);
    }

    /// <summary>
    /// Many moves are released in batches before <see cref="MotionPlanner.Flush"/>, so planning doesn't wait for the
    /// end of a program.
    /// </summary>
    [Fact]
    public void LongProgramsAreReleasedInBatches()
    {
        MotionPlanner planner = new(TestMachines.Scara()) { EncodeMoves = false };
        int releasedBeforeFlush = 0;
        for (int i = 0; i < 50; i++)
            releasedBeforeFlush += planner.Plan(Move(i % 2 == 0 ? 30 : 40, 10 + (i % 5))).ReadyToSend.Count;

        Assert.True(releasedBeforeFlush > 0);
        Assert.Equal(50, releasedBeforeFlush + planner.Flush().Count);
    }

    /// <summary>
    /// The run-time preview of a program matches the time of the stream the planner sends for it: its slices add up to
    /// the solved moves plus the smoothing tail.
    /// </summary>
    [Fact]
    public void PreviewMatchesPlannedDurations()
    {
        List<ICommand> program = [Move(30, 20), Move(20, 30), Move(10, 40)];

        MotionPlanner planner = new(TestMachines.Scara());
        List<QueuedCommand> released = [];
        foreach (ICommand command in program)
            released.AddRange(planner.Plan(command).ReadyToSend);
        released.AddRange(planner.Flush());
        double planned = released.Sum(queued => queued.ExpectedDuration.Seconds);

        Assert.Equal(planned, Estimate(program, 1.0).Seconds, 1e-9);
    }

    /// <summary>
    /// The preview stops at the first invalid command and says why.
    /// </summary>
    [Fact]
    public void PreviewReportsInvalidCommands()
    {
        Result<Duration> estimate = RunTimePreview.Estimate(TestMachines.Scara(), [Move(30, 20), Move(90, 20)], _ => null);
        Assert.True(estimate.IsError);
    }

    /// <summary>
    /// Previews a program on the test SCARA machine.
    /// </summary>
    /// <param name="program">The commands.</param>
    /// <param name="speedFactor">The speed factor.</param>
    /// <returns>The estimated run time.</returns>
    private static Duration Estimate(IEnumerable<ICommand> program, double speedFactor)
    {
        MachineStatePredicted start = TestMachines.Scara();
        Result<Duration> estimate = RunTimePreview.Estimate(start, program, _ => null, speedFactor);
        Assert.True(estimate.IsSuccess, estimate.IsError ? estimate.Exception.Message : null);
        return estimate.Value;
    }

    /// <summary>
    /// A relative move (a jog) is planned from the axis's current position, not to its distance as a position.
    /// </summary>
    [Fact]
    public void RelativeMovesArePlannedFromTheCurrentPosition()
    {
        MotionPlanner planner = new(TestMachines.Build(TestMachines.ScaraWithZSetupCommands())) { EncodeMoves = false };
        planner.Plan(ZJog(2));
        planner.Flush();

        Result<EpsilonCore.Motion.Move> move = ZJog(1).GetMove(planner.State);
        Assert.True(move.IsSuccess, move.IsError ? move.Exception.Message : null);
        Assert.Equal(2, move.Value.Points[0].AxisPositionsLinear[(int)TestMachines.Z_AXIS]!.Value.Millimeters, 9);
        Assert.Equal(3, move.Value.Points[^1].AxisPositionsLinear[(int)TestMachines.Z_AXIS]!.Value.Millimeters, 9);
    }

    /// <summary>
    /// Two moves along the same line join straight through, with no junction limit, and plan (an infinite corner
    /// speed factor once made the planner throw). Also with the SCARA arm unhomed, which leaves its joints unknown.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MovesAlongTheSameLineJoinStraightThrough(bool scaraHomed)
    {
        MotionPlanner planner = new(TestMachines.Build(TestMachines.ScaraWithZSetupCommands(scaraHomed: scaraHomed)))
        {
            EncodeMoves = false,
        };
        planner.Plan(ZJog(2));
        planner.Plan(ZJog(1));
        IReadOnlyList<QueuedCommand> released = planner.Flush();

        Assert.Equal(2, released.Count);
        Assert.All(released, queued => Assert.True(queued.ExpectedDuration > Duration.Zero));
        Assert.Equal(3, planner.State.Entities.AxesLinear[TestMachines.Z_AXIS].Pos!.Value.Millimeters, 9);
    }

    /// <summary>
    /// Creates a relative move of Z (<see cref="TestMachines.Z_AXIS"/>) at 20 mm/s, as a jog button sends.
    /// </summary>
    /// <param name="mm">The distance in mm.</param>
    /// <returns>The move command.</returns>
    private static MoveCommand ZJog(double mm) => MoveCommand.New(
        linearPositions: ImmutableDictionary<uint, Length>.Empty.Add(TestMachines.Z_AXIS, Length.FromMillimeters(mm)),
        requestedSpeedLinear: Speed.FromMillimetersPerSecond(20), absoluteMove: false).Value!;

    /// <summary>
    /// Creates an absolute move of X (axis 0) and Y (axis 1).
    /// </summary>
    /// <param name="x">Target X in mm.</param>
    /// <param name="y">Target Y in mm.</param>
    /// <param name="speedMmPerSecond">Requested speed.</param>
    /// <returns>The move command.</returns>
    private static MoveCommand Move(double x, double y, double speedMmPerSecond = 50)
    {
        Result<MoveCommand> move = MoveCommand.New(
            ImmutableDictionary<uint, Length>.Empty
                .Add(0, Length.FromMillimeters(x))
                .Add(1, Length.FromMillimeters(y)),
            Speed.FromMillimetersPerSecond(speedMmPerSecond));
        return move.Value;
    }
}
