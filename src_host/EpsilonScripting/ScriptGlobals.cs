using EpsilonCore.Display;
using EpsilonCore.Engine;
using EpsilonCore.Scripting;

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
}
