using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Commands.ImmediateCommands;
using EpsilonCore.Commands.QueueableCommands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.IoDevices;
using EpsilonCore.Machines;
using EpsilonCore.Thermal;
using UnitsNet;

namespace EpsilonCore.Tests.IoDevices;

/// <summary>
/// Tests for <see cref="IoDevice"/>s and <see cref="AddIoDeviceCommand"/>.
/// </summary>
public class IoDeviceTests
{
    /// <summary>
    /// A PWM output for a fan.
    /// </summary>
    private static readonly Pin FanPin = new("GPIO5", "Fan", boardId: 0, isOutput: true, isDigital: false);

    /// <summary>
    /// A digital output for an LED.
    /// </summary>
    private static readonly Pin LedPin = new("GPIO6", "LED", boardId: 0, isOutput: true, isDigital: true);

    /// <summary>
    /// A digital input for a button.
    /// </summary>
    private static readonly Pin ButtonPin = new("GPIO7", "Button", boardId: 0, isOutput: false, isDigital: true);

    /// <summary>
    /// An analog input for a potentiometer.
    /// </summary>
    private static readonly Pin KnobPin = new("GPIO26", "Knob", boardId: 0, isOutput: false, isDigital: false);

    /// <summary>
    /// A heater's output.
    /// </summary>
    private static readonly Pin HeaterPin = new("GPIO8", "Heater", boardId: 0, isOutput: true, isDigital: false);

    /// <summary>
    /// Fan 0 and LED 0 can both be added, since ids are unique only within a type, and each keeps the machine's copy of
    /// its pin.
    /// </summary>
    [Fact]
    public void DevicesOfDifferentTypesCanShareAnId()
    {
        MachineStatePredicted machine = Machine();

        IoDevice fan = machine.Entities.IoDevices[new IoDeviceKey(IoDeviceType.Fan, 0)];
        IoDevice led = machine.Entities.IoDevices[new IoDeviceKey(IoDeviceType.Led, 0)];
        Assert.IsType<AnalogOutput>(fan.Value);
        Assert.Equal("Part Fan", fan.Name);
        Assert.IsType<DigitalOutput>(led.Value);
        Assert.Same(machine.Entities.Pins.Values.Single(pin => pin.Name == "Fan"), fan.Pin);
        Assert.Equal(5, fan.Pin.BoardsPinId);
    }

    /// <summary>
    /// <see cref="Entities.IoDevicesOfType"/> lists only one type, in order of id.
    /// </summary>
    [Fact]
    public void DevicesAreFilteredByType()
    {
        MachineStatePredicted machine = Build(
            new AddPinCommand(LedPin),
            new AddPinCommand(FanPin),
            new AddIoDeviceCommand(new AnalogOutput(new IoDeviceKey(IoDeviceType.Fan, 3), "Hotend Fan", FanPin)),
            new AddIoDeviceCommand(new DigitalOutput(new IoDeviceKey(IoDeviceType.Fan, 1), "Board Fan", LedPin)));

        Assert.Equal(["Board Fan", "Hotend Fan"], machine.Entities.IoDevicesOfType(IoDeviceType.Fan).Select(fan => fan.Name));
        Assert.Empty(machine.Entities.IoDevicesOfType(IoDeviceType.Led));
    }

    /// <summary>
    /// Every kind of device reports whether it is an output and whether it is digital.
    /// </summary>
    [Fact]
    public void KindsAreReported()
    {
        IoDeviceKey key = new(IoDeviceType.GeneralInput, 0);

        IoDevice digitalInput = new DigitalInput(key, "A", ButtonPin);
        IoDevice digitalOutput = new DigitalOutput(key, "B", LedPin);
        IoDevice analogInput = new AnalogInput(key, "C", KnobPin);
        IoDevice analogOutput = new AnalogOutput(key, "D", FanPin);

        Assert.Equal([false, true, false, true], new[] { digitalInput, digitalOutput, analogInput, analogOutput }.Select(device => device.IsOutput));
        Assert.Equal([true, true, false, false], new[] { digitalInput, digitalOutput, analogInput, analogOutput }.Select(device => device.IsDigital));
    }

