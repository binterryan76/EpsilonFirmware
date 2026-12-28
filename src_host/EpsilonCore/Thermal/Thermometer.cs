using EpsilonCore.Boards;
using UnitsNet;

namespace EpsilonCore.Thermal;

/// <summary>
/// A thermistor read by its board's ADC: the thermistor runs from an analog input to ground, with a pull-up resistor
/// from the input to the ADC's reference. Added with <see cref="Commands.SetupCommands.AddThermometerCommand"/>.
/// This only holds its configuration; its latest reading is in
/// <see cref="Machines.MachineStateMeasured.Temperatures"/>, keyed by the thermometer's id.
/// </summary>
/// <param name="Name">Name of the thermometer.</param>
/// <param name="Pin">Analog input the thermometer is read from.</param>
/// <param name="Thermistor">The thermistor's characteristics.</param>
/// <param name="PullupResistance">The board's pull-up resistor on the input (4.7 kΩ on most printer boards).</param>
public record Thermometer(string Name, IPin Pin, Thermistor Thermistor, ElectricResistance PullupResistance)
{
    /// <summary>
    /// Returns the command that would add this thermometer again as it is configured. For exporting a machine as a
    /// setup script; its id is assigned again when the command is planned.
    /// </summary>
    /// <returns>The command.</returns>
    public Commands.SetupCommands.AddThermometerCommand ToSetupCommand() => new(this);
}
