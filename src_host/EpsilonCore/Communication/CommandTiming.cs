using GenericHelpers;

namespace EpsilonCore.Communication;

/// <summary>
/// How a board decides when to start a queued command.
/// </summary>
public enum CommandTimingMode : byte
{
    /// <summary>
    /// Start <see cref="CommandTiming.Value"/> board clock ticks after the previous queued command on this board finishes.
    /// Used when the host can't predict the board's clock, such as before the clocks are synchronized or
    /// while a command with an unknown duration is still running.
    /// </summary>
    AfterPrevious = 0,

    /// <summary>
    /// Start when the board's virtual clock reaches <see cref="CommandTiming.Value"/> ticks.
    /// If that time has already passed when the command reaches the front of the board's queue, start immediately.
    /// On the wire the tick is a signed delta from the previous <see cref="AtClock"/> command's tick in the same link
    /// session (from 0 at its start), so it usually takes 2 to 4 bytes.
    /// </summary>
    AtClock = 1,
}

/// <summary>
/// The timing prefix the engine puts in front of every queued command's message, just before it is sent: 1 byte
/// <see cref="Mode"/>, then for <see cref="CommandTimingMode.AfterPrevious"/> <see cref="Value"/> as a VLQ, or for
/// <see cref="CommandTimingMode.AtClock"/> the delta from the previous <see cref="CommandTimingMode.AtClock"/> tick as
/// an SVLQ. The prefix and message together are a queued command, which <see cref="Packing"/> packs into frames.
/// </summary>
/// <param name="Mode">How the board decides when to start the command.</param>
/// <param name="Value">Board clock ticks: the delay for <see cref="CommandTimingMode.AfterPrevious"/>, the absolute
/// tick for <see cref="CommandTimingMode.AtClock"/>.</param>
public readonly record struct CommandTiming(CommandTimingMode Mode, ulong Value)
{
    /// <summary>
    /// The longest a timing prefix can be: the mode byte and the longest VLQ.
    /// </summary>
    public const int MAX_PREFIX_LENGTH = 1 + Vlq.MAX_LENGTH;

    /// <summary>
    /// The longest queued message that always fits behind its timing prefix in <see cref="Packing.MAX_COMMAND_LENGTH"/>.
    /// </summary>
    public const int MAX_QUEUED_MESSAGE_LENGTH = Packing.MAX_COMMAND_LENGTH - MAX_PREFIX_LENGTH;

    /// <summary>
    /// Start as soon as the previous queued command finishes.
    /// </summary>
    /// <param name="delayTicks">Board clock ticks to wait after the previous command finishes.</param>
    /// <returns>The timing.</returns>
    public static CommandTiming AfterPrevious(ulong delayTicks = 0) => new(CommandTimingMode.AfterPrevious, delayTicks);

    /// <summary>
    /// Start at the given board clock tick.
    /// </summary>
    /// <param name="boardTick">Board clock tick to start at.</param>
    /// <returns>The timing.</returns>
    public static CommandTiming AtClock(ulong boardTick) => new(CommandTimingMode.AtClock, boardTick);

    /// <summary>
    /// Splits a queued command into its timing and its message.
    /// </summary>
    /// <param name="command">The command: timing prefix and message.</param>
    /// <param name="atClockReference">The previous <see cref="CommandTimingMode.AtClock"/> tick in the session (0 at its
    /// start). Advanced to this command's tick if it is <see cref="CommandTimingMode.AtClock"/>.</param>
    /// <param name="message">Receives the message's bytes.</param>
    /// <returns>The timing, or an error if the prefix is invalid.</returns>
    public static Result<CommandTiming> Split(ReadOnlySpan<byte> command, ref ulong atClockReference, out byte[] message)
    {
        message = [];
        if (command.Length < 2 || command[0] > (byte)CommandTimingMode.AtClock)
            return new InvalidDataException("A queued command must start with a timing mode (0 or 1) and a VLQ.");
        int position = 1;
        Result<ulong> value = Vlq.Read(command, ref position);
        if (value.IsError)
            return value.Exception;
        message = command[position..].ToArray();

        CommandTimingMode mode = (CommandTimingMode)command[0];
        if (mode == CommandTimingMode.AfterPrevious)
            return new CommandTiming(mode, value.Value);
        atClockReference = unchecked(atClockReference + (ulong)Vlq.ZigzagDecode(value.Value));
        return new CommandTiming(mode, atClockReference);
    }

    /// <summary>
    /// Puts this timing in front of a queued command's message.
    /// </summary>
    /// <param name="message">The message's bytes, starting with its code.</param>
    /// <param name="atClockReference">The previous <see cref="CommandTimingMode.AtClock"/> tick sent to the board in the
    /// session (0 at its start). Advanced to <see cref="Value"/> if this is <see cref="CommandTimingMode.AtClock"/>.</param>
    /// <returns>The command: prefix and message.</returns>
    public byte[] Prefix(ReadOnlySpan<byte> message, ref ulong atClockReference)
    {
        List<byte> command = new(MAX_PREFIX_LENGTH + message.Length) { (byte)Mode };
        if (Mode == CommandTimingMode.AtClock)
        {
            Vlq.Write(Vlq.ZigzagEncode(unchecked((long)(Value - atClockReference))), command);
            atClockReference = Value;
        }
        else
        {
            Vlq.Write(Value, command);
        }
        command.AddRange(message);
        return [.. command];
    }
}
