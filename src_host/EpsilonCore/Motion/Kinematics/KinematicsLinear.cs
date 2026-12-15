using EpsilonCore.Actuator;
using EpsilonCore.Motion.Axis;
using GenericHelpers;
using UnitsNet;

namespace EpsilonCore.Motion.Kinematics;

/// <summary>
/// One linear axis driven one to one by one linear actuator, such as the Z axis of a SCARA machine whose arm is
/// <see cref="KinematicsScara2D"/>. Its endstop set homes the axis.
/// </summary>
public sealed record KinematicsLinear : IKinematics
{
    /// <summary>
    /// Makes single-axis linear kinematics.
    /// </summary>
    /// <param name="name">Its name.</param>
    public KinematicsLinear(string name)
    {
        Name = name;
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <summary>
    /// One <see cref="AxisLinear"/>.
    /// </summary>
    public uint AxisLinearCount => 1;

    /// <summary>
    /// Zero <see cref="AxisRotational"/>s.
    /// </summary>
    public uint AxisRotationalCount => 0;

    /// <summary>
    /// One <see cref="IActuatorLinear"/>.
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
    /// The axis is its actuator, so homing one homes both; the endstop set is described as homing the axis.
    /// </summary>
    public bool AcceptsHomingActuators => false;

    /// <summary>
    /// The endstop set homes the axis.
    /// </summary>
    public bool AcceptsHomingAxes => true;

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
