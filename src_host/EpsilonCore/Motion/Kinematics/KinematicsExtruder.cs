using EpsilonCore.Actuator;
using EpsilonCore.Extrusion;
using EpsilonCore.Motion.Axis;
using GenericHelpers;
using UnitsNet;

namespace EpsilonCore.Motion.Kinematics;

/// <summary>
/// The kinematics of an <see cref="Extruder"/>: one linear extrusion axis driven one to one by one linear actuator.
/// Only <see cref="Commands.SetupCommands.AddExtruderCommand"/> makes them, so every one belongs to an extruder; the
/// <see cref="CompositeKinematicSystem"/> uses them to tell extrusion axes and actuators from the others.
/// </summary>
public sealed record KinematicsExtruder : IKinematics
{
    /// <summary>
    /// Makes the kinematics of an extruder.
    /// </summary>
    /// <param name="name">Its name, usually the extruder's.</param>
    internal KinematicsExtruder(string name)
    {
        Name = name;
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <summary>
    /// One <see cref="AxisLinear"/>: the filament length.
    /// </summary>
    public uint AxisLinearCount => 1;

    /// <summary>
    /// Zero <see cref="AxisRotational"/>s.
    /// </summary>
    public uint AxisRotationalCount => 0;

    /// <summary>
    /// One <see cref="IActuatorLinear"/>: the extruder's motor.
    /// </summary>
    public uint ActuatorLinearCount => 1;

    /// <summary>
    /// Zero <see cref="IActuatorRotational"/>s.
    /// </summary>
    public uint ActuatorRotationalCount => 0;

    /// <summary>
    /// One degree of freedom.
    /// </summary>
    public uint DegreesOfFreedom => 1;

    /// <summary>
    /// Extruders aren't homed: their position is only counted from where they were added.
    /// </summary>
    public bool AcceptsHomingActuators => false;

    /// <summary>
    /// Extruders aren't homed: their position is only counted from where they were added.
    /// </summary>
    public bool AcceptsHomingAxes => false;

    /// <summary>
    /// Copies the actuator's position to the axis.
    /// </summary>
    /// <param name="actuatorPositionsLinear">The actuator's position.</param>
    /// <param name="actuatorPositionsRotational">Empty.</param>
    /// <param name="axisPositionsLinear">Receives the axis position (null if the actuator's is null).</param>
    /// <param name="axisPositionsRotational">Empty.</param>
    /// <returns>Always <see cref="Result.Success"/>.</returns>
    public Result ForwardKinematics(
        Span<Length?> actuatorPositionsLinear,
        Span<Angle?> actuatorPositionsRotational,
        Memory<Length?> axisPositionsLinear,
        Memory<Angle?> axisPositionsRotational)
    {
        axisPositionsLinear.Span[0] = actuatorPositionsLinear[0];
        return Result.Success;
    }

    /// <summary>
    /// Copies the axis position to the actuator.
    /// </summary>
    /// <param name="axisPositionsLinear">The axis position.</param>
    /// <param name="axisPositionsRotational">Empty.</param>
    /// <param name="actuatorPositionsLinear">Receives the actuator's position (null if the axis's is null).</param>
    /// <param name="actuatorPositionsRotational">Empty.</param>
    /// <returns>Always <see cref="Result.Success"/>.</returns>
    public Result InverseKinematics(
        Span<Length?> axisPositionsLinear,
        Span<Angle?> axisPositionsRotational,
        Memory<Length?> actuatorPositionsLinear,
        Memory<Angle?> actuatorPositionsRotational)
    {
        actuatorPositionsLinear.Span[0] = axisPositionsLinear[0];
        return Result.Success;
    }
}
