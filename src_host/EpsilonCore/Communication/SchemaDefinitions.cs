using System.Collections.Immutable;

namespace EpsilonCore.Communication;

/// <summary>
/// Who sends a message and how the board treats it (the third argument of <c>MESSAGE</c> in <c>protocol.def</c>).
/// </summary>
public enum MessageKind
{
    /// <summary>Host to board, stored in the board's command buffer and run in order.</summary>
    Queued,

    /// <summary>Host to board, acted on as soon as it arrives.</summary>
    Immediate,

    /// <summary>Board to host.</summary>
    FromBoard,

    /// <summary>The command-specific data of a <c>COMMAND_RESULT</c> (a <c>RESULT</c> block).</summary>
    Result,
}

/// <summary>
/// How a field is written on the wire.
/// </summary>
public enum FieldType
{
    /// <summary>1 byte.</summary>
    U8,

    /// <summary>2 bytes, little endian.</summary>
    U16,

    /// <summary>4 bytes, little endian.</summary>
    U32,

    /// <summary>8 bytes, little endian.</summary>
    U64,

    /// <summary>Unsigned VLQ (LEB128), see <see cref="Communication.Vlq"/>.</summary>
    Vlq,

    /// <summary>Signed VLQ (zigzag, then LEB128), see <see cref="Communication.Vlq"/>.</summary>
    Svlq,

    /// <summary>IEEE 754 float, little endian.</summary>
    F32,

    /// <summary>1 byte, 0 or 1.</summary>
    Bool,

    /// <summary>VLQ length, then UTF-8 bytes.</summary>
    Text,

    /// <summary>VLQ length, then bytes.</summary>
    Bytes,
}

/// <summary>
/// What a field's value means. The value on the wire is the value in this unit times the field's scale, rounded.
/// The unit also says which C# value <see cref="CommunicationSchema.Encode(string, SchemaValue[])"/> accepts for the field.
/// </summary>
public enum FieldUnit
{
    /// <summary>A plain number, id or flag. Accepts integers, floats and bools.</summary>
    None,

    /// <summary>Board clock ticks. Accepts integers.</summary>
    Ticks,

    /// <summary>A temperature in kelvin. Accepts a <see cref="UnitsNet.Temperature"/>.</summary>
    Kelvin,

    /// <summary>A temperature difference in kelvin. Accepts a <see cref="UnitsNet.TemperatureDelta"/>.</summary>
    KelvinDelta,

    /// <summary>A duration in seconds. Accepts a <see cref="UnitsNet.Duration"/>.</summary>
    Second,

    /// <summary>Metres for linear actuators, radians for rotational ones. Accepts a <see cref="UnitsNet.Length"/>
    /// or an <see cref="UnitsNet.Angle"/>.</summary>
    ActuatorDistance,

    /// <summary>Metres or radians per second. Accepts a <see cref="UnitsNet.Speed"/> or a
    /// <see cref="UnitsNet.RotationalSpeed"/>.</summary>
    ActuatorSpeed,

    /// <summary>One of the values of the field's <see cref="FieldDefinition.Enum"/>. Accepts integers and C# enums.</summary>
    Enum,
}

/// <summary>
/// An <c>ENUM</c> block of <c>protocol.def</c>: fixed numbers for a field's values.
/// </summary>
/// <param name="Name">The enum's name, such as <c>RUN_STATE</c>.</param>
/// <param name="Values">Each value's name and number.</param>
public sealed record SchemaEnum(string Name, ImmutableDictionary<string, byte> Values)
{
    /// <summary>
    /// Finds the name of a number.
    /// </summary>
    /// <param name="number">The number.</param>
    /// <returns>The value's name, or null if no value has that number.</returns>
    public string? NameOf(ulong number) =>
        Values.FirstOrDefault(pair => pair.Value == number).Key;
}

/// <summary>
/// One item of a message: a <see cref="FieldDefinition"/> or a <see cref="RepeatDefinition"/>.
/// </summary>
/// <param name="Name">The item's name.</param>
public abstract record SchemaItem(string Name);

/// <summary>
/// A <c>FIELD(name, type, scale, unit)</c> line of <c>protocol.def</c>.
/// </summary>
/// <param name="Name">The field's name.</param>
/// <param name="Type">How it is written on the wire.</param>
/// <param name="Scale">The value on the wire is the value in <paramref name="Unit"/> times this, rounded.</param>
/// <param name="Unit">What the value means.</param>
/// <param name="Enum">The enum, if <paramref name="Unit"/> is <see cref="FieldUnit.Enum"/>.</param>
public sealed record FieldDefinition(string Name, FieldType Type, ulong Scale, FieldUnit Unit, SchemaEnum? Enum = null)
    : SchemaItem(Name);

/// <summary>
/// A <c>REPEAT(name, max)</c> ... <c>END_REPEAT</c> block of <c>protocol.def</c>: a VLQ entry count, then the
/// fields for each entry.
/// </summary>
/// <param name="Name">The block's name.</param>
/// <param name="Max">The most entries.</param>
/// <param name="Fields">The fields of each entry.</param>
public sealed record RepeatDefinition(string Name, int Max, ImmutableArray<FieldDefinition> Fields) : SchemaItem(Name);

/// <summary>
/// A <c>MESSAGE</c> or <c>RESULT</c> block of <c>protocol.def</c>.
/// </summary>
/// <param name="Name">The message's name; for a <see cref="MessageKind.Result"/>, the command's name.</param>
/// <param name="Code">The message code; for a <see cref="MessageKind.Result"/>, the command's code.</param>
/// <param name="Kind">Who sends it.</param>
/// <param name="Items">Its fields and repeats, in order.</param>
public sealed record MessageDefinition(string Name, byte Code, MessageKind Kind, ImmutableArray<SchemaItem> Items)
{
    /// <summary>
    /// The most values the message can hold (every repeat at its maximum, each repeat's count counted as one).
    /// </summary>
    public int MaxValueCount => Items.Sum(item => item switch
    {
        RepeatDefinition repeat => 1 + (repeat.Max * repeat.Fields.Length),
        _ => 1,
    });

    /// <inheritdoc/>
    public override string ToString() => Kind == MessageKind.Result ? $"{Name} result" : Name;
}

/// <summary>
/// The whole of <c>protocol.def</c>, as parsed by <see cref="CommunicationSchema.Parse"/>.
/// </summary>
/// <param name="Messages">Every <c>MESSAGE</c>, by name.</param>
/// <param name="Results">Every <c>RESULT</c>, by command name.</param>
/// <param name="Enums">Every <c>ENUM</c>, by name.</param>
/// <param name="Hash">The schema hash: the first 4 bytes, big endian, of the SHA-256 of the file's bytes with
/// every <c>'\r'</c> removed. The firmware is built with the same hash.</param>
public sealed record SchemaDefinition(
    ImmutableDictionary<string, MessageDefinition> Messages,
    ImmutableDictionary<string, MessageDefinition> Results,
    ImmutableDictionary<string, SchemaEnum> Enums,
    uint Hash)
{
    /// <summary>
    /// Every <c>MESSAGE</c>, by code.
    /// </summary>
    public ImmutableDictionary<byte, MessageDefinition> MessagesByCode { get; } =
        Messages.Values.ToImmutableDictionary(message => message.Code);

    /// <summary>
    /// Every <c>RESULT</c>, by its command's code.
    /// </summary>
    public ImmutableDictionary<byte, MessageDefinition> ResultsByCode { get; } =
        Results.Values.ToImmutableDictionary(result => result.Code);
}
