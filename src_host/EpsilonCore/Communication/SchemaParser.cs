using GenericHelpers;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace EpsilonCore.Communication;

/// <summary>
/// Parses <c>protocol.def</c> (the format is described at the top of the file) into a <see cref="SchemaDefinition"/>,
/// checking everything the C++ build checks with <c>static_assert</c>, so a file that compiles on one side parses
/// on the other.
/// </summary>
internal static partial class SchemaParser
{
    /// <summary>
    /// The most values one message can hold; matches <c>epsilon::protocol::MAX_VALUES</c>.
    /// </summary>
    public const int MAX_VALUES = 64;

    /// <summary>
    /// One macro per line: a name, optionally followed by arguments in parentheses.
    /// </summary>
    [GeneratedRegex(@"^(?<macro>[A-Z_]+)\s*(\((?<arguments>[^()]*)\))?$")]
    private static partial Regex MacroLine();

    /// <summary>
    /// A C identifier.
    /// </summary>
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex Identifier();

    /// <summary>
    /// Parses the bytes of <c>protocol.def</c> and calculates its hash.
    /// </summary>
    /// <param name="fileBytes">The file's bytes (UTF-8).</param>
    /// <returns>The schema, or an error naming the first problem and its line.</returns>
    public static Result<SchemaDefinition> Parse(byte[] fileBytes)
    {
        string text = new UTF8Encoding(false, true).GetString(fileBytes).TrimStart('﻿');
        Result<SchemaDefinition> schema = Parse(text);
        if (schema.IsError)
            return schema;

        return schema.Value! with { Hash = Hash(fileBytes) };
    }

    /// <summary>
    /// Calculates the schema hash: the first 4 bytes, big endian, of the SHA-256 of the bytes with every
    /// <c>'\r'</c> removed, so it doesn't depend on line endings. CMake calculates the same for the firmware.
    /// </summary>
    /// <param name="fileBytes">The file's bytes.</param>
    /// <returns>The hash.</returns>
    public static uint Hash(byte[] fileBytes)
    {
        byte[] withoutCarriageReturns = [.. fileBytes.Where(value => value != (byte)'\r')];
        return BinaryPrimitives.ReadUInt32BigEndian(SHA256.HashData(withoutCarriageReturns));
    }

