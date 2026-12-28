using EpsilonCore.Machines;
using EpsilonCore.Scripting;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Commands.ScriptCommands;

/// <summary>
/// Registers a compiled script on the machine under its name, so it can be called with <see cref="RunScriptCommand"/>.
/// A script with the same name is replaced, which is how a machine overrides a supported script. Make the compiled
/// script with the script runner first (EpsilonScripting's <c>ScriptRunner.Compile</c>), so compile errors show up
/// before anything is queued; a G-code script is a <see cref="GCodeScript"/>. Sends nothing.
/// </summary>
/// <param name="Script">The compiled script.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
/// <param name="Estimate">How long a call takes (see <see cref="ScriptDefinition.Estimate"/>), from the machine at the
/// call and its arguments, or null to keep the script's own (none for a C# script, a preview of its commands for a
/// G-code script).</param>
public record AddScriptCommand(
    ICompiledScript Script,
    CommandSource? Source = null,
    Func<MachineStatePredicted, ScriptArguments, Duration>? Estimate = null) : ICommand
{
    /// <summary>
    /// Registers a script that takes a known time whatever it is called with.
    /// </summary>
    /// <param name="script">The compiled script.</param>
    /// <param name="estimate">How long every call takes.</param>
    /// <param name="source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
    public AddScriptCommand(ICompiledScript script, Duration estimate, CommandSource? source = null)
        : this(script, source, (_, _) => estimate)
    {
    }

    /// <inheritdoc />
    public string Description => $"Add script '{Script.Definition.Name}'";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        ScriptDefinition definition = Estimate is null ? Script.Definition : Script.Definition with { Estimate = Estimate };
        if (definition.Validate() is string error)
            return QueuedCommand.Error(this, error);

        // A script with the same name is replaced: that is how a machine overrides a supported script.
        MachineStatePredicted resultantMachine = initialMachine with
        {
            Scripts = initialMachine.Scripts.SetItem(definition.Name, definition),
        };
        return QueuedCommand.Success(this, initialMachine, resultantMachine);
    }
}

/// <summary>
/// Calls a registered script (see <see cref="AddScriptCommand"/>) with arguments, which are checked against its
/// declared parameters when this is planned. It is a barrier tied to the call stack: once everything before it has
/// run, it resolves on the I/O thread, which starts the script on a thread of its own with a new frame of the call stack
/// (a <see cref="ScriptCall"/>). The commands the script enqueues go into that frame and are planned and run while the
/// commands after the call wait; when the script has returned and its frame is planned, the commands after the call
/// carry on from where the script left the machine. Sends nothing.
/// </summary>
/// <param name="Name">The script's registered name, matched ignoring case.</param>
/// <param name="Arguments">The arguments by parameter name, already parsed with their units (a UnitsNet quantity,
/// a number, a string or a flag), or null for none.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record RunScriptCommand(
    string Name,
    IImmutableDictionary<string, object>? Arguments = null,
    CommandSource? Source = null) : ICommand
{
    /// <inheritdoc />
    public string Description => Arguments is null || Arguments.Count <= 0
        ? $"Run script '{Name}'"
        : $"Run script '{Name}' ({string.Join(", ", Arguments.Select(pair => $"{pair.Key}={pair.Value}"))})";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => true;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        Result<(ScriptDefinition, ScriptArguments)> bound = Bind(initialMachine);
        return bound.IsError
            ? QueuedCommand.Error(this, bound.Exception.Message)
            : QueuedCommand.Success(this, initialMachine, initialMachine);
    }

    /// <summary>
    /// Finds the script and checks the arguments against its parameters.
    /// </summary>
    /// <param name="machine">The machine the script is called on.</param>
    /// <returns>The script and its arguments with defaults filled in, or why the call is invalid.</returns>
    public Result<(ScriptDefinition Definition, ScriptArguments Arguments)> Bind(MachineStatePredicted machine)
    {
        if (!machine.Scripts.TryGetValue(Name, out ScriptDefinition? definition))
            return new KeyNotFoundException($"Machine '{machine.Name}' has no script '{Name}'. Register it with {nameof(AddScriptCommand)} first.");

        Result<ScriptArguments> arguments = ScriptArguments.Bind(definition, Arguments?.ToDictionary());
        if (arguments.IsError)
            return arguments.Exception;
        return (definition, arguments.Value!);
    }
}
