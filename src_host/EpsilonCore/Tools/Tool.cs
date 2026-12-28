using EpsilonCore.Machines;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Tools;

/// <summary>
/// A tool the machine can use, such as a hotend on a tool changer or one carriage of an IDEX machine. A tool is a small
/// entity: what a tool change does is written in scripts (the supported <see cref="Scripting.SupportedScripts.TOOL_CHANGE"/>
/// script and its hooks), with as few assumptions as possible about what a tool is. Added with
/// <see cref="Commands.SetupCommands.AddToolCommand"/>, kept in <see cref="Entities.Tools"/> by its <see cref="Id"/>;
/// the active one is <see cref="MachineStatePredicted.ActiveToolId"/>. Decided in
/// <c>Architecture Decisions/Tools and Detachable Hardware.md</c>.
/// </summary>
/// <param name="Id">The tool number (<c>T0</c> is tool 0), chosen by whoever adds it.</param>
/// <param name="Name">Name used in messages about the tool.</param>
public sealed record Tool(uint Id, string Name) : IEntity
{
    /// <summary>
    /// Where the tool's tip is relative to the reference point (tool 0's tip, or the bare carriage), by linear axis id
    /// (usually X, Y and Z); an axis left out has none. While the tool is active, physical position = logical position
    /// − offset (the <see cref="Motion.Compensation.ToolOffset"/> compensation). Changed with
    /// <see cref="Commands.ToolCommands.SetToolOffsetCommand"/>.
    /// </summary>
    public IImmutableDictionary<uint, Length> Offset { get; init; } = ImmutableDictionary<uint, Length>.Empty;

    /// <summary>
    /// The entities that belong to the tool (its heater, temperature controller, extruder, fan, or a whole
    /// <see cref="Boards.Board"/>, which brings everything on it), used to find a tool's entities, such as the
    /// temperature controller <c>M104 T1</c> sets. Belonging to a tool doesn't make an entity inactive while another
    /// tool is active: idle tools that stay powered must stay usable.
    /// </summary>
    public IImmutableSet<EntityKey> Entities { get; init; } = ImmutableHashSet<EntityKey>.Empty;

    /// <summary>
    /// Returns the command that would add this tool again as it is configured. For exporting a machine as a setup
    /// script.
    /// </summary>
    /// <returns>The command.</returns>
    public Commands.SetupCommands.AddToolCommand ToSetupCommand() => new(this);
}