    /// <summary>
    /// Parses the text of <c>protocol.def</c>. The hash is left 0.
    /// </summary>
    /// <param name="text">The file's text.</param>
    /// <returns>The schema, or an error naming the first problem and its line.</returns>
    public static Result<SchemaDefinition> Parse(string text)
    {
        Dictionary<string, MessageDefinition> messages = [];
        Dictionary<string, MessageDefinition> results = [];
        Dictionary<string, SchemaEnum> enums = [];

        // The block being read: a message or result, a repeat inside it, or an enum.
        (string Name, byte Code, MessageKind Kind, List<SchemaItem> Items)? message = null;
        (string Name, int Max, List<FieldDefinition> Fields)? repeat = null;
        (string Name, Dictionary<string, byte> Values)? currentEnum = null;

        string[] lines = text.Split('\n');
        for (int index = 0; index < lines.Length; index++)
        {
            int lineNumber = index + 1;
            string line = lines[index];
            int comment = line.IndexOf("//", StringComparison.Ordinal);
            if (comment >= 0)
                line = line[..comment];
            line = line.Trim();
            if (line.Length == 0)
                continue;

            Match match = MacroLine().Match(line);
            if (!match.Success)
                return Error(lineNumber, $"expected one macro such as FIELD(...), not '{line}'");

            string macro = match.Groups["macro"].Value;
            string[] arguments = match.Groups["arguments"].Success
                ? [.. match.Groups["arguments"].Value.Split(',').Select(argument => argument.Trim())]
                : [];

            if (currentEnum is not null && macro is not ("VALUE" or "END_ENUM"))
                return Error(lineNumber, $"{macro} inside ENUM({currentEnum.Value.Name}); end it with END_ENUM first");

            switch (macro)
            {
                case "MESSAGE":
                {
                    if (!HasArguments(arguments, 3, out string? countError))
                        return Error(lineNumber, $"MESSAGE {countError}");
                    if (message is not null)
                        return Error(lineNumber, $"MESSAGE inside {message.Value.Name}; end it with END first");
                    if (!IsIdentifier(arguments[0]))
                        return Error(lineNumber, $"'{arguments[0]}' isn't a valid message name");
                    if (messages.ContainsKey(arguments[0]))
                        return Error(lineNumber, $"message {arguments[0]} is defined twice");
                    if (!byte.TryParse(arguments[1], out byte code) || code == 0)
                        return Error(lineNumber, $"message code '{arguments[1]}' must be a number from 1 to 255");
                    if (messages.Values.FirstOrDefault(other => other.Code == code) is { } sameCode)
                        return Error(lineNumber, $"messages {sameCode.Name} and {arguments[0]} both have code {code}");

                    MessageKind? kind = arguments[2] switch
                    {
                        "QUEUED" => MessageKind.Queued,
                        "IMMEDIATE" => MessageKind.Immediate,
                        "FROM_BOARD" => MessageKind.FromBoard,
                        _ => null,
                    };
                    if (kind is null)
                        return Error(lineNumber, $"message kind '{arguments[2]}' must be QUEUED, IMMEDIATE or FROM_BOARD");

                    message = (arguments[0], code, kind.Value, []);
                    break;
                }
                case "RESULT":
                {
                    if (!HasArguments(arguments, 1, out string? countError))
                        return Error(lineNumber, $"RESULT {countError}");
                    if (message is not null)
                        return Error(lineNumber, $"RESULT inside {message.Value.Name}; end it with END first");
                    if (!messages.TryGetValue(arguments[0], out MessageDefinition? command))
                        return Error(lineNumber, $"RESULT({arguments[0]}) must follow the MESSAGE it belongs to");
                    if (command.Kind != MessageKind.Queued)
                        return Error(lineNumber, $"RESULT({arguments[0]}): only queued commands have results");
                    if (results.ContainsKey(arguments[0]))
                        return Error(lineNumber, $"RESULT({arguments[0]}) is defined twice");

                    message = (arguments[0], command.Code, MessageKind.Result, []);
                    break;
                }
                case "FIELD":
                {
                    if (!HasArguments(arguments, 4, out string? countError))
                        return Error(lineNumber, $"FIELD {countError}");
                    if (message is null)
                        return Error(lineNumber, "FIELD outside a MESSAGE or RESULT");

                    Result<FieldDefinition> field = ParseField(arguments, enums);
                    if (field.IsError)
                        return Error(lineNumber, field.Exception!.Message);

                    IEnumerable<string> names = repeat is not null
                        ? repeat.Value.Fields.Select(other => other.Name)
                        : message.Value.Items.Select(other => other.Name);
                    if (names.Contains(field.Value!.Name))
                        return Error(lineNumber, $"{message.Value.Name} has two fields called {field.Value.Name}");

                    if (repeat is not null)
                        repeat.Value.Fields.Add(field.Value);
                    else
                        message.Value.Items.Add(field.Value);
                    break;
                }
                case "REPEAT":
                {
                    if (!HasArguments(arguments, 2, out string? countError))
                        return Error(lineNumber, $"REPEAT {countError}");
                    if (message is null)
                        return Error(lineNumber, "REPEAT outside a MESSAGE or RESULT");
                    if (repeat is not null)
                        return Error(lineNumber, "REPEATs can't be nested");
                    if (!IsIdentifier(arguments[0]))
                        return Error(lineNumber, $"'{arguments[0]}' isn't a valid repeat name");
                    if (message.Value.Items.Any(other => other.Name == arguments[0]))
                        return Error(lineNumber, $"{message.Value.Name} has two items called {arguments[0]}");
                    if (!byte.TryParse(arguments[1], out byte max) || max == 0)
                        return Error(lineNumber, $"REPEAT maximum '{arguments[1]}' must be a number from 1 to 255");

                    repeat = (arguments[0], max, []);
                    break;
                }
                case "END_REPEAT":
                {
                    if (arguments.Length != 0 || match.Groups["arguments"].Success)
                        return Error(lineNumber, "END_REPEAT takes no arguments");
                    if (repeat is null)
                        return Error(lineNumber, "END_REPEAT without REPEAT");
                    if (repeat.Value.Fields.Count == 0)
                        return Error(lineNumber, $"REPEAT({repeat.Value.Name}) has no fields");

                    message!.Value.Items.Add(new RepeatDefinition(repeat.Value.Name, repeat.Value.Max, [.. repeat.Value.Fields]));
                    repeat = null;
                    break;
                }
                case "END":
                {
                    if (arguments.Length != 0 || match.Groups["arguments"].Success)
                        return Error(lineNumber, "END takes no arguments");
                    if (message is null)
                        return Error(lineNumber, "END without MESSAGE or RESULT");
                    if (repeat is not null)
                        return Error(lineNumber, $"END inside REPEAT({repeat.Value.Name}); end it with END_REPEAT first");

                    MessageDefinition definition = new(message.Value.Name, message.Value.Code, message.Value.Kind, [.. message.Value.Items]);
                    if (definition.MaxValueCount > MAX_VALUES)
                        return Error(lineNumber, $"{definition} can hold {definition.MaxValueCount} values, more than {MAX_VALUES}");

                    if (definition.Kind == MessageKind.Result)
                        results.Add(definition.Name, definition);
                    else
                        messages.Add(definition.Name, definition);
                    message = null;
                    break;
                }
                case "ENUM":
                {
                    if (!HasArguments(arguments, 1, out string? countError))
                        return Error(lineNumber, $"ENUM {countError}");
                    if (message is not null)
                        return Error(lineNumber, $"ENUM inside {message.Value.Name}");
                    if (!IsIdentifier(arguments[0]) || IsUnitName(arguments[0]))
                        return Error(lineNumber, $"'{arguments[0]}' isn't a valid enum name");
                    if (enums.ContainsKey(arguments[0]))
                        return Error(lineNumber, $"enum {arguments[0]} is defined twice");

                    currentEnum = (arguments[0], []);
                    break;
                }
                case "VALUE":
                {
                    if (!HasArguments(arguments, 2, out string? countError))
                        return Error(lineNumber, $"VALUE {countError}");
                    if (currentEnum is null)
                        return Error(lineNumber, "VALUE outside an ENUM");
                    if (!IsIdentifier(arguments[0]))
                        return Error(lineNumber, $"'{arguments[0]}' isn't a valid value name");
                    if (!byte.TryParse(arguments[1], out byte number))
                        return Error(lineNumber, $"value '{arguments[1]}' must be a number from 0 to 255");
                    if (currentEnum.Value.Values.ContainsKey(arguments[0]) || currentEnum.Value.Values.ContainsValue(number))
                        return Error(lineNumber, $"ENUM({currentEnum.Value.Name}) repeats the name {arguments[0]} or the number {number}");

                    currentEnum.Value.Values.Add(arguments[0], number);
                    break;
                }
                case "END_ENUM":
                {
                    if (arguments.Length != 0 || match.Groups["arguments"].Success)
                        return Error(lineNumber, "END_ENUM takes no arguments");
                    if (currentEnum is null)
                        return Error(lineNumber, "END_ENUM without ENUM");
                    if (currentEnum.Value.Values.Count == 0)
                        return Error(lineNumber, $"ENUM({currentEnum.Value.Name}) has no values");

                    enums.Add(currentEnum.Value.Name, new SchemaEnum(currentEnum.Value.Name, currentEnum.Value.Values.ToImmutableDictionary()));
                    currentEnum = null;
                    break;
                }
                default:
                    return Error(lineNumber, $"unknown macro {macro}");
            }
        }

        if (message is not null)
            return new FormatException($"protocol.def: {message.Value.Name} has no END.");
        if (currentEnum is not null)
            return new FormatException($"protocol.def: ENUM({currentEnum.Value.Name}) has no END_ENUM.");

        return new SchemaDefinition(messages.ToImmutableDictionary(), results.ToImmutableDictionary(), enums.ToImmutableDictionary(), 0);
    }

