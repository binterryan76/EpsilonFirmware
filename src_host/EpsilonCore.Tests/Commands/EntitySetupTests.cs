using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Extrusion;
using EpsilonCore.IoDevices;
using EpsilonCore.Machines;
using EpsilonCore.Motion.Axis;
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
    /// The thermal and stepper entities send something to set up again, so the comparison above isn't empty.
    /// </summary>
    [Fact]
    public void ThermalAndStepperEntitiesSendTheirSetup()
    {
        Entities entities = TestMachines.Build(Setup("full")).Entities;

        Assert.Single(EntitySetup.CreateMessages(entities, new ThermometerKey(0)).Value!);
        Assert.Single(EntitySetup.CreateMessages(entities, new TempControllerKey(0)).Value!);
        Assert.Single(EntitySetup.CreateMessages(entities, new ActuatorRotationalKey(0)).Value!);
        Assert.Empty(EntitySetup.CreateMessages(entities, new BoardKey(0)).Value!);
        Assert.Empty(EntitySetup.CreateMessages(entities, new HeaterKey(0)).Value!);
        Assert.IsType<KeyNotFoundException>(EntitySetup.CreateMessages(entities, new ThermometerKey(9)).Exception);
    }

    /// <summary>
    /// Every entity has a setup command, and running the setup commands of a machine's communicators, boards, pins, I/O devices,
    /// endstops, heaters, thermometers, temperature controllers, stepper drivers, actuators and axes in that order on an empty machine
    /// gives the same entities (with axes unhomed and heaters off) and sends the same messages.
    /// </summary>
    [Fact]
    public void SetupCommandsRecreateTheEntities()
    {
        Entities original = TestMachines.Build(Setup("tmc thermal")).Entities;
        foreach (EntityKey key in original.Keys)
            Assert.True(EntitySetup.ToSetupCommand(original, key).IsSuccess, $"{key} has no setup command");

        IEnumerable<EntityKey> order = original.Keys.OrderBy(key => key switch
        {
            CommunicatorKey => -1,
            BoardKey => 0,
            PinKey => 1,
            IoDeviceKey => 2,
            EndstopKey => 3,
            HeaterKey => 4,
            ThermometerKey => 5,
            TempControllerKey => 6,
            StepperDriverKey => 7,
            ActuatorLinearKey => 8,
            ActuatorRotationalKey => 9,
            AxisLinearKey => 10,
            AxisRotationalKey => 11,
            _ => 12,
        });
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
        Assert.Equal(original.Heaters.Values, recreated.Heaters.Values);
        Assert.Equal(original.Thermometers.Values, recreated.Thermometers.Values);
        Assert.Equal(original.TempControllers.Values, recreated.TempControllers.Values);
        Assert.Equal(original.StepperDrivers.Values, recreated.StepperDrivers.Values);
        Assert.Equal(original.ActuatorsRotational.Values, recreated.ActuatorsRotational.Values);
        Assert.Equal(original.AxesLinear.Values.Select(axis => axis with { Pos = null }), recreated.AxesLinear.Values);
        Assert.Equal(original.Keys, recreated.Keys.OrderBy(key => original.Keys.ToList().IndexOf(key)));
        List<string> regenerated = [.. original.Keys.SelectMany(key => EntitySetup.CreateMessages(original, key).Value!).Select(Describe)];
        Assert.Equal(regenerated.Order(), sent.Order());
    }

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
    /// a rotational axis, the thermal parts and an extruder.</param>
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
            commands.AddRange(
            [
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
