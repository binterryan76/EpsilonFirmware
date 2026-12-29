using EpsilonCore.IoDevices;

namespace EpsilonCore.Machines;

/// <summary>
/// Identifies a <see cref="Boards.Board"/> in <see cref="Entities.Boards"/>.
/// </summary>
/// <param name="Id">The board's id.</param>
public readonly record struct BoardKey(uint Id)
{
    /// <summary>
    /// Describes the key for messages, such as <c>Board 0</c>.
    /// </summary>
    /// <returns>The kind of entity and the id.</returns>
    public override string ToString() => $"Board {Id}";
}

/// <summary>
/// Identifies a <see cref="Boards.IPin"/> in <see cref="Entities.Pins"/>.
/// </summary>
/// <param name="Id">The pin's id.</param>
public readonly record struct PinKey(uint Id)
{
    /// <summary>
    /// Describes the key for messages, such as <c>Pin 0</c>.
    /// </summary>
    /// <returns>The kind of entity and the id.</returns>
    public override string ToString() => $"Pin {Id}";
}

/// <summary>
/// Identifies a <see cref="Thermal.TempController"/> in <see cref="Entities.TempControllers"/>.
/// </summary>
/// <param name="Id">The temperature controller's id.</param>
public readonly record struct TempControllerKey(uint Id)
{
    /// <summary>
    /// Describes the key for messages, such as <c>Temperature controller 0</c>.
    /// </summary>
    /// <returns>The kind of entity and the id.</returns>
    public override string ToString() => $"Temperature controller {Id}";
}

/// <summary>
/// Identifies a <see cref="Boards.Endstop"/> in <see cref="Entities.Endstops"/>.
/// </summary>
/// <param name="Id">The endstop's id.</param>
public readonly record struct EndstopKey(uint Id)
{
    /// <summary>
    /// Describes the key for messages, such as <c>Endstop 0</c>.
    /// </summary>
    /// <returns>The kind of entity and the id.</returns>
    public override string ToString() => $"Endstop {Id}";
}

/// <summary>
/// Identifies an <see cref="Actuator.IActuatorLinear"/> in <see cref="Entities.ActuatorsLinear"/>.
/// </summary>
/// <param name="Id">The actuator's id.</param>
public readonly record struct ActuatorLinearKey(uint Id)
{
    /// <summary>
    /// Describes the key for messages, such as <c>Linear actuator 0</c>.
    /// </summary>
    /// <returns>The kind of entity and the id.</returns>
    public override string ToString() => $"Linear actuator {Id}";
}

/// <summary>
/// Identifies an <see cref="Actuator.IActuatorRotational"/> in <see cref="Entities.ActuatorsRotational"/>.
/// </summary>
/// <param name="Id">The actuator's id.</param>
public readonly record struct ActuatorRotationalKey(uint Id)
{
    /// <summary>
    /// Describes the key for messages, such as <c>Rotational actuator 0</c>.
    /// </summary>
    /// <returns>The kind of entity and the id.</returns>
    public override string ToString() => $"Rotational actuator {Id}";
}

/// <summary>
/// Identifies an <see cref="Motion.Axis.AxisLinear"/> in <see cref="Entities.AxesLinear"/>.
/// </summary>
/// <param name="Id">The axis's id.</param>
public readonly record struct AxisLinearKey(uint Id)
{
    /// <summary>
    /// Describes the key for messages, such as <c>Linear axis 0</c>.
    /// </summary>
    /// <returns>The kind of entity and the id.</returns>
    public override string ToString() => $"Linear axis {Id}";
}

/// <summary>
/// Identifies an <see cref="Motion.Axis.AxisRotational"/> in <see cref="Entities.AxesRotational"/>.
/// </summary>
/// <param name="Id">The axis's id.</param>
public readonly record struct AxisRotationalKey(uint Id)
{
    /// <summary>
    /// Describes the key for messages, such as <c>Rotational axis 0</c>.
    /// </summary>
    /// <returns>The kind of entity and the id.</returns>
    public override string ToString() => $"Rotational axis {Id}";
}

/// <summary>
/// Identifies a <see cref="Thermal.Heater"/> in <see cref="Entities.Heaters"/>.
/// </summary>
/// <param name="Id">The heater's id.</param>
public readonly record struct HeaterKey(uint Id)
{
    /// <summary>
    /// Describes the key for messages, such as <c>Heater 0</c>.
    /// </summary>
    /// <returns>The kind of entity and the id.</returns>
    public override string ToString() => $"Heater {Id}";
}

