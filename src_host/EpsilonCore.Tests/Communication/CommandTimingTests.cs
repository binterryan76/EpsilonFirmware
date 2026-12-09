using EpsilonCore.Commands;
using EpsilonCore.Communication;
using GenericHelpers;

namespace EpsilonCore.Tests.Communication;

/// <summary>
/// Tests for the <see cref="CommandTiming"/> prefix of a queued frame's payload, which the firmware must match (see the
/// Communication Protocol note), and the command code ranges.
/// </summary>
public class CommandTimingTests
{
    /// <summary>
    /// The prefix is the mode byte, then the ticks as a VLQ, then the message.
    /// </summary>
    [Fact]
    public void PrefixIsModeThenVlqThenMessage()
    {
        byte[] payload = CommandTiming.AtClock(300).Prefix([0xAA, 0xBB]);

        Assert.Equal([(byte)CommandTimingMode.AtClock, 0xAC, 0x02, 0xAA, 0xBB], payload);
        Assert.Equal([(byte)CommandTimingMode.AfterPrevious, 0x00, 0x05], CommandTiming.AfterPrevious().Prefix([0x05]));
    }

    /// <summary>
    /// Splitting a payload gives back the timing and the message.
    /// </summary>
    [Fact]
    public void SplitUndoesPrefix()
    {
        CommandTiming timing = CommandTiming.AtClock(ulong.MaxValue);
        byte[] payload = timing.Prefix([1, 2, 3]);

        Result<CommandTiming> split = CommandTiming.Split(payload, out byte[] message);

        Assert.True(split.IsSuccess);
        Assert.Equal(timing, split.Value);
        Assert.Equal([1, 2, 3], message);
        Assert.True(payload.Length - message.Length <= CommandTiming.MAX_PREFIX_LENGTH);
    }

    /// <summary>
    /// An unknown mode or a truncated VLQ is refused.
    /// </summary>
    [Fact]
    public void InvalidPrefixesAreRefused()
    {
        Assert.True(CommandTiming.Split([2, 0, 1], out _).IsError);
        Assert.True(CommandTiming.Split([0], out _).IsError);
        Assert.True(CommandTiming.Split([1, 0x80], out _).IsError);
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
