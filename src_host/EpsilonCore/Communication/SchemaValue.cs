using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Communication;

/// <summary>
/// What a <see cref="SchemaValue"/> holds.
/// </summary>
public enum SchemaValueKind
{
    /// <summary>An unsigned integer.</summary>
    Unsigned,

    /// <summary>A signed integer.</summary>
    Signed,

    /// <summary>A floating point number.</summary>
    Float,

    /// <summary>A bool.</summary>
    Bool,

    /// <summary>A string.</summary>
    Text,

    /// <summary>A byte array.</summary>
    Bytes,

    /// <summary>A <see cref="UnitsNet.Temperature"/>, stored in kelvin.</summary>
    Temperature,

    /// <summary>A <see cref="UnitsNet.TemperatureDelta"/>, stored in kelvin.</summary>
    TemperatureDelta,

    /// <summary>A <see cref="UnitsNet.Duration"/>, stored in seconds.</summary>
    Duration,

    /// <summary>A <see cref="UnitsNet.Length"/>, stored in metres.</summary>
    Length,

    /// <summary>An <see cref="UnitsNet.Angle"/>, stored in radians.</summary>
    Angle,

    /// <summary>A <see cref="UnitsNet.Speed"/>, stored in metres per second.</summary>
    Speed,

    /// <summary>A <see cref="UnitsNet.RotationalSpeed"/>, stored in radians per second.</summary>
    RotationalSpeed,

    /// <summary>The entries of a <see cref="RepeatDefinition"/>.</summary>
    Group,
}

