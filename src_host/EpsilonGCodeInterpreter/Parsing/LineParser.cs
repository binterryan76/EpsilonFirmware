using EpsilonGCodeInterpreter.Schema;
using GenericHelpers;
using System.Globalization;
using System.Text;

namespace EpsilonGCodeInterpreter.Parsing;

/// <summary>
/// Parses one line of G-code into its commands (the rules are in <c>G-code Syntax.md</c>). A line may start with line
/// number words (<c>N50</c>, <c>LINE=50</c>), then must start with a command; a <c>;</c> outside a string starts a
/// comment. Each word after a command is, in order: a parameter of that command or a unit of the word before it (both is
/// a clash, an error); a new command; several single-letter parameters given without values (<c>XY</c>); an axis word,
/// for a command that takes axes; a script argument, for a command that takes them; otherwise an error. Stateless: plain
/// numbers keep no unit until the command is bound. One parser per line.
/// </summary>
internal sealed class LineParser
{
    /// <summary>
    /// What <see cref="Resolve"/> returns for a command that took the rest of its line.
    /// </summary>
    private static readonly IReadOnlyList<UnitTypeDefinition> TookRestOfLine = new List<UnitTypeDefinition>().AsReadOnly();

    /// <summary>
    /// The schema the line is read against.
    /// </summary>
    private readonly GCodeSchema schema;

    /// <summary>
    /// The line, without its line ending.
    /// </summary>
    private readonly string line;

    /// <summary>
    /// The commands found so far.
    /// </summary>
    private readonly List<ParsedCommand> commands = [];

    /// <summary>
    /// Where the next character is.
    /// </summary>
    private int position;

    /// <summary>
    /// The command words are being added to, or null before the first.
    /// </summary>
    private ParsedCommand? current;

    /// <summary>
    /// Where <see cref="current"/> starts.
    /// </summary>
    private int currentStart;

    /// <summary>
    /// True if the next word may be glued to the one before it (which was a classic, single-letter word).
    /// </summary>
    private bool glueAllowed;

    /// <summary>
    /// The last word, if it is a plain number that may still take a unit written after whitespace.
    /// </summary>
    private Word? unitTaker;

    /// <summary>
    /// The unit types <see cref="unitTaker"/> accepts.
    /// </summary>
    private IReadOnlyList<UnitTypeDefinition> unitTakerTypes = [];

    /// <summary>
    /// Puts <see cref="unitTaker"/> back where it was stored, with its unit.
    /// </summary>
    private Action<Word>? replaceUnitTaker;

    /// <summary>
    /// Creates a parser for one line.
    /// </summary>
    /// <param name="line">The line.</param>
    /// <param name="schema">The schema.</param>
    private LineParser(string line, GCodeSchema schema)
    {
        this.line = line;
        this.schema = schema;
    }

    /// <summary>
    /// True if every character has been read.
    /// </summary>
    private bool AtEnd => position >= line.Length;

    /// <summary>
    /// True at the end of the line, at whitespace or at a comment: where a word may end.
    /// </summary>
    private bool AtBoundary => AtEnd || char.IsWhiteSpace(line[position]) || line[position] == ';';

    /// <summary>
    /// Parses a line.
    /// </summary>
    /// <param name="line">The line, without its line ending.</param>
    /// <param name="schema">The schema.</param>
    /// <returns>The line's commands, or why it is invalid (naming the column).</returns>
    public static Result<ParsedLine> Parse(string line, GCodeSchema schema) => new LineParser(line, schema).Parse();

