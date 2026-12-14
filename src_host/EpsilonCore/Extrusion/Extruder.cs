using EpsilonCore.Actuator;
using EpsilonCore.Machines;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Motion.Kinematics;
using EpsilonCore.Thermal;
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

    /// <inheritdoc />
    public uint Id { get; internal init; } = 0;

    /// <summary>
    /// The pressure advance K: how much filament to push ahead per unit of extrusion speed (filament length per
    /// filament speed, so a time). Zero turns pressure advance off. Not applied yet: pressure advance comes with the
    /// trajectory stage of the motion pipeline.
    /// </summary>
    public Duration PressureAdvance { get; init; } = Duration.Zero;

    /// <summary>
    /// The window the extrusion speed is smoothed over before <see cref="PressureAdvance"/> is applied. Not applied
    /// yet, like <see cref="PressureAdvance"/>.
    /// </summary>
    public Duration PressureAdvanceSmoothTime { get; init; } = DefaultPressureAdvanceSmoothTime;

    /// <summary>
    /// Multiplies how much filament every extruding move pushes (1 for none). Not applied yet: the live flow
    /// multiplier of stage 6 of the engine threading refactor builds on it.
    /// </summary>
    public double FlowMultiplier { get; init; } = 1.0;
}
