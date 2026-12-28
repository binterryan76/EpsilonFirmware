using EpsilonCore.Commands;
using EpsilonCore.Machines;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Scripting;

/// <summary>
/// A script registered on a machine under a name (see <see cref="Commands.ScriptCommands.AddScriptCommand"/>): its
/// code, the parameters it declares and how long it is estimated to take. Only this is kept in
/// <see cref="MachineStatePredicted.Scripts"/>, so it survives the rebuild after a communication fault; a C# script's
/// compiled code stays with the <see cref="IScriptRunner"/>. A G-code script (see <see cref="GCodeScript"/>) holds
/// the commands it was translated into once, at registration, and runs without a runner.
/// </summary>
/// <param name="Name">The name it is called by, matched ignoring case (such as <c>Home</c>).</param>
/// <param name="Code">Its C# code, or a G-code script's G-code.</param>
/// <param name="Parameters">The parameters it declares (none for a G-code script).</param>
/// <param name="Path">The file it came from, or null.</param>
public sealed record ScriptDefinition(
    string Name,
    string Code,
    ImmutableArray<ScriptParameter> Parameters,
    string? Path = null)
{
    /// <summary>
    /// A G-code script's commands, translated once when it was registered, with sources from its file (or name) and
    /// no caller; each call enqueues them called from the call (see <see cref="IUnboundCommand.WithCaller"/>). Null for
    /// a C# script.
    /// </summary>
    public ImmutableArray<IUnboundCommand>? GCodeCommands { get; init; }

    /// <summary>
    /// True for a G-code script (one with <see cref="GCodeCommands"/>).
    /// </summary>
    public bool IsGCode => GCodeCommands is not null;

    /// <summary>
    /// Estimates how long a call takes, from the machine at the call and the call's arguments (with defaults filled
    /// in), for the run-time preview (<see cref="Planning.RunTimePreview"/>). A script can't be dry-run, since a C#
    /// script is arbitrary code with side effects, so whoever registers it says how long it takes. Null if unknown:
    /// the call then counts as zero, with a warning in the preview. A G-code script's default previews its commands.
    /// </summary>
    public Func<MachineStatePredicted, ScriptArguments, Duration>? Estimate { get; init; }

    /// <summary>
    /// Checks the name and parameters.
    /// </summary>
    /// <returns>An error message, or null if the definition is valid.</returns>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Name))
            return "A script needs a name";
        if (Parameters.IsDefault)
            return $"Script '{Name}' has no parameter list";
        if (IsGCode && Parameters.Length > 0)
            return $"G-code script '{Name}' can't declare parameters: G-code has none";
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        foreach (ScriptParameter parameter in Parameters)
        {
            if (parameter.Validate() is string error)
                return $"Script '{Name}': {error}";
            if (!names.Add(parameter.Name))
                return $"Script '{Name}' declares parameter '{parameter.Name}' twice";
        }
        return null;
    }
}