    /// <summary>
    /// Parses the arguments of a <c>FIELD</c> line.
    /// </summary>
    /// <param name="arguments">Name, type, scale and unit.</param>
    /// <param name="enums">The enums defined so far.</param>
    /// <returns>The field, or an error describing the problem.</returns>
    private static Result<FieldDefinition> ParseField(string[] arguments, IReadOnlyDictionary<string, SchemaEnum> enums)
    {
        string name = arguments[0];
        if (!IsIdentifier(name))
            return new FormatException($"'{name}' isn't a valid field name");

        FieldType? type = arguments[1] switch
        {
            "U8" => FieldType.U8,
            "U16" => FieldType.U16,
            "U32" => FieldType.U32,
            "U64" => FieldType.U64,
            "VLQ" => FieldType.Vlq,
            "SVLQ" => FieldType.Svlq,
            "F32" => FieldType.F32,
            "BOOL" => FieldType.Bool,
            "TEXT" => FieldType.Text,
            "BYTES" => FieldType.Bytes,
            _ => null,
        };
        if (type is null)
            return new FormatException($"field {name}: unknown type '{arguments[1]}'");

        if (!ulong.TryParse(arguments[2], out ulong scale) || scale == 0 || scale > uint.MaxValue)
            return new FormatException($"field {name}: scale '{arguments[2]}' must be a whole number from 1 to {uint.MaxValue}");

        FieldUnit? unit = arguments[3] switch
        {
            "NONE" => FieldUnit.None,
            "TICKS" => FieldUnit.Ticks,
            "KELVIN" => FieldUnit.Kelvin,
            "KELVIN_DELTA" => FieldUnit.KelvinDelta,
            "SECOND" => FieldUnit.Second,
            "ACTUATOR_DISTANCE" => FieldUnit.ActuatorDistance,
            "ACTUATOR_SPEED" => FieldUnit.ActuatorSpeed,
            _ => enums.ContainsKey(arguments[3]) ? FieldUnit.Enum : null,
        };
        if (unit is null)
            return new FormatException($"field {name}: '{arguments[3]}' is neither a unit nor an ENUM defined above");

        bool isInteger = type is FieldType.U8 or FieldType.U16 or FieldType.U32 or FieldType.U64 or FieldType.Vlq or FieldType.Svlq;
        if (type is FieldType.Bool or FieldType.Text or FieldType.Bytes && (unit != FieldUnit.None || scale != 1))
            return new FormatException($"field {name}: {arguments[1]} fields must have scale 1 and unit NONE");
        if (unit is FieldUnit.Enum or FieldUnit.Ticks && (!isInteger || scale != 1))
            return new FormatException($"field {name}: {arguments[3]} fields must be integers with scale 1");

        return new FieldDefinition(name, type.Value, scale, unit.Value, unit == FieldUnit.Enum ? enums[arguments[3]] : null);
    }

