using EpsilonCore.Commands;
using EpsilonCore.Engine;
using EpsilonCore.Machines;
using EpsilonCore.Scripting;
using EpsilonScripting;
using GenericHelpers;

namespace EpsilonCore.Tests.Scripting;

/// <summary>
/// Runs scripts in tests without an engine: one shared <see cref="ScriptRunner"/> (so each script compiles once per
/// test run), and calls whose enqueued commands are collected instead of planned.
/// </summary>
internal static class ScriptHarness
{
    /// <summary>
    /// The shared runner. Its engine never starts; called scripts enqueue through their <see cref="ScriptCall"/>.
    /// </summary>
    public static ScriptRunner Runner { get; } = new(new EpsilonEngine(new CollectingLogger()), new CollectingLogger());

    /// <summary>
    /// Runs a supported script on a machine state and returns the commands it enqueued.
    /// </summary>
    /// <param name="name">The script's name (see <see cref="SupportedScripts"/>).</param>
    /// <param name="state">The machine when the script starts.</param>
    /// <param name="arguments">The call's arguments, or null for none.</param>
    /// <returns>The commands it enqueued, in order, or why the call or the script failed.</returns>
    public static Result<IReadOnlyList<ICommand>> RunSupported(string name, MachineStatePredicted state,
        IReadOnlyDictionary<string, object>? arguments = null) =>
        Run(SupportedScripts.All.Single(script => script.Name == name), state, arguments);

    /// <summary>
    /// Runs a script on a machine state and returns the commands it enqueued.
    /// </summary>
    /// <param name="definition">The script.</param>
    /// <param name="state">The machine when the script starts.</param>
    /// <param name="arguments">The call's arguments, or null for none.</param>
    /// <returns>The commands it enqueued, in order, or why the call or the script failed.</returns>
    public static Result<IReadOnlyList<ICommand>> Run(ScriptDefinition definition, MachineStatePredicted state,
        IReadOnlyDictionary<string, object>? arguments = null)
    {
        Result<ScriptArguments> bound = ScriptArguments.Bind(definition, arguments);
        if (bound.IsError)
            return bound.Exception;

        List<ICommand> enqueued = [];
        ScriptCall call = new(0, state, definition, bound.Value!, CommandSource.Script(definition.Path ?? definition.Name),
            commands =>
            {
                // Commands enqueued directly bind to themselves; unbound ones are bound against the state at the call.
                foreach (IUnboundCommand command in commands)
                {
                    Result<IReadOnlyList<ICommand>> bound = command.Bind(state);
                    if (bound.IsError)
                        return bound.Exception;
                    enqueued.AddRange(bound.Value!);
                }
                return Result.Success;
            },
            () => Task.FromResult(Result.Success),
            CancellationToken.None);
        Result result = Runner.Run(call);
        return result.IsError ? result.Exception : enqueued;
    }
}

/// <summary>
/// A script runner for engine tests whose scripts are C# functions, so they need no compiler.
/// </summary>
/// <param name="scripts">Each script's body by name; it gets the call and returns the script's result.</param>
internal sealed class DelegateScriptRunner(IReadOnlyDictionary<string, Func<ScriptCall, Result>> scripts) : IScriptRunner
{
    /// <inheritdoc />
    public IReadOnlyList<ICompiledScript> SupportedScripts { get; } = [];

    /// <summary>
    /// The scripts, ready to register with <see cref="Commands.ScriptCommands.AddScriptCommand"/>.
    /// </summary>
    public IReadOnlyList<ICompiledScript> Scripts { get; } =
        [.. scripts.Keys.Select(name => new FakeCompiledScript(new ScriptDefinition(name, $"// {name}", [])))];

    /// <inheritdoc />
    public Result Run(ScriptCall call) => scripts[call.Definition.Name](call);
}

/// <summary>
/// A "compiled" script that is only its definition.
/// </summary>
/// <param name="Definition">The script.</param>
internal sealed record FakeCompiledScript(ScriptDefinition Definition) : ICompiledScript;
