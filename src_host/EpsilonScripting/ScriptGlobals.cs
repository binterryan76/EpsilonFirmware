using EpsilonCore.Commands;
using EpsilonCore.Commands.ScriptCommands;
using EpsilonCore.Display;
using EpsilonCore.Engine;
using EpsilonCore.Machines;
using EpsilonCore.Scripting;
using EpsilonGCodeInterpreter;
using GenericHelpers;
using System.Runtime.CompilerServices;
using UnitsNet;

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
    /// (<see cref="ScriptRunner.RunAsync"/>). To register a script, <see cref="RegisterScript(string, string, Machine?, IEnumerable{ScriptParameter}?, string?, Func{MachineStatePredicted, ScriptArguments, Duration}?, string, int)"/> is simpler.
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
    /// <param name="estimate">How long a call takes, from the machine at the call and its arguments (see
    /// <see cref="ScriptDefinition.Estimate"/>), or null if unknown (a call then counts as zero in the run-time
    /// preview, with a warning).</param>
    /// <param name="scriptName">The calling script's name for messages.</param>
    /// <param name="lineNumber">The calling script's line, filled in by the compiler.</param>
    /// <returns>Success, or why the script is invalid, didn't compile or can't be enqueued.</returns>
    public Result RegisterScript(string name, string code, Machine? machine = null, IEnumerable<ScriptParameter>? parameters = null,
        string? path = null, Func<MachineStatePredicted, ScriptArguments, Duration>? estimate = null,
        string scriptName = "script", [CallerLineNumber] int lineNumber = 0)
    {
        CommandSource caller = Call?.Source.AtLine((uint)Math.Max(lineNumber, 1)) ?? CommandSource.Here(scriptName, lineNumber);
        Result<AddScriptCommand> command = Runner.CreateAddScriptCommand(name, code, parameters, path, caller, estimate);
        if (command.IsError)
            return command.Exception;
        return Enqueue(command.Value!, machine, "register a script on");
    }

    /// <summary>
    /// Registers a script as <see cref="RegisterScript(string, string, Machine?, IEnumerable{ScriptParameter}?, string?, Func{MachineStatePredicted, ScriptArguments, Duration}?, string, int)"/>
    /// does, estimated to take the same time whatever it is called with.
    /// </summary>
    /// <param name="name">The name the script is called by.</param>
    /// <param name="code">The script's C# code.</param>
    /// <param name="estimate">How long every call takes.</param>
    /// <param name="machine">The machine, for a top-level run; ignored in a called script.</param>
    /// <param name="parameters">The parameters it declares, or null for none.</param>
    /// <param name="path">The file it came from, for messages, or null.</param>
    /// <param name="scriptName">The calling script's name for messages.</param>
    /// <param name="lineNumber">The calling script's line, filled in by the compiler.</param>
    /// <returns>Success, or why the script is invalid, didn't compile or can't be enqueued.</returns>
    public Result RegisterScript(string name, string code, Duration estimate, Machine? machine = null,
        IEnumerable<ScriptParameter>? parameters = null, string? path = null, string scriptName = "script",
        [CallerLineNumber] int lineNumber = 0) =>
        RegisterScript(name, code, machine, parameters, path, (_, _) => estimate, scriptName, lineNumber);

    /// <summary>
    /// Reads a script from a file and registers it as <see cref="RegisterScript(string, string, Machine?, IEnumerable{ScriptParameter}?, string?, Func{MachineStatePredicted, ScriptArguments, Duration}?, string, int)"/>
    /// does, by default under the file's name without its extension (<c>Purge.cs</c> is <c>Purge</c>).
    /// </summary>
    /// <param name="path">The file's path; a relative path is relative to the process's current directory.</param>
    /// <param name="machine">The machine, for a top-level run; ignored in a called script.</param>
    /// <param name="parameters">The parameters it declares, or null for none.</param>
    /// <param name="name">The name the script is called by, or null for the file's name without its extension.</param>
    /// <param name="estimate">How long a call takes, from the machine at the call and its arguments, or null if
    /// unknown.</param>
    /// <param name="scriptName">The calling script's name for messages.</param>
    /// <param name="lineNumber">The calling script's line, filled in by the compiler.</param>
    /// <returns>Success, or why the file can't be read, the script is invalid, didn't compile or can't be enqueued.</returns>
    public Result RegisterScriptFile(string path, Machine? machine = null, IEnumerable<ScriptParameter>? parameters = null,
        string? name = null, Func<MachineStatePredicted, ScriptArguments, Duration>? estimate = null,
        string scriptName = "script", [CallerLineNumber] int lineNumber = 0)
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
        return RegisterScript(name ?? Path.GetFileNameWithoutExtension(path), code, machine, parameters, path, estimate,
            scriptName, lineNumber);
    }

    /// <summary>
    /// Registers a script read from a file as <see cref="RegisterScriptFile(string, Machine?, IEnumerable{ScriptParameter}?, string?, Func{MachineStatePredicted, ScriptArguments, Duration}?, string, int)"/>
    /// does, estimated to take the same time whatever it is called with.
    /// </summary>
    /// <param name="path">The file's path; a relative path is relative to the process's current directory.</param>
    /// <param name="estimate">How long every call takes.</param>
    /// <param name="machine">The machine, for a top-level run; ignored in a called script.</param>
    /// <param name="parameters">The parameters it declares, or null for none.</param>
    /// <param name="name">The name the script is called by, or null for the file's name without its extension.</param>
    /// <param name="scriptName">The calling script's name for messages.</param>
    /// <param name="lineNumber">The calling script's line, filled in by the compiler.</param>
    /// <returns>Success, or why the file can't be read, the script is invalid, didn't compile or can't be enqueued.</returns>
    public Result RegisterScriptFile(string path, Duration estimate, Machine? machine = null,
        IEnumerable<ScriptParameter>? parameters = null, string? name = null, string scriptName = "script",
        [CallerLineNumber] int lineNumber = 0) =>
        RegisterScriptFile(path, machine, parameters, name, (_, _) => estimate, scriptName, lineNumber);

    /// <summary>
    /// Translates a G-code file and enqueues the <see cref="AddScriptCommand"/> that registers it as a script (a
    /// <see cref="GCodeScript"/>) under a name, such as a tool change hook:
    /// <c>RegisterGCodeScript("ToolFree0", "tfree0.gcode")</c>. It is translated once, now, with its macros expanded, so
    /// syntax errors are returned here and nothing reads files during a print; each call enqueues its commands into
    /// the call's frame, bound against the machine there, with their lines called from the call. G-code has no
    /// parameters. Like <see cref="RegisterScript(string, string, Machine?, IEnumerable{ScriptParameter}?, string?, Func{MachineStatePredicted, ScriptArguments, Duration}?, string, int)"/>,
    /// it goes into the call's frame in a called script, otherwise at the end of <paramref name="machine"/>'s queue.
    /// </summary>
    /// <param name="name">The name the script is called by.</param>
    /// <param name="path">The G-code file's path; a relative path is relative to the process's current directory.</param>
    /// <param name="machine">The machine, for a top-level run; ignored in a called script.</param>
    /// <param name="estimate">How long a call takes, or null to preview its commands against the machine at the
    /// call (<see cref="GCodeScript.PreviewEstimate"/>).</param>
    /// <param name="scriptName">The calling script's name for messages.</param>
    /// <param name="lineNumber">The calling script's line, filled in by the compiler.</param>
    /// <returns>Success, or why the file can't be read, doesn't translate or can't be enqueued.</returns>
    public Result RegisterGCodeScript(string name, string path, Machine? machine = null,
        Func<MachineStatePredicted, ScriptArguments, Duration>? estimate = null, string scriptName = "script",
        [CallerLineNumber] int lineNumber = 0)
    {
        CommandSource caller = Call?.Source.AtLine((uint)Math.Max(lineNumber, 1)) ?? CommandSource.Here(scriptName, lineNumber);
        Result<string> text = GCodeOptions.Default.Read(path);
        if (text.IsError)
            return text.Exception;
        // The commands' call stack starts at the file; each call puts the call under it.
        Result<IReadOnlyList<IUnboundCommand>> commands = GCodeInterpreter.Translate(text.Value!, CommandSource.File(path));
        if (commands.IsError)
            return commands.Exception;
        GCodeScript script = GCodeScript.Create(name, text.Value!, commands.Value!, path, estimate);
        if (script.Definition.Validate() is string error)
            return new ArgumentException(error);
        return Enqueue(new AddScriptCommand(script, caller), machine, "register a script on");
    }

    /// <summary>
    /// Enqueues a command: in a called script into the call's frame, otherwise at the end of
    /// <paramref name="machine"/>'s queue.
    /// </summary>
    /// <param name="command">The command.</param>
    /// <param name="machine">The machine, for a top-level run; ignored in a called script.</param>
    /// <param name="what">What the command does, for the error without a machine ("register a script on").</param>
    /// <returns>Success, or why it can't be enqueued.</returns>
    private Result Enqueue(ICommand command, Machine? machine, string what)
    {
        if (Call is not null)
            return Call.Enqueue(command);
        if (machine is null)
            return new ArgumentNullException(nameof(machine), $"A top-level script must name the machine to {what}.");
        Engine.EnqueueCommand(machine.Id, command);
        return Result.Success;
    }
}
