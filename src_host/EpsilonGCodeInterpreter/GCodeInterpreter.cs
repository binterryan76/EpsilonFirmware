using EpsilonCore.Commands;
using EpsilonCore.Helpers;
using EpsilonCore.Machines;
using EpsilonGCodeInterpreter.Binding;
using EpsilonGCodeInterpreter.Parsing;
using EpsilonGCodeInterpreter.Schema;
using GenericHelpers;

namespace EpsilonGCodeInterpreter;

/// <summary>
/// How G-code is translated.
/// </summary>
/// <param name="ReadFile">Reads a macro's file by its path (relative paths are resolved against the calling file's
/// folder first), or null to read it from disk.</param>
public sealed record GCodeOptions(Func<string, Result<string>>? ReadFile = null)
{
    /// <summary>
    /// Reads macros from disk.
    /// </summary>
    public static GCodeOptions Default { get; } = new();

    /// <summary>
    /// Reads a file with <see cref="ReadFile"/>, or from disk.
    /// </summary>
    /// <param name="path">The file's path.</param>
    /// <returns>Its text, or why it can't be read.</returns>
    public Result<string> Read(string path)
    {
        if (ReadFile is not null)
            return ReadFile(path);
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new IOException($"Can't read '{path}': {exception.Message}", exception);
        }
    }
}

/// <summary>
/// A command translated from G-code but not yet bound: it is bound against the machine state where it runs, so plain
/// numbers take the unit set there, relative positions the positions there, and axis words the axes there.
/// </summary>
/// <param name="Description">The command as written.</param>
/// <param name="Source">Its file (or the terminal) and line, with the call stack of macros that led there.</param>
/// <param name="Binder">Binds it against a state, tagging what it binds to with the source it is given (its
/// <paramref name="Source"/>, which <see cref="WithCaller"/> changes).</param>
internal sealed record UnboundCommand(string Description, CommandSource Source, Func<MachineStatePredicted, CommandSource, Result<IReadOnlyList<ICommand>>> Binder)
    : IUnboundCommand
{
    /// <inheritdoc />
    public Result<IReadOnlyList<ICommand>> Bind(MachineStatePredicted state)
    {
        try
        {
            return Binder(state, Source);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            return new InvalidOperationException($"{Description}: {exception.Message}", exception);
        }
    }

    /// <inheritdoc />
    public IUnboundCommand WithCaller(CommandSource caller) => this with { Source = Source.CalledFrom(caller) };
}

/// <summary>
/// Translates G-code into <see cref="IUnboundCommand"/>s for <see cref="EpsilonCore.Engine.EpsilonEngine.EnqueueCommands(uint, IEnumerable{IUnboundCommand})"/>
/// (syntax and supported commands in <c>G-code Syntax.md</c>; the commands themselves in the embedded schema). Each
/// line is parsed now, so a syntax error fails the whole program before anything runs; each command is bound when the
/// planner gets to it, against the machine as it will be then. Macros (<c>M98 P"purge.gcode"</c>) are expanded here,
/// with their lines' sources calling from the line that called them. Stateless and thread safe.
/// </summary>
public static class GCodeInterpreter
{
    /// <summary>
    /// The file extensions of macros: an <c>M98</c> whose P ends in one of them is expanded in place; any other P is a
    /// registered script's name.
    /// </summary>
    public static IReadOnlyList<string> MacroExtensions { get; } = [".gcode", ".g", ".txt"];

    /// <summary>
    /// The names of every command the interpreter knows, supported or skipped with a warning.
    /// </summary>
    public static IReadOnlyList<string> CommandNames => [.. GCodeSchema.Default.Commands.Select(command => command.Name)];

    /// <summary>
    /// Translates G-code text.
    /// </summary>
    /// <param name="gcode">The G-code, with lines ending in <c>\n</c> or <c>\r\n</c>.</param>
    /// <param name="source">Where it comes from (its lines are added), or null for <see cref="CommandSource.Terminal"/>.</param>
    /// <param name="options">How to translate it, or null for <see cref="GCodeOptions.Default"/>.</param>
    /// <returns>The commands in order, or the first line that is invalid and why.</returns>
    public static Result<IReadOnlyList<IUnboundCommand>> Translate(string gcode, CommandSource? source = null, GCodeOptions? options = null)
    {
        List<IUnboundCommand> commands = [];
        Result result = Translate(gcode, source ?? CommandSource.Terminal, options ?? GCodeOptions.Default, commands);
        return result.IsError ? result.Exception : commands;
    }

