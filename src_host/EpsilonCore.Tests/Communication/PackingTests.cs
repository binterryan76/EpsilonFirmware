using EpsilonCore.Commands;
using EpsilonCore.Communication;
using EpsilonCore.Tests.Fakes;
using GenericHelpers;
using System.Diagnostics;
using UnitsNet;

namespace EpsilonCore.Tests.Communication;

/// <summary>
/// Tests for <see cref="Packing"/>: several messages per frame, and queued commands split across frames, which the
/// firmware (<c>epsilon::packing</c>) must read the same way.
/// </summary>
public class PackingTests
{
    /// <summary>
    /// Small commands share a frame, each behind a header holding its length.
    /// </summary>
    [Fact]
    public void SmallCommandsShareAFrame()
    {
        List<byte> open = [];
        List<byte[]> closed = [];

        Packing.AddCommand(open, [1, 2, 3], closed);
        Packing.AddCommand(open, [4, 5], closed);

        Assert.Empty(closed);
        Assert.Equal([3, 1, 2, 3, 2, 4, 5], open);
        Assert.Equal(1, Packing.FramesNeeded(open, 10));
    }

    /// <summary>
    /// A command that doesn't fit what's left of the frame, but fits a frame of its own, starts a new frame whole.
    /// </summary>
    [Fact]
    public void CommandThatFitsAFrameIsNotSplit()
    {
        List<byte> open = [];
        List<byte[]> closed = [];
        Packing.AddCommand(open, new byte[40], closed);

        Assert.Equal(2, Packing.FramesNeeded(open, 40));
        Packing.AddCommand(open, new byte[40], closed);

        Assert.Single(closed);
        Assert.Equal(41, closed[0].Length);
        Assert.Equal(41, open.Count);
        Assert.Equal(40, open[0]);
    }

    /// <summary>
    /// A command longer than a frame fills the rest of the open frame and continues in new frames; every part but the
    /// last has <see cref="Packing.MORE_PARTS"/>, and unpacking the frames gives back the command.
    /// </summary>
    [Fact]
    public void LongCommandIsSplitAndReassembled()
    {
        byte[] command = [.. Enumerable.Range(0, Packing.MAX_COMMAND_LENGTH).Select(i => (byte)i)];
        List<byte> open = [];
        List<byte[]> closed = [];
        Packing.AddCommand(open, [9, 9], closed);

        int expectedFrames = Packing.FramesNeeded(open, command.Length);
        Packing.AddCommand(open, command, closed);
        closed.Add([.. open]);

        Assert.Equal(expectedFrames, closed.Count);
        Assert.All(closed, frame => Assert.InRange(frame.Length, 1, LinkWindow.MAX_PAYLOAD));
        List<PackedPart> parts = [.. closed.SelectMany(frame => Packing.Unpack(frame).Value)];
        Assert.Equal([9, 9], parts[0].Bytes);
        Assert.True(parts[0].Last);
        Assert.All(parts[1..^1], part => Assert.False(part.Last));
        Assert.True(parts[^1].Last);
        Assert.Equal(command, parts[1..].SelectMany(part => part.Bytes));
    }

    /// <summary>
    /// Malformed payloads are refused: empty, a zero length, the reserved bit, or a part past the end.
    /// </summary>
    [Fact]
    public void MalformedPayloadsAreRefused()
    {
        Assert.True(Packing.Unpack([]).IsError);
        Assert.True(Packing.Unpack([0]).IsError);
        Assert.True(Packing.Unpack([0x41, 7]).IsError);
        Assert.True(Packing.Unpack([3, 1, 2]).IsError);
        Assert.True(Packing.Unpack([1, 1, 2, 2]).IsError);
        Assert.Equal(2, Packing.Unpack([1, 1, 0x81, 2]).Value.Count);
    }

    /// <summary>
    /// The real firmware reassembles a command split across frames and numbers packed commands one by one: a homing
    /// command with 8 endstops (longer than a frame) between two blinks packed with it.
    /// </summary>
    [Fact]
    public void FirmwareReassemblesSplitCommands()
    {
        using FakeBoard board = new() { MachineId = 0, Name = "Packing Test Board", AutoComplete = false };
        LinkWindow link = new(32, 0.05, 0.001);
        FrameSplitter splitter = new();
        Lock gate = new();
        Stopwatch clock = Stopwatch.StartNew();
        board.BytesReceived += (_, bytes) => splitter.Push(bytes, frame =>
        {
            lock (gate)
                link.Receive(frame.IsSuccess ? frame.Value : [], clock.Elapsed.TotalSeconds, _ => true);
        });

        lock (gate)
            link.StartSession(42, clock.Elapsed.TotalSeconds);
        Pump(board, link, gate, clock, () => link.HasSession);

        byte[] blink = CommunicationSchema.Encode(nameof(CommandCode.BLINK_PIN), 3u, 2u, Duration.FromSeconds(1), Duration.FromSeconds(1)).Value;
        byte[] homing = CommunicationSchema.Encode(nameof(CommandCode.MOVE_INTO_ENDSTOPS), Duration.FromSeconds(60),
            SchemaValue.Group(Enumerable.Range(0, 8).Select(pin => (SchemaValue[])
            [
                (uint)pin, false, uint.MaxValue, false, false, RotationalSpeed.FromDegreesPerSecond(100),
            ]))).Value;
        Assert.True(homing.Length > LinkWindow.MAX_PAYLOAD);

        List<byte> open = [];
        List<byte[]> frames = [];
        ulong reference = 0;
        foreach (byte[] message in new[] { blink, homing, blink })
            Packing.AddCommand(open, CommandTiming.AfterPrevious().Prefix(message, ref reference), frames);
        frames.Add([.. open]);
        lock (gate)
            foreach (byte[] frame in frames)
                Assert.True(link.Queue(frame, immediate: false));
        Pump(board, link, gate, clock, () => board.ReceivedQueued.Count == 3);

        Assert.Equal([nameof(CommandCode.BLINK_PIN), nameof(CommandCode.MOVE_INTO_ENDSTOPS), nameof(CommandCode.BLINK_PIN)],
            board.ReceivedQueued.Select(message => message.Definition.Name));
        Assert.Equal(8, board.ReceivedQueued[1].Entries("endstops").Count);
        Assert.Equal(3, board.BufferedCount);
    }

    /// <summary>
    /// Sends what the link has due to the board until a condition holds.
    /// </summary>
    /// <param name="board">The board.</param>
    /// <param name="link">The host's side of the link.</param>
    /// <param name="gate">Lock shared with the receive handler.</param>
    /// <param name="clock">Host time.</param>
    /// <param name="done">The condition.</param>
    /// <exception cref="TimeoutException">It didn't hold within 5 seconds.</exception>
    private static void Pump(FakeBoard board, LinkWindow link, Lock gate, Stopwatch clock, Func<bool> done)
    {
        double deadline = clock.Elapsed.TotalSeconds + 5;
        while (true)
        {
            lock (gate)
            {
                if (done())
                    return;
                link.Poll(clock.Elapsed.TotalSeconds, content =>
                {
                    Result<byte[]> encoded = Framing.Encode(content);
                    return encoded.IsSuccess && board.Send(encoded.Value);
                });
            }
            if (clock.Elapsed.TotalSeconds > deadline)
                throw new TimeoutException("The board didn't get there within 5 seconds.");
            Thread.Sleep(2);
        }
    }
}
