using EpsilonCore.Commands;
using EpsilonCore.Commands.ImmediateCommands;
using EpsilonCore.Communication;
using EpsilonCore.Tests.Fakes;
using EpsilonProtocol;
using GenericHelpers;
using System.Text;
using System.Text.RegularExpressions;
using UnitsNet;

namespace EpsilonCore.Tests.Communication;

/// <summary>
/// Tests for <see cref="CommunicationSchema"/>: the embedded <c>protocol.def</c>, its format, and encoding and
/// decoding with the checks on every value.
/// </summary>
public partial class CommunicationSchemaTests
{
    /// <summary>
    /// The embedded schema for these tests.
    /// </summary>
    private static SchemaDefinition Schema => CommunicationSchema.Definition.Value!;

    /// <summary>
    /// Splits PascalCase where UPPER_SNAKE puts an underscore (<c>SerialRXOver</c> → <c>Serial_RX_Over</c>).
    /// </summary>
    [GeneratedRegex("(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])")]
    private static partial Regex WordBoundary();

    /// <summary>
    /// The embedded <c>protocol.def</c> loads.
    /// </summary>
    [Fact]
    public void EmbeddedSchemaLoads()
    {
        Result loaded = CommunicationSchema.Load();

        Assert.True(loaded.IsSuccess, loaded.IsError ? loaded.Exception!.Message : "");
        Assert.NotEmpty(Schema.Messages);
    }

    /// <summary>
    /// The host and the firmware calculate the same schema hash, so they agree on which <c>protocol.def</c> they use.
    /// </summary>
    [Fact]
    public void HashMatchesTheFirmware()
    {
        Assert.Equal(NativeBoard.SchemaHash(), Schema.Hash);
    }

    /// <summary>
    /// The hash ignores line endings, so a checkout with CRLF and one with LF agree.
    /// </summary>
    [Fact]
    public void HashIgnoresCarriageReturns()
    {
        byte[] lf = Encoding.UTF8.GetBytes("MESSAGE(A, 1, IMMEDIATE)\nEND\n");
        byte[] crlf = Encoding.UTF8.GetBytes("MESSAGE(A, 1, IMMEDIATE)\r\nEND\r\n");

        Assert.Equal(CommunicationSchema.Parse(lf).Value!.Hash, CommunicationSchema.Parse(crlf).Value!.Hash);
    }

    /// <summary>
    /// Every v1 <see cref="CommandCode"/> has a message with the same name and code in the schema, except MOVE, which
    /// sends nothing until curve segments (stage 5).
    /// </summary>
    [Fact]
    public void EveryV1CodeIsInTheSchema()
    {
        foreach (CommandCode code in Enum.GetValues<CommandCode>().Where(code => code != CommandCode.MOVE))
        {
            Assert.True(Schema.Messages.TryGetValue(code.ToString(), out MessageDefinition? message), $"{code} is missing");
            Assert.Equal((byte)code, message.Code);
            MessageKind expectedKind = code.IsQueued() ? MessageKind.Queued : code.IsImmediate() ? MessageKind.Immediate : MessageKind.FromBoard;
            Assert.Equal(expectedKind, message.Kind);
        }
    }

    /// <summary>
    /// The C# enums that mirror schema enums have the same names and numbers.
    /// </summary>
    /// <param name="schemaEnum">The schema enum's name.</param>
    /// <param name="type">The C# enum.</param>
    [Theory]
    [InlineData("RUN_STATE", typeof(BoardRunState))]
    [InlineData("COMMAND_STATUS", typeof(CommandOutcomeStatus))]
    [InlineData("BOARD_ERROR", typeof(ErrorCode))]
    [InlineData("PIN_EDGES", typeof(PinEdges))]
    public void EnumsMatchTheirCSharpTwins(string schemaEnum, Type type)
    {
        Dictionary<string, byte> expected = Enum.GetValues(type).Cast<Enum>().ToDictionary(
            value => WordBoundary().Replace(value.ToString(), "_").ToUpperInvariant(),
            value => Convert.ToByte(value));

        Assert.Equal(expected.OrderBy(pair => pair.Key), Schema.Enums[schemaEnum].Values.OrderBy(pair => pair.Key));
    }

