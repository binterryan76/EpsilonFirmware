using EpsilonCore.Actuator;
using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Communication;
using EpsilonCore.Extrusion;
using EpsilonCore.Machines;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Planning;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Tests.Extrusion;

/// <summary>
/// Tests for <see cref="Extruder"/>s: <see cref="AddExtruderCommand"/>, and extrusion axes left out of a move's speed
/// and junction angle.
/// </summary>
public class ExtruderTests
{
    /// <summary>
    /// The extruder's filament axis id in <see cref="Machine"/>: after the SCARA's X and Y.
    /// </summary>
    private const uint E_AXIS = 2;

    /// <summary>
    /// Adding an extruder joins its axis and actuator to the kinematics, marks them as extrusion ones and starts the
    /// filament axis at 0.
    /// </summary>
    [Fact]
    public void AddingAnExtruderJoinsTheKinematics()
    {
        MachineStatePredicted machine = Machine();

        Assert.Equal([false, false, true], machine.MotionSystem.CompositeKinematicSystem.ExtrusionAxesLinear);
        Assert.Equal([true], machine.MotionSystem.CompositeKinematicSystem.ExtrusionActuatorsLinear);
        Assert.True(machine.Entities.IsExtrusionAxis(E_AXIS));
        Assert.False(machine.Entities.IsExtrusionAxis(0));
        Assert.Equal(Length.Zero, machine.Entities.AxesLinear[E_AXIS].Pos);
        Assert.Equal("E", Assert.Single(machine.Entities.Extruders.Values).Name);
    }

    /// <summary>
    /// An axis or actuator can only belong to one extruder, and a missing heater is refused.
    /// </summary>
    [Fact]
    public void ExtrudersAreValidated()
    {
        MachineStatePredicted machine = Machine();

        Assert.Equal(ErrorLevel.Error, new AddExtruderCommand(new Extruder("E2", E_AXIS, 0)).EnqueueCommandSpecific(machine).ErrorLevel);
        Assert.Equal(ErrorLevel.Error, new AddExtruderCommand(new Extruder("E2", 0, 0, HeaterId: 7)).EnqueueCommandSpecific(machine).ErrorLevel);
        Assert.Equal(ErrorLevel.Error, new AddExtruderCommand(new Extruder("E2", 9, 0)).EnqueueCommandSpecific(machine).ErrorLevel);
    }

    /// <summary>
    /// The extruder's linear actuator, added after the SCARA's rotational ones, doesn't shift which motor each of the
    /// SCARA's endstops homes.
    /// </summary>
    [Fact]
    public void HomingStillMovesTheArmMotorsWithAnExtruder()
    {
        QueuedCommand homing = new MoveIntoEndstopsCommand([0, 1]).EnqueueCommandSpecific(Machine());

        DecodedMessage message = CommunicationSchema.Decode(Assert.Single(homing.Messages).Bytes.AsSpan()).Value!;
        Dictionary<ulong, ulong> stepperByPin = message.Entries("endstops").ToDictionary(entry => entry[0].Bits, entry => entry[3].Bits);
        Assert.Equal(0ul, stepperByPin[TestMachines.ENDSTOP_PIN_PROXIMAL]);
        Assert.Equal(1ul, stepperByPin[TestMachines.ENDSTOP_PIN_DISTAL]);
    }

    /// <summary>
    /// Extruding during a move doesn't slow the toolhead: the requested speed is the speed of the other axes.
    /// </summary>
    [Fact]
    public void ExtrusionDoesNotSlowTheToolhead()
    {
        Duration dry = Duration(Machine(), [Move(30, 20)]);
        Duration extruding = Duration(Machine(), [Move(30, 20, e: 2)]);

        Assert.Equal(dry.Seconds, extruding.Seconds, 9);
    }

    /// <summary>
    /// A move of the filament axis alone uses the requested speed as the filament speed (plus the time the stream adds
    /// to a run from rest to rest, <see cref="TrajectoryEncoder.RestTime"/>).
    /// </summary>
    [Fact]
    public void ExtrusionOnlyMovesUseTheirFilamentSpeed()
    {
        Duration duration = Duration(Machine(), [Move(e: 10, speedMmPerSecond: 5)]);

        Assert.InRange(duration.Seconds - TrajectoryEncoder.RestTime(Machine()).Seconds, 2.0, 2.05);
    }

