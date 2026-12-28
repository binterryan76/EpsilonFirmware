using EpsilonCore.Communication;
using EpsilonCore.Machines;

namespace EpsilonCore.Commands.SetupCommands;

/// <summary>
/// Adds a <see cref="CommunicatorDefinition"/> to a machine under its id, before the board that uses it
/// (<see cref="Boards.Board.CommunicatorId"/>). It only records how to reach the board and sends nothing: the live
/// connection is made by <see cref="Engine.EpsilonEngine.ConnectBoardAsync"/>, given the same definition.
/// </summary>
/// <param name="Definition">The definition.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record AddCommunicatorDefinitionCommand(CommunicatorDefinition Definition, CommandSource? Source = null) : ICommand
{
    /// <inheritdoc />
    public string Description => $"Add communicator {Definition.Id} '{Definition.Name}' to a machine";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        if (Definition.Value is null)
            return QueuedCommand.Error(this, "The communicator definition is empty");
        Entities entities = initialMachine.Entities;
        if (entities.Communicators.ContainsKey(Definition.Id))
            return QueuedCommand.Error(this, $"Machine '{initialMachine.Name}' already has a communicator {Definition.Id}");

        MachineStatePredicted resultantMachine = initialMachine with
        {
            Entities = entities with { Communicators = entities.Communicators.Add(Definition.Id, Definition) },
        };
        if (entities.Communicators.Values.Any(other => other.Name == Definition.Name))
            return QueuedCommand.Warning(this,
                $"A communicator with the same name '{Definition.Name}' has already been added to machine '{initialMachine.Name}'",
                initialMachine, resultantMachine);
        return QueuedCommand.Success(this, initialMachine, resultantMachine);
    }
}
