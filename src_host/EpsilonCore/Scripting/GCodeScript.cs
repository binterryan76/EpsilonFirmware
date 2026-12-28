using EpsilonCore.Commands;
using EpsilonCore.Machines;
using EpsilonCore.Planning;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Scripting;

/// <summary>
/// A G-code program registered as a script (see <see cref="Commands.ScriptCommands.AddScriptCommand"/>), such as a
/// tool change hook (<c>ToolFree0</c> from <c>tfree0.gcode</c>). It is translated once, when it is registered, so
/// syntax errors show up at setup and nothing reads files during a print; each call enqueues its commands into the
/// call's frame, where they are bound against the machine as it is then. G-code has no parameters. Made by
/// EpsilonScripting's <c>ScriptGlobals.RegisterGCodeScript</c>, which translates the file (EpsilonCore knows nothing
/// of G-code).
/// </summary>
/// <param name="Definition">The script's definition, with its <see cref="ScriptDefinition.GCodeCommands"/>.</param>
public sealed record GCodeScript(ScriptDefinition Definition) : ICompiledScript
{
    /// <summary>
    /// Makes a G-code script from its translated commands.
    /// </summary>
    /// <param name="name">The name it is called by.</param>
    /// <param name="gcode">Its G-code, kept for messages and display.</param>
    /// <param name="commands">The commands it translated into, with sources from its file and no caller.</param>
    /// <param name="path">The file it came from, or null.</param>
    /// <param name="estimate">How long a call takes, or null to preview its commands against the machine at the
    /// call (see <see cref="PreviewEstimate"/>).</param>
    /// <returns>The script.</returns>
    public static GCodeScript Create(string name, string gcode, IEnumerable<IUnboundCommand> commands, string? path = null,
        Func<MachineStatePredicted, ScriptArguments, Duration>? estimate = null)
    {
        ImmutableArray<IUnboundCommand> translated = [.. commands];
        return new GCodeScript(new ScriptDefinition(name, gcode, [], path)
        {
            GCodeCommands = translated,
            Estimate = estimate ?? ((state, _) => PreviewEstimate(state, translated)),
        });
    }

    /// <summary>
    /// Estimates a G-code script by previewing its commands against the machine at the call. Safe, unlike a C#
    /// script, because G-code has no side effects. Heaters start from <see cref="Helpers.Constants.ESTIMATE_START_TEMPERATURE"/>
    /// and moves are solved at a speed factor of 1. A command that is invalid there ends the preview: the commands
    /// before it are counted.
    /// </summary>
    /// <param name="state">The machine at the call.</param>
    /// <param name="commands">The script's commands.</param>
    /// <returns>The estimated run time.</returns>
    public static Duration PreviewEstimate(MachineStatePredicted state, IEnumerable<IUnboundCommand> commands)
    {
        RunTimePreview preview = new(state, commands, _ => null);
        preview.Advance(TimeSpan.MaxValue);
        return preview.Total;
    }
}