    /// <summary>
    /// Every <c>FAULT</c> code a board can report maps to a <see cref="Machines.Faults.FaultType"/>, and every mapping
    /// names a code that exists.
    /// </summary>
    [Fact]
    public void EveryFaultCodeHasAFaultType() =>
        Assert.Equal(Schema.Enums["FAULT"].Values.Keys.Order(), FaultReport.FaultTypes.Keys.Order());

    /// <summary>
    /// Values are converted to their field's unit and scale, and decode back to the same wire values.
    /// </summary>
    [Fact]
    public void EncodesInFieldUnits()
    {
        byte[] bytes = CommunicationSchema.Encode("WAIT_FOR_TEMP",
            (byte)3, Temperature.FromDegreesCelsius(200), Temperature.FromKelvins(500.0004), Duration.FromSeconds(60)).Value!;

        DecodedMessage message = CommunicationSchema.Decode(bytes).Value!;
        Assert.Equal("WAIT_FOR_TEMP", message.Definition.Name);
        Assert.Equal(bytes.Length, message.Length);
        Assert.Equal([3ul, 473150ul, 500000ul, 60000ul], message.Values.Select(value => value.Bits));
        Assert.Equal("WAIT_FOR_TEMP(thermometer_pin=3, min_temp=473.15 K, max_temp=500 K, timeout=60 s)", message.ToString());
    }

    /// <summary>
    /// Signed fields, floats, enums, text, bytes and repeats round trip.
    /// </summary>
    [Fact]
    public void EncodesEveryKindOfField()
    {
        byte[] babystep = CommunicationSchema.Encode("BABYSTEP", (byte)7, -40L).Value!;
        Assert.Equal("BABYSTEP(stepper=7, microsteps=-40)", CommunicationSchema.Describe(babystep));

        byte[] homing = CommunicationSchema.Encode("MOVE_INTO_ENDSTOPS", Duration.FromSeconds(2), SchemaValue.Group(
            [[(byte)1, false, Duration.FromMicroseconds(500), (byte)0, -51200L, 512000UL]])).Value!;
        Assert.Equal("MOVE_INTO_ENDSTOPS(timeout=2 s, endstops=[{endstop_pin=1, inverted=false, debounce=0.0005 s, stepper=0, speed=-51200, acceleration=512000}])",
            CommunicationSchema.Describe(homing));

        byte[] pin = CommunicationSchema.Encode("SET_PIN_OUTPUT", (byte)4, 0.25).Value!;
        Assert.Equal("SET_PIN_OUTPUT(pin=4, value=0.25)", CommunicationSchema.Describe(pin));

        byte[] status = CommunicationSchema.Encode("STATUS_REPORT", SchemaValue.FromEnum(BoardRunState.Paused), true, (ushort)513, false).Value!;
        Assert.Equal("STATUS_REPORT(state=PAUSED, any_finished=true, last_finished=513, moving=false)", CommunicationSchema.Describe(status));

        byte[] error = CommunicationSchema.Encode("ERROR", SchemaValue.FromEnum(ErrorCode.SerialRXOver), 42u, "main.cpp").Value!;
        Assert.Equal("ERROR(code=SERIAL_RX_OVER, line=42, file=\"main.cpp\")", CommunicationSchema.Describe(error));

        byte[] result = CommunicationSchema.Encode("COMMAND_RESULT", (ushort)9, SchemaValue.FromEnum(CommandOutcomeStatus.Success),
            123456ul, new byte[] { 0xAB, 0xCD }).Value!;
        Assert.Equal("COMMAND_RESULT(command=9, status=SUCCESS, completion_tick=123456, data=ABCD)", CommunicationSchema.Describe(result));

        byte[] homingResult = CommunicationSchema.EncodeResult("MOVE_INTO_ENDSTOPS",
            SchemaValue.Group([[(byte)1, true, (byte)0, -320L], [(byte)2, false, (byte)255, 0L]])).Value!;
        Assert.Equal("MOVE_INTO_ENDSTOPS result(endstops=[{endstop_pin=1, triggered=true, stepper=0, microsteps=-320}, " +
            "{endstop_pin=2, triggered=false, stepper=255, microsteps=0}])",
            CommunicationSchema.DecodeResult("MOVE_INTO_ENDSTOPS", homingResult).Value!.ToString());
    }

