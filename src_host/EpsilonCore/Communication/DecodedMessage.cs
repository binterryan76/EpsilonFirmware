using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace EpsilonCore.Communication;

/// <summary>
/// One message value in wire units, as the C++ <c>epsilon::protocol::RawValue</c>: integers as their bits (signed
/// ones as two's complement), F32 as the float's bit pattern, BOOL as 0 or 1, TEXT and BYTES as their bytes, and a
/// REPEAT as its entry count followed by each entry's fields.
/// </summary>
/// <param name="Bits">The integer, float or bool bits, or a REPEAT's entry count.</param>
/// <param name="Data">TEXT and BYTES: the bytes; otherwise empty.</param>
public readonly record struct RawValue(ulong Bits, ImmutableArray<byte> Data)
{
    /// <summary>
    /// Creates a value without bytes.
    /// </summary>
    /// <param name="bits">The bits.</param>
    public RawValue(ulong bits) : this(bits, [])
    {
    }

    /// <summary>
    /// True if both values have the same bits and bytes.
    /// </summary>
    /// <param name="other">The other value.</param>
    /// <returns>True if they are equal.</returns>
    public bool Equals(RawValue other) =>
        Bits == other.Bits && Data.AsSpan().SequenceEqual(other.Data.AsSpan());

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Bits, Data.Length);
}

/// <summary>
/// A message decoded with <see cref="CommunicationSchema.Decode(ReadOnlySpan{byte})"/> or <see cref="CommunicationSchema.DecodeResult"/>.
/// </summary>
/// <param name="Definition">The message's definition.</param>
/// <param name="Values">Its values in schema order, in wire units; a REPEAT as its count, then each entry's fields.</param>
/// <param name="Length">The number of bytes it took.</param>
public sealed record DecodedMessage(MessageDefinition Definition, ImmutableArray<RawValue> Values, int Length)
{
    /// <summary>
    /// Gets a field's raw value by name. Only fields outside a REPEAT; use <see cref="Entries"/> for those.
    /// </summary>
    /// <param name="fieldName">The field's name in <c>protocol.def</c>.</param>
    /// <returns>The value.</returns>
    /// <exception cref="KeyNotFoundException">The message has no such field outside a REPEAT.</exception>
    public RawValue this[string fieldName] => Values[IndexOf(fieldName)];

    /// <summary>
    /// Gets a numeric field in SI units (kelvin, seconds, metres or radians), or as a plain number: the wire value
    /// divided by the field's scale; signed for SVLQ, the float for F32.
    /// </summary>
    /// <param name="fieldName">The field's name in <c>protocol.def</c>.</param>
    /// <returns>The value.</returns>
    /// <exception cref="KeyNotFoundException">The message has no such field outside a REPEAT.</exception>
    public double Number(string fieldName)
    {
        int index = IndexOf(fieldName);
        FieldDefinition field = (FieldDefinition)Definition.Items.First(item => item.Name == fieldName);
        ulong bits = Values[index].Bits;
        double number = field.Type switch
        {
            FieldType.F32 => BitConverter.UInt32BitsToSingle((uint)bits),
            FieldType.Svlq => (long)bits,
            _ => bits,
        };
        return number / field.Scale;
    }

    /// <summary>
    /// Gets a TEXT field.
    /// </summary>
    /// <param name="fieldName">The field's name in <c>protocol.def</c>.</param>
    /// <returns>The text.</returns>
    /// <exception cref="KeyNotFoundException">The message has no such field outside a REPEAT.</exception>
    public string Text(string fieldName) => Encoding.UTF8.GetString(this[fieldName].Data.AsSpan());

    /// <summary>
    /// Gets a REPEAT's entries, each as its fields' raw values in schema order.
    /// </summary>
    /// <param name="repeatName">The REPEAT's name in <c>protocol.def</c>.</param>
    /// <returns>The entries.</returns>
    /// <exception cref="KeyNotFoundException">The message has no such REPEAT.</exception>
    public IReadOnlyList<ImmutableArray<RawValue>> Entries(string repeatName)
    {
        int next = 0;
        foreach (SchemaItem item in Definition.Items)
        {
            if (item is FieldDefinition)
            {
                next++;
                continue;
            }

            RepeatDefinition repeat = (RepeatDefinition)item;
            int count = (int)Values[next++].Bits;
            if (item.Name == repeatName)
                return [.. Enumerable.Range(0, count).Select(entry => Values.Slice(next + (entry * repeat.Fields.Length), repeat.Fields.Length))];
            next += count * repeat.Fields.Length;
        }
        throw new KeyNotFoundException($"{Definition} has no REPEAT called {repeatName}.");
    }