    /// <summary>
    /// Checks a macro's argument count.
    /// </summary>
    /// <param name="arguments">The arguments.</param>
    /// <param name="count">The number expected.</param>
    /// <param name="error">A description of the problem, if the count is wrong.</param>
    /// <returns>True if the count is right.</returns>
    private static bool HasArguments(string[] arguments, int count, out string? error)
    {
        error = arguments.Length == count && arguments.All(argument => argument.Length > 0)
            ? null
            : $"takes {count} arguments but has {arguments.Count(argument => argument.Length > 0)}";
        return error is null;
    }

    /// <summary>
    /// Checks for a C identifier.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <returns>True if it is one.</returns>
    private static bool IsIdentifier(string text) => Identifier().IsMatch(text);

    /// <summary>
    /// Checks whether a name is one of the built-in units, which an enum mustn't reuse.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <returns>True if it is a unit name.</returns>
    private static bool IsUnitName(string name) =>
        name is "NONE" or "TICKS" or "KELVIN" or "KELVIN_DELTA" or "SECOND" or "ACTUATOR_DISTANCE" or "ACTUATOR_SPEED";

    /// <summary>
    /// Builds a parse error.
    /// </summary>
    /// <param name="lineNumber">The line, counted from 1.</param>
    /// <param name="message">What is wrong.</param>
    /// <returns>The error.</returns>
    private static Result<SchemaDefinition> Error(int lineNumber, string message) =>
        new FormatException($"protocol.def line {lineNumber}: {message}.");
}
