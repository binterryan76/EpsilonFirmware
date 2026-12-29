using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Extrusion;
using EpsilonCore.IoDevices;
using EpsilonCore.Machines;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Motion.Kinematics;
using EpsilonCore.Thermal;
using EpsilonProtocol;
using GenericHelpers;
using UnitsNet;

namespace EpsilonCore.Tests.Commands;

/// <summary>
/// Tests for <see cref="EntitySetup"/>: the setup regenerated from the stored entities matches what the Add commands
/// sent, and <c>ToSetupCommand</c> recreates each entity.
/// </summary>
public class EntitySetupTests
{
    /// <summary>
    /// The temperature controlled hotend fan of the <c>full</c> setup.
    /// </summary>
    private static readonly IoDeviceKey HotendFan = new(IoDeviceType.Fan, 0);

    /// <summary>
    /// Every Add command sends exactly the messages <see cref="EntitySetup.CreateMessages"/> builds again from the
    /// entity it added, plus the stop tails, which <see cref="EntitySetup.StopTailMessages"/> builds again from the
    /// machine as it ends.
    /// </summary>
    /// <param name="setup">Which setup to check: <c>tmc</c> or <c>full</c>.</param>
    [Theory]
    [InlineData("tmc")]
    [InlineData("full")]
    public void RegeneratedSetupMatchesWhatWasSent(string setup)
    {
        MachineStatePredicted machine = TestMachines.Empty();
        List<string> lastStopTails = [];
        foreach (ICommand command in Setup(setup))
        {
            HashSet<EntityKey> before = [.. machine.Entities.Keys];
            MachineStatePredicted after = Apply(machine, command, out QueuedCommand queued);
            List<EntityKey> added = [.. after.Entities.Keys.Where(key => !before.Contains(key))];
            List<BoardMessage> sent = [.. queued.Messages];
            List<BoardMessage> stopTails = [.. sent.Where(IsStopTail)];
            if (stopTails.Count > 0)
                lastStopTails = [.. stopTails.Select(Describe)];

            List<string> regenerated = [];
            foreach (EntityKey key in added)
            {
                Result<BoardMessage[]> messages = EntitySetup.CreateMessages(after.Entities, key);
                Assert.True(messages.IsSuccess, $"{key}: {(messages.IsError ? messages.Exception!.Message : "")}");
                regenerated.AddRange(messages.Value!.Select(Describe));
            }
            Assert.Equal(sent.Where(message => !IsStopTail(message)).Select(Describe), regenerated);
            machine = after;
        }

        Result<BoardMessage[]> finalTails = EntitySetup.StopTailMessages(machine.Entities);
        Assert.Equal(lastStopTails, finalTails.Value!.Select(Describe));
        Assert.NotEmpty(lastStopTails);
    }

    /// <summary>
    /// The thermal and stepper entities (and the temperature controlled hotend fan) send something to set up again, so
    /// the comparison above isn't empty.
    /// </summary>
    [Fact]
    public void ThermalAndStepperEntitiesSendTheirSetup()
    {
        Entities entities = TestMachines.Build(Setup("full")).Entities;

        Assert.Single(EntitySetup.CreateMessages(entities, new ThermometerKey(0)).Value!);
        Assert.Single(EntitySetup.CreateMessages(entities, new TempControllerKey(0)).Value!);
        Assert.Single(EntitySetup.CreateMessages(entities, HotendFan).Value!);
        Assert.Single(EntitySetup.CreateMessages(entities, new ActuatorRotationalKey(0)).Value!);
        Assert.Empty(EntitySetup.CreateMessages(entities, new BoardKey(0)).Value!);
        Assert.Empty(EntitySetup.CreateMessages(entities, new HeaterKey(0)).Value!);
        Assert.IsType<KeyNotFoundException>(EntitySetup.CreateMessages(entities, new ThermometerKey(9)).Exception);
    }

