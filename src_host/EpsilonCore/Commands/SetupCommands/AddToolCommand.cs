using EpsilonCore.Commands.ToolCommands;
using EpsilonCore.Machines;
using EpsilonCore.Tools;
using GenericHelpers;

namespace EpsilonCore.Commands.SetupCommands;

/// <summary>
/// Adds a <see cref="Tools.Tool"/> to a machine under its tool number. Every one of its
/// <see cref="Tool.Entities"/> must have been added (checked with <see cref="Entities.Find"/>), and its offset's axes
/// must be linear axes that aren't filament axes. If the tool is the machine's
/// <see cref="MachineStatePredicted.ActiveToolId"/> (as after a rebuild, which keeps it), its offset is put in. Sends
/// nothing.
/// </summary>
/// <param name="Tool">The tool.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record AddToolCommand(Tool Tool, CommandSource? Source = null) : ICommand
{
    /// <inheritdoc />
    public string Description => $"Add tool {Tool.Id} '{Tool.Name}' to a machine";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        Entities entities = initialMachine.Entities;
        if (entities.Tools.ContainsKey(Tool.Id))
            return QueuedCommand.Error(this, $"Machine '{initialMachine.Name}' already has a tool {Tool.Id}");
        foreach (EntityKey key in Tool.Entities)
        {
            Result<object> found = entities.Find(key);
            if (found.IsError)
                return QueuedCommand.Error(this, $"Entity of tool '{Tool.Name}': {found.Exception.Message}");
        }
        if (ToolOffsets.Validate(initialMachine, Tool.Offset, $"tool '{Tool.Name}'") is string invalid)
            return QueuedCommand.Error(this, invalid);

        MachineStatePredicted resultantMachine = initialMachine with
        {
            Entities = entities with { Tools = entities.Tools.Add(Tool.Id, Tool) },
        };
        if (initialMachine.ActiveToolId == new ToolKey(Tool.Id))
        {
            Result<MachineStatePredicted> withOffset = ToolOffsets.WithActiveTool(resultantMachine, Tool);
            if (withOffset.IsError)
                return QueuedCommand.Error(this, withOffset.Exception.Message);
            resultantMachine = withOffset.Value!;
        }

        if (entities.Tools.Values.Any(other => other.Name == Tool.Name))
            return QueuedCommand.Warning(this,
                $"A tool with the same name '{Tool.Name}' has already been added to machine '{initialMachine.Name}'",
                initialMachine, resultantMachine);
        return QueuedCommand.Success(this, initialMachine, resultantMachine);
    }
}
