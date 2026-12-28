using EpsilonCore.Boards;
using UnitsNet;

namespace EpsilonCore.Thermal;

/// <summary>
/// What a heater heats. Sets its default <see cref="Heater.HeatingRate"/> for run-time estimates.
/// </summary>
public enum HeaterKind
{
    /// <summary>
    /// A hotend. Default heating rate 1.5 °C/s.
    /// </summary>
    Hotend,

    /// <summary>
    /// A heated bed. Default heating rate 0.1 °C/s.
    /// </summary>
    Bed,

    /// <summary>
    /// A heated chamber. Default heating rate 0.02 °C/s.
    /// </summary>
    Chamber,

    /// <summary>
    /// Any other heater. Default heating rate 0.1 °C/s.
    /// </summary>
    Other,
}

/// <summary>
/// Represents a heater attached to a digital output pin.
/// </summary>
/// <param name="Name">Name of the heater.</param>
/// <param name="Pin">Pin to activate to turn on heater.</param>
/// <param name="Activated">True if the heater is on.</param>
/// <param name="Kind">What the heater heats. Sets the default <see cref="HeatingRate"/>.</param>
/// <param name="HeatingRateOverride">How fast the heater heats, or null for the default of its <paramref name="Kind"/>.</param>
public record Heater(
    string Name,
    IPin Pin,
    bool Activated,
    HeaterKind Kind = HeaterKind.Other,
    TemperatureChangeRate? HeatingRateOverride = null)
{
    /// <summary>
    /// How fast the heater heats, used to estimate how long waiting for a temperature takes.
    /// Cooling uses the same rate until cooling rates exist.
    /// </summary>
    public TemperatureChangeRate HeatingRate => HeatingRateOverride ?? GetDefaultHeatingRate(Kind);

    /// <summary>
    /// Returns the default heating rate of a kind of heater.
    /// </summary>
    /// <param name="kind">The kind of heater.</param>
    /// <returns>1.5 °C/s for a hotend, 0.1 °C/s for a bed, 0.02 °C/s for a chamber and 0.1 °C/s otherwise.</returns>
    public static TemperatureChangeRate GetDefaultHeatingRate(HeaterKind kind) => kind switch
    {
        HeaterKind.Hotend => TemperatureChangeRate.FromDegreesCelsiusPerSecond(1.5),
        HeaterKind.Bed => TemperatureChangeRate.FromDegreesCelsiusPerSecond(0.1),
        HeaterKind.Chamber => TemperatureChangeRate.FromDegreesCelsiusPerSecond(0.02),
        _ => TemperatureChangeRate.FromDegreesCelsiusPerSecond(0.1),
    };

    /// <summary>
    /// Returns the command that would add this heater again as it is configured, off. For exporting a machine as a
    /// setup script; its id is assigned again when the command is planned.
    /// </summary>
    /// <returns>The command.</returns>
    public Commands.SetupCommands.AddHeaterCommand ToSetupCommand() => new(this with { Activated = false });
}