    /// <summary>
    /// Several messages back to back are described one per line, and undecodable bytes end the description.
    /// </summary>
    [Fact]
    public void DescribesSeveralMessages()
    {
        byte[] bytes = [.. CommunicationSchema.Encode("PAUSE").Value!, .. CommunicationSchema.Encode("TURN_HEATER_OFF", 2u).Value!, 0x77, 0x01];

        string[] lines = CommunicationSchema.Describe(bytes).Split(Environment.NewLine);

        Assert.Equal(["PAUSE()", "TURN_HEATER_OFF(controller_id=2)"], lines[..2]);
        Assert.StartsWith("<No message has code 119.> 7701", lines[2]);
    }

    /// <summary>
    /// The encoder refuses values that don't match their fields.
    /// </summary>
    [Fact]
    public void RefusesMismatchedValues()
    {
        // Unknown message, too few and too many values.
        Assert.True(CommunicationSchema.Encode("NO_SUCH_MESSAGE").IsError);
        Assert.True(CommunicationSchema.Encode("TURN_HEATER_OFF").IsError);
        Assert.True(CommunicationSchema.Encode("TURN_HEATER_OFF", 1u, 2u).IsError);

        // The wrong quantity, or a plain number where a quantity belongs.
        Assert.True(CommunicationSchema.Encode("SET_TARGET_TEMP", Duration.FromSeconds(1)).IsError);
        Assert.True(CommunicationSchema.Encode("SET_TARGET_TEMP", 300.0).IsError);

        // Out of range: negative for an unsigned field, too big for U8, a non-whole plain number.
        Assert.True(CommunicationSchema.Encode("TURN_HEATER_OFF", -1).IsError);
        Assert.True(CommunicationSchema.Encode("SET_PIN_OUTPUT", 256, 0.5).IsError);
        Assert.True(CommunicationSchema.Encode("TURN_HEATER_OFF", 1.5).IsError);
        Assert.True(CommunicationSchema.Encode("SET_TARGET_TEMP", Temperature.FromKelvins(-1)).IsError);

        // A float that isn't finite, a number for a BOOL, a value that isn't in the enum.
        Assert.True(CommunicationSchema.Encode("SET_PIN_OUTPUT", (byte)1, double.NaN).IsError);
        Assert.True(CommunicationSchema.Encode("STATUS_REPORT", 0u, 1u, (ushort)0).IsError);
        Assert.True(CommunicationSchema.Encode("STATUS_REPORT", 9u, true, (ushort)0).IsError);

        // A repeat that isn't a group, too many entries, an entry with the wrong number of values.
        Assert.True(CommunicationSchema.EncodeResult("MOVE_INTO_ENDSTOPS", (byte)1).IsError);
        Assert.True(CommunicationSchema.EncodeResult("MOVE_INTO_ENDSTOPS",
            SchemaValue.Group(Enumerable.Repeat<SchemaValue[]>([(byte)1, true, (byte)0, 0L], 9))).IsError);
        Assert.True(CommunicationSchema.EncodeResult("MOVE_INTO_ENDSTOPS", SchemaValue.Group([[(byte)1]])).IsError);
    }

    /// <summary>
    /// The decoder refuses truncated messages, unknown codes, bad BOOLs, unknown enum values and invalid UTF-8.
    /// </summary>
    [Fact]
    public void RefusesInvalidBytes()
    {
        byte[] message = CommunicationSchema.Encode("WAIT_FOR_TEMP",
            (byte)3, Temperature.FromKelvins(400), Temperature.FromKelvins(410), Duration.FromSeconds(60)).Value!;
        for (int length = 0; length < message.Length; length++)
            Assert.True(CommunicationSchema.Decode(message[..length]).IsError, $"length {length}");

        Assert.True(CommunicationSchema.Decode([0x77]).IsError);
        Assert.True(CommunicationSchema.Decode([249, 0, 2, 0, 0]).IsError);
        Assert.True(CommunicationSchema.Decode([249, 9, 1, 0, 0]).IsError);
        Assert.True(CommunicationSchema.Decode([253, 2, 0xC3, 0x28]).IsError);
    }