    /// <summary>
    /// Describes the message for logs: its name, then each field's name and value in its unit, such as
    /// <c>WAIT_FOR_TEMP(thermometer_pin=3, min_temp=473.15 K, max_temp=483.15 K, timeout=60 s)</c>.
    /// </summary>
    /// <returns>The description.</returns>
    public override string ToString()
    {
        StringBuilder text = new(Definition.ToString());
        text.Append('(');
        int next = 0;
        bool first = true;
        foreach (SchemaItem item in Definition.Items)
        {
            if (!first)
                text.Append(", ");
            first = false;
            text.Append(item.Name).Append('=');

            if (item is FieldDefinition field)
            {
                text.Append(Describe(field, Values[next++]));
                continue;
            }

            RepeatDefinition repeat = (RepeatDefinition)item;
            ulong count = Values[next++].Bits;
            text.Append('[');
            for (ulong entry = 0; entry < count; entry++)
            {
                if (entry > 0)
                    text.Append(", ");
                text.Append('{');
                text.AppendJoin(", ", repeat.Fields.Select(entryField => $"{entryField.Name}={Describe(entryField, Values[next++])}"));
                text.Append('}');
            }
            text.Append(']');
        }

        return text.Append(')').ToString();
    }

    /// <summary>
    /// Finds where a field outside any REPEAT is in <see cref="Values"/>.
    /// </summary>
    /// <param name="fieldName">The field's name.</param>
    /// <returns>Its index.</returns>
    /// <exception cref="KeyNotFoundException">The message has no such field outside a REPEAT.</exception>
    private int IndexOf(string fieldName)
    {
        int next = 0;
        foreach (SchemaItem item in Definition.Items)
        {
            if (item is FieldDefinition)
            {
                if (item.Name == fieldName)
                    return next;
                next++;
                continue;
            }
            int count = (int)Values[next++].Bits;
            next += count * ((RepeatDefinition)item).Fields.Length;
        }
        throw new KeyNotFoundException($"{Definition} has no field called {fieldName}.");
    }

    /// <summary>
    /// Describes one value in its field's unit.
    /// </summary>
    /// <param name="field">The field.</param>
    /// <param name="value">The value.</param>
    /// <returns>The description.</returns>
    private static string Describe(FieldDefinition field, RawValue value)
    {
        CultureInfo culture = CultureInfo.InvariantCulture;
        double number;
        switch (field.Type)
        {
            case FieldType.Bool:
                return value.Bits != 0 ? "true" : "false";
            case FieldType.Text:
                return $"\"{Encoding.UTF8.GetString(value.Data.AsSpan())}\"";
            case FieldType.Bytes:
                return value.Data.IsEmpty ? "[]" : Convert.ToHexString(value.Data.AsSpan());
            case FieldType.F32:
                number = BitConverter.UInt32BitsToSingle((uint)value.Bits);
                break;
            case FieldType.Svlq:
                number = (long)value.Bits;
                break;
            default:
                if (field.Unit == FieldUnit.Enum)
                    return field.Enum!.NameOf(value.Bits) ?? value.Bits.ToString(culture);
                if (field.Scale == 1 && field.Unit is FieldUnit.None or FieldUnit.Ticks)
                    return value.Bits.ToString(culture);
                number = value.Bits;
                break;
        }

        number /= field.Scale;
        string unit = field.Unit switch
        {
            FieldUnit.Ticks => " ticks",
            FieldUnit.Kelvin or FieldUnit.KelvinDelta => " K",
            FieldUnit.Second => " s",
            FieldUnit.ActuatorDistance => " m|rad",
            FieldUnit.ActuatorSpeed => " m/s|rad/s",
            _ => "",
        };
        return number.ToString("G9", culture) + unit;
    }
}