    /// <summary>
    /// Reads and translates a G-code file.
    /// </summary>
    /// <param name="path">The file's path.</param>
    /// <param name="caller">The frame that called it, or null.</param>
    /// <param name="options">How to translate it, or null for <see cref="GCodeOptions.Default"/>.</param>
    /// <returns>The commands in order, or why the file can't be read or the first line that is invalid.</returns>
    public static Result<IReadOnlyList<IUnboundCommand>> TranslateFile(string path, CommandSource? caller = null, GCodeOptions? options = null)
    {
        options ??= GCodeOptions.Default;
        Result<string> text = options.Read(path);
        if (text.IsError)
            return text.Exception;
        return Translate(text.Value!, CommandSource.File(path, caller: caller), options);
    }

    /// <summary>
    /// Translates G-code text into a list.
    /// </summary>
    /// <param name="gcode">The G-code.</param>
    /// <param name="source">Its frame.</param>
    /// <param name="options">How to translate it.</param>
    /// <param name="commands">Where to add the commands.</param>
    /// <returns>Success, or the first line that is invalid.</returns>
    private static Result Translate(string gcode, CommandSource source, GCodeOptions options, List<IUnboundCommand> commands)
    {
        GCodeSchema schema = GCodeSchema.Default;
        string[] lines = gcode.Split('\n');
        for (int index = 0; index < lines.Length; index++)
        {
            string text = lines[index].TrimEnd('\r');
            CommandSource physical = source.AtLine((uint)index + 1);
            Result<ParsedLine> parsed = LineParser.Parse(text, schema);
            if (parsed.IsError)
                return new FormatException($"{physical}: {parsed.Exception.Message}", parsed.Exception);

            // A line number word names the line in messages, as a host streaming G-code numbers its lines.
            CommandSource lineSource = parsed.Value!.LineNumber is uint number ? source.AtLine(number) : physical;
            foreach (ParsedCommand command in parsed.Value.Commands)
            {
                if (command.Definition.Name == "M98" && command.Parameter("P") is { Kind: WordValueKind.String, Text: string target } &&
                    MacroExtensions.Any(extension => target.EndsWith(extension, StringComparison.OrdinalIgnoreCase)))
                {
                    Result expanded = ExpandMacro(target, command, lineSource, options, commands);
                    if (expanded.IsError)
                        return expanded;
                    continue;
                }

                Func<BindContext, Result<IReadOnlyList<ICommand>>> binder = Binders.For(command.Definition)
                    ?? throw new InvalidOperationException($"Command {command.Definition.Name} has no binder.");
                ParsedCommand captured = command;
                commands.Add(new UnboundCommand(command.Text, lineSource,
                    (state, source) => binder(new BindContext(captured, state, source, schema))));
            }
        }
        return Result.Success;
    }

    /// <summary>
    /// Expands a macro in place: its file is read and translated with its lines calling from the line that called it.
    /// A macro that calls itself (directly or not) or calls too deep is an error.
    /// </summary>
    /// <param name="target">The macro's path as written.</param>
    /// <param name="command">The M98 that calls it.</param>
    /// <param name="caller">The calling line.</param>
    /// <param name="options">How to translate it.</param>
    /// <param name="commands">Where to add the commands.</param>
    /// <returns>Success, or why the macro can't be expanded.</returns>
    private static Result ExpandMacro(string target, ParsedCommand command, CommandSource caller, GCodeOptions options, List<IUnboundCommand> commands)
    {
        if (command.Arguments.Count > 0)
            return new FormatException($"{caller}: a macro takes no arguments, but {command.Text} gives {string.Join(", ", command.Arguments)}");

        string path = target;
        if (!Path.IsPathRooted(path) && caller.CallStack.FirstOrDefault(frame => frame.Kind == CommandSourceKind.File)?.Name is string callerPath &&
            Path.GetDirectoryName(callerPath) is string folder && folder.Length > 0)
            path = Path.Combine(folder, path);

        if (caller.Contains(CommandSourceKind.File, path))
            return new FormatException($"{caller}: macro '{target}' calls itself");
        if (caller.Depth >= Constants.MAX_SCRIPT_CALL_DEPTH)
            return new FormatException($"{caller}: macro '{target}' is called more than {Constants.MAX_SCRIPT_CALL_DEPTH} deep");

        Result<string> text = options.Read(path);
        if (text.IsError)
            return new FormatException($"{caller}: {text.Exception.Message}", text.Exception);
        return Translate(text.Value!, CommandSource.File(path, caller: caller), options, commands);
    }
}
