using EpsilonCore.Boards;
using EpsilonCore.Helpers; using GenericHelpers;
using EpsilonCore.Machines;

namespace EpsilonCore.Commands.SetupCommands;

/// <summary>
/// Adds a pin to a machine.
/// </summary>
/// <param name="Pin">The pin. Its id is assigned when the command is planned.</param>
/// <param name="LineNumber">Line of the program the command came from, if any.</param>
/// <param name="LiveAdjustable">True if the pin's output may be overridden live with
/// <see cref="ImmediateCommands.SetPinOutputCommand"/> (lights, buzzers). Endstops and heaters refuse such pins.</param>
public record AddPinCommand(Pin Pin, uint? LineNumber = null, bool LiveAdjustable = false) : ICommand
{
    /// <inheritdoc />
    public string Description { get; } = $"Adds pin '{Pin.Name}' to a machine";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        Pin pinToAdd = Pin with { Id = initialMachine.Entities.Pins.NextId(), LiveAdjustable = LiveAdjustable };

        MachineStatePredicted resultantMachine = initialMachine with
        {
            Entities = initialMachine.Entities with
            {
                Pins = initialMachine.Entities.Pins.Add(pinToAdd.Id, pinToAdd)
            }
        };

        if (initialMachine.Entities.Pins.ContainsEntityWithName(pinToAdd.Name))
            return QueuedCommand.Warning(this,
                $"A pin with the same name '{pinToAdd.Name}' has already been added to machine '{initialMachine.Name}'",
                initialMachine,
                resultantMachine);

        return QueuedCommand.Success(this, initialMachine, resultantMachine);
    }
}
