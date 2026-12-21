using GenericHelpers;
using System.Collections.Immutable;
using System.Text;

namespace EpsilonProtocol;

/// <summary>
/// The message schema shared with the firmware: <c>src_mcu/protocol.def</c>, embedded in EpsilonProtocol as
/// <see cref="PROTOCOL_DEFINITION_RESOURCE"/>. Turns values into message bytes and back, checking every
/// value against its field, and describes messages for logs. One schema serves every board.
/// It is parsed once, on first use; EpsilonCore's engine calls <see cref="Load"/> so a broken file stops it from
/// starting.
/// </summary>
public static class CommunicationSchema
{
    /// <summary>
    /// Name of the embedded resource holding <c>src_mcu/protocol.def</c>, the message definitions shared with the
    /// MCU firmware.
    /// </summary>
    public const string PROTOCOL_DEFINITION_RESOURCE = "EpsilonProtocol.protocol.def";

    /// <summary>
    /// The embedded schema, parsed on first use.
    /// </summary>
    private static readonly Lazy<Result<SchemaDefinition>> embedded = new(LoadEmbedded, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// The embedded schema, or the error that stopped it loading.
    /// </summary>
    public static Result<SchemaDefinition> Definition => embedded.Value;

    /// <summary>
    /// Parses the embedded <c>protocol.def</c> if it hasn't been parsed yet.
    /// </summary>
    /// <returns>Success, or the error that stopped it loading (a missing resource or a malformed file).</returns>
    public static Result Load() => embedded.Value.IsSuccess ? Result.Success : embedded.Value.Exception!;

    /// <summary>
    /// Parses a schema file. Used by <see cref="Load"/> and by tests of the format.
    /// </summary>
    /// <param name="fileBytes">The file's bytes (UTF-8).</param>
    /// <returns>The schema, or an error naming the first problem and its line.</returns>
    public static Result<SchemaDefinition> Parse(byte[] fileBytes) => SchemaParser.Parse(fileBytes);

    /// <summary>
    /// Encodes a message: its code, then its fields.
    /// </summary>
    /// <param name="messageName">The message's name in <c>protocol.def</c>, such as <c>WAIT_FOR_TEMP</c>.</param>
    /// <param name="values">Its values in schema order; a REPEAT as one <see cref="SchemaValue.Group"/>.</param>
    /// <returns>The message's bytes, or an error if the message is unknown or the values don't match its fields
    /// (count, kind, unit or range).</returns>
    public static Result<byte[]> Encode(string messageName, params SchemaValue[] values)
    {
        Result<MessageDefinition> definition = FindMessage(messageName);
        if (definition.IsError)
            return definition.Exception!;

        return Encode(definition.Value!, values);
    }

    /// <summary>
    /// Encodes a message of any schema (see <see cref="Encode(string, SchemaValue[])"/>).
    /// </summary>
    /// <param name="definition">The message.</param>
    /// <param name="values">Its values in schema order.</param>
    /// <returns>The message's bytes (code first, unless it is a <see cref="MessageKind.Result"/>), or an error.</returns>
    public static Result<byte[]> Encode(MessageDefinition definition, IReadOnlyList<SchemaValue> values)
    {
        Result<ImmutableArray<RawValue>> raw = SchemaCodec.ToRawValues(definition, values);
        if (raw.IsError)
            return raw.Exception!;

        return EncodeRaw(definition, raw.Value);
    }

    /// <summary>
    /// Encodes a message from values already in wire units.
    /// </summary>
    /// <param name="definition">The message.</param>
    /// <param name="values">The raw values in schema order; a REPEAT as its count, then each entry's fields.</param>
    /// <returns>The message's bytes (code first, unless it is a <see cref="MessageKind.Result"/>), or an error.</returns>
    public static Result<byte[]> EncodeRaw(MessageDefinition definition, IReadOnlyList<RawValue> values)
    {
        List<byte> output = [];
        if (definition.Kind != MessageKind.Result)
            output.Add(definition.Code);

        Result written = SchemaCodec.WriteFields(definition, values, output);
        if (written.IsError)
            return written.Exception!;

        return output.ToArray();
    }

    /// <summary>
    /// Encodes a queued command's <c>COMMAND_RESULT</c> data (its fields only, no code).
    /// </summary>
    /// <param name="commandName">The command's message name, such as <c>MOVE_INTO_ENDSTOPS</c>.</param>
    /// <param name="values">The values in schema order.</param>
    /// <returns>The data, or an error.</returns>
    public static Result<byte[]> EncodeResult(string commandName, params SchemaValue[] values)
    {
        Result<SchemaDefinition> schema = Definition;
        if (schema.IsError)
            return schema.Exception!;
        if (!schema.Value!.Results.TryGetValue(commandName, out MessageDefinition? definition))
            return new ArgumentException($"protocol.def has no RESULT({commandName}).");

        return Encode(definition, values);
    }

    /// <summary>
    /// Decodes one message from the start of the bytes. Messages have no length prefix: the schema says where each
    /// one ends, given in <see cref="DecodedMessage.Length"/>.
    /// </summary>
    /// <param name="bytes">The bytes, starting with a message code.</param>
    /// <returns>The message, or an error if its code is unknown, the bytes end early or a value is invalid.</returns>
    public static Result<DecodedMessage> Decode(ReadOnlySpan<byte> bytes)
    {
        Result<SchemaDefinition> schema = Definition;
        if (schema.IsError)
            return schema.Exception!;

        return Decode(schema.Value!, bytes);
    }

    /// <summary>
    /// Decodes one message of any schema (see <see cref="Decode(ReadOnlySpan{byte})"/>).
    /// </summary>
    /// <param name="schema">The schema.</param>
    /// <param name="bytes">The bytes, starting with a message code.</param>
    /// <returns>The message, or an error.</returns>
    public static Result<DecodedMessage> Decode(SchemaDefinition schema, ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return new FormatException("There are no bytes to decode.");
        if (!schema.MessagesByCode.TryGetValue(bytes[0], out MessageDefinition? definition))
            return new FormatException($"No message has code {bytes[0]}.");

        int position = 1;
        Result<ImmutableArray<RawValue>> values = SchemaCodec.ReadFields(definition, bytes, ref position);
        if (values.IsError)
            return values.Exception!;

        return new DecodedMessage(definition, values.Value, position);
    }

    /// <summary>
    /// Decodes a queued command's <c>COMMAND_RESULT</c> data.
    /// </summary>
    /// <param name="commandName">The command's message name, such as <c>MOVE_INTO_ENDSTOPS</c>.</param>
    /// <param name="data">The data.</param>
    /// <returns>The values, or an error.</returns>
    public static Result<DecodedMessage> DecodeResult(string commandName, ReadOnlySpan<byte> data)
    {
        Result<SchemaDefinition> schema = Definition;
        if (schema.IsError)
            return schema.Exception!;
        if (!schema.Value!.Results.TryGetValue(commandName, out MessageDefinition? definition))
            return new ArgumentException($"protocol.def has no RESULT({commandName}).");

        int position = 0;
        Result<ImmutableArray<RawValue>> values = SchemaCodec.ReadFields(definition, data, ref position);
        if (values.IsError)
            return values.Exception!;

        return new DecodedMessage(definition, values.Value, position);
    }

    /// <summary>
    /// Describes every message in the bytes for logs, one per line (see <see cref="DecodedMessage.ToString"/>).
    /// If a message can't be decoded, the error and the remaining bytes in hex end the description.
    /// </summary>
    /// <param name="bytes">One or more messages, back to back.</param>
    /// <returns>The description.</returns>
    public static string Describe(ReadOnlySpan<byte> bytes)
    {
        StringBuilder text = new();
        int position = 0;
        while (position < bytes.Length)
        {
            if (text.Length > 0)
                text.AppendLine();

            Result<DecodedMessage> message = Decode(bytes[position..]);
            if (message.IsError)
            {
                text.Append($"<{message.Exception!.Message}> {Convert.ToHexString(bytes[position..])}");
                break;
            }

            text.Append(message.Value);
            position += message.Value!.Length;
        }

        return text.ToString();
    }

    /// <summary>
    /// Finds a message of the embedded schema by name.
    /// </summary>
    /// <param name="messageName">The message's name.</param>
    /// <returns>Its definition, or an error if the schema didn't load or has no such message.</returns>
    public static Result<MessageDefinition> FindMessage(string messageName)
    {
        Result<SchemaDefinition> schema = Definition;
        if (schema.IsError)
            return schema.Exception!;
        if (!schema.Value!.Messages.TryGetValue(messageName, out MessageDefinition? definition))
            return new ArgumentException($"protocol.def has no message {messageName}.");

        return definition;
    }

    /// <summary>
    /// Reads and parses the embedded <c>protocol.def</c>.
    /// </summary>
    /// <returns>The schema, or an error.</returns>
    private static Result<SchemaDefinition> LoadEmbedded()
    {
        using Stream? stream = typeof(CommunicationSchema).Assembly.GetManifestResourceStream(PROTOCOL_DEFINITION_RESOURCE);
        if (stream is null)
            return new InvalidOperationException($"EpsilonProtocol doesn't contain the resource {PROTOCOL_DEFINITION_RESOURCE} (src_mcu/protocol.def).");

        using MemoryStream bytes = new();
        stream.CopyTo(bytes);
        return SchemaParser.Parse(bytes.ToArray());
    }
}
