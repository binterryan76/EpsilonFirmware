using GenericHelpers;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text;

namespace EpsilonCore.Communication;

/// <summary>
/// Encodes and decodes messages by walking a <see cref="MessageDefinition"/>, as the C++ <c>schema.cpp</c> does.
/// Used through <see cref="CommunicationSchema"/>.
/// </summary>
internal static class SchemaCodec
{
    /// <summary>
    /// UTF-8 that throws on invalid bytes, for decoding TEXT.
    /// </summary>
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>
    /// Converts values to wire units, checking their count, kind, unit and range against the definition.
    /// </summary>
    /// <param name="definition">The message.</param>
    /// <param name="values">The values in schema order; a REPEAT as one <see cref="SchemaValue.Group"/>.</param>
    /// <returns>The raw values (a REPEAT as its count, then each entry's fields), or an error.</returns>
    public static Result<ImmutableArray<RawValue>> ToRawValues(MessageDefinition definition, IReadOnlyList<SchemaValue> values)
    {
        if (values.Count != definition.Items.Length)
            return new ArgumentException($"{definition} takes {definition.Items.Length} values but was given {values.Count}.");

        List<RawValue> raw = [];
        for (int i = 0; i < values.Count; i++)
        {
            SchemaItem item = definition.Items[i];
            if (item is FieldDefinition field)
            {
                Result<RawValue> value = ToRawValue(definition, field, values[i]);
                if (value.IsError)
                    return value.Exception!;
                raw.Add(value.Value);
                continue;
            }

            RepeatDefinition repeat = (RepeatDefinition)item;
            if (values[i].Kind != SchemaValueKind.Group)
                return new ArgumentException($"{definition}.{repeat.Name} needs a SchemaValue.Group, not {values[i].Kind}.");

            ImmutableArray<ImmutableArray<SchemaValue>> entries = values[i].Entries;
            if (entries.Length > repeat.Max)
                return new ArgumentException($"{definition}.{repeat.Name} holds at most {repeat.Max} entries, not {entries.Length}.");

            raw.Add(new RawValue((ulong)entries.Length));
            foreach (ImmutableArray<SchemaValue> entry in entries)
            {
                if (entry.Length != repeat.Fields.Length)
                    return new ArgumentException($"Each entry of {definition}.{repeat.Name} takes {repeat.Fields.Length} values but one has {entry.Length}.");

                for (int f = 0; f < entry.Length; f++)
                {
                    Result<RawValue> value = ToRawValue(definition, repeat.Fields[f], entry[f]);
                    if (value.IsError)
                        return value.Exception!;
                    raw.Add(value.Value);
                }
            }
        }

        return raw.ToImmutableArray();
    }

    /// <summary>
    /// Writes a message's fields from raw values (no message code).
    /// </summary>
    /// <param name="definition">The message.</param>
    /// <param name="values">The raw values in schema order.</param>
    /// <param name="output">The bytes to append to.</param>
    /// <returns>Success, or an error if the values don't match the definition.</returns>
    public static Result WriteFields(MessageDefinition definition, IReadOnlyList<RawValue> values, List<byte> output)
    {
        int next = 0;
        foreach (SchemaItem item in definition.Items)
        {
            if (item is FieldDefinition field)
            {
                if (next >= values.Count)
                    return new ArgumentException($"{definition} has more fields than values.");
                Result written = WriteField(definition, field, values[next++], output);
                if (written.IsError)
                    return written;
                continue;
            }

            RepeatDefinition repeat = (RepeatDefinition)item;
            if (next >= values.Count)
                return new ArgumentException($"{definition} has more fields than values.");
            ulong count = values[next++].Bits;
            if (count > (ulong)repeat.Max)
                return new ArgumentException($"{definition}.{repeat.Name} holds at most {repeat.Max} entries, not {count}.");

            Vlq.Write(count, output);
            for (ulong entry = 0; entry < count; entry++)
            {
                foreach (FieldDefinition entryField in repeat.Fields)
                {
                    if (next >= values.Count)
                        return new ArgumentException($"{definition} has more fields than values.");
                    Result written = WriteField(definition, entryField, values[next++], output);
                    if (written.IsError)
                        return written;
                }
            }
        }

        return next == values.Count ? Result.Success : new ArgumentException($"{definition} has fewer fields than values.");
    }