    /// <summary>
    /// Every entity but an extruder's kinematics has a setup command, and running the setup commands of a machine's
    /// communicators, boards, pins, I/O devices, endstops, heaters, thermometers, temperature controllers, stepper
    /// drivers, actuators (in board stepper order) and axes in that order on an empty machine, then its kinematics and extruders in the order of
    /// their kinematics' ids, then the rest, gives the same entities (with axes unhomed and heaters off), the same
    /// composite kinematic system and sends the same messages.
    /// </summary>
    /// <param name="setup">Which setup to recreate.</param>
    [Theory]
    [InlineData("tmc thermal")]
    [InlineData("full")]
    public void SetupCommandsRecreateTheEntities(string setup)
    {
        MachineStatePredicted built = TestMachines.Build(Setup(setup));
        Entities original = built.Entities;
        Dictionary<uint, uint> extruderKinematics = original.Kinematics.Values
            .Where(definition => definition.ExtruderId is not null)
            .ToDictionary(definition => definition.ExtruderId!.Value, definition => definition.Id);
        foreach (EntityKey key in original.Keys)
        {
            bool extruders = key is KinematicsKey kinematics && original.Kinematics[kinematics.Id].ExtruderId is not null;
            Assert.True(EntitySetup.ToSetupCommand(original, key).IsSuccess != extruders, $"{key} has no setup command, or an extruder's kinematics has one");
        }

        IEnumerable<EntityKey> order = original.Keys.OrderBy(key => key switch
        {
            CommunicatorKey => -1,
            BoardKey => 0,
            PinKey => 1,
            // A temperature controlled output reads its thermometer, so it comes after the thermometers.
            IoDeviceKey device when original.IoDevices[device].TemperatureControl is not null => 6,
            IoDeviceKey => 2,
            EndstopKey => 3,
            HeaterKey => 4,
            ThermometerKey => 5,
            TempControllerKey => 6,
            StepperDriverKey => 7,
            ActuatorLinearKey => 8,
            ActuatorRotationalKey => 8,
            AxisLinearKey => 10,
            AxisRotationalKey => 11,
            KinematicsKey or ExtruderKey => 12,
            _ => 13,
        }).ThenBy(key => key switch
        {
            KinematicsKey kinematics => kinematics.Id,
            ExtruderKey extruder => extruderKinematics[extruder.Id],
            // Steppers take board steppers in the order they are added.
            ActuatorLinearKey actuator => (original.ActuatorsLinear[actuator.Id] as IStepper)?.BoardStepper ?? 0u,
            ActuatorRotationalKey actuator => (original.ActuatorsRotational[actuator.Id] as IStepper)?.BoardStepper ?? 0u,
            _ => 0u,
        }).Where(key => EntitySetup.ToSetupCommand(original, key).IsSuccess);
        MachineStatePredicted machine = TestMachines.Empty();
        List<string> sent = [];
        foreach (EntityKey key in order)
        {
            machine = Apply(machine, EntitySetup.ToSetupCommand(original, key).Value!, out QueuedCommand queued);
            sent.AddRange(queued.Messages.Where(message => !IsStopTail(message)).Select(Describe));
        }

        Entities recreated = machine.Entities;
        Assert.Equal(original.Communicators.Values, recreated.Communicators.Values);
        Assert.Equal(original.Boards.Values, recreated.Boards.Values);
        Assert.Equal(original.Pins.Values, recreated.Pins.Values);
        Assert.Equal(original.IoDevices.Values, recreated.IoDevices.Values);
        Assert.Equal(original.Heaters.Values, recreated.Heaters.Values);
        Assert.Equal(original.Thermometers.Values, recreated.Thermometers.Values);
        Assert.Equal(original.TempControllers.Values, recreated.TempControllers.Values);
        Assert.Equal(original.StepperDrivers.Values, recreated.StepperDrivers.Values);
        Assert.Equal(original.ActuatorsRotational.Values, recreated.ActuatorsRotational.Values);
        Assert.Equal(original.AxesLinear.Values.Select(axis => axis with { Pos = null, }).Select(Unhomed(original)), recreated.AxesLinear.Values);
        Assert.Equal(original.Kinematics.Values.OrderBy(definition => definition.Id), recreated.Kinematics.Values.OrderBy(definition => definition.Id));
        Assert.Equal(original.Extruders.Values, recreated.Extruders.Values);
        CompositeKinematicSystem before = built.MotionSystem.CompositeKinematicSystem;
        CompositeKinematicSystem after = machine.MotionSystem.CompositeKinematicSystem;
        Assert.Equal(before.KinematicsIds, after.KinematicsIds);
        Assert.Equal(before.ActuatorIdsLinear, after.ActuatorIdsLinear);
        Assert.Equal(before.ActuatorIdsRotational, after.ActuatorIdsRotational);
        Assert.Equal(before.AxisIdsLinear, after.AxisIdsLinear);
        Assert.Equal(before.EndstopTargets, after.EndstopTargets);
        Assert.Equal(before.ExtrusionAxesLinear, after.ExtrusionAxesLinear);
        Assert.Equal(original.Keys, recreated.Keys.OrderBy(key => original.Keys.ToList().IndexOf(key)));
        List<string> regenerated = [.. original.Keys.SelectMany(key => EntitySetup.CreateMessages(original, key).Value!).Select(Describe)];
        Assert.Equal(regenerated.Order(), sent.Order());
    }

    /// <summary>
    /// An axis as a recreated machine has it: unhomed, except an extruder's filament axis, which its extruder puts at 0.
    /// </summary>
    /// <param name="entities">The original machine's entities.</param>
    /// <returns>The axis as recreated.</returns>
    private static Func<AxisLinear, AxisLinear> Unhomed(Entities entities) => axis =>
        entities.Extruders.Values.Any(extruder => extruder.AxisId == axis.Id) ? axis with { Pos = UnitsNet.Length.Zero } : axis;

