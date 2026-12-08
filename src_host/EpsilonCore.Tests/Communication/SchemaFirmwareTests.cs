using EpsilonCore.Communication;
using EpsilonCore.Tests.Fakes;
using System.Collections.Immutable;
using System.Text;

namespace EpsilonCore.Tests.Communication;

/// <summary>
/// Checks that the host's <see cref="CommunicationSchema"/> and the firmware's <c>schema.cpp</c> (through the desktop
/// DLL) agree on every message in <c>protocol.def</c>: C# encodes and the firmware decodes, and the other way round.
/// </summary>
public class SchemaFirmwareTests
{
    /// <summary>
    /// Random value sets tried per message.
    /// </summary>
    private const int SAMPLES_PER_MESSAGE = 25;

    /// <summary>
    /// Every message and result in the schema, by name (results as "RESULT name").
    /// </summary>
    public static TheoryData<string> Definitions
    {
        get
        {
            SchemaDefinition schema = CommunicationSchema.Definition.Value!;
            TheoryData<string> names = [];
            foreach (string name in schema.Messages.Keys.Order())
                names.Add(name);
            foreach (string name in schema.Results.Keys.Order())
                names.Add($"RESULT {name}");
            return names;
        }
    }

    /// <summary>
    /// For random values (including the extremes of every type and every repeat count), the C# encoding decodes in the
    /// firmware to the same values and length, and the firmware encodes the same values to the same bytes, which C#
    /// decodes back.
    /// </summary>
    /// <param name="name">The message, or "RESULT command".</param>
    [Theory]
    [MemberData(nameof(Definitions))]
    public void HostAndFirmwareAgree(string name)
    {
        SchemaDefinition schema = CommunicationSchema.Definition.Value!;
        bool isResult = name.StartsWith("RESULT ", StringComparison.Ordinal);
        MessageDefinition definition = isResult ? schema.Results[name["RESULT ".Length..]] : schema.Messages[name];
        // A seed from the name, stable across runs (string.GetHashCode isn't).
        Random random = new(name.Aggregate(17, (seed, character) => unchecked((seed * 31) + character)));

        for (int sample = 0; sample < SAMPLES_PER_MESSAGE; sample++)
        {
            ImmutableArray<RawValue> values = RandomValues(definition, random, sample);
            byte[] bytes = CommunicationSchema.EncodeRaw(definition, values).Value!;

            // Firmware decodes the host's bytes.
            NativeRawValue[] decoded = new NativeRawValue[64];
            int read = NativeBoard.DecodeMessage(bytes, (nuint)bytes.Length, isResult ? (byte)1 : (byte)0, definition.Code,
                out byte code, decoded, (nuint)decoded.Length, out nuint count);
            Assert.True(read == bytes.Length, $"{definition} sample {sample}: the firmware read {read} of {bytes.Length} bytes");
            Assert.Equal(definition.Code, code);
            Assert.Equal(values.ToArray(), decoded.Take((int)count).Select(value => ToRawValue(value, bytes)).ToArray());

            // Firmware encodes the same values to the same bytes.
            (NativeRawValue[] native, byte[] blob) = ToNative(values);
            byte[] output = new byte[1024];
            int written = NativeBoard.EncodeMessage(definition.Code, isResult ? (byte)1 : (byte)0, native, (nuint)native.Length,
                blob, output, (nuint)output.Length);
            Assert.True(written > 0, $"{definition} sample {sample}: the firmware refused the values ({written})");
            Assert.Equal(bytes, output[..written]);

            // And the host decodes them.
            DecodedMessage message = isResult
                ? CommunicationSchema.DecodeResult(definition.Name, output.AsSpan(0, written)).Value!
                : CommunicationSchema.Decode(output.AsSpan(0, written)).Value!;
            Assert.Equal(values.ToArray(), message.Values.ToArray());
        }
    }

    /// <summary>
    /// The firmware refuses what the host refuses: truncated messages, unknown codes and too many repeat entries.
    /// </summary>
    [Fact]
    public void FirmwareRefusesInvalidBytes()
    {
        SchemaDefinition schema = CommunicationSchema.Definition.Value!;
        MessageDefinition waitForTemp = schema.Messages["WAIT_FOR_TEMP"];
        byte[] message = CommunicationSchema.EncodeRaw(waitForTemp,
            [new RawValue(3), new RawValue(400000), new RawValue(410000), new RawValue(60000)]).Value!;
        NativeRawValue[] values = new NativeRawValue[64];

        for (int length = 0; length < message.Length; length++)
            Assert.True(NativeBoard.DecodeMessage(message[..length], (nuint)length, 0, 0, out _, values, (nuint)values.Length, out _) < 0);

        Assert.True(NativeBoard.DecodeMessage([0x77], 1, 0, 0, out _, values, (nuint)values.Length, out _) < 0);

        // MOVE_INTO_ENDSTOPS with 9 endstops, one more than its maximum.
        byte[] tooMany = [2, 0x01, 9, .. Enumerable.Repeat<byte>(0, 6 * 9)];
        Assert.True(NativeBoard.DecodeMessage(tooMany, (nuint)tooMany.Length, 0, 0, out _, values, (nuint)values.Length, out _) < 0);
    }

