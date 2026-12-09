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
    /// </summary>
    AtClock = 1,
}

/// <summary>
/// The timing prefix the engine puts in front of every queued command's message, just before it is sent. Until packing
/// (stage 3 of "Communication protocol v2"), each queued command travels alone in a frame whose payload is this prefix
/// followed by the message: 1 byte <see cref="Mode"/>, then <see cref="Value"/> as a VLQ.
/// </summary>
/// <param name="Mode">How the board decides when to start the command.</param>
/// <param name="Value">Board clock ticks. Meaning depends on <see cref="Mode"/>.</param>
public readonly record struct CommandTiming(CommandTimingMode Mode, ulong Value)
{
    /// <summary>
    /// The longest a timing prefix can be: the mode byte and the longest VLQ.
    /// </summary>
    public const int MAX_PREFIX_LENGTH = 1 + Vlq.MAX_LENGTH;

    /// <summary>
    /// The longest queued message that always fits in one frame behind its timing prefix. Longer messages need packing
    /// across frames (stage 3 of "Communication protocol v2").
    /// </summary>
    public const int MAX_QUEUED_MESSAGE_LENGTH = LinkWindow.MAX_PAYLOAD - MAX_PREFIX_LENGTH;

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
    /// Splits a queued frame's payload into its timing and its message.
    /// </summary>
    /// <param name="payload">The payload.</param>
    /// <param name="message">Receives the message's bytes.</param>
    /// <returns>The timing, or an error if the prefix is invalid.</returns>
    public static Result<CommandTiming> Split(ReadOnlySpan<byte> payload, out byte[] message)
    {
        message = [];
        if (payload.Length < 2 || payload[0] > (byte)CommandTimingMode.AtClock)
            return new InvalidDataException("A queued frame must start with a timing mode (0 or 1) and a VLQ.");
        int position = 1;
        Result<ulong> value = Vlq.Read(payload, ref position);
        if (value.IsError)
            return value.Exception;
        message = payload[position..].ToArray();
        return new CommandTiming((CommandTimingMode)payload[0], value.Value);
    }

    /// <summary>
    /// Puts this timing in front of a queued command's message.
    /// </summary>
    /// <param name="message">The message's bytes, starting with its code.</param>
    /// <returns>The frame payload.</returns>
    public byte[] Prefix(ReadOnlySpan<byte> message)
    {
        List<byte> payload = new(1 + Vlq.MAX_LENGTH + message.Length) { (byte)Mode };
        Vlq.Write(Value, payload);
        payload.AddRange(message);
        return [.. payload];
    }
}
