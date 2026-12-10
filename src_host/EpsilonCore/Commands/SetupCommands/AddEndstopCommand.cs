using EpsilonCore.Boards;
using EpsilonCore.Helpers; using GenericHelpers;
using EpsilonCore.Machines;

namespace EpsilonCore.Commands.SetupCommands;

/// <summary>
/// Command to add a new <see cref="Boards.Endstop"/> to a <see cref="MachineStatePredicted"/>.
/// </summary>
/// <param name="Endstop"></param>
/// <param name="LineNumber"></param>
public record AddEndstopCommand(
    Endstop Endstop,
    uint? LineNumber = null) : ICommand
{
    /// <inheritdoc />
    public string Description { get; } = $"Add endstop '{Endstop.Name}' to a machine";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        if (Endstop.Debounce < UnitsNet.Duration.Zero || Endstop.Debounce > Endstop.MaxDebounce)
            return QueuedCommand.Error(this,
                $"The debounce time of endstop '{Endstop.Name}' must be from 0 to {Endstop.MaxDebounce}");

        Result<Pin> pin = AddPinCommand.FindAdded(initialMachine, Endstop.Pin);
        if (pin.IsError)
            return QueuedCommand.Error(this, pin.Exception.Message);
        if (pin.Value.LiveAdjustable)
            return QueuedCommand.Error(this,
                $"Pin '{pin.Value.Name}' is live adjustable, so it can't be used by endstop '{Endstop.Name}': homing depends on it");

        Endstop endstopToAdd = Endstop with
        {
            Id = initialMachine.Entities.Endstops.NextId(),
            Pin = pin.Value,
        };


        MachineStatePredicted resultantMachine = initialMachine with
        {
            Entities = initialMachine.Entities with
            {
                Endstops = initialMachine.Entities.Endstops.Add(endstopToAdd.Id, endstopToAdd),
            }
        };

        if (initialMachine.Entities.Endstops.ContainsEntityWithName(endstopToAdd.Name))
            return QueuedCommand.Warning(this,
                $"An endstop with the same name '{endstopToAdd.Name}' has already been added to machine '{initialMachine.Name}'",
                initialMachine,
                resultantMachine);

        return QueuedCommand.Success(this, initialMachine, resultantMachine);
    }
}
