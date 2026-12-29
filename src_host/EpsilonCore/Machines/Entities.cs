using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using EpsilonCore.Communication;
using EpsilonCore.Extrusion;
using EpsilonCore.IoDevices;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Probing;
using EpsilonCore.Thermal;
using EpsilonCore.Tools;
using GenericHelpers;
using System.Collections.Immutable;

namespace EpsilonCore.Machines;

#pragma warning disable CS1591 

/// <summary>
/// Contains the master lists of all Epsilon Firmware entities.
/// For each of the dictionaries, the key is the <see cref="IEntity.Id"/>.
/// </summary>
public record Entities
{
    /// <summary>
    /// Dictionary of microcontroller boards associated with this machine.
    /// Data is sent between the C# machine and the C++ microcontroller(s).
    /// </summary>
    public IImmutableDictionary<uint, Board> Boards { get; init; }
        = ImmutableDictionary<uint, Board>.Empty;

    public IImmutableDictionary<uint, Pin> Pins { get; init; }
        = ImmutableDictionary<uint, Pin>.Empty;

    public IImmutableDictionary<uint, TempController> TempControllers { get; init; }
        = ImmutableDictionary<uint, TempController>.Empty;

    /// <summary>
    /// Fans, LEDs, buttons and the other <see cref="IoDevice"/>s, added with
    /// <see cref="Commands.SetupCommands.AddIoDeviceCommand"/>. Keyed by <see cref="IoDevice.Key"/>, not by an
    /// <see cref="IEntity.Id"/>.
    /// </summary>
    public IImmutableDictionary<IoDeviceKey, IoDevice> IoDevices { get; init; }
        = ImmutableDictionary<IoDeviceKey, IoDevice>.Empty;

    public IImmutableDictionary<uint, Endstop> Endstops { get; init; }
        = ImmutableDictionary<uint, Endstop>.Empty;

    public IImmutableDictionary<uint, IActuatorLinear> ActuatorsLinear { get; init; }
        = ImmutableDictionary<uint, IActuatorLinear>.Empty;

    public IImmutableDictionary<uint, IActuatorRotational> ActuatorsRotational { get; init; }
        = ImmutableDictionary<uint, IActuatorRotational>.Empty;

    public IImmutableDictionary<uint, AxisLinear> AxesLinear { get; init; }
        = ImmutableDictionary<uint, AxisLinear>.Empty;

    public IImmutableDictionary<uint, AxisRotational> AxesRotational { get; init; }
        = ImmutableDictionary<uint, AxisRotational>.Empty;

    public IImmutableDictionary<uint, Heater> Heaters { get; init; }
        = ImmutableDictionary<uint, Heater>.Empty;

    public IImmutableDictionary<uint, Thermometer> Thermometers { get; init; }
        = ImmutableDictionary<uint, Thermometer>.Empty;

    /// <summary>
    /// Extruders, added with <see cref="Commands.SetupCommands.AddExtruderCommand"/>.
    /// </summary>
    public IImmutableDictionary<uint, Extruder> Extruders { get; init; }
        = ImmutableDictionary<uint, Extruder>.Empty;

    /// <summary>
    /// Z probes, added with <see cref="Commands.SetupCommands.AddZProbeCommand"/>.
    /// </summary>
    public IImmutableDictionary<uint, ZProbe> ZProbes { get; init; }
        = ImmutableDictionary<uint, ZProbe>.Empty;

    /// <summary>
    /// How to reach each board, added with <see cref="Commands.SetupCommands.AddCommunicatorDefinitionCommand"/> before
    /// the board that uses it (<see cref="Board.CommunicatorId"/>), keyed by their script-chosen id.
    /// </summary>
    public IImmutableDictionary<uint, CommunicatorDefinition> Communicators { get; init; }
        = ImmutableDictionary<uint, CommunicatorDefinition>.Empty;

    /// <summary>
    /// Stepper drivers, added with <see cref="Commands.SetupCommands.AddStepperDriverCommand"/> before the steppers
    /// that use them (<see cref="IStepper.DriverId"/>), keyed by their script-chosen id.
    /// </summary>
    public IImmutableDictionary<uint, StepperDriver> StepperDrivers { get; init; }
        = ImmutableDictionary<uint, StepperDriver>.Empty;

    /// <summary>
    /// Kinematics, added with <see cref="Commands.SetupCommands.AddKinematicsCommand"/> (an extruder's with
    /// <see cref="Commands.SetupCommands.AddExtruderCommand"/>), keyed by an id that gives the order they run in. The
    /// machine's <see cref="Motion.Kinematics.CompositeKinematicSystem"/> is built from them.
    /// </summary>
    public IImmutableDictionary<uint, Motion.Kinematics.KinematicsDefinition> Kinematics { get; init; }
        = ImmutableDictionary<uint, Motion.Kinematics.KinematicsDefinition>.Empty;

