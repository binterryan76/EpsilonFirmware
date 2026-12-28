using EpsilonCore.Boards;
using EpsilonCore.Helpers; using GenericHelpers;
using EpsilonCore.Machines;

namespace EpsilonCore.Commands.SetupCommands;

/// <summary>
/// Command to add a board to a machine. Its <see cref="Board.CommunicatorId"/> must name a communicator definition
/// added first (<see cref="AddCommunicatorDefinitionCommand"/>) that no other board uses.
/// </summary>
/// <param name="Board">New board to add.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record AddBoardCommand(Board Board, CommandSource? Source = null) : ICommand
{
    /// <inheritdoc />
    public string Description { get; } = $"Add board '{Board.Name}' to a machine";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        if (!initialMachine.Entities.Communicators.ContainsKey(Board.CommunicatorId))
            return QueuedCommand.Error(this,
                $"Communicator {Board.CommunicatorId} of board '{Board.Name}' hasn't been added to machine '{initialMachine.Name}'");
        if (initialMachine.Entities.Boards.Values.FirstOrDefault(other => other.CommunicatorId == Board.CommunicatorId) is Board sharing)
            return QueuedCommand.Error(this,
                $"Board '{sharing.Name}' already uses communicator {Board.CommunicatorId}: a board's messages are addressed by its communicator");
        Board boardToAdd = Board with { Id = initialMachine.Entities.Boards.NextId() };

        MachineStatePredicted resultantMachine = initialMachine with
        {
            Entities = initialMachine.Entities with
            {
                Boards = initialMachine.Entities.Boards.Add(boardToAdd.Id, boardToAdd)
            }
        };

        if (initialMachine.Entities.Boards.ContainsEntityWithName(boardToAdd.Name))
            return QueuedCommand.Warning(this,
                $"A board with the same name'{Board.Name}' has already been added to machine '{initialMachine.Name}'",
                initialMachine,
                resultantMachine);

        return QueuedCommand.Success(this, initialMachine, resultantMachine);
    }
}
