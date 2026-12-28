using EpsilonCore.Commands;
using EpsilonCore.Commands.ScriptCommands;
using EpsilonCore.Display;
using EpsilonCore.Engine;
using EpsilonCore.Machines;
using EpsilonCore.Scripting;
using GenericHelpers;
using Microsoft.CodeAnalysis.Scripting;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection;

namespace EpsilonScripting;

/// <summary>
/// Compiles and runs C# scripts with Roslyn, for any host (the desktop app, tests, a future headless host). It is the
/// engine's <see cref="IScriptRunner"/>: create it, set it as <see cref="EpsilonEngine.ScriptRunner"/> before adding
/// machines, and the engine registers the supported scripts on every machine and calls this to run each script call.
/// It also runs top-level scripts (a startup script, code typed in the UI) with <see cref="RunAsync"/>.
///
/// Compiled scripts are cached by their code, so registering or calling a script again doesn't compile it again. The
/// supported scripts start compiling in the background when the runner is created.
/// </summary>
public sealed class ScriptRunner : IScriptRunner
{
    /// <summary>
    /// The namespaces every script can use without a <c>using</c> directive.
    /// </summary>
    public static readonly ImmutableArray<string> DEFAULT_IMPORTS =
    [
        "System",
        "System.Collections.Generic",
        "System.Linq",
        "System.Threading.Tasks",
        "EpsilonCore",
        "EpsilonCore.Commands",
        "EpsilonCore.Commands.ScriptCommands",
        "EpsilonCore.Commands.TestCommands",
        "EpsilonCore.Commands.TriggerCommands",
        "EpsilonCore.Machines.Events",
        "EpsilonCore.Machines.Faults",
        "EpsilonCore.Machines.Triggers",
        "EpsilonCore.Scripting",
        "EpsilonGCodeInterpreter",
        "GenericHelpers",
        "UnitsNet",
        "UnitsNetHelpers",
    ];

    private readonly EpsilonEngine engine;
    private readonly IResultMessageLogger logger;
    private readonly ConcurrentDictionary<string, CompiledScript> cache = [];

    /// <summary>
    /// Creates the runner and starts compiling the supported scripts in the background.
    /// </summary>
    /// <param name="engine">The engine scripts get as <see cref="ScriptGlobals.Engine"/>.</param>
    /// <param name="logger">The logger scripts get as <see cref="ScriptGlobals.Logger"/>.</param>
    /// <param name="references">Assemblies scripts may use besides EpsilonCore, EpsilonScripting, GenericHelpers,
    /// UnitsNet and UnitsNetHelpers (such as the host's own), or null.</param>
    /// <param name="imports">Namespaces to import besides <see cref="DEFAULT_IMPORTS"/>, or null.</param>
    public ScriptRunner(EpsilonEngine engine, IResultMessageLogger logger, IEnumerable<Assembly>? references = null,
        IEnumerable<string>? imports = null)
    {
        this.engine = engine;
        this.logger = logger;
        Options = ScriptOptions.Default
            .AddReferences(
                typeof(EpsilonEngine).Assembly,
                typeof(EpsilonGCodeInterpreter.GCodeInterpreter).Assembly,
                typeof(ScriptGlobals).Assembly,
                typeof(Result).Assembly,
                typeof(UnitsNet.Length).Assembly,
                typeof(UnitsNetHelpers.ReciprocalDuration).Assembly)
            .AddReferences(references ?? [])
            .AddImports(DEFAULT_IMPORTS)
            .AddImports(imports ?? []);

        SupportedScripts = [.. EpsilonCore.Scripting.SupportedScripts.All.Select(GetOrCreate)];
        foreach (CompiledScript script in SupportedScripts.Cast<CompiledScript>())
            _ = Task.Run(script.Compile);
    }

    /// <summary>
    /// The options scripts are compiled with: references and imports.
    /// </summary>
    public ScriptOptions Options { get; }

    /// <inheritdoc />
    public IReadOnlyList<ICompiledScript> SupportedScripts { get; }