    /// <summary>
    /// Parses the whole line.
    /// </summary>
    /// <returns>The line's commands, or why it is invalid.</returns>
    private Result<ParsedLine> Parse()
    {
        SkipWhitespace();
        Result<(uint? Number, bool Had)> lineNumber = ParseLineNumbers();
        if (lineNumber.IsError)
            return lineNumber.Exception;

        while (true)
        {
            bool spaced = SkipWhitespace() || position == 0 || char.IsWhiteSpace(line[position - 1]);
            if (AtEnd || line[position] == ';')
                break;

            int start = position;
            if (!spaced && !glueAllowed)
                return Error(start, "Words with names longer than one letter must be separated by whitespace");

            // A unit written after whitespace belongs to the plain number before it.
            if (spaced && unitTaker is not null)
            {
                string run = PeekRun();
                if (unitTakerTypes.Any(unitType => unitType.Units.ContainsKey(run)))
                {
                    if (current?.Definition.FindParameter(run) is { ValueMode: not ValueMode.VALUE_REQUIRED } clashing)
                        return Error(start, $"'{run}' is both a unit of {unitTaker.Name} and the parameter {clashing.Name} of {current.Definition.Name}; glue the unit to its number or write the parameter's value");
                    replaceUnitTaker!(unitTaker with { Unit = run, UnitSeparate = true });
                    position += run.Length;
                    unitTaker = null;
                    glueAllowed = false;
                    continue;
                }
            }
            unitTaker = null;

            char next = line[position];
            if (!char.IsAsciiLetter(next))
                return Error(start, next == '"' ? "A string must follow a word's name, as in P\"purge.gcode\"" : $"Unexpected '{next}'");

            Result<Word> word = ReadWord(start);
            if (word.IsError)
                return word.Exception;
            Result<IReadOnlyList<UnitTypeDefinition>> resolved = Resolve(word.Value!, start);
            if (resolved.IsError)
                return resolved.Exception;
            if (ReferenceEquals(resolved.Value, TookRestOfLine))
                continue; // A command that took the rest of the line.

            Result glued = ReadGluedRun(word.Value!, resolved.Value);
            if (glued.IsError)
                return glued.Exception;
        }

        FinishCurrent(position);
        return new ParsedLine(lineNumber.Value.Number, commands);
    }

    /// <summary>
    /// Reads the line number words at the start of the line: <c>N50</c> (classic, so a command may be glued to it) and
    /// <c>LINE=50</c>, which wins over <c>N</c>.
    /// </summary>
    /// <returns>The line number (null for none) and whether there was a line number word, or why a line number word
    /// is invalid.</returns>
    private Result<(uint? Number, bool Had)> ParseLineNumbers()
    {
        uint? n = null;
        uint? lineWord = null;
        bool hadLineNumber = false;
        while (!AtEnd)
        {
            int start = position;
            if (string.Compare(line, position, "LINE", 0, 4, StringComparison.OrdinalIgnoreCase) == 0 &&
                (position + 4 >= line.Length || !char.IsAsciiLetter(line[position + 4]) && line[position + 4] != '_'))
            {
                position += 4;
                SkipWhitespace();
                if (AtEnd || line[position] != '=')
                    return Error(start, "LINE needs a value, as in LINE=50");
                position++;
                SkipWhitespace();
                Result<uint> number = ReadLineNumber(start, "LINE");
                if (number.IsError)
                    return number.Exception;
                if (lineWord is not null)
                    return Error(start, "LINE is given twice");
                lineWord = number.Value;
                glueAllowed = false;
            }
            else if (line[position] is 'N' or 'n' && position + 1 < line.Length && char.IsAsciiDigit(line[position + 1]))
            {
                position++;
                Result<uint> number = ReadLineNumber(start, "N");
                if (number.IsError)
                    return number.Exception;
                if (n is not null)
                    return Error(start, "N is given twice");
                n = number.Value;
                glueAllowed = true;
            }
            else
                break;

            hadLineNumber = true;
            if (!AtBoundary && !(glueAllowed && char.IsAsciiLetter(line[position])))
                return Error(position, $"Unexpected '{line[position]}' after the line number");
            if (SkipWhitespace())
                glueAllowed = false;
        }
        return (lineWord ?? n, hadLineNumber);
    }

