using System.Runtime.CompilerServices;

namespace EpsilonCore.Commands;

/// <summary>
/// Where a <see cref="CommandSource"/> frame's commands come from.
/// </summary>
public enum CommandSourceKind
{
    /// <summary>
    /// A file of commands, such as a G-code program or macro; <see cref="CommandSource.Name"/> is its path.
    /// </summary>
    File,

    /// <summary>
    /// A C# script; <see cref="CommandSource.Name"/> is its name or path.
    /// </summary>
    Script,

    /// <summary>
    /// The user interface, such as a jog button.
    /// </summary>
    UserInterface,

    /// <summary>
    /// A terminal the user types commands into.
    /// </summary>
    Terminal,
}

/// <summary>
/// Where a command came from: one frame of a call stack (a file, a script, the user interface or the terminal), the
/// line in it, and the frame of the call that led there (null at the top), so it holds the whole call stack. Messages
/// about a command describe it, such as "line 12 of `purge.gcode`, called from line 3 of `print.gcode`", and the same
/// call stack serves the macro loop check and the script depth limit (see <see cref="Contains"/> and
/// <see cref="Depth"/>). Carried by <see cref="ICommand.Source"/>.
/// </summary>
/// <param name="Kind">What the frame is.</param>
/// <param name="Name">The file's path or the script's name; null for the user interface and the terminal.</param>
/// <param name="LineNumber">The line in the frame the command came from, if known.</param>
/// <param name="Caller">The frame of the call that led to this one, or null at the top of the call stack.</param>
public sealed record CommandSource(
    CommandSourceKind Kind,
    string? Name = null,
    uint? LineNumber = null,
    CommandSource? Caller = null)
{
    /// <summary>
    /// The user interface, at the top of a call stack.
    /// </summary>
    public static CommandSource UserInterface { get; } = new(CommandSourceKind.UserInterface);

    /// <summary>
    /// The terminal, at the top of a call stack.
    /// </summary>
    public static CommandSource Terminal { get; } = new(CommandSourceKind.Terminal);

    /// <summary>
    /// How many frames the call stack has: 1 at the top.
    /// </summary>
    public int Depth => CallStack.Count();

    /// <summary>
    /// The call stack's frames, from this one to the top.
    /// </summary>
    public IEnumerable<CommandSource> CallStack
    {
        get
        {
            for (CommandSource? frame = this; frame is not null; frame = frame.Caller)
                yield return frame;
        }
    }

    /// <summary>
    /// Creates a frame for a file of commands.
    /// </summary>
    /// <param name="path">The file's path.</param>
    /// <param name="lineNumber">The line in it, if known.</param>
    /// <param name="caller">The frame of the call that led to it, or null at the top.</param>
    /// <returns>The frame.</returns>
    public static CommandSource File(string path, uint? lineNumber = null, CommandSource? caller = null) =>
        new(CommandSourceKind.File, path, lineNumber, caller);

    /// <summary>
    /// Creates a frame for a script.
    /// </summary>
    /// <param name="name">The script's name or path.</param>
    /// <param name="lineNumber">The line in it, if known.</param>
    /// <param name="caller">The frame of the call that led to it, or null at the top.</param>
    /// <returns>The frame.</returns>
    public static CommandSource Script(string name, uint? lineNumber = null, CommandSource? caller = null) =>
        new(CommandSourceKind.Script, name, lineNumber, caller);

    /// <summary>
    /// Creates a frame for the line of a script or source file that calls this, found by the compiler
    /// (<see cref="CallerLineNumberAttribute"/>), so a script can tag its commands with their real lines:
    /// <c>new AddPinCommand(pin, CommandSource.Here("LilBinSkrPico.cs"))</c>.
    /// </summary>
    /// <param name="scriptName">The script's name or path.</param>
    /// <param name="lineNumber">Leave out: the compiler fills in the calling line.</param>
    /// <param name="caller">The frame of the call that led to the script, or null at the top.</param>
    /// <returns>The frame.</returns>
    public static CommandSource Here(string scriptName, [CallerLineNumber] int lineNumber = 0, CommandSource? caller = null) =>
        new(CommandSourceKind.Script, scriptName, lineNumber > 0 ? (uint)lineNumber : null, caller);

    /// <summary>
    /// Returns the same frame at another line, keeping its callers.
    /// </summary>
    /// <param name="lineNumber">The line.</param>
    /// <returns>The frame at <paramref name="lineNumber"/>.</returns>
    public CommandSource AtLine(uint lineNumber) => this with { LineNumber = lineNumber };

    /// <summary>
    /// Returns a new frame called from this one, such as a macro a file calls.
    /// </summary>
    /// <param name="kind">What the new frame is.</param>
    /// <param name="name">The new frame's file path or script name.</param>
    /// <param name="lineNumber">The line in the new frame, if known.</param>
    /// <returns>The new frame, with this one as its <see cref="Caller"/>.</returns>
    public CommandSource Call(CommandSourceKind kind, string name, uint? lineNumber = null) =>
        new(kind, name, lineNumber, this);

    /// <summary>
    /// Returns this call stack as called from another frame: its outermost frame (the one without a
    /// <see cref="Caller"/>) gets <paramref name="caller"/> as its caller. Used when commands translated once (a
    /// registered G-code script) run at a call, so messages read "line 3 of `tfree0.gcode`, called from line 12 of
    /// `print.gcode`".
    /// </summary>
    /// <param name="caller">The frame of the call.</param>
    /// <returns>The call stack ending in <paramref name="caller"/>'s.</returns>
    public CommandSource CalledFrom(CommandSource caller) =>
        this with { Caller = Caller is null ? caller : Caller.CalledFrom(caller) };

    /// <summary>
    /// Checks whether a file or script is already on the call stack, so calling it again would loop.
    /// </summary>
    /// <param name="kind">What it is.</param>
    /// <param name="name">Its path or name, compared ignoring case.</param>
    /// <returns>True if a frame on the call stack (this one included) is that file or script.</returns>
    public bool Contains(CommandSourceKind kind, string name) => CallStack.Any(frame =>
        frame.Kind == kind && string.Equals(frame.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Describes the call stack for messages, such as "line 12 of `purge.gcode`, called from line 3 of
    /// `print.gcode`".
    /// </summary>
    /// <returns>Each frame, from this one to the top.</returns>
    public override string ToString() => string.Join(", called from ", CallStack.Select(Describe));

    /// <summary>
    /// Describes one frame, without its callers.
    /// </summary>
    /// <param name="frame">The frame.</param>
    /// <returns>Such as "line 12 of `purge.gcode`" or "the user interface".</returns>
    private static string Describe(CommandSource frame)
    {
        string where = frame.Kind switch
        {
            CommandSourceKind.File or CommandSourceKind.Script => $"`{frame.Name}`",
            CommandSourceKind.UserInterface => "the user interface",
            CommandSourceKind.Terminal => "the terminal",
            _ => frame.Kind.ToString(),
        };
        return frame.LineNumber is uint line ? $"line {line} of {where}" : where;
    }
}