    /// <summary>
    /// Tools, added with <see cref="Commands.SetupCommands.AddToolCommand"/>, keyed by their tool number.
    /// </summary>
    public IImmutableDictionary<uint, Tool> Tools { get; init; }
        = ImmutableDictionary<uint, Tool>.Empty;

    /// <summary>
    /// The key of every entity in every dictionary, a dictionary at a time in the order of <see cref="EntityKey"/>'s
    /// cases. Each resolves with <see cref="Find"/>.
    /// </summary>
    public IEnumerable<EntityKey> Keys =>
        Boards.Keys.Select(id => (EntityKey)new BoardKey(id))
        .Concat(Pins.Keys.Select(id => (EntityKey)new PinKey(id)))
        .Concat(TempControllers.Keys.Select(id => (EntityKey)new TempControllerKey(id)))
        .Concat(IoDevices.Keys.Select(key => (EntityKey)key))
        .Concat(Endstops.Keys.Select(id => (EntityKey)new EndstopKey(id)))
        .Concat(ActuatorsLinear.Keys.Select(id => (EntityKey)new ActuatorLinearKey(id)))
        .Concat(ActuatorsRotational.Keys.Select(id => (EntityKey)new ActuatorRotationalKey(id)))
        .Concat(AxesLinear.Keys.Select(id => (EntityKey)new AxisLinearKey(id)))
        .Concat(AxesRotational.Keys.Select(id => (EntityKey)new AxisRotationalKey(id)))
        .Concat(Heaters.Keys.Select(id => (EntityKey)new HeaterKey(id)))
        .Concat(Thermometers.Keys.Select(id => (EntityKey)new ThermometerKey(id)))
        .Concat(Extruders.Keys.Select(id => (EntityKey)new ExtruderKey(id)))
        .Concat(ZProbes.Keys.Select(id => (EntityKey)new ZProbeKey(id)))
        .Concat(Tools.Keys.Select(id => (EntityKey)new ToolKey(id)))
        .Concat(StepperDrivers.Keys.Select(id => (EntityKey)new StepperDriverKey(id)))
        .Concat(Communicators.Keys.Select(id => (EntityKey)new CommunicatorKey(id)))
        .Concat(Kinematics.Keys.Order().Select(id => (EntityKey)new KinematicsKey(id)));

    /// <summary>
    /// Finds the entity a key identifies, in the dictionary its kind names. This is the one place that checks that a
    /// key resolves.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <returns>
    /// The entity (a <see cref="Board"/>, <see cref="IPin"/>, <see cref="IoDevice"/> and so on, by the kind of
    /// <paramref name="key"/>), or a <see cref="KeyNotFoundException"/> naming the key if nothing has it, or an
    /// <see cref="ArgumentException"/> if <paramref name="key"/> is <c>default</c>.
    /// </returns>
    public Result<object> Find(EntityKey key)
    {
        if (key.Value is null)
            return new ArgumentException($"The {nameof(EntityKey)} is empty, so it names no entity");
        object? entity = key switch
        {
            BoardKey board => Boards.GetValueOrDefault(board.Id),
            PinKey pin => Pins.GetValueOrDefault(pin.Id),
            TempControllerKey controller => TempControllers.GetValueOrDefault(controller.Id),
            IoDeviceKey device => IoDevices.TryGetValue(device, out IoDevice found) ? (object)found : null,
            EndstopKey endstop => Endstops.GetValueOrDefault(endstop.Id),
            ActuatorLinearKey actuator => ActuatorsLinear.GetValueOrDefault(actuator.Id),
            ActuatorRotationalKey actuator => ActuatorsRotational.GetValueOrDefault(actuator.Id),
            AxisLinearKey axis => AxesLinear.GetValueOrDefault(axis.Id),
            AxisRotationalKey axis => AxesRotational.GetValueOrDefault(axis.Id),
            HeaterKey heater => Heaters.GetValueOrDefault(heater.Id),
            ThermometerKey thermometer => Thermometers.GetValueOrDefault(thermometer.Id),
            ExtruderKey extruder => Extruders.GetValueOrDefault(extruder.Id),
            ZProbeKey probe => ZProbes.GetValueOrDefault(probe.Id),
            ToolKey tool => Tools.GetValueOrDefault(tool.Id),
            StepperDriverKey driver => StepperDrivers.TryGetValue(driver.Id, out StepperDriver found) ? (object)found : null,
            CommunicatorKey communicator => Communicators.TryGetValue(communicator.Id, out CommunicatorDefinition found) ? (object)found : null,
            KinematicsKey kinematics => Kinematics.GetValueOrDefault(kinematics.Id),
        };
        if (entity is null)
            return new KeyNotFoundException($"{key} hasn't been added");
        return entity;
    }

