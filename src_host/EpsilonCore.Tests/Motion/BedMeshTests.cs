using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Commands.Macros;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Machines;
using EpsilonCore.Motion;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Motion.Compensation;
using EpsilonCore.Motion.Kinematics;
using EpsilonCore.Planning;
using EpsilonCore.Probing;
using EpsilonMotion;
using EpsilonProtocol;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Tests.Motion;

/// <summary>
/// Tests for <see cref="BedMesh"/> and <see cref="SetBedMeshCommand"/>: interpolation, fading, the inverse, and the
/// mesh running through moves, homing and the kinematics.
/// </summary>
public class BedMeshTests
{
    /// <summary>
    /// The Z axis's id in <see cref="Machine"/>.
    /// </summary>
    private const uint Z_AXIS = TestMachines.Z_AXIS;

    /// <summary>
    /// The Z stepper's board stepper in <see cref="Machine"/>.
    /// </summary>
    private const byte Z_STEPPER = TestMachines.Z_STEPPER;

    /// <summary>
    /// The mesh passes through its points, is flat for a flat grid, and is clamped to its edges outside the grid.
    /// </summary>
    [Fact]
    public void InterpolationPassesThroughThePoints()
    {
        BedMesh mesh = Mesh();

        for (int row = 0; row < 3; row++)
            for (int column = 0; column < 3; column++)
                Assert.Equal(mesh.Height(column, row).Millimeters,
                    mesh.HeightAt(Mm(20 + (10 * column)), Mm(-10 + (10 * row))).Millimeters, 9);

        Assert.Equal(mesh.HeightAt(Mm(20), Mm(-10)).Millimeters, mesh.HeightAt(Mm(0), Mm(-30)).Millimeters, 9);

        BedMesh flat = BedMesh.Create(0, 1, Z_AXIS, Mm(0), Mm(10), Mm(0), Mm(10),
            [[Mm(0.2), Mm(0.2)], [Mm(0.2), Mm(0.2)]]).Value!;
        Assert.Equal(0.2, flat.HeightAt(Mm(3.7), Mm(8.1)).Millimeters, 9);
    }

    /// <summary>
    /// Physical Z is logical Z plus the height, faded out up to the fade height, and the inverse gives logical Z back
    /// below 0, inside the fade and above it.
    /// </summary>
    [Fact]
    public void FadeAndInverse()
    {
        BedMesh mesh = BedMesh.Create(0, 1, Z_AXIS, Mm(0), Mm(10), Mm(0), Mm(10),
            [[Mm(0.4), Mm(0.4)], [Mm(0.4), Mm(0.4)]], fadeHeight: Mm(10)).Value!;
        CompositeKinematicSystem system = Machine().MotionSystem.CompositeKinematicSystem;

        foreach ((double logical, double physical) in (ReadOnlySpan<(double, double)>)[(-1, -0.6), (0, 0.4), (5, 5.2), (10, 10), (20, 20)])
        {
            Length?[] positions = [Mm(5), Mm(5), Mm(logical)];
            Assert.True(mesh.ToPhysical(system, positions, []).IsSuccess);
            Assert.Equal(physical, positions[2]!.Value.Millimeters, 9);
            Assert.True(mesh.ToLogical(system, positions, []).IsSuccess);
            Assert.Equal(logical, positions[2]!.Value.Millimeters, 9);
        }
    }

    /// <summary>
    /// Z is unknown while X or Y is, since the correction depends on them.
    /// </summary>
    [Fact]
    public void UnknownXYMakesZUnknown()
    {
        CompositeKinematicSystem system = Machine().MotionSystem.CompositeKinematicSystem;
        Length?[] positions = [null, Mm(5), Mm(1)];

        Assert.True(Mesh().ToPhysical(system, positions, []).IsSuccess);

        Assert.Null(positions[2]);
    }

    /// <summary>
    /// Bad meshes are refused.
    /// </summary>
    [Fact]
    public void BadMeshesAreRefused()
    {
        Assert.True(BedMesh.Create(0, 1, Z_AXIS, Mm(0), Mm(10), Mm(0), Mm(10), [[Mm(0), Mm(0)]]).IsError);
        Assert.True(BedMesh.Create(0, 1, Z_AXIS, Mm(0), Mm(10), Mm(0), Mm(10), [[Mm(0), Mm(0)], [Mm(0)]]).IsError);
        Assert.True(BedMesh.Create(0, 1, Z_AXIS, Mm(10), Mm(0), Mm(0), Mm(10), [[Mm(0), Mm(0)], [Mm(0), Mm(0)]]).IsError);
        Assert.True(BedMesh.Create(0, 0, Z_AXIS, Mm(0), Mm(10), Mm(0), Mm(10), [[Mm(0), Mm(0)], [Mm(0), Mm(0)]]).IsError);
        Assert.True(BedMesh.Create(0, 1, Z_AXIS, Mm(0), Mm(10), Mm(0), Mm(10), [[Mm(0), Mm(2)], [Mm(0), Mm(0)]], fadeHeight: Mm(1)).IsError);
    }