    /// <summary>
    /// Reads a message's fields (after its code).
    /// </summary>
    /// <param name="definition">The message.</param>
    /// <param name="input">The bytes.</param>
    /// <param name="position">Where its fields start; advanced past them on success.</param>
    /// <returns>The raw values, or an error if the bytes end early or hold an invalid value.</returns>
    public static Result<ImmutableArray<RawValue>> ReadFields(MessageDefinition definition, ReadOnlySpan<byte> input, ref int position)
    {
        List<RawValue> values = [];
        int at = position;
        foreach (SchemaItem item in definition.Items)
        {
            if (item is FieldDefinition field)
            {
                Result<RawValue> value = ReadField(definition, field, input, ref at);
                if (value.IsError)
                    return value.Exception!;
                values.Add(value.Value);
                continue;
            }

            RepeatDefinition repeat = (RepeatDefinition)item;
            Result<ulong> count = Vlq.Read(input, ref at);
            if (count.IsError)
                return new FormatException($"{definition}.{repeat.Name}: {count.Exception!.Message}");
            if (count.Value > (ulong)repeat.Max)
                return new FormatException($"{definition}.{repeat.Name} holds at most {repeat.Max} entries, not {count.Value}.");

            values.Add(new RawValue(count.Value));
            for (ulong entry = 0; entry < count.Value; entry++)
            {
                foreach (FieldDefinition entryField in repeat.Fields)
                {
                    Result<RawValue> value = ReadField(definition, entryField, input, ref at);
                    if (value.IsError)
                        return value.Exception!;
                    values.Add(value.Value);
                }
            }
        }

        position = at;
        return values.ToImmutableArray();
    }

    /// <summary>
    /// Converts one value to wire units.
    /// </summary>
    /// <param name="definition">The message, for error messages.</param>
    /// <param name="field">The field.</param>
    /// <param name="value">The value.</param>
    /// <returns>The raw value, or an error if the value's kind doesn't suit the field or it is out of range.</returns>
    private static Result<RawValue> ToRawValue(MessageDefinition definition, FieldDefinition field, SchemaValue value)
    {
        string name = $"{definition}.{field.Name}";
        switch (field.Type)
        {
            case FieldType.Bool:
                return value.Kind == SchemaValueKind.Bool
                    ? new RawValue(value.Integer)
                    : new ArgumentException($"{name} is a BOOL, not {value.Kind}.");
            case FieldType.Text:
                return value.Kind == SchemaValueKind.Text
                    ? new RawValue(0, [.. Encoding.UTF8.GetBytes((string)value.Reference!)])
                    : new ArgumentException($"{name} is TEXT, not {value.Kind}.");
            case FieldType.Bytes:
                return value.Kind == SchemaValueKind.Bytes
                    ? new RawValue(0, [.. (byte[])value.Reference!])
                    : new ArgumentException($"{name} is BYTES, not {value.Kind}.");
        }

        // A number: check the value's kind against the unit.
        SchemaValueKind[] accepted = field.Unit switch
        {
            FieldUnit.Kelvin => [SchemaValueKind.Temperature],
            FieldUnit.KelvinDelta => [SchemaValueKind.TemperatureDelta],
            FieldUnit.Second => [SchemaValueKind.Duration],
            FieldUnit.ActuatorDistance => [SchemaValueKind.Length, SchemaValueKind.Angle],
            FieldUnit.ActuatorSpeed => [SchemaValueKind.Speed, SchemaValueKind.RotationalSpeed],
            FieldUnit.Ticks or FieldUnit.Enum => [SchemaValueKind.Unsigned, SchemaValueKind.Signed],
            _ => [SchemaValueKind.Unsigned, SchemaValueKind.Signed, SchemaValueKind.Float],
        };
        if (!accepted.Contains(value.Kind))
            return new ArgumentException($"{name} takes {string.Join(" or ", accepted)}, not {value.Kind}.");

        if (field.Type == FieldType.F32)
        {
            double number = value.Kind switch
            {
                SchemaValueKind.Unsigned => value.Integer,
                SchemaValueKind.Signed => value.Signed,
                _ => value.Number,
            } * field.Scale;
            if (!double.IsFinite(number) || Math.Abs(number) > float.MaxValue)
                return new ArgumentException($"{name} must be a finite float, not {number}.");
            return new RawValue(BitConverter.SingleToUInt32Bits((float)number));
        }

        // An integer type. Integers are scaled exactly; quantities are rounded; plain floats must be whole.
        Int128 scaled;
        if (value.Kind is SchemaValueKind.Unsigned or SchemaValueKind.Signed)
        {
            Int128 integer = value.Kind == SchemaValueKind.Unsigned ? value.Integer : value.Signed;
            scaled = integer * field.Scale;
        }
        else
        {
            double number = value.Number * field.Scale;
            if (!double.IsFinite(number) || Math.Abs(number) >= 1.9e19)
                return new ArgumentException($"{name} is out of range: {number}.");
            double rounded = Math.Round(number, MidpointRounding.AwayFromZero);
            if (value.Kind == SchemaValueKind.Float && rounded != number)
                return new ArgumentException($"{name} must be a whole number after scaling, not {number}.");
            scaled = (Int128)rounded;
        }

        (Int128 min, Int128 max) = field.Type switch
        {
            FieldType.U8 => ((Int128)0, (Int128)byte.MaxValue),
            FieldType.U16 => (0, ushort.MaxValue),
            FieldType.U32 => (0, uint.MaxValue),
            FieldType.Svlq => (long.MinValue, long.MaxValue),
            _ => (0, ulong.MaxValue),
        };
        if (scaled < min || scaled > max)
            return new ArgumentException($"{name} must be from {min} to {max} on the wire (scale {field.Scale}), not {scaled}.");

        if (field.Unit == FieldUnit.Enum && field.Enum!.NameOf((ulong)scaled) is null)
            return new ArgumentException($"{name}: {scaled} isn't a value of ENUM({field.Enum.Name}).");

        return new RawValue(field.Type == FieldType.Svlq ? (ulong)(long)scaled : (ulong)scaled);
    }

