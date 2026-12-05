using EpsilonCore.Commands;
using EpsilonCore.Communication;
using GenericHelpers;

namespace EpsilonCore.Tests.Communication;

/// <summary>
/// Tests for the <see cref="DataPacket"/> byte layout and the <see cref="CommandTiming"/> header, which the board
/// firmware must match (see the Communication Protocol note).
/// </summary>
public class DataPacketTests
{
    /// <summary>
    /// Byte 0 is the number of bytes after it, byte 1 the sequence number, byte 2 the command code, then the payload.
    /// </summary>
    [Fact]
    public void LayoutIsLengthSequenceCodePayload()
    {
        DataPacket packet = DataPacket.New(3, 7, CommandCode.BLINK_PIN, [0xAA, 0xBB]).Value;

        Assert.Equal<byte>([4, 7, (byte)CommandCode.BLINK_PIN, 0xAA, 0xBB], packet.AllData);
        Assert.Equal(4, packet.DataLength);
        Assert.Equal(7, packet.SequenceNumber);
        Assert.Equal((byte)CommandCode.BLINK_PIN, packet.CommandCode);
        Assert.Equal<byte>([0xAA, 0xBB], packet.Payload.ToArray());
        Assert.Equal(3u, packet.CommunicatorId);
    }

    /// <summary>
    /// The data length byte can't exceed 255.
    /// </summary>
    [Fact]
    public void PayloadTooLongIsRefused()
    {
        Assert.True(DataPacket.New(0, 0, CommandCode.BLINK_PIN, new byte[253]).IsSuccess);
        Assert.True(DataPacket.New(0, 0, CommandCode.BLINK_PIN, new byte[254]).IsError);
    }

    /// <summary>
    /// Raw bytes are only accepted if their length byte matches.
    /// </summary>
    [Fact]
    public void RawBytesMustMatchTheirLengthByte()
    {
        Assert.True(DataPacket.New(0, [2, 0, (byte)CommandCode.COMMAND_COMPLETE]).IsSuccess);
        Assert.True(DataPacket.New(0, [3, 0, (byte)CommandCode.COMMAND_COMPLETE]).IsError);
        Assert.True(DataPacket.New(0, [1, 0]).IsError);
    }

    /// <summary>
    /// Setting the sequence number changes only byte 1.
    /// </summary>
    [Fact]
    public void SetSequenceNumberChangesOnlyByteOne()
    {
        DataPacket packet = DataPacket.New(0, 0, CommandCode.BLINK_PIN, [9]).Value;
        DataPacket numbered = packet.SetSequenceNumber(200);

        Assert.Equal<byte>([3, 200, (byte)CommandCode.BLINK_PIN, 9], numbered.AllData);
        Assert.Equal(0, packet.SequenceNumber);
    }

    /// <summary>
    /// The 9 byte timing header goes at the start of the payload (mode byte, then a little endian uint64), and the data
    /// length grows by 9.
    /// </summary>
    [Fact]
    public void TimingHeaderGoesBeforeThePayload()
    {
        DataPacket packet = DataPacket.New(0, 5, CommandCode.BLINK_PIN, [0xAA]).Value;
        Result<DataPacket> timed = packet.WithTiming(CommandTiming.AtClock(0x0102030405060708));

        Assert.True(timed.IsSuccess);
        Assert.Equal<byte>(
            [12, 5, (byte)CommandCode.BLINK_PIN, 1, 0x08, 0x07, 0x06, 0x05, 0x04, 0x03, 0x02, 0x01, 0xAA],
            timed.Value.AllData);
    }

    /// <summary>
    /// <see cref="CommandTiming.AfterPrevious"/> has mode 0.
    /// </summary>
    [Fact]
    public void AfterPreviousHasModeZero()
    {
        Assert.Equal<byte>([0, 3, 0, 0, 0, 0, 0, 0, 0], CommandTiming.AfterPrevious(3).ToBytes());
        Assert.Equal(CommandTiming.LENGTH, CommandTiming.AfterPrevious().ToBytes().Length);
    }

    /// <summary>
    /// A timing header that would push the data length past 255 is refused.
    /// </summary>
    [Fact]
    public void TimingHeaderTooLongIsRefused()
    {
        DataPacket packet = DataPacket.New(0, 0, CommandCode.BLINK_PIN, new byte[253 - CommandTiming.LENGTH + 1]).Value;
        Assert.True(packet.WithTiming(CommandTiming.AfterPrevious()).IsError);
    }

    /// <summary>
    /// Command codes fall in the protocol's ranges: 1 to 127 queued, 128 to 191 immediate.
    /// </summary>
    [Fact]
    public void CommandCodeRanges()
    {
        foreach (CommandCode code in Enum.GetValues<CommandCode>())
        {
            byte value = (byte)code;
            if (value < 128)
                Assert.True(code.IsQueued() && !code.IsImmediate(), $"{code} should be queued.");
            else if (value <= 191)
                Assert.True(code.IsImmediate() && !code.IsQueued(), $"{code} should be immediate.");
            else
                Assert.True(value >= 240 && !code.IsQueued() && !code.IsImmediate(), $"{code} should be a board message.");
        }
    }
}
