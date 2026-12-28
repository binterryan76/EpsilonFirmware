using EpsilonCore.Actuator;
using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Extrusion;
using EpsilonCore.Machines;
using EpsilonCore.Motion.Axis;
using UnitsNet;

namespace EpsilonCore.Tests.Motion;

/// <summary>
/// Tests for <see cref="AxisLinear.KeepsPositionWhenUnpowered"/>: which axes stay homed when their motors lose power
/// (<see cref="SetMotorsEnabledCommand"/>, <see cref="MachineStatePredicted.WithAxesUnpowered"/>), and that an
/// emergency stop (<see cref="MachineStatePredicted.WithAllAxesUnhomed"/>) unhomes them anyway.
/// </summary>
public class UnpoweredAxesTests
{
    /// <summary>
    /// The id of the filament axis of <see cref="Machine"/>.
    /// </summary>
    private const uint E_AXIS = 3;

    /// <summary>
    /// Disabling the motors unhomes the axes, except Z (flagged to keep its position) and the filament axis (which
    /// keeps it by default).
    /// </summary>
    [Fact]
    public void DisablingMotorsKeepsFlaggedAxes()
    {
        MachineStatePredicted machine = Machine(zKeeps: true);

        MachineStatePredicted disabled = Apply(machine, new SetMotorsEnabledCommand(false));

        Assert.Null(disabled.Entities.AxesLinear[0].Pos);
        Assert.Null(disabled.Entities.AxesLinear[1].Pos);
        Assert.NotNull(disabled.Entities.AxesLinear[TestMachines.Z_AXIS].Pos);
        Assert.NotNull(disabled.Entities.AxesLinear[E_AXIS].Pos);
        Assert.Null(Apply(Machine(zKeeps: null), new SetMotorsEnabledCommand(false)).Entities.AxesLinear[TestMachines.Z_AXIS].Pos);
    }

    /// <summary>
    /// Disabling only the arm's motors leaves Z alone, flagged or not.
    /// </summary>
    [Fact]
    public void DisablingSomeMotorsUnhomesOnlyTheirAxes()
    {
        MachineStatePredicted disabled = Apply(Machine(zKeeps: null), new SetMotorsEnabledCommand(false, [0]));

        Assert.Null(disabled.Entities.AxesLinear[0].Pos);
        Assert.NotNull(disabled.Entities.AxesLinear[TestMachines.Z_AXIS].Pos);
    }

    /// <summary>
    /// An emergency stop may lose steps, so it unhomes flagged axes too; filament axes, which can't be homed, keep
    /// theirs.
    /// </summary>
    [Fact]
    public void EmergencyStopsUnhomeFlaggedAxes()
    {
        MachineStatePredicted stopped = Machine(zKeeps: true).WithAllAxesUnhomed();

        Assert.Null(stopped.Entities.AxesLinear[TestMachines.Z_AXIS].Pos);
        Assert.NotNull(stopped.Entities.AxesLinear[E_AXIS].Pos);
    }

    /// <summary>
    /// A filament axis can't be set to lose its position, since it can't be homed; the flag is part of an axis's
    /// setup.
    /// </summary>
    [Fact]
    public void FilamentAxesMustKeepTheirPosition()
    {
        MachineStatePredicted machine = TestMachines.Build([.. TestMachines.ScaraWithZSetupCommands(),
            new AddLinearAxisCommand(FilamentAxis() with { KeepsPositionWhenUnpowered = false }), ExtruderMotor()]);

        Assert.Equal(ErrorLevel.Error, new AddExtruderCommand(new Extruder("E", E_AXIS, 1)).EnqueueCommandSpecific(machine).ErrorLevel);
        Assert.True(Machine(zKeeps: true).Entities.AxesLinear[TestMachines.Z_AXIS].ToSetupCommand().Axis.KeepsPositionWhenUnpowered);
    }

    /// <summary>
    /// A homed SCARA printer with Z and an extruder.
    /// </summary>
    /// <param name="zKeeps">Z's <see cref="AxisLinear.KeepsPositionWhenUnpowered"/>.</param>
    /// <returns>The machine.</returns>
    private static MachineStatePredicted Machine(bool? zKeeps) => TestMachines.Build(
    [
        .. TestMachines.ScaraWithZSetupCommands().Select(command => command is AddLinearAxisCommand { Axis.Name: "Z" } z
            ? new AddLinearAxisCommand(z.Axis with { KeepsPositionWhenUnpowered = zKeeps })
            : command),
        new AddLinearAxisCommand(FilamentAxis()),
        ExtruderMotor(),
        new AddExtruderCommand(new Extruder("E", E_AXIS, 1)),
    ]);

    /// <summary>
    /// The filament axis E.
    /// </summary>
    /// <returns>The axis.</returns>
    private static AxisLinear FilamentAxis() => new("E", KinematicSystemId: 0,
        PosMin: Length.FromMillimeters(-1000), PosMax: Length.FromMillimeters(1000));

    /// <summary>
    /// The extruder's motor, linear actuator 1.
    /// </summary>
    /// <returns>The command that adds it.</returns>
    private static AddActuatorLinearCommand ExtruderMotor() => new(new StepperMotorLinear(1, "Extruder Motor", 0, 200, 16,
        Speed.FromMillimetersPerSecond(100), Speed.FromMillimetersPerSecond(50), Speed.FromMillimetersPerSecond(10),
        Acceleration.FromMillimetersPerSecondSquared(5000), Length.FromMillimeters(8)));

    /// <summary>
    /// Plans a command that must succeed.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <param name="command">The command.</param>
    /// <returns>The machine after it.</returns>
    private static MachineStatePredicted Apply(MachineStatePredicted machine, ICommand command)
    {
        QueuedCommand queued = command.EnqueueCommandSpecific(machine);
        Assert.True(queued.ErrorLevel is ErrorLevel.Success or ErrorLevel.Warning, queued.DisplayMessage);
        return queued.ResultantMachine!;
    }
}
