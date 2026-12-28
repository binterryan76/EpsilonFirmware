using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Machines;
using EpsilonCore.Motion.Compensation;
using EpsilonCore.Motion.Kinematics;
using EpsilonCore.Tools;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Commands.ToolCommands;

/// <summary>
/// Makes a tool active, or none, and puts in its offset (the <see cref="ToolOffset"/> compensation). Changing tools
/// moves nothing: the axes' logical positions jump by the difference between the offsets, so the next move moves the
/// carriage by that difference, as in RepRapFirmware; any move to make up for it is the tool change hooks' job. It
/// makes no entity active or inactive. Normally enqueued by the supported
/// <see cref="Scripting.SupportedScripts.TOOL_CHANGE"/> script between its hooks, and by a startup script to declare
/// the tool that is mounted. Sends nothing.
/// </summary>
/// <param name="Tool">The tool to make active, or null for none.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record SetActiveToolCommand(ToolKey? Tool, CommandSource? Source = null) : ICommand
{
    /// <inheritdoc />
    public string Description => Tool is ToolKey key ? $"Make tool {key.Id} active" : "Make no tool active";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        Tools.Tool? tool = null;
        if (Tool is ToolKey key && !initialMachine.Entities.Tools.TryGetValue(key.Id, out tool))
            return QueuedCommand.Error(this, $"Machine '{initialMachine.Name}' has no tool {key.Id}");
        if (initialMachine.ActiveToolId == Tool && initialMachine.MotionSystem.CompositeKinematicSystem.ToolOffset?.ToolId == OffsetToolId(tool))
            return QueuedCommand.Unnecessary(this, Tool is ToolKey active ? $"Tool {active.Id} is already active" : "No tool is active already");

        Result<MachineStatePredicted> result = ToolOffsets.WithActiveTool(initialMachine with { ActiveToolId = Tool }, tool);
        return result.IsError
            ? QueuedCommand.Error(this, result.Exception.Message)
            : QueuedCommand.Success(this, initialMachine, result.Value!);
    }

    /// <summary>
    /// The tool id the offset compensation has while a tool is active.
    /// </summary>
    /// <param name="tool">The tool, or null.</param>
    /// <returns>Its id if it has an offset, otherwise null.</returns>
    private static uint? OffsetToolId(Tools.Tool? tool) => tool is { Offset.Count: > 0 } ? tool.Id : null;
}

/// <summary>
/// Changes a tool's offset (<see cref="Tool.Offset"/>): the given axes get the given offsets, and the others keep
/// theirs. If the tool is active its new offset is put in at once, so the axes' logical positions change and the
/// carriage doesn't move. G-code's <c>G10 P</c> and <c>M218 T</c> bind to it. Sends nothing.
/// </summary>
/// <param name="ToolId">The tool number.</param>
/// <param name="Offset">The new offsets, by linear axis id.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record SetToolOffsetCommand(uint ToolId, IImmutableDictionary<uint, Length> Offset, CommandSource? Source = null) : ICommand
{
    /// <inheritdoc />
    public string Description =>
        $"Set the offset of tool {ToolId} ({string.Join(", ", Offset.Select(pair => $"linear axis {pair.Key}: {pair.Value}"))})";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        if (!initialMachine.Entities.Tools.TryGetValue(ToolId, out Tool? tool))
            return QueuedCommand.Error(this, $"Machine '{initialMachine.Name}' has no tool {ToolId}");
        if (ToolOffsets.Validate(initialMachine, Offset, $"tool '{tool.Name}'") is string invalid)
            return QueuedCommand.Error(this, invalid);

        IImmutableDictionary<uint, Length> offset = tool.Offset.SetItems(Offset);
        if (offset.Count == tool.Offset.Count && offset.All(pair => tool.Offset.TryGetValue(pair.Key, out Length old) && old == pair.Value))
            return QueuedCommand.Unnecessary(this, $"Tool '{tool.Name}' already has this offset");

        Tool changed = tool with { Offset = offset };
        MachineStatePredicted withTool = initialMachine with
        {
            Entities = initialMachine.Entities with { Tools = initialMachine.Entities.Tools.SetItem(ToolId, changed) },
        };
        if (initialMachine.ActiveToolId != new ToolKey(ToolId))
            return QueuedCommand.Success(this, initialMachine, withTool);

        Result<MachineStatePredicted> result = ToolOffsets.WithActiveTool(withTool, changed);
        return result.IsError
            ? QueuedCommand.Error(this, result.Exception.Message)
            : QueuedCommand.Success(this, initialMachine, result.Value!);
    }
}

/// <summary>
/// Puts tools' offsets into a machine's kinematic system, for the tool commands.
/// </summary>
internal static class ToolOffsets
{
    /// <summary>
    /// Puts the active tool's offset in as the <see cref="ToolOffset"/> compensation (or takes it out for no tool or a
    /// tool without an offset), changing the axes' logical positions so their physical ones don't change.
    /// </summary>
    /// <param name="machine">The machine, with its <see cref="MachineStatePredicted.ActiveToolId"/> already set.</param>
    /// <param name="tool">The active tool, or null for none.</param>
    /// <returns>The machine with the compensation, or an error if a compensation fails.</returns>
    public static Result<MachineStatePredicted> WithActiveTool(MachineStatePredicted machine, Tool? tool)
    {
        CompositeKinematicSystem system = machine.MotionSystem.CompositeKinematicSystem;
        ToolOffset? offset = tool is { Offset.Count: > 0 } ? new ToolOffset(tool.Id, tool.Offset) : null;
        if (offset is null && system.ToolOffset is null)
            return machine;
        return SetBedMeshCommand.KeepPhysicalPositions(machine, system, system.WithCompensation(offset));
    }

    /// <summary>
    /// Checks a tool's offsets: each must be of a linear axis the machine has that isn't an extruder's filament axis.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <param name="offset">The offsets, by linear axis id.</param>
    /// <param name="owner">Whose offsets they are, for messages, such as <c>tool 'Left'</c>.</param>
    /// <returns>Why they are invalid, or null.</returns>
    public static string? Validate(MachineStatePredicted machine, IImmutableDictionary<uint, Length> offset, string owner)
    {
        foreach (uint axisId in offset.Keys)
        {
            if (!machine.Entities.AxesLinear.ContainsKey(axisId))
                return $"Linear axis {axisId} of the offset of {owner} doesn't exist in machine '{machine.Name}'";
            if (machine.Entities.IsExtrusionAxis(axisId))
                return $"Linear axis {axisId} of the offset of {owner} is an extruder's filament axis";
        }
        return null;
    }
}