    /// <summary>
    /// Reads the digits of a line number.
    /// </summary>
    /// <param name="start">Where its word starts, for errors.</param>
    /// <param name="name">The word's name, for errors.</param>
    /// <returns>The number, or why it is invalid.</returns>
    private Result<uint> ReadLineNumber(int start, string name)
    {
        int digits = position;
        while (!AtEnd && char.IsAsciiDigit(line[position]))
            position++;
        if (position == digits || !uint.TryParse(line.AsSpan(digits, position - digits), NumberStyles.None, CultureInfo.InvariantCulture, out uint number))
            return Error(start, $"{name} needs a whole number");
        return number;
    }

    /// <summary>
    /// Reads a word: a name, then an optional value, either glued (<c>X10</c>) or after an <c>=</c> with optional
    /// whitespace around it (<c>SPEED = 10</c>). Its unit, if glued, is read by <see cref="ReadGluedRun"/>.
    /// </summary>
    /// <param name="start">Where it starts.</param>
    /// <returns>The word, or why it is invalid.</returns>
    private Result<Word> ReadWord(int start)
    {
        while (!AtEnd && (char.IsAsciiLetter(line[position]) || line[position] == '_'))
            position++;
        string name = line[start..position];

        int afterName = position;
        SkipWhitespace();
        bool equals = !AtEnd && line[position] == '=';
        if (equals)
        {
            position++;
            SkipWhitespace();
        }
        else
            position = afterName;

        if (!AtEnd && (char.IsAsciiDigit(line[position]) || line[position] is '+' or '-' or '.'))
        {
            int numberStart = position;
            if (line[position] is '+' or '-')
                position++;
            int digits = 0;
            while (!AtEnd && char.IsAsciiDigit(line[position])) { position++; digits++; }
            if (!AtEnd && line[position] == '.')
            {
                position++;
                while (!AtEnd && char.IsAsciiDigit(line[position])) { position++; digits++; }
            }
            if (digits <= 0)
                return Error(numberStart, $"{name} has a sign or decimal point without digits");
            string text = line[numberStart..position];
            return new Word(name, WordValueKind.Number, double.Parse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture),
                text, null, false, start + 1);
        }
        if (!AtEnd && line[position] == '"')
        {
            Result<string> text = ReadString();
            return text.IsError ? text.Exception : new Word(name, WordValueKind.String, 0, text.Value, null, false, start + 1);
        }
        if (equals)
            return Error(position, $"'=' after {name} must be followed by a number or a quoted string");
        return new Word(name, WordValueKind.None, 0, null, null, false, start + 1);
    }

    /// <summary>
    /// Reads a quoted string with the escapes <c>\"</c>, <c>\\</c>, <c>\n</c> and <c>\t</c>.
    /// </summary>
    /// <returns>The string, or why it is invalid.</returns>
    private Result<string> ReadString()
    {
        int start = position;
        position++;
        StringBuilder text = new();
        while (!AtEnd)
        {
            char next = line[position++];
            if (next == '"')
                return text.ToString();
            if (next != '\\')
            {
                text.Append(next);
                continue;
            }
            if (AtEnd)
                break;
            char escaped = line[position++];
            switch (escaped)
            {
                case '"': text.Append('"'); break;
                case '\\': text.Append('\\'); break;
                case 'n': text.Append('\n'); break;
                case 't': text.Append('\t'); break;
                default: return Error(position - 2, $"Unknown escape '\\{escaped}' (escapes are \\\", \\\\, \\n and \\t)");
            }
        }
        return Error(start, "The string has no closing quote");
    }

    /// <summary>
    /// Decides what a word is and stores it.
    /// </summary>
    /// <param name="word">The word.</param>
    /// <param name="start">Where it starts.</param>
    /// <returns>The unit types a number in it accepts (empty for none), <see cref="TookRestOfLine"/> if it was a command
    /// that took the rest of the line, or why the word is invalid.</returns>
    private Result<IReadOnlyList<UnitTypeDefinition>> Resolve(Word word, int start)
    {
        // A parameter of the current command: a word without a value is never a parameter that needs one.
        if (current?.Definition.FindParameter(word.Name) is ParameterDefinition parameter &&
            (word.Kind != WordValueKind.None || parameter.ValueMode != ValueMode.VALUE_REQUIRED))
        {
            Result check = CheckParameter(current, parameter, word, start);
            if (check.IsError)
                return check.Exception;
            current.Parameters[parameter] = word;
            if (word.Kind == WordValueKind.Number && parameter.Units is UnitTypeDefinition units)
            {
                SetUnitTaker(word, [units], replaced => current.Parameters[parameter] = replaced);
                return new([units]);
            }
            return new([]);
        }

        // A command.
        string? commandName = word.Kind switch
        {
            WordValueKind.None => word.Name,
            WordValueKind.Number when word.Name.Length == 1 => ClassicCommandName(word.Name, word.Text!),
            _ => null,
        };
        if (commandName is not null && schema.FindCommand(commandName) is CommandDefinition definition)
            return StartCommand(definition, start);

        // A one-letter command whose number is a parameter, such as T1 or T-1.
        if (word.Kind == WordValueKind.Number && word.Name.Length == 1 &&
            schema.FindCommand(word.Name) is { NumberParameter: string numberParameter } numbered)
        {
            Result<IReadOnlyList<UnitTypeDefinition>> started = StartCommand(numbered, start);
            if (started.IsError)
                return started;
            current!.Parameters[numbered.FindParameter(numberParameter)!] = word with { Name = numberParameter };
            return new([]);
        }

        if (word.Name.Equals("N", StringComparison.OrdinalIgnoreCase) || word.Name.Equals("LINE", StringComparison.OrdinalIgnoreCase))
            return Error(start, "A line number must start the line");
        if (word.Kind == WordValueKind.Number && word.Name.Length == 1 && word.Name.ToUpperInvariant() is "G" or "M")
            return Error(start, $"Unknown command {commandName ?? word.ToString()}");
        if (current is null)
            return Error(start, $"A line must start with a command, not '{word}'");

        // Several single-letter parameters without values.
        if (word.Kind == WordValueKind.None && word.Name.Length > 1 && word.Name.All(letter =>
                current.Definition.FindParameter(letter.ToString()) is { ValueMode: not ValueMode.VALUE_REQUIRED }))
        {
            foreach (char letter in word.Name)
            {
                ParameterDefinition single = current.Definition.FindParameter(letter.ToString())!;
                Word part = word with { Name = letter.ToString() };
                Result check = CheckParameter(current, single, part, start);
                if (check.IsError)
                    return check.Exception;
                current.Parameters[single] = part;
            }
            return new([]);
        }

        if (current.Definition.TakesAxes)
        {
            if (word.Kind == WordValueKind.String)
                return Error(start, $"Axis word {word.Name} of {current.Definition.Name} needs a number, not a string");
            if (word.Kind != WordValueKind.None && current.Definition.AxisValues == ValueMode.VALUE_DISALLOWED)
                return Error(start, $"{current.Definition.Name} takes axis names without values, not '{word}'");
            if (word.Kind == WordValueKind.None && current.Definition.AxisValues == ValueMode.VALUE_REQUIRED)
                return Error(start, $"'{word.Name}' isn't a parameter, unit or command, and as an axis word of {current.Definition.Name} it needs a value");
            ParsedCommand command = current;
            int index = command.AxisWords.Count;
            command.AxisWords.Add(word);
            if (word.Kind != WordValueKind.Number)
                return new([]);
            SetUnitTaker(word, schema.AxisUnitTypes, replaced => command.AxisWords[index] = replaced);
            return new(schema.AxisUnitTypes);
        }

        if (current.Definition.TakesArguments)
        {
            ParsedCommand command = current;
            int index = command.Arguments.Count;
            command.Arguments.Add(word);
            if (word.Kind != WordValueKind.Number)
                return new([]);
            SetUnitTaker(word, schema.UnitTypes, replaced => command.Arguments[index] = replaced);
            return new(schema.UnitTypes);
        }

        return Error(start, $"{current.Definition.Name} has no parameter '{word.Name}', and it isn't a unit or a command");
    }

    /// <summary>
    /// Checks a parameter's value against its definition.
    /// </summary>
    /// <param name="command">The command it belongs to.</param>
    /// <param name="parameter">The parameter.</param>
    /// <param name="word">The word given for it.</param>
    /// <param name="start">Where the word starts.</param>
    /// <returns>Success, or why the value is invalid.</returns>
    private Result CheckParameter(ParsedCommand command, ParameterDefinition parameter, Word word, int start)
    {
        string name = $"{parameter.Name} of {command.Definition.Name}";
        if (command.Parameters.ContainsKey(parameter))
            return ErrorResult(start, $"{name} is given twice");
        if (word.Kind != WordValueKind.None && parameter.ValueMode == ValueMode.VALUE_DISALLOWED)
            return ErrorResult(start, $"{name} takes no value");
        if (word.Kind == WordValueKind.String && parameter.ValueType != ParameterValueType.String)
            return ErrorResult(start, $"{name} needs a number, not a string");
        if (word.Kind == WordValueKind.Number && parameter.ValueType == ParameterValueType.String)
            return ErrorResult(start, $"{name} needs a quoted string, not a number");
        return Result.Success;
    }

    /// <summary>
    /// Starts a command: finishes the one before it and, for a command that takes the rest of the line or ignores its
    /// parameters, reads up to the comment.
    /// </summary>
    /// <param name="definition">The command.</param>
    /// <param name="start">Where its word starts.</param>
    /// <returns>No unit types, or <see cref="TookRestOfLine"/> if it took the rest of the line.</returns>
    private Result<IReadOnlyList<UnitTypeDefinition>> StartCommand(CommandDefinition definition, int start)
    {
        FinishCurrent(start);
        current = new ParsedCommand(definition, "");
        currentStart = start;
        commands.Add(current);

        if (definition.RestOfLine)
        {
            if (!AtEnd && char.IsWhiteSpace(line[position]))
                position++;
            int end = line.IndexOf(';', position);
            if (end < 0)
                end = line.Length;
            current.RestOfLine = line[position..end].TrimEnd();
            position = end;
            glueAllowed = false;
            return new(TookRestOfLine);
        }
        if (definition.IgnoresParameters)
        {
            bool quoted = false;
            while (!AtEnd && (quoted || line[position] != ';'))
            {
                if (line[position] == '\\' && quoted)
                    position++;
                else if (line[position] == '"')
                    quoted = !quoted;
                position++;
            }
            position = Math.Min(position, line.Length);
            glueAllowed = false;
            return new(TookRestOfLine);
        }
        return new([]);
    }

    /// <summary>
    /// Reads what is glued after a word: its unit (for a number that takes one), or nothing if the next classic word is
    /// glued to it (<c>X10Y20</c>).
    /// </summary>
    /// <param name="word">The word just read.</param>
    /// <param name="unitTypes">The unit types a number in it accepts.</param>
    /// <returns>Success, or why what follows is invalid.</returns>
    private Result ReadGluedRun(Word word, IReadOnlyList<UnitTypeDefinition> unitTypes)
    {
        if (AtBoundary)
        {
            glueAllowed = false;
            return Result.Success;
        }

        int start = position;
        string run = PeekRun();
        bool classic = word.Name.Length == 1 && word.Kind != WordValueKind.None;
        if (word.Kind == WordValueKind.Number && unitTypes.Count > 0)
        {
            if (unitTypes.Any(unitType => unitType.Units.ContainsKey(run)))
            {
                replaceUnitTaker!(unitTaker! with { Unit = run, UnitSeparate = false });
                unitTaker = null;
                position += run.Length;
                glueAllowed = false;
                return Result.Success;
            }

            // Letters followed by a value are the next word (X10Y20); letters alone are a unit that doesn't fit.
            int letters = 0;
            while (letters < run.Length && (char.IsAsciiLetter(run[letters]) || run[letters] == '_'))
                letters++;
            bool nextWord = letters > 0 && letters < run.Length && (char.IsAsciiDigit(run[letters]) || run[letters] is '+' or '-' or '.' or '"' or '=');
            if (nextWord && classic)
            {
                glueAllowed = true;
                return Result.Success;
            }
            if (nextWord)
                return ErrorResult(start, "Words with names longer than one letter must be separated by whitespace");
            return ErrorResult(start, schema.IsAnyUnit(run)
                ? $"'{run}' isn't a unit of {string.Join(" or ", unitTypes.Select(unitType => unitType.Name))} for {word.Name}"
                : $"Unknown unit '{run}' after {word.Name}{word.Text} (units are case-sensitive)");
        }
        if (char.IsAsciiLetter(run[0]))
        {
            if (!classic)
                return ErrorResult(start, "Words with names longer than one letter must be separated by whitespace");
            glueAllowed = true;
            return Result.Success;
        }
        return ErrorResult(start, $"Unexpected '{run}' after {word}");
    }

    /// <summary>
    /// Remembers a plain number that may take a unit after whitespace.
    /// </summary>
    /// <param name="word">The word.</param>
    /// <param name="unitTypes">The unit types it accepts.</param>
    /// <param name="replace">Stores the word again with its unit.</param>
    private void SetUnitTaker(Word word, IReadOnlyList<UnitTypeDefinition> unitTypes, Action<Word> replace)
    {
        unitTaker = word;
        unitTakerTypes = unitTypes;
        replaceUnitTaker = replace;
    }

    /// <summary>
    /// Gives the current command its text, up to where the next one starts.
    /// </summary>
    /// <param name="end">Where it ends.</param>
    private void FinishCurrent(int end)
    {
        if (current is not null)
            current.Text = line[currentStart..end].Trim();
    }

    /// <summary>
    /// The characters from here to the next whitespace, comment or end of line.
    /// </summary>
    /// <returns>The run, which may be empty.</returns>
    private string PeekRun()
    {
        int end = position;
        while (end < line.Length && !char.IsWhiteSpace(line[end]) && line[end] != ';')
            end++;
        return line[position..end];
    }

    /// <summary>
    /// Skips whitespace.
    /// </summary>
    /// <returns>True if there was any.</returns>
    private bool SkipWhitespace()
    {
        int start = position;
        while (!AtEnd && char.IsWhiteSpace(line[position]))
            position++;
        return position > start;
    }

    /// <summary>
    /// The name of a classic command: its letter and its number without leading zeros (<c>G01</c> is <c>G1</c>;
    /// <c>G38.2</c> keeps its fraction).
    /// </summary>
    /// <param name="letter">The letter.</param>
    /// <param name="number">The number as written.</param>
    /// <returns>The name, or null if the number has a sign.</returns>
    private static string? ClassicCommandName(string letter, string number)
    {
        if (number.StartsWith('+') || number.StartsWith('-'))
            return null;
        int point = number.IndexOf('.');
        string whole = (point < 0 ? number : number[..point]).TrimStart('0');
        string fraction = point < 0 ? "" : number[(point + 1)..];
        return letter.ToUpperInvariant() + (whole.Length > 0 ? whole : "0") + (fraction.Length > 0 ? "." + fraction : "");
    }

    /// <summary>
    /// An error naming the column.
    /// </summary>
    /// <param name="at">Where the problem is.</param>
    /// <param name="message">What it is.</param>
    /// <returns>A <see cref="FormatException"/>.</returns>
    private static FormatException Error(int at, string message) => new($"column {at + 1}: {message}");

    /// <summary>
    /// An error naming the column, as a <see cref="Result"/>.
    /// </summary>
    /// <param name="at">Where the problem is.</param>
    /// <param name="message">What it is.</param>
    /// <returns>The error.</returns>
    private static Result ErrorResult(int at, string message) => Error(at, message);
}