    /// <summary>
    /// Creates random raw values for a message. Sample 0 uses every field's smallest value and no repeat entries,
    /// sample 1 the largest values and full repeats.
    /// </summary>
    /// <param name="definition">The message.</param>
    /// <param name="random">The random source.</param>
    /// <param name="sample">Which sample this is.</param>
    /// <returns>The values in schema order.</returns>
    private static ImmutableArray<RawValue> RandomValues(MessageDefinition definition, Random random, int sample)
    {
        List<RawValue> values = [];
        foreach (SchemaItem item in definition.Items)
        {
            if (item is FieldDefinition field)
            {
                values.Add(RandomValue(field, random, sample));
                continue;
            }

            RepeatDefinition repeat = (RepeatDefinition)item;
            int count = sample switch { 0 => 0, 1 => repeat.Max, _ => random.Next(repeat.Max + 1) };
            values.Add(new RawValue((ulong)count));
            for (int entry = 0; entry < count; entry++)
                values.AddRange(repeat.Fields.Select(entryField => RandomValue(entryField, random, sample)));
        }

        return [.. values];
    }

    /// <summary>
    /// Creates a random raw value for a field.
    /// </summary>
    /// <param name="field">The field.</param>
    /// <param name="random">The random source.</param>
    /// <param name="sample">Which sample this is (0: smallest, 1: largest, otherwise random).</param>
    /// <returns>The value.</returns>
    private static RawValue RandomValue(FieldDefinition field, Random random, int sample)
    {
        if (field.Unit == FieldUnit.Enum)
        {
            byte[] numbers = [.. field.Enum!.Values.Values.Order()];
            return new RawValue(sample switch { 0 => numbers[0], 1 => numbers[^1], _ => numbers[random.Next(numbers.Length)] });
        }

        // A random number of random bits, so VLQs of every length appear.
        ulong RandomBits(int maxBits)
        {
            ulong bits = (ulong)random.NextInt64() ^ ((ulong)random.NextInt64() << 1);
            int width = random.Next(maxBits + 1);
            return width == 64 ? bits : bits & ((1ul << width) - 1);
        }

        switch (field.Type)
        {
            case FieldType.Bool:
                return new RawValue(sample switch { 0 => 0ul, 1 => 1ul, _ => (ulong)random.Next(2) });
            case FieldType.F32:
                float number = sample switch { 0 => float.MinValue, 1 => float.MaxValue, _ => (float)((random.NextDouble() - 0.5) * 1e6) };
                return new RawValue(BitConverter.SingleToUInt32Bits(number));
            case FieldType.Text:
            case FieldType.Bytes:
                int length = sample switch { 0 => 0, 1 => 40, _ => random.Next(20) };
                byte[] data = field.Type == FieldType.Text
                    ? Encoding.UTF8.GetBytes(new string([.. Enumerable.Range(0, length).Select(_ => (char)random.Next(32, 127))]))
                    : [.. Enumerable.Range(0, length).Select(_ => (byte)random.Next(256))];
                return new RawValue(0, [.. data]);
            case FieldType.Svlq:
                return new RawValue(sample switch
                {
                    0 => unchecked((ulong)long.MinValue),
                    1 => long.MaxValue,
                    _ => random.Next(2) == 0 ? RandomBits(63) : unchecked((ulong)-(long)RandomBits(63)),
                });
        }

        int bitsOfType = field.Type switch { FieldType.U8 => 8, FieldType.U16 => 16, FieldType.U32 => 32, _ => 64 };
        ulong max = bitsOfType == 64 ? ulong.MaxValue : (1ul << bitsOfType) - 1;
        return new RawValue(sample switch { 0 => 0ul, 1 => max, _ => RandomBits(bitsOfType) });
    }

    /// <summary>
    /// Converts a value from the firmware.
    /// </summary>
    /// <param name="value">The firmware's value.</param>
    /// <param name="bytes">The bytes its offset points into.</param>
    /// <returns>The host's raw value.</returns>
    private static RawValue ToRawValue(NativeRawValue value, byte[] bytes) =>
        new(value.Bits, value.Length == 0 ? [] : [.. bytes.AsSpan((int)value.Offset, (int)value.Length)]);

    /// <summary>
    /// Converts values for the firmware: TEXT and BYTES are copied into one byte array and passed as offsets.
    /// </summary>
    /// <param name="values">The host's raw values.</param>
    /// <returns>The firmware's values and the byte array.</returns>
    private static (NativeRawValue[] Values, byte[] Blob) ToNative(IReadOnlyList<RawValue> values)
    {
        List<byte> blob = [];
        NativeRawValue[] native = new NativeRawValue[values.Count];
        for (int i = 0; i < values.Count; i++)
        {
            native[i] = new NativeRawValue(values[i].Bits, (uint)blob.Count, (uint)values[i].Data.Length);
            blob.AddRange(values[i].Data);
        }

        return (native, blob.Count == 0 ? [0] : [.. blob]);
    }
}
