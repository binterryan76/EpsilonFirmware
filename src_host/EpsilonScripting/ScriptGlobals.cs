using EpsilonCore.Commands;
using EpsilonCore.Commands.ScriptCommands;
using EpsilonCore.Display;
using EpsilonCore.Engine;
using EpsilonCore.Machines;
using EpsilonCore.Scripting;
using EpsilonGCodeInterpreter;
using GenericHelpers;
using System.Runtime.CompilerServices;

namespace EpsilonScripting;

/// <summary>
/// What a script can use without declaring it: its globals. Roslyn fixes a script's globals type when it compiles, so
/// every script has these, whether it is a top-level run (a startup script, code typed in the UI) or a call of a
/// registered script.
/// </summary>
/// <param name="runner">The runner running the script, which compiles the scripts it registers.</param>
/// <param name="engine">The engine.</param>
/// <param name="logger">Where messages for the user go.</param>
/// <param name="args">The call's arguments, or <see cref="ScriptArguments.None"/> for a top-level run.</param>
/// <param name="call">The call, or null for a top-level run.</param>
public class ScriptGlobals(ScriptRunner runner, EpsilonEngine engine, IResultMessageLogger logger, ScriptArguments args, ScriptCall? call)
{
    /// <summary>
    /// The engine: add machines, enqueue commands, send immediate commands, wait for commands. A called script
    /// enqueues through <see cref="Call"/> instead, so its commands run at the call.
    /// </summary>
    public EpsilonEngine Engine { get; } = engine;

    /// <summary>
    /// Where messages for the user go.
    /// </summary>
    public IResultMessageLogger Logger { get; } = logger;

    /// <summary>
    /// The call's arguments, checked against the script's parameters and with defaults filled in:
    /// <c>Args.Get&lt;Length&gt;("Clearance")</c>. Empty for a top-level run.
    /// </summary>
    public ScriptArguments Args { get; } = args;

    /// <summary>
    /// The call (the machine, its state when the script started, the frame to enqueue into and the cancellation), or
    /// null for a top-level run.
    /// </summary>
    public ScriptCall? Call { get; } = call;

    /// <summary>
    /// The runner running the script: compiles scripts (<see cref="ScriptRunner.Compile"/>) and runs top-level ones
    /// (<see cref="ScriptRunner.RunAsync"/>). To register a script, <see cref="RegisterScript"/> is simpler.
    /// </summary>
    public ScriptRunner Runner { get; } = runner;

    /// <summary>
    /// Translates G-code and enqueues it: in a called script into the call's frame (so it runs at the call, on the
    /// call's machine), otherwise at the end of <paramref name="machine"/>'s queue. Each command is bound when the
    /// planner gets to it, so it uses the program modes (units, positioning) of the machine there. Its lines are named
    /// as lines of the G-code, called from the script's line.
    /// </summary>
    /// <param name="gcode">The G-code, one or more lines.</param>
    /// <param name="machine">The machine, for a top-level run; ignored in a called script.</param>
    /// <param name="scriptName">The script's name for messages.</param>
    /// <param name="lineNumber">The script's line, filled in by the compiler.</param>
    /// <returns>Success, or why the G-code doesn't translate or can't be enqueued.</returns>
    public Result GCode(string gcode, Machine? machine = null, string scriptName = "script", [CallerLineNumber] int lineNumber = 0)
    {
        CommandSource caller = Call?.Source.AtLine((uint)Math.Max(lineNumber, 1)) ?? CommandSource.Here(scriptName, lineNumber);
        Result<IReadOnlyList<IUnboundCommand>> commands = GCodeInterpreter.Translate(gcode, caller.Call(CommandSourceKind.Script, "G-code"));
        if (commands.IsError)
            return commands.Exception;
        if (Call is not null)
            return Call.Enqueue(commands.Value!);
        if (machine is null)
            return new ArgumentNullException(nameof(machine), "A top-level script must name the machine to send G-code to.");
        Engine.EnqueueCommands(machine.Id, commands.Value!);
        return Result.Success;
    }

    /// <summary>
    /// Compiles a script and enqueues the <see cref="AddScriptCommand"/> that registers it under its name, so G-code
    /// (<c>M98 P"name"</c>), triggers and other scripts can call it once that command has been planned. Adding a script
    /// under a name already used replaces it, which is how a machine overrides a supported script such as
    /// <see cref="SupportedScripts.HOME"/>. In a called script it goes into the call's frame (on the call's machine),
    /// otherwise at the end of <paramref name="machine"/>'s queue. Compile errors are returned here, with their lines,
    /// and nothing is enqueued.
    /// </summary>
    /// <param name="name">The name the script is called by.</param>
    /// <param name="code">The script's C# code.</param>
    /// <param name="machine">The machine, for a top-level run; ignored in a called script.</param>
    /// <param name="parameters">The parameters it declares, or null for none.</param>
    /// <param name="path">The file it came from, for messages, or null.</param>
    /// <param name="scriptName">The calling script's name for messages.</param>
    /// <param name="lineNumber">The calling script's line, filled in by the compiler.</param>
    /// <returns>Success, or why the script is invalid, didn't compile or can't be enqueued.</returns>
    public Result RegisterScript(string name, string code, Machine? machine = null, IEnumerable<ScriptParameter>? parameters = null,
        string? path = null, string scriptName = "script", [CallerLineNumber] int lineNumber = 0)
    {
        CommandSource caller = Call?.Source.AtLine((uint)Math.Max(lineNumber, 1)) ?? CommandSource.Here(scriptName, lineNumber);
        Result<AddScriptCommand> command = Runner.CreateAddScriptCommand(name, code, parameters, path, caller);
        if (command.IsError)
            return command.Exception;
        if (Call is not null)
            return Call.Enqueue(command.Value!);
        if (machine is null)
            return new ArgumentNullException(nameof(machine), "A top-level script must name the machine to register a script on.");
        Engine.EnqueueCommand(machine.Id, command.Value!);
        return Result.Success;
    }

    /// <summary>
    /// Reads a script from a file and registers it as <see cref="RegisterScript"/> does, by default under the file's
    /// name without its extension (<c>Purge.cs</c> is <c>Purge</c>).
    /// </summary>
    /// <param name="path">The file's path; a relative path is relative to the process's current directory.</param>
    /// <param name="machine">The machine, for a top-level run; ignored in a called script.</param>
    /// <param name="parameters">The parameters it declares, or null for none.</param>
    /// <param name="name">The name the script is called by, or null for the file's name without its extension.</param>
    /// <param name="scriptName">The calling script's name for messages.</param>
    /// <param name="lineNumber">The calling script's line, filled in by the compiler.</param>
    /// <returns>Success, or why the file can't be read, the script is invalid, didn't compile or can't be enqueued.</returns>
    public Result RegisterScriptFile(string path, Machine? machine = null, IEnumerable<ScriptParameter>? parameters = null,
        string? name = null, string scriptName = "script", [CallerLineNumber] int lineNumber = 0)
    {
        string code;
        try
        {
            code = File.ReadAllText(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new IOException($"Can't read script '{path}': {exception.Message}", exception);
        }
        return RegisterScript(name ?? Path.GetFileNameWithoutExtension(path), code, machine, parameters, path, scriptName, lineNumber);
    }
}