    /// <summary>
    /// A setup command resets what isn't setup: an axis's position, a heater's state and a controller's target.
    /// </summary>
    [Fact]
    public void SetupCommandsLeaveOutRunningState()
    {
        Entities entities = TestMachines.Build(Setup("tmc thermal")).Entities;
        AxisLinear homed = entities.AxesLinear[0];
        Heater on = entities.Heaters[0] with { Activated = true };
        TempController hot = entities.TempControllers[0] with { TargetTemp = Temperature.FromDegreesCelsius(200) };

        Assert.NotNull(homed.Pos);
        Assert.Null(homed.ToSetupCommand().Axis.Pos);
        Assert.False(on.ToSetupCommand().Heater.Activated);
        Assert.Equal(Units.DefaultUnits.RoomTemp, hot.ToSetupCommand().Controller.TargetTemp);
    }

    /// <summary>
    /// The setup commands to check.
    /// </summary>
    /// <param name="setup">Words naming the parts: <c>tmc</c> for the SCARA arm with TMC2209 drivers,
    /// <c>thermal</c> for a heater, thermometer and controller on top, and <c>full</c> for the arm with Z, a probe,
    /// a rotational axis, the thermal parts with a temperature controlled hotend fan (<see cref="HotendFan"/>) and an
    /// extruder.</param>
    /// <returns>The commands, in order.</returns>
    private static IReadOnlyList<ICommand> Setup(string setup)
    {
        List<ICommand> commands = [];
        bool full = setup.Contains("full");
        if (full)
            commands.AddRange(TestMachines.ScaraWithZSetupCommands());
        else
            commands.AddRange(TestMachines.ScaraWithTmcSetupCommands(ElectricCurrent.FromAmperes(0.8)));
        if (full || setup.Contains("thermal"))
        {
            Pin heaterPin = new("GPIO20", "Heater", boardId: 0, isOutput: true, isDigital: false);
            Pin thermistorPin = new("GPIO27", "Thermistor", boardId: 0, isOutput: false, isDigital: false);
            commands.AddRange(
            [
                new AddPinCommand(heaterPin),
                new AddPinCommand(thermistorPin),
                new AddHeaterCommand(new Heater("Hotend", heaterPin, Activated: false, HeaterKind.Hotend)),
                new AddThermometerCommand(new Thermometer("Hotend Thermistor", thermistorPin, Thermistor.Semitec104Gt2,
                    ElectricResistance.FromOhms(4700))),
                new AddTempControllerCommand(new TempController("Hotend", heaterId: 0, thermometerId: 0,
                    Temperature.FromDegreesCelsius(280), PidGains.TypicalHotend)),
            ]);
        }
        if (full)
        {
            Pin fanPin = new("GPIO21", "Hotend Fan", boardId: 0, isOutput: true, isDigital: true);
            commands.AddRange(
            [
                new AddPinCommand(fanPin),
                new AddIoDeviceCommand(new DigitalOutput(HotendFan, "Hotend Fan", fanPin)
                {
                    TemperatureControl = new TemperatureControl(0, Temperature.FromDegreesCelsius(50)),
                }),
                new AddRotationalAxisCommand(new AxisRotational("A", KinematicSystemId: 0, PosMin: Angle.FromDegrees(-180),
                    PosMax: Angle.FromDegrees(180))),
                new AddLinearAxisCommand(new AxisLinear("E", KinematicSystemId: 0,
                    PosMin: Length.FromMillimeters(-1000), PosMax: Length.FromMillimeters(1000))),
                new AddActuatorLinearCommand(new StepperMotorLinear(0, "Extruder Motor", 0, 200, 16,
                    Speed.FromMillimetersPerSecond(100), Speed.FromMillimetersPerSecond(50), Speed.FromMillimetersPerSecond(10),
                    Acceleration.FromMillimetersPerSecondSquared(5000), Length.FromMillimeters(8))),
                new AddExtruderCommand(new Extruder("E", AxisId: 3, ActuatorId: 1, HeaterId: 0)),
            ]);
        }
        return commands;
    }

    /// <summary>
    /// Plans a setup command directly against a machine.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <param name="command">The command.</param>
    /// <param name="queued">The planned command, with its messages.</param>
    /// <returns>The machine after it.</returns>
    /// <exception cref="Xunit.Sdk.XunitException">The command was refused.</exception>
    private static MachineStatePredicted Apply(MachineStatePredicted machine, ICommand command, out QueuedCommand queued)
    {
        queued = command.EnqueueCommandSpecific(machine);
        Assert.True(queued.ErrorLevel is ErrorLevel.Success or ErrorLevel.Warning && queued.ResultantMachine is not null,
            $"'{command.Description}' failed: {queued.DisplayMessage}");
        return queued.ResultantMachine!;
    }

    /// <summary>
    /// Checks whether a message is a <c>CONFIG_STOP_TAIL</c>.
    /// </summary>
    /// <param name="message">The message.</param>
    /// <returns>True for a stop tail.</returns>
    private static bool IsStopTail(BoardMessage message) => message.Definition.Name == nameof(CommandCode.CONFIG_STOP_TAIL);

    /// <summary>
    /// Describes a message by its board and bytes, so messages compare by content.
    /// </summary>
    /// <param name="message">The message.</param>
    /// <returns>Its communicator and decoded bytes.</returns>
    private static string Describe(BoardMessage message) => $"{message} [{Convert.ToHexString(message.Bytes.AsSpan())}]";
}
