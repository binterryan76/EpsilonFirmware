using EpsilonCore.Boards;
using UnitsNet;

namespace EpsilonCore.IoDevices;

/// <summary>
/// An input that reads high or low, such as a push button or an endstop's switch.
/// </summary>
/// <param name="Key"><inheritdoc cref="IIoDevice.Key" path="/summary"/></param>
/// <param name="Name"><inheritdoc cref="IIoDevice.Name" path="/summary"/></param>
/// <param name="Pin"><inheritdoc cref="IIoDevice.Pin" path="/summary"/> A digital input.</param>
/// <param name="Inverted">True if the input is active when its pin reads low.</param>
public record DigitalInput(IoDeviceKey Key, string Name, IPin Pin, bool Inverted = false) : IIoDevice
{
    /// <summary>
    /// <see cref="Debounce"/> when it isn't set.
    /// </summary>
    public static readonly Duration DefaultDebounce = Duration.FromMilliseconds(1);

    /// <summary>
    /// The longest <see cref="Debounce"/> accepted.
    /// </summary>
    public static readonly Duration MaxDebounce = Duration.FromMilliseconds(100);

    /// <summary>
    /// How long the input must hold a new level without a break before it counts as changed, so noise can't change it
    /// (0 to <see cref="MaxDebounce"/>). Defaults to <see cref="DefaultDebounce"/>.
    /// </summary>
    public Duration Debounce { get; init; } = DefaultDebounce;
}

/// <summary>
/// An output that is switched high or low, such as a relay or an LED that can't be dimmed.
/// </summary>
/// <param name="Key"><inheritdoc cref="IIoDevice.Key" path="/summary"/></param>
/// <param name="Name"><inheritdoc cref="IIoDevice.Name" path="/summary"/></param>
/// <param name="Pin"><inheritdoc cref="IIoDevice.Pin" path="/summary"/> A digital output.</param>
/// <param name="Inverted">True if the device is on when its pin is low.</param>
public record DigitalOutput(IoDeviceKey Key, string Name, IPin Pin, bool Inverted = false) : IIoDevice
{
    /// <summary>
    /// If set, the board switches the device on and off itself by a thermometer's temperature (a hotend fan, say),
    /// even without the host. Null (the default) for a device the host sets.
    /// </summary>
    public TemperatureControl? TemperatureControl { get; init; }
}

/// <summary>
/// An input read as a fraction of the board's ADC reference, such as a potentiometer.
/// </summary>
/// <param name="Key"><inheritdoc cref="IIoDevice.Key" path="/summary"/></param>
/// <param name="Name"><inheritdoc cref="IIoDevice.Name" path="/summary"/></param>
/// <param name="Pin"><inheritdoc cref="IIoDevice.Pin" path="/summary"/> An analog input.</param>
public record AnalogInput(IoDeviceKey Key, string Name, IPin Pin) : IIoDevice;

/// <summary>
/// An output driven anywhere from off to fully on with PWM, such as a fan or a dimmable LED. Its PWM settings
/// (frequency and the like) come later.
/// </summary>
/// <param name="Key"><inheritdoc cref="IIoDevice.Key" path="/summary"/></param>
/// <param name="Name"><inheritdoc cref="IIoDevice.Name" path="/summary"/></param>
/// <param name="Pin"><inheritdoc cref="IIoDevice.Pin" path="/summary"/> An analog (PWM) output.</param>
public record AnalogOutput(IoDeviceKey Key, string Name, IPin Pin) : IIoDevice
{
    /// <summary>
    /// If set, the board switches the device fully on and off itself by a thermometer's temperature (a hotend fan,
    /// say), even without the host. Null (the default) for a device the host sets.
    /// </summary>
    public TemperatureControl? TemperatureControl { get; init; }
}
