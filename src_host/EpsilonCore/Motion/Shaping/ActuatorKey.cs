namespace EpsilonCore.Motion.Shaping;

/// <summary>
/// Names an actuator of a machine: linear and rotational actuators are numbered separately
/// (<see cref="Machines.Entities.ActuatorsLinear"/> and <see cref="Machines.Entities.ActuatorsRotational"/>).
/// </summary>
/// <param name="IsLinear">True for a linear actuator, false for a rotational one.</param>
/// <param name="Id">Its id among the actuators of its kind.</param>
public sealed record ActuatorKey(bool IsLinear, uint Id);
