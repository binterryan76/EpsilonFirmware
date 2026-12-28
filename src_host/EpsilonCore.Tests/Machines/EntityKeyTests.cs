using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Extrusion;
using EpsilonCore.IoDevices;
using EpsilonCore.Machines;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Thermal;
using GenericHelpers;
using System.Collections.Immutable;
using System.Reflection;
using UnitsNet;

namespace EpsilonCore.Tests.Machines;

/// <summary>
/// Tests for <see cref="EntityKey"/> and <see cref="Entities.Find"/>.
/// </summary>
public class EntityKeyTests
{
    /// <summary>
    /// Every dictionary in <see cref="Entities"/> has exactly one <see cref="EntityKey"/> case, so a new dictionary
    /// can't be left out of <see cref="Entities.Find"/> and <see cref="Entities.Keys"/>.
    /// </summary>
    [Fact]
    public void EveryDictionaryHasAKeyCase()
    {
        int dictionaries = typeof(Entities).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Count(property => property.PropertyType.IsGenericType
                && property.PropertyType.GetGenericTypeDefinition() == typeof(IImmutableDictionary<,>));

        Assert.Equal(dictionaries, CaseTypes().Count);
    }

    /// <summary>
    /// A key of every kind that hasn't been added is a <see cref="KeyNotFoundException"/> naming it, so every case of
    /// the <c>switch</c> in <see cref="Entities.Find"/> is reached.
    /// </summary>
    [Fact]
    public void MissingKeysOfEveryKindAreNotFound()
    {
        Entities entities = new();
        foreach (Type caseType in CaseTypes())
        {
            object caseKey = caseType == typeof(IoDeviceKey)
                ? new IoDeviceKey(IoDeviceType.Fan, 3)
                : Activator.CreateInstance(caseType, 3u)!;
            EntityKey key = (EntityKey)Activator.CreateInstance(typeof(EntityKey), caseKey)!;

            Result<object> found = entities.Find(key);

            Assert.True(found.IsError, $"{key} was found in empty entities");
            Assert.IsType<KeyNotFoundException>(found.Exception);
            Assert.Contains(caseKey.ToString()!, found.Exception!.Message);
        }
    }

    /// <summary>
    /// Every key in <see cref="Entities.Keys"/> finds the entity stored under it.
    /// </summary>
    [Fact]
    public void EveryKeyFindsItsEntity()
    {
        Entities entities = MachineWithEveryKind().Entities;

        List<EntityKey> keys = entities.Keys.ToList();

        Assert.Equal(keys.Count, keys.Distinct().Count());
        Assert.Contains(new BoardKey(0), keys);
        Assert.Contains(new HeaterKey(0), keys);
        Assert.Contains(new IoDeviceKey(IoDeviceType.ZProbe, 0), keys);
        foreach (EntityKey key in keys)
            Assert.True(entities.Find(key).IsSuccess, $"{key} wasn't found");
        Assert.Same(entities.Boards[0], entities.Find(new BoardKey(0)).Value);
        Assert.Same(entities.Heaters[0], entities.Find(new HeaterKey(0)).Value);
        Assert.Same(entities.Extruders[0], entities.Find(new ExtruderKey(0)).Value);
        Assert.Equal(entities.IoDevices[new IoDeviceKey(IoDeviceType.Endstop, 0)],
            entities.Find(new IoDeviceKey(IoDeviceType.Endstop, 0)).Value);
    }

    /// <summary>
    /// Keys are equal when they are the same kind with the same id, so a set holds keys of different kinds with the
    /// same id, and I/O device keys of different types with the same id.
    /// </summary>
    [Fact]
    public void KeysCompareByKindAndId()
    {
        HashSet<EntityKey> keys =
        [
            new BoardKey(0),
            new BoardKey(0),
            new PinKey(0),
            new HeaterKey(1),
            new IoDeviceKey(IoDeviceType.Fan, 0),
            new IoDeviceKey(IoDeviceType.Led, 0),
            new IoDeviceKey(IoDeviceType.Fan, 0),
        ];

        Assert.Equal(5, keys.Count);
        Assert.Contains(new HeaterKey(1), keys);
        Assert.DoesNotContain(new HeaterKey(0), keys);
        Assert.Equal("Fan 0", ((EntityKey)new IoDeviceKey(IoDeviceType.Fan, 0)).ToString());
        Assert.Equal("Board 2", ((EntityKey)new BoardKey(2)).ToString());
    }

    /// <summary>
    /// An empty <c>default</c> key names no entity.
    /// </summary>
    [Fact]
    public void DefaultKeyIsAnError()
    {
        Result<object> found = new Entities().Find(default);

        Assert.IsType<ArgumentException>(found.Exception);
    }

    /// <summary>
    /// Lists the cases of <see cref="EntityKey"/>: the types of its one-parameter constructors.
    /// </summary>
    /// <returns>The case types.</returns>
    private static List<Type> CaseTypes() => typeof(EntityKey).GetConstructors()
        .Select(constructor => constructor.GetParameters())
        .Where(parameters => parameters.Length == 1)
        .Select(parameters => parameters[0].ParameterType)
        .ToList();

    /// <summary>
    /// Builds the SCARA arm with Z and a probe of <see cref="TestMachines.ScaraWithZSetupCommands"/>, plus a heater,
    /// thermometer and temperature controller, and an extruder on a filament axis of its own.
    /// </summary>
    /// <returns>The machine.</returns>
    private static MachineStatePredicted MachineWithEveryKind()
    {
        Pin heaterPin = new("GPIO20", "Heater", boardId: 0, isOutput: true, isDigital: false);
        Pin thermistorPin = new("GPIO27", "Thermistor", boardId: 0, isOutput: false, isDigital: false);
        IReadOnlyList<ICommand> setup =
        [
            .. TestMachines.ScaraWithZSetupCommands(),
            new AddPinCommand(heaterPin),
            new AddPinCommand(thermistorPin),
            new AddHeaterCommand(new Heater("Hotend", heaterPin, Activated: false, HeaterKind.Hotend)),
            new AddThermometerCommand(new Thermometer("Hotend Thermistor", thermistorPin, Thermistor.Semitec104Gt2,
                ElectricResistance.FromOhms(4700))),
            new AddTempControllerCommand(new TempController("Hotend", heaterId: 0, thermometerId: 0,
                Temperature.FromDegreesCelsius(280), PidGains.TypicalHotend)),
            new AddLinearAxisCommand(new AxisLinear("E", KinematicSystemId: 0,
                PosMin: Length.FromMillimeters(-1000), PosMax: Length.FromMillimeters(1000))),
            new AddActuatorLinearCommand(new StepperMotorLinear(0, "Extruder Motor", 0, 200, 16,
                Speed.FromMillimetersPerSecond(100), Speed.FromMillimetersPerSecond(50), Speed.FromMillimetersPerSecond(10),
                Acceleration.FromMillimetersPerSecondSquared(5000), Length.FromMillimeters(8))),
            new AddExtruderCommand(new Extruder("E", AxisId: 3, ActuatorId: 1)),
        ];
        return TestMachines.Build(setup);
    }
}