/// <summary>
/// A value passed to <see cref="CommunicationSchema.Encode(string, SchemaValue[])"/>. Implicit conversions let commands pass integers,
/// floats, bools, strings, byte arrays and UnitsNet quantities directly; the encoder checks each against its field's
/// type and unit, so passing a <see cref="UnitsNet.Duration"/> where a <see cref="UnitsNet.Temperature"/> belongs is
/// an error rather than a wrong number on the wire.
/// </summary>
public readonly struct SchemaValue
{
    /// <summary>
    /// Creates a value.
    /// </summary>
    /// <param name="kind">What it holds.</param>
    /// <param name="integer">The bits of an integer or bool.</param>
    /// <param name="number">A float, or a quantity in SI units.</param>
    /// <param name="reference">A string, byte array or group.</param>
    private SchemaValue(SchemaValueKind kind, ulong integer = 0, double number = 0, object? reference = null)
    {
        Kind = kind;
        Integer = integer;
        Number = number;
        Reference = reference;
    }

    /// <summary>
    /// What the value holds.
    /// </summary>
    public SchemaValueKind Kind { get; }

    /// <summary>
    /// An unsigned integer, the two's complement bits of a signed one, or 0/1 for a bool.
    /// </summary>
    public ulong Integer { get; }

    /// <summary>
    /// A float, or a quantity in SI units (kelvin, seconds, metres, radians, per second).
    /// </summary>
    public double Number { get; }

    /// <summary>
    /// A string, a byte array, or the entries of a group.
    /// </summary>
    public object? Reference { get; }

    /// <summary>
    /// The value as a signed integer, for <see cref="SchemaValueKind.Signed"/>.
    /// </summary>
    public long Signed => (long)Integer;

    /// <summary>
    /// True for the UnitsNet quantity kinds.
    /// </summary>
    public bool IsQuantity => Kind is >= SchemaValueKind.Temperature and <= SchemaValueKind.RotationalSpeed;

    /// <summary>
    /// The entries of a <see cref="SchemaValueKind.Group"/> value, in order, each with its fields' values.
    /// </summary>
    public ImmutableArray<ImmutableArray<SchemaValue>> Entries =>
        Reference as ImmutableArray<ImmutableArray<SchemaValue>>? ?? [];

    /// <summary>
    /// Creates the value of a <c>REPEAT</c>: one array of field values per entry.
    /// </summary>
    /// <param name="entries">The entries.</param>
    /// <returns>The value.</returns>
    public static SchemaValue Group(IEnumerable<IEnumerable<SchemaValue>> entries) =>
        new(SchemaValueKind.Group, reference: entries.Select(entry => entry.ToImmutableArray()).ToImmutableArray());

    /// <summary>
    /// Creates a value from a C# enum, for a field whose unit is a <c>protocol.def</c> ENUM.
    /// </summary>
    /// <param name="value">The enum value; its number is sent.</param>
    /// <returns>The value.</returns>
    public static SchemaValue FromEnum(Enum value) => Convert.ToInt64(value) is long number && number < 0
        ? new(SchemaValueKind.Signed, (ulong)number)
        : new(SchemaValueKind.Unsigned, Convert.ToUInt64(value));

    /// <summary>Converts a <see cref="byte"/>.</summary>
    /// <param name="value">The value.</param>
    public static implicit operator SchemaValue(byte value) => new(SchemaValueKind.Unsigned, value);

    /// <summary>Converts a <see cref="ushort"/>.</summary>
    /// <param name="value">The value.</param>
    public static implicit operator SchemaValue(ushort value) => new(SchemaValueKind.Unsigned, value);

    /// <summary>Converts a <see cref="uint"/>.</summary>
    /// <param name="value">The value.</param>
    public static implicit operator SchemaValue(uint value) => new(SchemaValueKind.Unsigned, value);

    /// <summary>Converts a <see cref="ulong"/>.</summary>
    /// <param name="value">The value.</param>
    public static implicit operator SchemaValue(ulong value) => new(SchemaValueKind.Unsigned, value);

    /// <summary>Converts an <see cref="int"/>.</summary>
    /// <param name="value">The value.</param>
    public static implicit operator SchemaValue(int value) => new(SchemaValueKind.Signed, (ulong)(long)value);

    /// <summary>Converts a <see cref="long"/>.</summary>
    /// <param name="value">The value.</param>
    public static implicit operator SchemaValue(long value) => new(SchemaValueKind.Signed, (ulong)value);

    /// <summary>Converts a <see cref="bool"/>.</summary>
    /// <param name="value">The value.</param>
    public static implicit operator SchemaValue(bool value) => new(SchemaValueKind.Bool, value ? 1ul : 0ul);

    /// <summary>Converts a <see cref="float"/>.</summary>
    /// <param name="value">The value.</param>
    public static implicit operator SchemaValue(float value) => new(SchemaValueKind.Float, number: value);

    /// <summary>Converts a <see cref="double"/>.</summary>
    /// <param name="value">The value.</param>
    public static implicit operator SchemaValue(double value) => new(SchemaValueKind.Float, number: value);

    /// <summary>Converts a <see cref="string"/>, sent as UTF-8.</summary>
    /// <param name="value">The value.</param>
    public static implicit operator SchemaValue(string value) => new(SchemaValueKind.Text, reference: value);

    /// <summary>Converts a byte array.</summary>
    /// <param name="value">The value.</param>
    public static implicit operator SchemaValue(byte[] value) => new(SchemaValueKind.Bytes, reference: value);

    /// <summary>Converts a <see cref="UnitsNet.Temperature"/>.</summary>
    /// <param name="value">The value.</param>
    public static implicit operator SchemaValue(Temperature value) => new(SchemaValueKind.Temperature, number: value.Kelvins);

    /// <summary>Converts a <see cref="UnitsNet.TemperatureDelta"/>.</summary>
    /// <param name="value">The value.</param>
    public static implicit operator SchemaValue(TemperatureDelta value) => new(SchemaValueKind.TemperatureDelta, number: value.Kelvins);

    /// <summary>Converts a <see cref="UnitsNet.Duration"/>.</summary>
    /// <param name="value">The value.</param>
    public static implicit operator SchemaValue(Duration value) => new(SchemaValueKind.Duration, number: value.Seconds);

    /// <summary>Converts a <see cref="UnitsNet.Length"/>.</summary>
    /// <param name="value">The value.</param>
    public static implicit operator SchemaValue(Length value) => new(SchemaValueKind.Length, number: value.Meters);

    /// <summary>Converts an <see cref="UnitsNet.Angle"/>.</summary>
    /// <param name="value">The value.</param>
    public static implicit operator SchemaValue(Angle value) => new(SchemaValueKind.Angle, number: value.Radians);

    /// <summary>Converts a <see cref="UnitsNet.Speed"/>.</summary>
    /// <param name="value">The value.</param>
    public static implicit operator SchemaValue(Speed value) => new(SchemaValueKind.Speed, number: value.MetersPerSecond);

    /// <summary>Converts a <see cref="UnitsNet.RotationalSpeed"/>.</summary>
    /// <param name="value">The value.</param>
    public static implicit operator SchemaValue(RotationalSpeed value) =>
        new(SchemaValueKind.RotationalSpeed, number: value.RadiansPerSecond);

    /// <inheritdoc/>
    public override string ToString() => Kind switch
    {
        SchemaValueKind.Unsigned => Integer.ToString(),
        SchemaValueKind.Signed => Signed.ToString(),
        SchemaValueKind.Bool => (Integer != 0).ToString(),
        SchemaValueKind.Text => $"\"{Reference}\"",
        SchemaValueKind.Bytes => Convert.ToHexString((byte[])Reference!),
        SchemaValueKind.Group => $"[{Entries.Length} entries]",
        _ => $"{Number} ({Kind})",
    };
}
