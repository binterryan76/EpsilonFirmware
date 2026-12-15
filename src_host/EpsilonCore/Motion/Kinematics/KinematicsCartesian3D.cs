using EpsilonCore.Actuator;
using EpsilonCore.Motion.Axis;
using GenericHelpers;
using UnitsNet;

namespace EpsilonCore.Motion.Kinematics;

/// <summary>
/// Cartesian kinematics: three linear axes, each driven one to one by its own linear actuator (X, Y and Z in order).
/// </summary>
public record KinematicsCartesian3D : IKinematics
{
    /// <summary>
    /// Makes Cartesian kinematics.
    /// </summary>
    /// <param name="name">Its name.</param>
    public KinematicsCartesian3D(string name)
    {
        Name = name;
    }

    /// <summary>
    /// Three <see cref="AxisLinear"/>s.
    /// </summary>
    public uint AxisLinearCount { get; } = 3;

    /// <summary>
    /// Zero <see cref="AxisRotational"/>s.
    /// </summary>
    public uint AxisRotationalCount { get; } = 0;

    /// <summary>
    /// Three <see cref="IActuatorLinear"/>s.
    /// </summary>
    public uint ActuatorLinearCount { get; } = 3;

    /// <summary>
    /// Zero <see cref="IActuatorRotational"/>s.
    /// </summary>
    public uint ActuatorRotationalCount { get; } = 0;

    /// <summary>
    /// Three degrees of freedom.
    /// </summary>
    public uint DegreesOfFreedom { get; } = 3;

    /// <inheritdoc cref="IKinematics.Name"/>
    public string Name { get; }

    /// <summary>
    /// Cartesian machines home axes since each endstop corresponds to only 1 axis.
    /// </summary>
    public bool AcceptsHomingActuators { get; } = false;

    /// <summary>
    /// Cartesian machines home axes since each endstop corresponds to only 1 axis.
    /// </summary>
    public bool AcceptsHomingAxes { get; } = true;

    /// <summary>
    /// Copies each actuator's position to its axis.
    /// </summary>
    /// <param name="actuatorPositionsLinear">The three actuators' positions.</param>
    /// <param name="actuatorPositionsRotational">Empty.</param>
    /// <param name="axisPositionsLinear">Receives the three axis positions (null where the actuator's is null).</param>
    /// <param name="axisPositionsRotational">Empty.</param>
    /// <returns>Always <see cref="Result.Success"/>.</returns>
    public Result ForwardKinematics(
        Span<Length?> actuatorPositionsLinear,
        Span<Angle?> actuatorPositionsRotational,
        Memory<Length?> axisPositionsLinear,
        Memory<Angle?> axisPositionsRotational)
    {
        actuatorPositionsLinear.CopyTo(axisPositionsLinear.Span);
        return Result.Success;
    }

    /// <summary>
    /// Copies each axis position to its actuator.
    /// </summary>
    /// <param name="axisPositionsLinear">The three axis positions.</param>
    /// <param name="axisPositionsRotational">Empty.</param>
    /// <param name="actuatorPositionsLinear">Receives the three actuators' positions (null where the axis's is null).</param>
    /// <param name="actuatorPositionsRotational">Empty.</param>
    /// <returns>Always <see cref="Result.Success"/>.</returns>
    public Result InverseKinematics(
        Span<Length?> axisPositionsLinear,
        Span<Angle?> axisPositionsRotational,
        Memory<Length?> actuatorPositionsLinear,
        Memory<Angle?> actuatorPositionsRotational)
    {
        axisPositionsLinear.CopyTo(actuatorPositionsLinear.Span);
        return Result.Success;
    }
}