    /// <summary>
    /// Loading a mesh doesn't move the machine: Z's logical position changes so the stepper stays where it is. A mesh
    /// whose axes aren't in the kinematics is refused, and clearing no mesh is unnecessary.
    /// </summary>
    [Fact]
    public void LoadingAMeshKeepsTheSteppersStill()
    {
        MachineStatePredicted machine = Machine();
        double before = StepperPositions.HostSubsteps(machine).Value![(TestMachines.COMMUNICATOR_ID, Z_STEPPER)];

        QueuedCommand loaded = new SetBedMeshCommand(Mesh()).EnqueueCommandSpecific(machine);

        Assert.Equal(ErrorLevel.Success, loaded.ErrorLevel);
        Assert.Empty(loaded.Messages);
        MachineStatePredicted meshed = loaded.ResultantMachine!;
        Assert.NotNull(meshed.MotionSystem.CompositeKinematicSystem.BedMesh);
        double height = Mesh().HeightAt(Mm(40), Mm(10)).Millimeters;
        Assert.Equal(-height, meshed.Entities.AxesLinear[Z_AXIS].Pos!.Value.Millimeters, 9);
        Assert.Equal(before, StepperPositions.HostSubsteps(meshed).Value![(TestMachines.COMMUNICATOR_ID, Z_STEPPER)], 6);

        QueuedCommand cleared = new SetBedMeshCommand(null).EnqueueCommandSpecific(meshed);
        Assert.Equal(0, cleared.ResultantMachine!.Entities.AxesLinear[Z_AXIS].Pos!.Value.Millimeters, 9);
        Assert.Equal(ErrorLevel.Unnecessary, new SetBedMeshCommand(null).EnqueueCommandSpecific(machine).ErrorLevel);

        BedMesh missingAxis = BedMesh.Create(0, 1, 7, Mm(0), Mm(10), Mm(0), Mm(10), [[Mm(0), Mm(0)], [Mm(0), Mm(0)]]).Value!;
        Assert.Equal(ErrorLevel.Error, new SetBedMeshCommand(missingAxis).EnqueueCommandSpecific(machine).ErrorLevel);
    }

    /// <summary>
    /// A move in X and Y at a constant logical Z follows the mesh: the Z stepper moves by the difference in height
    /// between the start and the end, in the slices sent to the board.
    /// </summary>
    [Fact]
    public void MovesFollowTheMesh()
    {
        MachineStatePredicted machine = new SetBedMeshCommand(Mesh()).EnqueueCommandSpecific(Machine()).ResultantMachine!;
        MotionPlanner planner = new(machine);
        List<QueuedCommand> released = [];
        PlanStep step = planner.Plan(MoveCommand.New(ImmutableDictionary<uint, Length>.Empty
            .Add(0, Mm(30)).Add(1, Mm(0)), Speed.FromMillimetersPerSecond(20)).Value!);
        Assert.Equal(PlanStepKind.Planned, step.Kind);
        released.AddRange(step.ReadyToSend);
        released.AddRange(planner.Flush());

        Dictionary<(uint, byte), long> counts = [];
        foreach (BoardMessage message in released.SelectMany(command => command.Messages))
            StepperPositions.Track(counts, message);

        double expected = (Mesh().HeightAt(Mm(30), Mm(0)) - Mesh().HeightAt(Mm(40), Mm(10))).Millimeters *
            TestMachines.Z_MICROSTEPS_PER_MM * CurveFitter.SUBSTEPS_PER_MICROSTEP;
        Assert.InRange(counts[(TestMachines.COMMUNICATOR_ID, Z_STEPPER)], expected - CurveFitter.SUBSTEPS_PER_MICROSTEP, expected + CurveFitter.SUBSTEPS_PER_MICROSTEP);
        Assert.NotEqual(0, counts[(TestMachines.COMMUNICATOR_ID, Z_STEPPER)]);
    }