    /// <summary>
    /// Extrusion doesn't count towards the junction angle: two moves in a straight line don't slow down between them
    /// because only the first one extrudes.
    /// </summary>
    [Fact]
    public void ExtrusionDoesNotCountTowardsTheJunctionAngle()
    {
        Duration dry = Duration(Machine(), [Move(35, 20), Move(30, 30)]);
        Duration extruding = Duration(Machine(), [Move(35, 20, e: 5), Move(30, 30)]);

        Assert.Equal(dry.Seconds, extruding.Seconds, 9);
    }

    /// <summary>
    /// Losing positions unhomes every axis except extruders' filament axes, which have nothing to home.
    /// </summary>
    [Fact]
    public void UnhomingKeepsFilamentAxes()
    {
        MachineStatePredicted unhomed = Machine().WithAllAxesUnhomed();

        Assert.Null(unhomed.Entities.AxesLinear[0].Pos);
        Assert.Equal(Length.Zero, unhomed.Entities.AxesLinear[E_AXIS].Pos);
    }

    /// <summary>
    /// Builds the SCARA arm with endstops and drivers of <see cref="TestMachines.ScaraWithEndstopsSetupCommands"/> and
    /// an extruder (filament axis <see cref="E_AXIS"/>, a linear actuator without a driver) added after it.
    /// </summary>
    /// <returns>The machine.</returns>
    private static MachineStatePredicted Machine() => TestMachines.Build(
    [
        .. TestMachines.ScaraWithEndstopsSetupCommands(withDrivers: true),
        new AddLinearAxisCommand(new AxisLinear("E", KinematicSystemId: 0,
            PosMin: Length.FromMillimeters(-1000), PosMax: Length.FromMillimeters(1000))),
        new AddActuatorLinearCommand(new StepperMotorLinear(0, "Extruder Motor", 0, 200, 16,
            Speed.FromMillimetersPerSecond(100), Speed.FromMillimetersPerSecond(50), Speed.FromMillimetersPerSecond(10),
            Acceleration.FromMillimetersPerSecondSquared(5000), Length.FromMillimeters(8))),
        new AddExtruderCommand(new Extruder("E", E_AXIS, 0)),
    ]);

    /// <summary>
    /// A move of the machine's axes.
    /// </summary>
    /// <param name="x">X target in mm, or null to leave X.</param>
    /// <param name="y">Y target in mm, or null to leave Y.</param>
    /// <param name="e">How far to extrude in mm (relative to where the filament axis starts at 0), or null for none.</param>
    /// <param name="speedMmPerSecond">The requested speed.</param>
    /// <returns>The command.</returns>
    private static MoveCommand Move(double? x = null, double? y = null, double? e = null, double speedMmPerSecond = 20)
    {
        ImmutableDictionary<uint, Length> positions = ImmutableDictionary<uint, Length>.Empty;
        if (x is double xMm)
            positions = positions.Add(0, Length.FromMillimeters(xMm));
        if (y is double yMm)
            positions = positions.Add(1, Length.FromMillimeters(yMm));
        if (e is double eMm)
            positions = positions.Add(E_AXIS, Length.FromMillimeters(eMm));
        return MoveCommand.New(positions, Speed.FromMillimetersPerSecond(speedMmPerSecond)).Value!;
    }

    /// <summary>
    /// Plans moves together and adds up their solved durations.
    /// </summary>
    /// <param name="machine">The machine they start from.</param>
    /// <param name="moves">The moves.</param>
    /// <returns>Their total duration.</returns>
    private static Duration Duration(MachineStatePredicted machine, IEnumerable<ICommand> moves)
    {
        MotionPlanner planner = new(machine) { EncodeMoves = false };
        List<QueuedCommand> released = [];
        foreach (ICommand move in moves)
        {
            PlanStep step = planner.Plan(move);
            Assert.True(step.Kind == PlanStepKind.Planned, step.Error);
            released.AddRange(step.ReadyToSend);
        }
        released.AddRange(planner.Flush());
        return released.Aggregate(UnitsNet.Duration.Zero, (total, command) => total + command.ExpectedDuration);
    }
}