    /// <summary>
    /// The entities an entity refers to directly: a board's communicator definition; a pin's board; a heater's, thermometer's or I/O device's pin and its
    /// board; a temperature controller's board, heater and thermometer; an endstop's or Z probe's input; a stepper's
    /// driver; a driver's pins and their boards; an extruder's axis, actuator and heater; a kinematics' actuators,
    /// axes, endstops and extruder.
    /// Axes, tools and communicator definitions refer to nothing.
    /// Used to find what belongs to a <see cref="Tool"/> (<see cref="Tool.Owns(Entities, EntityKey)"/>): an entity belongs to whatever
    /// anything it refers to belongs to, so a tool that has a board has everything on it.
    /// </summary>
    /// <param name="key">The entity's key.</param>
    /// <returns>The keys it refers to (some may not have been added, such as a pin that isn't in <see cref="Pins"/>),
    /// or none if <paramref name="key"/> names nothing.</returns>
    public IEnumerable<EntityKey> References(EntityKey key)
    {
        if (key.Value is null)
            return [];
        return key switch
        {
            BoardKey board => Boards.TryGetValue(board.Id, out Board? found) ? [new CommunicatorKey(found.CommunicatorId)] : [],
            AxisLinearKey or AxisRotationalKey or ToolKey => [],
            PinKey pin => Pins.TryGetValue(pin.Id, out Pin? found) ? [new BoardKey(found.BoardId)] : [],
            TempControllerKey controller => TempControllers.TryGetValue(controller.Id, out TempController? found)
                ? [new BoardKey(found.BoardId), new HeaterKey(found.HeaterId), new ThermometerKey(found.ThermometerId)]
                : [],
            IoDeviceKey device => IoDevices.TryGetValue(device, out IoDevice found)
                ? [.. PinReferences(found.Pin), .. found.TemperatureControl is IoDevices.TemperatureControl control
                    ? [new ThermometerKey(control.ThermometerId)] : Array.Empty<EntityKey>()]
                : [],
            EndstopKey endstop => Endstops.TryGetValue(endstop.Id, out Endstop? found) ? [found.Input] : [],
            ActuatorLinearKey actuator => ActuatorsLinear.TryGetValue(actuator.Id, out IActuatorLinear? found) ? StepperReferences(found) : [],
            ActuatorRotationalKey actuator => ActuatorsRotational.TryGetValue(actuator.Id, out IActuatorRotational? found) ? StepperReferences(found) : [],
            HeaterKey heater => Heaters.TryGetValue(heater.Id, out Heater? found) ? PinReferences(found.Pin) : [],
            ThermometerKey thermometer => Thermometers.TryGetValue(thermometer.Id, out Thermometer? found) ? PinReferences(found.Pin) : [],
            ExtruderKey extruder => Extruders.TryGetValue(extruder.Id, out Extruder? found)
                ? [new AxisLinearKey(found.AxisId), new ActuatorLinearKey(found.ActuatorId), .. found.HeaterId is uint heaterId ? [new HeaterKey(heaterId)] : Array.Empty<EntityKey>()]
                : [],
            ZProbeKey probe => ZProbes.TryGetValue(probe.Id, out ZProbe? found) ? [found.Input] : [],
            StepperDriverKey driver => StepperDrivers.TryGetValue(driver.Id, out StepperDriver found) ? DriverReferences(found) : [],
            CommunicatorKey => [],
            KinematicsKey kinematics => Kinematics.TryGetValue(kinematics.Id, out Motion.Kinematics.KinematicsDefinition? found)
                ? [
                    .. found.ActuatorIdsLinear.Select(id => (EntityKey)new ActuatorLinearKey(id)),
                    .. found.ActuatorIdsRotational.Select(id => (EntityKey)new ActuatorRotationalKey(id)),
                    .. found.AxisIdsLinear.Select(id => (EntityKey)new AxisLinearKey(id)),
                    .. found.AxisIdsRotational.Select(id => (EntityKey)new AxisRotationalKey(id)),
                    .. found.EndstopSets.SelectMany(set => new[] { set.MinEndstopId, set.MaxEndstopId })
                        .Where(id => id is not null).Select(id => (EntityKey)new EndstopKey(id!.Value)),
                    .. found.ExtruderId is uint extruder ? [new ExtruderKey(extruder)] : Array.Empty<EntityKey>(),
                ]
                : [],
        };
    }