    /// <summary>
    /// Malformed files are refused with the line of the problem.
    /// </summary>
    /// <param name="text">The file.</param>
    /// <param name="error">Part of the expected error.</param>
    [Theory]
    [InlineData("MESSAGE(A, 1, QUEUED)", "has no END")]
    [InlineData("MESSAGE(A, 1, QUEUED)\nMESSAGE(B, 2, QUEUED)\nEND", "line 2")]
    [InlineData("MESSAGE(A, 0, QUEUED)\nEND", "from 1 to 255")]
    [InlineData("MESSAGE(A, 1, QUEUED)\nEND\nMESSAGE(B, 1, QUEUED)\nEND", "both have code 1")]
    [InlineData("MESSAGE(A, 1, SIDEWAYS)\nEND", "QUEUED, IMMEDIATE or FROM_BOARD")]
    [InlineData("MESSAGE(A, 1, QUEUED)\nFIELD(x, U9, 1, NONE)\nEND", "unknown type")]
    [InlineData("MESSAGE(A, 1, QUEUED)\nFIELD(x, U8, 1, FURLONG)\nEND", "neither a unit nor an ENUM")]
    [InlineData("MESSAGE(A, 1, QUEUED)\nFIELD(x, U8, 0, NONE)\nEND", "scale")]
    [InlineData("MESSAGE(A, 1, QUEUED)\nFIELD(x, U8, 1)\nEND", "takes 4 arguments")]
    [InlineData("MESSAGE(A, 1, QUEUED)\nFIELD(x, U8, 1, NONE)\nFIELD(x, U8, 1, NONE)\nEND", "two fields called x")]
    [InlineData("MESSAGE(A, 1, QUEUED)\nFIELD(x, BOOL, 1, KELVIN)\nEND", "scale 1 and unit NONE")]
    [InlineData("MESSAGE(A, 1, QUEUED)\nREPEAT(r, 2)\nREPEAT(s, 2)\nEND_REPEAT\nEND_REPEAT\nEND", "can't be nested")]
    [InlineData("MESSAGE(A, 1, QUEUED)\nREPEAT(r, 2)\nFIELD(x, U8, 1, NONE)\nEND", "END_REPEAT first")]
    [InlineData("MESSAGE(A, 1, QUEUED)\nREPEAT(r, 100)\nFIELD(x, U8, 1, NONE)\nEND_REPEAT\nEND", "more than 64")]
    [InlineData("FIELD(x, U8, 1, NONE)", "outside a MESSAGE")]
    [InlineData("RESULT(A)\nEND", "must follow the MESSAGE")]
    [InlineData("MESSAGE(A, 1, IMMEDIATE)\nEND\nRESULT(A)\nEND", "only queued commands")]
    [InlineData("ENUM(E)\nVALUE(X, 1)\nVALUE(Y, 1)\nEND_ENUM", "repeats")]
    [InlineData("ENUM(E)\nEND_ENUM", "no values")]
    [InlineData("MESSAGE(A, 1, QUEUED) END", "one macro")]
    [InlineData("#if 1", "one macro")]
    public void RefusesMalformedFiles(string text, string error)
    {
        Result<SchemaDefinition> schema = CommunicationSchema.Parse(Encoding.UTF8.GetBytes(text));

        Assert.True(schema.IsError);
        Assert.Contains(error, schema.Exception!.Message);
    }

    /// <summary>
    /// Comments, blank lines and spacing are ignored, and enums can name a field's unit.
    /// </summary>
    [Fact]
    public void ParsesAWellFormedFile()
    {
        const string text = """
            // A comment.
            ENUM(MODE)
                VALUE(OFF, 0)   // trailing comment
                VALUE(ON, 1)
            END_ENUM

            MESSAGE( SET_MODE , 5 , IMMEDIATE )
                FIELD(mode, U8, 1, MODE)
                REPEAT(levels, 3)
                    FIELD(level, SVLQ, 1000, KELVIN_DELTA)
                END_REPEAT
            END
            """;

        SchemaDefinition schema = CommunicationSchema.Parse(Encoding.UTF8.GetBytes(text)).Value!;

        MessageDefinition message = schema.Messages["SET_MODE"];
        Assert.Equal(5, message.Code);
        Assert.Equal(MessageKind.Immediate, message.Kind);
        Assert.Equal(1 + 1 + 3, message.MaxValueCount);
        FieldDefinition mode = Assert.IsType<FieldDefinition>(message.Items[0]);
        Assert.Equal(FieldUnit.Enum, mode.Unit);
        Assert.Equal("MODE", mode.Enum!.Name);
        RepeatDefinition levels = Assert.IsType<RepeatDefinition>(message.Items[1]);
        Assert.Equal(1000ul, levels.Fields[0].Scale);
    }
}