/// <summary>
/// Identifies a <see cref="Thermal.Thermometer"/> in <see cref="Entities.Thermometers"/>.
/// </summary>
/// <param name="Id">The thermometer's id.</param>
public readonly record struct ThermometerKey(uint Id)
{
    /// <summary>
    /// Describes the key for messages, such as <c>Thermometer 0</c>.
    /// </summary>
    /// <returns>The kind of entity and the id.</returns>
    public override string ToString() => $"Thermometer {Id}";
}

/// <summary>
/// Identifies an <see cref="Extrusion.Extruder"/> in <see cref="Entities.Extruders"/>.
/// </summary>
/// <param name="Id">The extruder's id.</param>
public readonly record struct ExtruderKey(uint Id)
{
    /// <summary>
    /// Describes the key for messages, such as <c>Extruder 0</c>.
    /// </summary>
    /// <returns>The kind of entity and the id.</returns>
    public override string ToString() => $"Extruder {Id}";
}

/// <summary>
/// Identifies a <see cref="Probing.ZProbe"/> in <see cref="Entities.ZProbes"/>.
/// </summary>
/// <param name="Id">The Z probe's id.</param>
public readonly record struct ZProbeKey(uint Id)
{
    /// <summary>
    /// Describes the key for messages, such as <c>Z probe 0</c>.
    /// </summary>
    /// <returns>The kind of entity and the id.</returns>
    public override string ToString() => $"Z probe {Id}";
}

/// <summary>
/// Identifies a <see cref="Tools.Tool"/> in <see cref="Entities.Tools"/>: its tool number.
/// </summary>
/// <param name="Id">The tool number.</param>
public readonly record struct ToolKey(uint Id)
{
    /// <summary>
    /// Describes the key for messages, such as <c>Tool 0</c>.
    /// </summary>
    /// <returns>The kind of entity and the id.</returns>
    public override string ToString() => $"Tool {Id}";
}

/// <summary>
/// Identifies a <see cref="Actuator.StepperDriver"/> in <see cref="Entities.StepperDrivers"/>.
/// </summary>
/// <param name="Id">The driver's id.</param>
public readonly record struct StepperDriverKey(uint Id)
{
    /// <summary>
    /// Describes the key for messages, such as <c>Stepper driver 0</c>.
    /// </summary>
    /// <returns>The kind of entity and the id.</returns>
    public override string ToString() => $"Stepper driver {Id}";
}

/// <summary>
/// Identifies a <see cref="Communication.CommunicatorDefinition"/> in <see cref="Entities.Communicators"/>.
/// </summary>
/// <param name="Id">The definition's id, which is also its communicator's.</param>
public readonly record struct CommunicatorKey(uint Id)
{
    /// <summary>
    /// Describes the key for messages, such as <c>Communicator 0</c>.
    /// </summary>
    /// <returns>The kind of entity and the id.</returns>
    public override string ToString() => $"Communicator {Id}";
}

/// <summary>
/// Identifies a <see cref="Motion.Kinematics.KinematicsDefinition"/> in <see cref="Entities.Kinematics"/>.
/// </summary>
/// <param name="Id">The kinematics' id.</param>
public readonly record struct KinematicsKey(uint Id)
{
    /// <summary>
    /// Describes the key for messages, such as <c>Kinematics 0</c>.
    /// </summary>
    /// <returns>The kind of entity and the id.</returns>
    public override string ToString() => $"Kinematics {Id}";
}

/// <summary>
/// Identifies any entity in <see cref="Entities"/>: one typed key per dictionary there, with
/// <see cref="IoDeviceKey"/> for <see cref="Entities.IoDevices"/>. Two keys are equal when they are the same kind with
/// the same id, so a set of them (such as a tool's associated entities) can hold entities of every kind. A
/// <c>switch</c> on it is checked for missing cases, so a new dictionary in <see cref="Entities"/> needs a key here
/// and a case in <see cref="Entities.Find"/>. Decided in <c>Architecture Decisions/Tools and Detachable Hardware.md</c>.
/// </summary>
public union EntityKey(
    BoardKey,
    PinKey,
    TempControllerKey,
    IoDeviceKey,
    EndstopKey,
    ActuatorLinearKey,
    ActuatorRotationalKey,
    AxisLinearKey,
    AxisRotationalKey,
    HeaterKey,
    ThermometerKey,
    ExtruderKey,
    ZProbeKey,
    ToolKey,
    StepperDriverKey,
    CommunicatorKey,
    KinematicsKey)
{
    /// <summary>
    /// Describes the key for messages, such as <c>Board 0</c> or <c>Fan 1</c>.
    /// </summary>
    /// <returns>The key it holds, or <c>No entity</c> for a <c>default</c> key.</returns>
    public override string ToString() => Value?.ToString() ?? "No entity";
}