    /// <summary>
    /// Homing Z with a mesh puts the physical Z at the endstop, so the logical Z is the endstop's position less the
    /// bed's height there.
    /// </summary>
    [Fact]
    public void HomingZWithAMeshGivesTheLogicalPosition()
    {
        MachineStatePredicted machine = new SetBedMeshCommand(Mesh()).EnqueueCommandSpecific(Machine()).ResultantMachine!;
        MoveIntoEndstopsCommand homing = new([0]);
        QueuedCommand queued = homing.EnqueueCommandSpecific(machine);
        Assert.Equal(ErrorLevel.Success, queued.ErrorLevel);
        byte[] result = CommunicationSchema.EncodeResult(nameof(CommandCode.MOVE_INTO_ENDSTOPS),
            SchemaValue.Group([[TestMachines.Z_ENDSTOP_PIN, true, Z_STEPPER, -100L]])).Value!;

        Result<MachineStatePredicted> homed = homing.Resolve(queued, new Dictionary<uint, CommandOutcome>
        {
            [TestMachines.COMMUNICATOR_ID] = new(TestMachines.COMMUNICATOR_ID, 0, CommandOutcomeStatus.Success, 0, [.. result]),
        });

        Assert.True(homed.IsSuccess, homed.IsError ? homed.Exception.Message : null);
        Assert.Equal(-Mesh().HeightAt(Mm(40), Mm(10)).Millimeters, homed.Value!.Entities.AxesLinear[Z_AXIS].Pos!.Value.Millimeters, 9);
    }

    /// <summary>
    /// Probing moves only the Z stepper, down at the probe's speed, and resolves to a measurement where the probe
    /// touched (the nozzle plus the probe's offset) at the height where the probe triggered, with Z where the stepper
    /// stopped.
    /// </summary>
    [Fact]
    public void ProbingResolvesToAMeasurement()
    {
        MachineStatePredicted machine = Machine();
        ProbeCommand probe = new(0);
        QueuedCommand queued = probe.EnqueueCommandSpecific(machine);
        Assert.Equal(ErrorLevel.Success, queued.ErrorLevel);
        DecodedMessage message = CommunicationSchema.Decode(Assert.Single(queued.Messages).Bytes.AsSpan()).Value!;
        ImmutableArray<RawValue> stepper = Assert.Single(message.Entries("steppers"));
        Assert.Equal((ulong)Z_STEPPER, stepper[0].Bits);
        Assert.Equal(-5 * TestMachines.Z_MICROSTEPS_PER_MM * CurveFitter.SUBSTEPS_PER_MICROSTEP, (long)stepper[1].Bits);

        long triggerSubsteps = (long)Math.Round(-1.234 * TestMachines.Z_MICROSTEPS_PER_MM * CurveFitter.SUBSTEPS_PER_MICROSTEP);
        Result<MachineStatePredicted> probed = probe.Resolve(queued, Outcome(triggered: true, triggerSubsteps, microsteps: -500));

        Assert.True(probed.IsSuccess, probed.IsError ? probed.Exception.Message : null);
        ProbeMeasurement measurement = Assert.Single(probed.Value!.ProbeMeasurements);
        Assert.Equal(45, measurement.X.Millimeters, 9);
        Assert.Equal(10, measurement.Y.Millimeters, 9);
        Assert.Equal(-1.234, measurement.Height.Millimeters, 5);
        Assert.Equal(-1.25, probed.Value.Entities.AxesLinear[Z_AXIS].Pos!.Value.Millimeters, 9);

        Assert.True(probe.Resolve(queued, Outcome(triggered: false, 0, -500)).IsError);
        Assert.True(probe.Resolve(queued, Outcome(triggered: true, 10, 0)).IsError);
    }

    /// <summary>
    /// Measurements are physical, so probing with a mesh loaded measures the same bed.
    /// </summary>
    [Fact]
    public void ProbingWithAMeshMeasuresPhysicalHeights()
    {
        MachineStatePredicted machine = new SetBedMeshCommand(Mesh()).EnqueueCommandSpecific(Machine()).ResultantMachine!;
        ProbeCommand probe = new(0);
        QueuedCommand queued = probe.EnqueueCommandSpecific(machine);
        long triggerSubsteps = (long)Math.Round(-1.234 * TestMachines.Z_MICROSTEPS_PER_MM * CurveFitter.SUBSTEPS_PER_MICROSTEP);

        MachineStatePredicted probed = probe.Resolve(queued, Outcome(true, triggerSubsteps, -500)).Value!;

        Assert.Equal(-1.234, Assert.Single(probed.ProbeMeasurements).Height.Millimeters, 5);
    }

