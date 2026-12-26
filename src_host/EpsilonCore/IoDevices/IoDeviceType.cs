namespace EpsilonCore.IoDevices;

/// <summary>
/// What an <see cref="IoDevice"/> is for. It only categorizes the device, so scripts can find and filter devices
/// ("every fan") and G-code commands can address one type (<c>M106 P0</c> is fan 0); it changes nothing about how the
/// device works.
/// </summary>
public enum IoDeviceType
{
    /// <summary>
    /// A fan, such as a part cooling or hotend fan.
    /// </summary>
    Fan,

    /// <summary>
    /// A light.
    /// </summary>
    Led,

    /// <summary>
    /// A button the user presses.
    /// </summary>
    PushButton,

    /// <summary>
    /// A hobby servo, driven by the width of its pulses.
    /// </summary>
    Servo,

    /// <summary>
    /// A relay that switches something else on and off.
    /// </summary>
    Relay,

    /// <summary>
    /// A buzzer or speaker.
    /// </summary>
    Buzzer,

    /// <summary>
    /// A homing switch.
    /// </summary>
    Endstop,

    /// <summary>
    /// A probe that measures the bed.
    /// </summary>
    ZProbe,

    /// <summary>
    /// Any other output.
    /// </summary>
    GeneralOutput,

    /// <summary>
    /// Any other input.
    /// </summary>
    GeneralInput,
}