    /// <summary>
    /// A key already in use, a pin that wasn't added, a pin of the wrong kind, a pin something else uses, a debounce
    /// out of range and an empty device are refused; a repeated name is only a warning.
    /// </summary>
    [Fact]
    public void DevicesAreValidated()
    {
        MachineStatePredicted machine = Machine();
        Pin unaddedPin = new("GPIO20", "Unadded", boardId: 0, isOutput: true, isDigital: true);

        Assert.Equal(ErrorLevel.Error, Plan(machine, new DigitalOutput(new IoDeviceKey(IoDeviceType.Led, 0), "Other", ButtonPin)));
        Assert.Equal(ErrorLevel.Error, Plan(machine, new DigitalOutput(new IoDeviceKey(IoDeviceType.Led, 1), "Other", unaddedPin)));
        Assert.Equal(ErrorLevel.Error, Plan(machine, new DigitalOutput(new IoDeviceKey(IoDeviceType.Led, 1), "Other", ButtonPin)));
        Assert.Equal(ErrorLevel.Error, Plan(machine, new AnalogInput(new IoDeviceKey(IoDeviceType.GeneralInput, 0), "Other", ButtonPin)));
        Assert.Equal(ErrorLevel.Error, Plan(machine, new AnalogOutput(new IoDeviceKey(IoDeviceType.Fan, 1), "Other", FanPin)));
        Assert.Equal(ErrorLevel.Error, Plan(machine, new AnalogOutput(new IoDeviceKey(IoDeviceType.Fan, 1), "Other", HeaterPin)));
        Assert.Equal(ErrorLevel.Error, Plan(machine, new DigitalInput(new IoDeviceKey(IoDeviceType.PushButton, 1), "Other", ButtonPin)
        {
            Debounce = Duration.FromSeconds(1),
        }));
        Assert.Equal(ErrorLevel.Error, new AddIoDeviceCommand(default).EnqueueCommandSpecific(machine).ErrorLevel);
        Assert.Equal(ErrorLevel.Warning, Plan(machine, new AnalogInput(new IoDeviceKey(IoDeviceType.GeneralInput, 0), "Part Fan", KnobPin)));
        Assert.Equal(ErrorLevel.Success, Plan(machine, new AnalogInput(new IoDeviceKey(IoDeviceType.GeneralInput, 0), "Knob", KnobPin)));
    }

    /// <summary>
    /// An endstop and a Z probe can read the same input (a probe that also homes Z), but an input that wasn't added,
    /// one of another type, one that isn't a <see cref="DigitalInput"/> and one on a live adjustable pin are refused.
    /// </summary>
    [Fact]
    public void EndstopsAndProbesReadDigitalInputs()
    {
        Pin liveInputPin = new("GPIO9", "Live", boardId: 0, isOutput: false, isDigital: true);
        Pin analogPin = new("GPIO27", "Analog", boardId: 0, isOutput: false, isDigital: false);
        Pin otherButtonPin = new("GPIO10", "Other Button", boardId: 0, isOutput: false, isDigital: true);
        IoDeviceKey probeInput = new(IoDeviceType.ZProbe, 0);
        IoDeviceKey liveInput = new(IoDeviceType.Endstop, 1);
        IoDeviceKey analogInput = new(IoDeviceType.Endstop, 2);
        MachineStatePredicted machine = Build(
            new AddPinCommand(ButtonPin),
            new AddPinCommand(liveInputPin, LiveAdjustable: true),
            new AddPinCommand(analogPin),
            new AddPinCommand(otherButtonPin),
            new AddIoDeviceCommand(new DigitalInput(probeInput, "Probe", ButtonPin)),
            new AddIoDeviceCommand(new DigitalInput(liveInput, "Live", liveInputPin)),
            new AddIoDeviceCommand(new AnalogInput(analogInput, "Analog", analogPin)),
            new AddIoDeviceCommand(new DigitalInput(new IoDeviceKey(IoDeviceType.PushButton, 0), "Other Button", otherButtonPin)));

        ErrorLevel AddEndstop(IoDeviceKey key) =>
            new AddEndstopCommand(new Endstop("Z Endstop", key, isMinEndstop: true)).EnqueueCommandSpecific(machine).ErrorLevel;

        Assert.Equal(ErrorLevel.Success, AddEndstop(probeInput));
        Assert.Equal(ErrorLevel.Error, AddEndstop(new IoDeviceKey(IoDeviceType.Endstop, 7)));
        Assert.Equal(ErrorLevel.Error, AddEndstop(new IoDeviceKey(IoDeviceType.PushButton, 0)));
        Assert.Equal(ErrorLevel.Error, AddEndstop(liveInput));
        Assert.Equal(ErrorLevel.Error, AddEndstop(analogInput));
    }

    /// <summary>
    /// A temperature controlled fan is set up on its board with <c>CONFIG_TEMPERATURE_FAN</c> (its pin, its thermometer's
    /// pin, inversion and temperatures), refers to its thermometer, and can't be set by the host.
    /// </summary>
    [Fact]
    public void TemperatureControlledFanIsSetUpOnItsBoard()
    {
        Pin hotendFanPin = new("GPIO9", "Hotend Fan", boardId: 0, isOutput: true, isDigital: true);
        IoDeviceKey key = new(IoDeviceType.Fan, 1);
        MachineStatePredicted machine = Build([
            .. ThermometerSetup(),
            new AddPinCommand(hotendFanPin),
        ]);
        QueuedCommand added = new AddIoDeviceCommand(new DigitalOutput(key, "Hotend Fan", hotendFanPin, Inverted: true)
        {
            TemperatureControl = new TemperatureControl(0, Temperature.FromDegreesCelsius(50)) { Hysteresis = TemperatureDelta.FromKelvins(3) },
        }).EnqueueCommandSpecific(machine);

        Assert.Equal(ErrorLevel.Success, added.ErrorLevel);
        EpsilonProtocol.BoardMessage message = Assert.Single(added.Messages);
        EpsilonProtocol.DecodedMessage decoded = EpsilonProtocol.CommunicationSchema.Decode(message.Bytes.AsSpan()).Value!;
        Assert.Equal(nameof(CommandCode.CONFIG_TEMPERATURE_FAN), decoded.Definition.Name);
        Assert.Equal(9ul, decoded["fan_pin"].Bits);
        Assert.Equal(26ul, decoded["thermometer_pin"].Bits);
        Assert.Equal(1ul, decoded["inverted"].Bits);
        Assert.Equal(323150ul, decoded["on_temp"].Bits);
        Assert.Equal(3000ul, decoded["hysteresis"].Bits);

        MachineStatePredicted withFan = added.ResultantMachine!;
        Assert.Contains(new ThermometerKey(0), withFan.Entities.References(key));
        Assert.Equal(ErrorLevel.Error, new SetPinOutputQueueableCommand(key, 1).EnqueueCommandSpecific(withFan).ErrorLevel);
        Assert.True(new SetPinOutputImmediateCommand(key, 1).CreateMessages(new ImmediateCommandContext(withFan, [0u])).IsError);
    }

