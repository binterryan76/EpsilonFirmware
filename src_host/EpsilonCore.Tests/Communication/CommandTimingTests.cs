using EpsilonCore.Commands;
using EpsilonCore.Communication;
using GenericHelpers;

namespace EpsilonCore.Tests.Communication;

/// <summary>
/// Tests for the <see cref="CommandTiming"/> prefix of a queued command, which the firmware must match (see the
/// Communication Protocol note), and the command code ranges.
/// </summary>
public class CommandTimingTests
{
    /// <summary>
    /// The prefix is the mode byte, then the ticks, then the message. An <see cref="CommandTimingMode.AtClock"/> tick
    /// is a zigzag delta from the previous one; an <see cref="CommandTimingMode.AfterPrevious"/> delay is a plain VLQ
    /// and leaves the reference alone.
    /// </summary>
    [Fact]
    public void PrefixIsModeThenTicksThenMessage()
    {
        ulong reference = 0;

        Assert.Equal([(byte)CommandTimingMode.AtClock, 0xD8, 0x04, 0xAA, 0xBB], CommandTiming.AtClock(300).Prefix([0xAA, 0xBB], ref reference));
        Assert.Equal(300ul, reference);
        Assert.Equal([(byte)CommandTimingMode.AfterPrevious, 0x07, 0x05], CommandTiming.AfterPrevious(7).Prefix([0x05], ref reference));
        Assert.Equal(300ul, reference);
        Assert.Equal([(byte)CommandTimingMode.AtClock, 0x14, 0x05], CommandTiming.AtClock(310).Prefix([0x05], ref reference));
        Assert.Equal([(byte)CommandTimingMode.AtClock, 0x01, 0x05], CommandTiming.AtClock(309).Prefix([0x05], ref reference));
    }

    /// <summary>
    /// Splitting commands in the order they were prefixed gives back each timing and message, whatever the jumps
    /// between ticks.
    /// </summary>
    [Fact]
    public void SplitUndoesPrefix()
    {
        CommandTiming[] timings =
        [
            CommandTiming.AtClock(ulong.MaxValue), CommandTiming.AfterPrevious(ulong.MaxValue), CommandTiming.AtClock(5),
            CommandTiming.AtClock(5), CommandTiming.AtClock(1_000_000_000_000), CommandTiming.AfterPrevious(),
        ];
        ulong sent = 0;
        ulong received = 0;
        foreach (CommandTiming timing in timings)
        {
            byte[] command = timing.Prefix([1, 2, 3], ref sent);

            Result<CommandTiming> split = CommandTiming.Split(command, ref received, out byte[] message);

            Assert.True(split.IsSuccess);
            Assert.Equal(timing, split.Value);
            Assert.Equal([1, 2, 3], message);
            Assert.True(command.Length - message.Length <= CommandTiming.MAX_PREFIX_LENGTH);
        }
        Assert.Equal(sent, received);
    }

    /// <summary>
    /// An unknown mode or a truncated VLQ is refused.
    /// </summary>
    [Fact]
    public void InvalidPrefixesAreRefused()
    {
        ulong reference = 0;
        Assert.True(CommandTiming.Split([2, 0, 1], ref reference, out _).IsError);
        Assert.True(CommandTiming.Split([0], ref reference, out _).IsError);
        Assert.True(CommandTiming.Split([1, 0x80], ref reference, out _).IsError);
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