    /// <summary>
    /// Compiles a script so it can be registered (see <see cref="CreateAddScriptCommand"/>).
    /// </summary>
    /// <param name="definition">The script.</param>
    /// <returns>The compiled script, or why it is invalid or didn't compile, with the lines of the errors.</returns>
    public Result<CompiledScript> Compile(ScriptDefinition definition)
    {
        if (definition.Validate() is string error)
            return new Result<CompiledScript>(new ArgumentException(error));
        CompiledScript script = GetOrCreate(definition);
        Result<ScriptRunner<object>> compiled = script.Compile();
        return compiled.IsError ? new Result<CompiledScript>(compiled.Exception) : script;
    }

    /// <summary>
    /// Compiles a script and makes the command that registers it on a machine, so compile errors show up before
    /// anything is queued.
    /// </summary>
    /// <param name="name">The name it is called by.</param>
    /// <param name="code">Its C# code.</param>
    /// <param name="parameters">The parameters it declares, or null for none.</param>
    /// <param name="path">The file it came from, for messages, or null.</param>
    /// <param name="source">Where the command came from, or null.</param>
    /// <param name="estimate">How long a call takes, from the machine at the call and its arguments (see
    /// <see cref="ScriptDefinition.Estimate"/>), or null if unknown (a call then counts as zero in the run-time
    /// preview, with a warning).</param>
    /// <returns>The command, or why the script is invalid or didn't compile.</returns>
    public Result<AddScriptCommand> CreateAddScriptCommand(string name, string code,
        IEnumerable<ScriptParameter>? parameters = null, string? path = null, CommandSource? source = null,
        Func<MachineStatePredicted, ScriptArguments, UnitsNet.Duration>? estimate = null)
    {
        Result<CompiledScript> compiled = Compile(new ScriptDefinition(name, code, [.. parameters ?? []], path));
        return compiled.IsError
            ? new Result<AddScriptCommand>(compiled.Exception)
            : new AddScriptCommand(compiled.Value!, source, estimate);
    }

    /// <inheritdoc />
    public Result Run(ScriptCall call)
    {
        Result<ScriptRunner<object>> compiled = GetOrCreate(call.Definition).Compile();
        if (compiled.IsError)
            return compiled.Exception;

        ScriptGlobals globals = new(this, engine, logger, call.Arguments, call);
        return Execute(compiled.Value!, globals, call.Cancellation).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Runs a top-level script (a startup script, code typed in the UI, a file sent from the UI) on a thread of its
    /// own, never the caller's, so the caller's thread (such as the UI thread) stays free. It needn't be registered and
    /// gets no arguments.
    /// </summary>
    /// <param name="code">The script's C# code.</param>
    /// <param name="name">Its file's path or a name, for messages.</param>
    /// <param name="cancellation">Cancels the script, if it checks.</param>
    /// <returns>Success, or why it failed: compile errors with their lines, an exception or a returned error.</returns>
    public Task<Result> RunAsync(string code, string name, CancellationToken cancellation = default)
    {
        ScriptDefinition definition = new(name, code, [], name);
        return Task.Factory.StartNew(() =>
        {
            Result<ScriptRunner<object>> compiled = GetOrCreate(definition).Compile();
            if (compiled.IsError)
                return Task.FromResult<Result>(compiled.Exception);
            return Execute(compiled.Value!, new ScriptGlobals(this, engine, logger, ScriptArguments.None, null), cancellation);
        }, cancellation, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
    }

    /// <summary>
    /// Finds a compiled script by its code, or prepares a new one.
    /// </summary>
    /// <param name="definition">The script.</param>
    /// <returns>The script, compiled once on first use.</returns>
    private CompiledScript GetOrCreate(ScriptDefinition definition)
    {
        CompiledScript script = cache.GetOrAdd(definition.Code, _ => new CompiledScript(definition, Options));
        // The same code under another name or with other parameters shares the compiled code.
        return script.Definition == definition ? script : new CompiledScript(definition, script);
    }

    /// <summary>
    /// Runs compiled code and turns how it ended into a result.
    /// </summary>
    /// <param name="run">The compiled script.</param>
    /// <param name="globals">Its globals.</param>
    /// <param name="cancellation">Cancels the script, if it checks.</param>
    /// <returns>Success, the error a script returned (a <see cref="Result"/> that is an error), or the exception it
    /// threw.</returns>
    private static async Task<Result> Execute(ScriptRunner<object> run, ScriptGlobals globals, CancellationToken cancellation)
    {
        try
        {
            object returned = await run(globals, cancellation).ConfigureAwait(false);
            return returned is Result { IsError: true } failed ? failed : Result.Success;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }
}