    /// <summary>
    /// A temperature control needs a thermometer that was added on the device's board, a pin that isn't live adjustable,
    /// a temperature above absolute zero and a hysteresis from 0 to less than it.
    /// </summary>
    [Fact]
    public void TemperatureControlIsValidated()
    {
        Pin fanPin = new("GPIO9", "Hotend Fan", boardId: 0, isOutput: true, isDigital: true);
        Pin livePin = new("GPIO10", "Live Fan", boardId: 0, isOutput: true, isDigital: true);
        MachineStatePredicted machine = Build([
            .. ThermometerSetup(),
            new AddPinCommand(fanPin),
            new AddPinCommand(livePin, LiveAdjustable: true),
        ]);
        ErrorLevel PlanFan(Pin pin, TemperatureControl control) => Plan(machine,
            new DigitalOutput(new IoDeviceKey(IoDeviceType.Fan, 1), "Hotend Fan", pin) { TemperatureControl = control });
        TemperatureControl valid = new(0, Temperature.FromDegreesCelsius(50));

        Assert.Equal(ErrorLevel.Success, PlanFan(fanPin, valid));
        Assert.Equal(ErrorLevel.Error, PlanFan(fanPin, valid with { ThermometerId = 4 }));
        Assert.Equal(ErrorLevel.Error, PlanFan(livePin, valid));
        Assert.Equal(ErrorLevel.Error, PlanFan(fanPin, valid with { OnAbove = Temperature.FromKelvins(0) }));
        Assert.Equal(ErrorLevel.Error, PlanFan(fanPin, valid with { Hysteresis = TemperatureDelta.FromKelvins(-1) }));
        Assert.Equal(ErrorLevel.Error, PlanFan(fanPin, valid with { Hysteresis = TemperatureDelta.FromKelvins(400) }));
    }

    /// <summary>
    /// A thermometer on <see cref="KnobPin"/>'s analog input.
    /// </summary>
    /// <returns>The commands that add it.</returns>
    private static ICommand[] ThermometerSetup() =>
    [
        new AddPinCommand(KnobPin),
        new AddThermometerCommand(new Thermometer("Hotend Thermistor", KnobPin, Thermistor.Semitec104Gt2, ElectricResistance.FromOhms(4700))),
    ];

    /// <summary>
    /// Plans adding a device to a machine.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <param name="device">The device.</param>
    /// <returns>How the command was judged.</returns>
    private static ErrorLevel Plan(MachineStatePredicted machine, IoDevice device) =>
        new AddIoDeviceCommand(device).EnqueueCommandSpecific(machine).ErrorLevel;

    /// <summary>
    /// A machine with every test pin added, a heater on <see cref="HeaterPin"/>, fan 0 on <see cref="FanPin"/>, LED 0
    /// on <see cref="LedPin"/> and push button 0 on <see cref="ButtonPin"/>.
    /// </summary>
    /// <returns>The machine.</returns>
    private static MachineStatePredicted Machine() => Build(
        new AddPinCommand(FanPin),
        new AddPinCommand(LedPin),
        new AddPinCommand(ButtonPin),
        new AddPinCommand(KnobPin),
        new AddPinCommand(HeaterPin),
        new AddHeaterCommand(new Heater("Hotend", HeaterPin, Activated: false)),
        new AddIoDeviceCommand(new AnalogOutput(new IoDeviceKey(IoDeviceType.Fan, 0), "Part Fan", FanPin)),
        new AddIoDeviceCommand(new DigitalOutput(new IoDeviceKey(IoDeviceType.Led, 0), "Status LED", LedPin)),
        new AddIoDeviceCommand(new DigitalInput(new IoDeviceKey(IoDeviceType.PushButton, 0), "Button", ButtonPin, Inverted: true)));

    /// <summary>
    /// Builds a machine on one board from setup commands.
    /// </summary>
    /// <param name="commands">The commands after the board is added.</param>
    /// <returns>The machine.</returns>
    private static MachineStatePredicted Build(params ICommand[] commands) =>
        TestMachines.Build([.. TestMachines.AddBoard(), .. commands]);
}