    /// <summary>
    /// Writes one field.
    /// </summary>
    /// <param name="definition">The message, for error messages.</param>
    /// <param name="field">The field.</param>
    /// <param name="value">The raw value.</param>
    /// <param name="output">The bytes to append to.</param>
    /// <returns>Success, or an error if the value doesn't fit the field's type.</returns>
    private static Result WriteField(MessageDefinition definition, FieldDefinition field, RawValue value, List<byte> output)
    {
        int width = FixedWidth(field.Type);
        if (width > 0)
        {
            if (width < 8 && value.Bits >> (8 * width) != 0)
                return new ArgumentException($"{definition}.{field.Name}: {value.Bits} doesn't fit {field.Type}.");
            if (field.Type == FieldType.Bool && value.Bits > 1)
                return new ArgumentException($"{definition}.{field.Name}: a BOOL must be 0 or 1, not {value.Bits}.");
            for (int i = 0; i < width; i++)
                output.Add((byte)(value.Bits >> (8 * i)));
            return Result.Success;
        }

        switch (field.Type)
        {
            case FieldType.Vlq:
                Vlq.Write(value.Bits, output);
                break;
            case FieldType.Svlq:
                Vlq.Write(Vlq.ZigzagEncode((long)value.Bits), output);
                break;
            default:
                Vlq.Write((ulong)value.Data.Length, output);
                output.AddRange(value.Data);
                break;
        }

        return Result.Success;
    }

    /// <summary>
    /// Reads one field.
    /// </summary>
    /// <param name="definition">The message, for error messages.</param>
    /// <param name="field">The field.</param>
    /// <param name="input">The bytes.</param>
    /// <param name="position">Where the field starts; advanced past it on success.</param>
    /// <returns>The raw value, or an error if the bytes end early or the value is invalid.</returns>
    private static Result<RawValue> ReadField(MessageDefinition definition, FieldDefinition field, ReadOnlySpan<byte> input, ref int position)
    {
        string name = $"{definition}.{field.Name}";
        int width = FixedWidth(field.Type);
        if (width > 0)
        {
            if (input.Length - position < width)
                return new FormatException($"{name}: the bytes end before the field does.");

            ReadOnlySpan<byte> bytes = input.Slice(position, width);
            ulong bits = width switch
            {
                1 => bytes[0],
                2 => BinaryPrimitives.ReadUInt16LittleEndian(bytes),
                4 => BinaryPrimitives.ReadUInt32LittleEndian(bytes),
                _ => BinaryPrimitives.ReadUInt64LittleEndian(bytes),
            };
            position += width;

            if (field.Type == FieldType.Bool && bits > 1)
                return new FormatException($"{name}: a BOOL must be 0 or 1, not {bits}.");
            if (field.Unit == FieldUnit.Enum && field.Enum!.NameOf(bits) is null)
                return new FormatException($"{name}: {bits} isn't a value of ENUM({field.Enum.Name}).");
            return new RawValue(bits);
        }

        Result<ulong> vlq = Vlq.Read(input, ref position);
        if (vlq.IsError)
            return new FormatException($"{name}: {vlq.Exception!.Message}");

        switch (field.Type)
        {
            case FieldType.Vlq:
                if (field.Unit == FieldUnit.Enum && field.Enum!.NameOf(vlq.Value) is null)
                    return new FormatException($"{name}: {vlq.Value} isn't a value of ENUM({field.Enum.Name}).");
                return new RawValue(vlq.Value);
            case FieldType.Svlq:
                return new RawValue((ulong)Vlq.ZigzagDecode(vlq.Value));
        }

        // TEXT or BYTES: the VLQ is the length.
        if ((ulong)(input.Length - position) < vlq.Value)
            return new FormatException($"{name}: the bytes end before the field does.");

        ImmutableArray<byte> data = [.. input.Slice(position, (int)vlq.Value)];
        position += (int)vlq.Value;
        if (field.Type == FieldType.Text)
        {
            try
            {
                StrictUtf8.GetString(data.AsSpan());
            }
            catch (DecoderFallbackException)
            {
                return new FormatException($"{name} isn't valid UTF-8.");
            }
        }

        return new RawValue(0, data);
    }

    /// <summary>
    /// The number of bytes of a fixed-width type.
    /// </summary>
    /// <param name="type">The type.</param>
    /// <returns>1, 2, 4 or 8, or 0 if the type isn't fixed width.</returns>
    private static int FixedWidth(FieldType type) => type switch
    {
        FieldType.U8 or FieldType.Bool => 1,
        FieldType.U16 => 2,
        FieldType.U32 or FieldType.F32 => 4,
        FieldType.U64 => 8,
        _ => 0,
    };
}
