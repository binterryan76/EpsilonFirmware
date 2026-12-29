using UnitsNet;

namespace EpsilonCore.IoDevices;

/// <summary>
/// Makes an output device (a <see cref="DigitalOutput"/> or <see cref="AnalogOutput"/>, such as a hotend fan) a
/// temperature controlled one: its board switches it fully on while a thermometer reads <see cref="OnAbove"/> or more,
/// and off once it reads below <see cref="OnAbove"/> minus <see cref="Hysteresis"/>, and on for a reading that means the
/// thermistor is disconnected or shorted. The board does this by itself, whatever it is doing (paused, faulted,
/// emergency stopped, without the host), and remembers it across power cycles, so the fan runs from power-up before the
/// host connects (<c>CONFIG_TEMPERATURE_FAN</c> in <c>protocol.def</c>). The host can't set such a device: its pin
/// can't be live adjustable, and <see cref="Commands.QueueableCommands.SetPinOutputQueueableCommand"/> refuses it.
/// </summary>
/// <param name="ThermometerId">The id of the <see cref="Thermal.Thermometer"/> it follows, on the same board as the
/// device.</param>
/// <param name="OnAbove">The temperature at which it switches on (above absolute zero).</param>
public record TemperatureControl(uint ThermometerId, Temperature OnAbove)
{
    /// <summary>
    /// <see cref="Hysteresis"/> when it isn't set.
    /// </summary>
    public static readonly TemperatureDelta DefaultHysteresis = TemperatureDelta.FromKelvins(5);

    /// <summary>
    /// How far below <see cref="OnAbove"/> the thermometer must read before the device switches off again, so a
    /// temperature hovering at <see cref="OnAbove"/> doesn't switch it on and off with every reading. From 0 to less
    /// than <see cref="OnAbove"/> in kelvins. Defaults to <see cref="DefaultHysteresis"/>.
    /// </summary>
    public TemperatureDelta Hysteresis { get; init; } = DefaultHysteresis;
}
