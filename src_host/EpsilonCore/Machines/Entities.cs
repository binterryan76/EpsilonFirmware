using EpsilonCore.Actuator;
using EpsilonCore.Boards;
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
        .Concat(Tools.Keys.Select(id => (EntityKey)new ToolKey(id)));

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
        };
        if (entity is null)
            return new KeyNotFoundException($"{key} hasn't been added");
        return entity;
    }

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
