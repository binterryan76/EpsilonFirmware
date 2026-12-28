using EpsilonCore.Actuator;
using EpsilonCore.Machines;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Motion.Kinematics;
using EpsilonCore.Thermal;
using EpsilonMotion;
using UnitsNet;

namespace EpsilonCore.Extrusion;

/// <summary>
/// An extruder: ties together its extrusion axis (E, filament length), the linear actuator that drives it, its heater
/// and its extrusion settings. Added with <see cref="Commands.SetupCommands.AddExtruderCommand"/>, which also joins the
/// axis and actuator to the <see cref="CompositeKinematicSystem"/> through a one-to-one <see cref="KinematicsExtruder"/>.
///
/// An extrusion axis is left out of a move's speed (a move's requested linear speed is the speed of its other linear
/// axes, as F is in G-code; a move of extrusion axes only uses it as the filament speed) and out of the junction
/// angle, but its actuator's speed and acceleration limits still cap the move.
/// </summary>
/// <param name="Name">Name used in messages about the extruder.</param>
/// <param name="AxisId">Id of its <see cref="AxisLinear"/> in <see cref="Entities.AxesLinear"/>: the filament length.</param>
/// <param name="ActuatorId">Id of its <see cref="IActuatorLinear"/> in <see cref="Entities.ActuatorsLinear"/>.</param>
/// <param name="HeaterId">Id of the <see cref="Heater"/> that heats it in <see cref="Entities.Heaters"/>, or null if
/// it has none.</param>
public record Extruder(
    string Name,
    uint AxisId,
    uint ActuatorId,
    uint? HeaterId = null)
    : IEntity
{
    /// <summary>
    /// The default <see cref="PressureAdvanceSmoothTime"/>: 40 ms.
    /// </summary>
    public static readonly Duration DefaultPressureAdvanceSmoothTime = Duration.FromMilliseconds(40);

    /// <summary>
    /// The longest <see cref="PressureAdvanceSmoothTime"/> accepted: 200 ms.
    /// </summary>
    public static readonly Duration MaxPressureAdvanceSmoothTime = Duration.FromMilliseconds(200);

    /// <inheritdoc />
    public uint Id { get; internal init; } = 0;

    /// <summary>
    /// The pressure advance K: how much filament to push ahead per unit of extrusion speed (filament length per
    /// filament speed, so a time). Zero turns pressure advance off. Applied by <see cref="EpsilonMotion.TrajectoryEncoder"/>
    /// while the toolhead moves and the extruder pushes filament forward; set with
    /// <see cref="Commands.SetupCommands.SetPressureAdvanceCommand"/>.
    /// </summary>
    public Duration PressureAdvance { get; init; } = Duration.Zero;

    /// <summary>
    /// The window the extruder's motion (with its <see cref="PressureAdvance"/>) is smoothed over instead of the
    /// machine's <see cref="Motion.MotionSystem.SmoothTime"/>, whether or not pressure advance is on. Positive, at most
    /// <see cref="MaxPressureAdvanceSmoothTime"/>. A window longer than the machine's needs half the difference of the
    /// motion ahead, so motion from rest starts that much later.
    /// </summary>
    public Duration PressureAdvanceSmoothTime { get; init; } = DefaultPressureAdvanceSmoothTime;

    /// <summary>
    /// Multiplies how much filament every extruding move pushes (1 for none). Not applied yet: the live flow
    /// multiplier of stage 6 of the engine threading refactor builds on it.
    /// </summary>
    public double FlowMultiplier { get; init; } = 1.0;

    /// <summary>
    /// Returns the command that would add this extruder again as it is configured, with its pressure advance and flow multiplier. For exporting a machine as a
    /// setup script; its id is assigned again when the command is planned.
    /// </summary>
    /// <returns>The command.</returns>
    public Commands.SetupCommands.AddExtruderCommand ToSetupCommand() => new(this);
}
