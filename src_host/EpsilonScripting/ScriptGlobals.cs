using EpsilonCore.Commands;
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
/// <param name="engine">The engine.</param>
/// <param name="logger">Where messages for the user go.</param>
/// <param name="args">The call's arguments, or <see cref="ScriptArguments.None"/> for a top-level run.</param>
/// <param name="call">The call, or null for a top-level run.</param>
public class ScriptGlobals(EpsilonEngine engine, IResultMessageLogger logger, ScriptArguments args, ScriptCall? call)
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
}