    /// <summary>
    /// A mesh is built from the latest measurement at each grid point, the measurements are cleared, and a missing
    /// point is refused.
    /// </summary>
    [Fact]
    public void BuildingAMeshUsesTheMeasurements()
    {
        MachineStatePredicted machine = Machine() with
        {
            ProbeMeasurements =
            [
                new(0, Mm(30), Mm(0), Mm(0.5)),
                new(0, Mm(30), Mm(0), Mm(0.1)),
                new(0, Mm(40.02), Mm(0), Mm(0.2)),
                new(0, Mm(30), Mm(10), Mm(-0.1)),
                new(0, Mm(40), Mm(9.98), Mm(0.3)),
            ],
        };
        BuildBedMeshCommand build = new(0, Mm(30), Mm(40), Mm(0), Mm(10), 2, 2);

        QueuedCommand built = build.EnqueueCommandSpecific(machine);

        Assert.Equal(ErrorLevel.Success, built.ErrorLevel);
        BedMesh mesh = built.ResultantMachine!.MotionSystem.CompositeKinematicSystem.BedMesh!;
        Assert.Equal([0.1, 0.2, -0.1, 0.3], [mesh.Height(0, 0).Millimeters, mesh.Height(1, 0).Millimeters,
            mesh.Height(0, 1).Millimeters, mesh.Height(1, 1).Millimeters]);
        Assert.Empty(built.ResultantMachine.ProbeMeasurements);
        Assert.Equal(ErrorLevel.Error, (build with { CountX = 3 }).EnqueueCommandSpecific(machine).ErrorLevel);
    }

    /// <summary>
    /// The probing macro goes up, then moves the probe over each point (snaking), probes and goes up again, and ends
    /// by building the mesh.
    /// </summary>
    [Fact]
    public void TheMacroProbesEveryPoint()
    {
        ZProbe probe = Machine().Entities.ZProbes[0];
        BuildBedMeshCommand build = new(0, Mm(30), Mm(40), Mm(0), Mm(10), 2, 2);

        IReadOnlyList<ICommand> commands = BedMeshMacros.ProbeMesh(probe, build, Mm(2),
            Speed.FromMillimetersPerSecond(50), Speed.FromMillimetersPerSecond(5)).Value!;

        Assert.Equal(1 + (4 * 3) + 1, commands.Count);
        Assert.Equal(4, commands.Count(command => command is ProbeCommand));
        Assert.Same(build, commands[^1]);
        MoveCommand[] overPoints = [.. commands.Where((command, i) => i + 1 < commands.Count && commands[i + 1] is ProbeCommand).Cast<MoveCommand>()];
        Assert.Equal([25.0, 35.0, 35.0, 25.0], overPoints.Select(move => move.PositionsLinear[0].Millimeters));
        Assert.Equal([0.0, 0.0, 10.0, 10.0], overPoints.Select(move => move.PositionsLinear[1].Millimeters));
    }

    /// <summary>
    /// A board's outcome for a probe of the Z stepper.
    /// </summary>
    /// <param name="triggered">Whether the probe triggered.</param>
    /// <param name="triggerSubsteps">Where the stepper was at the trigger, from where it started.</param>
    /// <param name="microsteps">How far it moved.</param>
    /// <returns>The outcomes, keyed by communicator id.</returns>
    private static Dictionary<uint, CommandOutcome> Outcome(bool triggered, long triggerSubsteps, long microsteps)
    {
        byte[] result = CommunicationSchema.EncodeResult(nameof(CommandCode.PROBE), triggered,
            SchemaValue.Group([[Z_STEPPER, triggerSubsteps, microsteps]])).Value!;
        return new() { [TestMachines.COMMUNICATOR_ID] = new(TestMachines.COMMUNICATOR_ID, 0, CommandOutcomeStatus.Success, 0, [.. result]) };
    }

    /// <summary>
    /// A 3 × 3 mesh from X 20 to 40 and Y -10 to 10 mm with uneven heights and no fade.
    /// </summary>
    /// <returns>The mesh.</returns>
    private static BedMesh Mesh() => BedMesh.Create(0, 1, Z_AXIS, Mm(20), Mm(40), Mm(-10), Mm(10),
    [
        [Mm(0.10), Mm(-0.05), Mm(0.20)],
        [Mm(0.00), Mm(0.15), Mm(-0.10)],
        [Mm(0.30), Mm(0.05), Mm(0.25)],
    ]).Value!;

    /// <summary>
    /// The SCARA arm with a Z axis and a probe of <see cref="TestMachines.ScaraWithZSetupCommands"/>.
    /// </summary>
    /// <returns>The machine.</returns>
    private static MachineStatePredicted Machine() => TestMachines.Build(TestMachines.ScaraWithZSetupCommands());

    /// <summary>
    /// A length in millimeters.
    /// </summary>
    /// <param name="millimeters">The length in mm.</param>
    /// <returns>The length.</returns>
    private static Length Mm(double millimeters) => Length.FromMillimeters(millimeters);
}