    /// <summary>
    /// The pin and board an entity on a pin refers to.
    /// </summary>
    /// <param name="pin">The pin.</param>
    /// <returns>Its key and its board's.</returns>
    private static EntityKey[] PinReferences(IPin pin) => [new PinKey(pin.Id), new BoardKey(pin.BoardId)];

    /// <summary>
    /// The driver a stepper refers to.
    /// </summary>
    /// <param name="actuator">The actuator.</param>
    /// <returns>Its driver's key, or none if it isn't a stepper with a driver.</returns>
    private static IEnumerable<EntityKey> StepperReferences(IActuator actuator) =>
        actuator is IStepper { DriverId: uint driverId } ? [new StepperDriverKey(driverId)] : [];

    /// <summary>
    /// The pins and boards a driver refers to: its step, direction and enable pins and, for a TMC2209, its UART pins.
    /// </summary>
    /// <param name="driver">The driver.</param>
    /// <returns>The pins' keys and their boards'.</returns>
    private static IEnumerable<EntityKey> DriverReferences(StepperDriver driver) =>
        ((IPin?[])[driver.Step, driver.Direction, driver.Enable, driver.Tmc?.UartTx, driver.Tmc?.UartRx])
            .OfType<IPin>().SelectMany(PinReferences).Distinct();

    /// <summary>
    /// Whether a linear axis keeps its position while its motors are unpowered: its
    /// <see cref="AxisLinear.KeepsPositionWhenUnpowered"/>, or by default whether it is an extruder's filament axis.
    /// </summary>
    /// <param name="axis">The axis.</param>
    /// <returns>True if it stays homed.</returns>
    public bool KeepsPositionWhenUnpowered(AxisLinear axis) => axis.KeepsPositionWhenUnpowered ?? IsExtrusionAxis(axis.Id);

    /// <summary>
    /// Whether a rotational axis keeps its position while its motors are unpowered: its
    /// <see cref="AxisRotational.KeepsPositionWhenUnpowered"/>, false by default.
    /// </summary>
    /// <param name="axis">The axis.</param>
    /// <returns>True if it stays homed.</returns>
    public static bool KeepsPositionWhenUnpowered(AxisRotational axis) => axis.KeepsPositionWhenUnpowered ?? false;

    /// <summary>
    /// Checks whether a linear axis is an <see cref="Extruder"/>'s filament axis.
    /// </summary>
    /// <param name="axisId">The axis's id in <see cref="AxesLinear"/>.</param>
    /// <returns>True if an extruder uses it.</returns>
    public bool IsExtrusionAxis(uint axisId) => Extruders.Values.Any(extruder => extruder.AxisId == axisId);

    /// <summary>
    /// Lists the <see cref="IoDevices"/> of one type, such as every fan, in order of id.
    /// </summary>
    /// <param name="type">The type.</param>
    /// <returns>The devices of that type.</returns>
    public IEnumerable<IoDevice> IoDevicesOfType(IoDeviceType type) => IoDevices
        .Where(pair => pair.Key.Type == type)
        .OrderBy(pair => pair.Key.Id)
        .Select(pair => pair.Value);

    /// <summary>
    /// Finds the <see cref="DigitalInput"/> an <see cref="Endstop"/> or a <see cref="ZProbe"/> reads: it must be in
    /// <see cref="IoDevices"/>, be of type <see cref="IoDeviceType.Endstop"/> or <see cref="IoDeviceType.ZProbe"/>, and
    /// its pin must not be live adjustable, since homing and probing depend on it.
    /// </summary>
    /// <param name="key">The input's key.</param>
    /// <param name="user">What reads it, for messages, such as <c>endstop 'X'</c>.</param>
    /// <returns>The input, or an error saying why it can't be used.</returns>
    public Result<DigitalInput> FindHomingInput(IoDeviceKey key, string user)
    {
        if (key.Type is not (IoDeviceType.Endstop or IoDeviceType.ZProbe))
            return new ArgumentException($"{key} can't be read by {user}: it must be an {IoDeviceType.Endstop} or a {IoDeviceType.ZProbe}");
        if (!IoDevices.TryGetValue(key, out IoDevice device))
            return new ArgumentException($"{key} of {user} hasn't been added; add it with an {nameof(Commands.SetupCommands.AddIoDeviceCommand)} first.");
        if (device.Value is not DigitalInput input)
            return new ArgumentException($"{key} '{device.Name}' of {user} isn't a {nameof(DigitalInput)}");
        if (input.Pin.LiveAdjustable)
            return new ArgumentException($"Pin '{input.Pin.Name}' of {key} '{input.Name}' is live adjustable, so it can't be read by {user}: homing and probing depend on it");
        return input;
    }
}
