using EpsilonCore.Helpers;
using EpsilonCore.Machines;
using EpsilonCore.Thermal;

namespace EpsilonCore.Commands.SetupCommands;

/// <summary>
/// Adds a <see cref="Heater"/> to a machine. Set <see cref="Heater.Kind"/> and optionally
/// <see cref="Heater.HeatingRateOverride"/> so run-time estimates know how fast it heats.
/// </summary>
/// <param name="Heater">The heater to add.</param>
/// <param name="LineNumber"><inheritdoc cref="ICommand.LineNumber"/></param>
public record AddHeaterCommand(Heater Heater, uint? LineNumber = null) : ICommand
{
    /// <inheritdoc />
    public string Description { get; } = $"Add heater '{Heater.Name}' to a machine";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        if (Heater.HeatingRateOverride is { } rate && rate.DegreesCelsiusPerSecond <= 0)
            return QueuedCommand.Error(this, $"Heater '{Heater.Name}' must have a positive heating rate");

        uint id = initialMachine.Entities.Heaters.NextId();
        MachineStatePredicted resultantMachine = initialMachine with
        {
            Entities = initialMachine.Entities with
            {
                Heaters = initialMachine.Entities.Heaters.Add(id, Heater)
            }
        };

        if (initialMachine.Entities.Heaters.Values.Any(heater => heater.Name == Heater.Name))
            return QueuedCommand.Warning(this,
                $"A heater with the same name '{Heater.Name}' has already been added to machine '{initialMachine.Name}'",
                initialMachine,
                resultantMachine);

        return QueuedCommand.Success(this, initialMachine, resultantMachine);
    }
}
