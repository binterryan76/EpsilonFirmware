using EpsilonCore.Boards;
using EpsilonCore.Helpers;
using EpsilonCore.IoDevices;
using EpsilonCore.Machines;
using GenericHelpers;

namespace EpsilonCore.Commands.SetupCommands;

/// <summary>
/// Adds an <see cref="Boards.Endstop"/> to a machine. Its <see cref="Endstop.Input"/> must have been added with an
/// <see cref="AddIoDeviceCommand"/> (see <see cref="Entities.FindHomingInput"/>).
/// </summary>
/// <param name="Endstop">The endstop. Its id is filled in when the command is planned.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record AddEndstopCommand(
    Endstop Endstop,
    CommandSource? Source = null) : ICommand
{
    /// <inheritdoc />
    public string Description { get; } = $"Add endstop '{Endstop.Name}' to a machine";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        Result<DigitalInput> input = initialMachine.Entities.FindHomingInput(Endstop.Input, $"endstop '{Endstop.Name}'");
        if (input.IsError)
            return QueuedCommand.Error(this, input.Exception.Message);

        Endstop endstopToAdd = Endstop with { Id = initialMachine.Entities.Endstops.NextId() };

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
