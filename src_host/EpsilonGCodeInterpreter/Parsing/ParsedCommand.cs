using EpsilonGCodeInterpreter.Schema;

namespace EpsilonGCodeInterpreter.Parsing;

/// <summary>
/// What a word's value is.
/// </summary>
internal enum WordValueKind
{
    /// <summary>
    /// The word has no value.
    /// </summary>
    None,

    /// <summary>
    /// A number, with an optional unit.
    /// </summary>
    Number,

    /// <summary>
    /// A quoted string.
    /// </summary>
    String,
}

/// <summary>
/// One word of a line: a name and an optional value, as written.
/// </summary>
/// <param name="Name">The name as written (letters and underscores).</param>
/// <param name="Kind">What the value is.</param>
/// <param name="Number">The number, for <see cref="WordValueKind.Number"/>.</param>
/// <param name="Text">The string, for <see cref="WordValueKind.String"/>; for a number, the number as written.</param>
/// <param name="Unit">The unit written with a number (case-sensitive), or null for a plain number.</param>
/// <param name="UnitSeparate">True if the unit came after whitespace rather than glued to the number.</param>
/// <param name="Column">The column the word starts at, from 1.</param>
internal sealed record Word(
    string Name,
    WordValueKind Kind,
    double Number,
    string? Text,
    string? Unit,
    bool UnitSeparate,
    int Column)
{
    /// <summary>
    /// The word as it would be written.
    /// </summary>
    /// <returns>Such as <c>X10mm</c> or <c>P"purge.gcode"</c>.</returns>
    public override string ToString() => Kind switch
    {
        WordValueKind.Number => $"{Name}{Text}{(Unit is null ? "" : UnitSeparate ? " " + Unit : Unit)}",
        WordValueKind.String => $"{Name}\"{Text}\"",
        _ => Name,
    };
}

/// <summary>
/// One command of a line with its words sorted by what they are: parameters, axis words (for a command that takes
/// axes, bound against the machine later) and script arguments. Built by <see cref="LineParser"/> and not changed after.
/// </summary>
/// <param name="Definition">The command in the schema.</param>
/// <param name="Text">The command as written on its line, without a comment.</param>
internal sealed class ParsedCommand(CommandDefinition Definition, string Text)
{
    /// <summary>
    /// The command in the schema.
    /// </summary>
    public CommandDefinition Definition { get; } = Definition;

    /// <summary>
    /// The command as written on its line, without a comment.
    /// </summary>
    public string Text { get; internal set; } = Text;

    /// <summary>
    /// The parameters given, by their definition.
    /// </summary>
    public Dictionary<ParameterDefinition, Word> Parameters { get; } = [];

    /// <summary>
    /// The axis words, in order.
    /// </summary>
    public List<Word> AxisWords { get; } = [];

    /// <summary>
    /// The script arguments, in order.
    /// </summary>
    public List<Word> Arguments { get; } = [];

    /// <summary>
    /// The rest of the line, for a command that takes it as one string.
    /// </summary>
    public string? RestOfLine { get; internal set; }

    /// <summary>
    /// The word given for a parameter.
    /// </summary>
    /// <param name="name">One of the parameter's names.</param>
    /// <returns>The word, or null if it wasn't given.</returns>
    public Word? Parameter(string name) =>
        Definition.FindParameter(name) is ParameterDefinition parameter ? Parameters.GetValueOrDefault(parameter) : null;
}

/// <summary>
/// A parsed line: its line number word, if any, and its commands.
/// </summary>
/// <param name="LineNumber">The number of an <c>N</c> or <c>LINE=</c> word (<c>LINE</c> wins), or null.</param>
/// <param name="Commands">The commands, in order.</param>
internal sealed record ParsedLine(uint? LineNumber, IReadOnlyList<ParsedCommand> Commands);
