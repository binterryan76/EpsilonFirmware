using EpsilonCore.Boards;

namespace EpsilonCore.IoDevices;

/// <summary>
/// A pin the machine reads or drives that has no behaviour of its own (fans, LEDs, buttons, relays and so on): one of
/// <see cref="DigitalInput"/>, <see cref="DigitalOutput"/>, <see cref="AnalogInput"/> and <see cref="AnalogOutput"/>.
/// A <c>switch</c> on it is checked for missing cases. Pins with behaviour of their own (heaters, thermistors and
/// motors) aren't I/O devices. Added with <see cref="Commands.SetupCommands.AddIoDeviceCommand"/>.
/// </summary>
public union IoDevice(DigitalInput, DigitalOutput, AnalogInput, AnalogOutput)
{
    /// <summary>
    /// The device as its common members.
    /// </summary>
    /// <exception cref="InvalidOperationException">The device is <c>default</c>, so it holds no record.</exception>
    public IIoDevice Device => Value as IIoDevice
        ?? throw new InvalidOperationException($"This {nameof(IoDevice)} holds no device");

    /// <inheritdoc cref="IIoDevice.Key"/>
    /// <exception cref="InvalidOperationException">The device is <c>default</c>, so it holds no record.</exception>
    public IoDeviceKey Key => Device.Key;

    /// <inheritdoc cref="IIoDevice.Name"/>
    /// <exception cref="InvalidOperationException">The device is <c>default</c>, so it holds no record.</exception>
    public string Name => Device.Name;

    /// <inheritdoc cref="IIoDevice.Pin"/>
    /// <exception cref="InvalidOperationException">The device is <c>default</c>, so it holds no record.</exception>
    public IPin Pin => Device.Pin;

    /// <summary>
    /// True for an output (<see cref="DigitalOutput"/>, <see cref="AnalogOutput"/>), false for an input.
    /// </summary>
    /// <exception cref="System.Runtime.CompilerServices.SwitchExpressionException">The device is <c>default</c>, so it holds no record.</exception>
    public bool IsOutput => this switch
    {
        DigitalInput => false,
        DigitalOutput => true,
        AnalogInput => false,
        AnalogOutput => true,
    };

    /// <summary>
    /// True for a digital device (<see cref="DigitalInput"/>, <see cref="DigitalOutput"/>), false for an analog one.
    /// </summary>
    /// <exception cref="System.Runtime.CompilerServices.SwitchExpressionException">The device is <c>default</c>, so it holds no record.</exception>
    public bool IsDigital => this switch
    {
        DigitalInput => true,
        DigitalOutput => true,
        AnalogInput => false,
        AnalogOutput => false,
    };

    /// <summary>
    /// The output's <see cref="IoDevices.TemperatureControl"/> (<see cref="DigitalOutput.TemperatureControl"/>,
    /// <see cref="AnalogOutput.TemperatureControl"/>), or null for an output the host sets and for an input.
    /// </summary>
    /// <exception cref="System.Runtime.CompilerServices.SwitchExpressionException">The device is <c>default</c>, so it holds no record.</exception>
    public TemperatureControl? TemperatureControl => this switch
    {
        DigitalInput => null,
        DigitalOutput output => output.TemperatureControl,
        AnalogInput => null,
        AnalogOutput output => output.TemperatureControl,
    };

    /// <summary>
    /// True if the device is the inverse of its pin: an inverted <see cref="DigitalInput"/> or
    /// <see cref="DigitalOutput"/>.
    /// </summary>
    /// <exception cref="System.Runtime.CompilerServices.SwitchExpressionException">The device is <c>default</c>, so it holds no record.</exception>
    public bool IsInverted => this switch
    {
        DigitalInput input => input.Inverted,
        DigitalOutput output => output.Inverted,
        AnalogInput => false,
        AnalogOutput => false,
    };

    /// <summary>
    /// Returns the same device on another pin, keeping everything else.
    /// </summary>
    /// <param name="pin">The new pin.</param>
    /// <returns>The device with <paramref name="pin"/>.</returns>
    /// <exception cref="System.Runtime.CompilerServices.SwitchExpressionException">The device is <c>default</c>, so it holds no record.</exception>
    public IoDevice WithPin(IPin pin) => this switch
    {
        DigitalInput input => input with { Pin = pin },
        DigitalOutput output => output with { Pin = pin },
        AnalogInput input => input with { Pin = pin },
        AnalogOutput output => output with { Pin = pin },
    };

    /// <summary>
    /// Returns the command that would add this device again as it is configured. For exporting a machine as a
    /// setup script; its id is assigned again when the command is planned.
    /// </summary>
    /// <returns>The command.</returns>
    /// <exception cref="InvalidOperationException">The device is <c>default</c>, so it holds no record.</exception>
    public Commands.SetupCommands.AddIoDeviceCommand ToSetupCommand() => Value is null
        ? throw new InvalidOperationException($"This {nameof(IoDevice)} holds no device")
        : new(this);
}
