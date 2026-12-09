using GenericHelpers;

namespace EpsilonCore.Communication;

/// <summary>
/// One part of a frame payload's entry, from <see cref="Packing.Unpack"/>.
/// </summary>
/// <param name="Bytes">The part, without its header.</param>
/// <param name="Last">False if more parts of the same queued command follow.</param>
public readonly record struct PackedPart(byte[] Bytes, bool Last);

/// <summary>
/// How messages share a link frame's payload (the same rules as <c>epsilon::packing</c> on the board).
/// <para>
/// A payload is one or more entries. Each entry is a header byte followed by a part: bits 0-5 of the header are the
/// part's length (1 to 63), bit 6 is reserved (0) and bit 7 (<see cref="MORE_PARTS"/>) says more parts of the same
/// queued command follow, in this frame or the next ones.
/// </para>
/// <para>
/// An immediate message, and a message from the board, is always one whole part. A queued command (its
/// <see cref="CommandTiming"/> prefix and message) is usually one part too, but one too long for the space left in a
/// frame is split. Its parts are consecutive, and the board starts it only once it holds every part.
/// </para>
/// </summary>
public static class Packing
{
    /// <summary>
    /// Bytes in front of each part.
    /// </summary>
    public const int HEADER_LENGTH = 1;

    /// <summary>
    /// Header bit: more parts of this command follow.
    /// </summary>
    public const byte MORE_PARTS = 0x80;

    /// <summary>
    /// Header bit that must be 0.
    /// </summary>
    public const byte RESERVED = 0x40;

    /// <summary>
    /// Header bits that give the part's length.
    /// </summary>
    public const byte LENGTH_MASK = 0x3F;

    /// <summary>
    /// The longest queued command (timing prefix and message), whatever the number of parts. Matches the board's
    /// <c>packing::MAX_COMMAND_LENGTH</c>.
    /// </summary>
    public const int MAX_COMMAND_LENGTH = 256;

    /// <summary>
    /// The longest single-part message: an immediate message or a message from the board.
    /// </summary>
    public const int MAX_MESSAGE_LENGTH = LinkWindow.MAX_PAYLOAD - HEADER_LENGTH;

    /// <summary>
    /// Makes a payload holding one whole message.
    /// </summary>
    /// <param name="message">The message (1 to <see cref="MAX_MESSAGE_LENGTH"/> bytes).</param>
    /// <returns>The payload.</returns>
    /// <exception cref="ArgumentException">The message is empty or too long.</exception>
    public static byte[] PackMessage(ReadOnlySpan<byte> message)
    {
        if (message.IsEmpty || message.Length > MAX_MESSAGE_LENGTH)
            throw new ArgumentException($"A message must be 1 to {MAX_MESSAGE_LENGTH} bytes, not {message.Length}.", nameof(message));
        byte[] payload = new byte[HEADER_LENGTH + message.Length];
        payload[0] = (byte)message.Length;
        message.CopyTo(payload.AsSpan(HEADER_LENGTH));
        return payload;
    }

    /// <summary>
    /// Adds a queued command to the frame being filled. It goes whole into <paramref name="openFrame"/> if it fits,
    /// otherwise whole into a new frame if it fits one, otherwise it is split: the rest of the open frame, then as
    /// many frames as it needs. Frames that are full are moved to <paramref name="closedFrames"/>.
    /// </summary>
    /// <param name="openFrame">The payload being filled. Left holding the last, possibly partial, frame.</param>
    /// <param name="command">The command: timing prefix and message (1 to <see cref="MAX_COMMAND_LENGTH"/> bytes).</param>
    /// <param name="closedFrames">Receives the payloads that are complete, in order.</param>
    /// <exception cref="ArgumentException">The command is empty or too long.</exception>
    public static void AddCommand(List<byte> openFrame, ReadOnlySpan<byte> command, List<byte[]> closedFrames)
    {
        if (command.IsEmpty || command.Length > MAX_COMMAND_LENGTH)
            throw new ArgumentException($"A queued command must be 1 to {MAX_COMMAND_LENGTH} bytes, not {command.Length}.", nameof(command));

        // Splitting is only worth it for a command that doesn't fit a frame of its own.
        int room = LinkWindow.MAX_PAYLOAD - openFrame.Count;
        if (HEADER_LENGTH + command.Length > room && HEADER_LENGTH + command.Length <= LinkWindow.MAX_PAYLOAD)
            Close(openFrame, closedFrames);

        int position = 0;
        while (position < command.Length)
        {
            room = LinkWindow.MAX_PAYLOAD - openFrame.Count;
            if (room <= HEADER_LENGTH)
            {
                Close(openFrame, closedFrames);
                continue;
            }

            int length = Math.Min(Math.Min(room - HEADER_LENGTH, LENGTH_MASK), command.Length - position);
            bool more = position + length < command.Length;
            openFrame.Add((byte)(length | (more ? MORE_PARTS : 0)));
            openFrame.AddRange(command.Slice(position, length));
            position += length;
        }
    }

    /// <summary>
    /// Counts the frames that would go to the link if a command were added and the open frame then sent, without
    /// changing anything.
    /// </summary>
    /// <param name="openFrame">The payload being filled.</param>
    /// <param name="commandLength">The command's length.</param>
    /// <returns>The number of frames: the closed ones and the open one, if it isn't empty.</returns>
    public static int FramesNeeded(IReadOnlyList<byte> openFrame, int commandLength)
    {
        List<byte> copy = [.. openFrame];
        List<byte[]> closed = [];
        AddCommand(copy, new byte[commandLength], closed);
        return closed.Count + (copy.Count > 0 ? 1 : 0);
    }

    /// <summary>
    /// Splits a payload into its parts.
    /// </summary>
    /// <param name="payload">The frame's payload.</param>
    /// <returns>The parts in order, or an error if a header is invalid or the parts don't exactly fill the payload.</returns>
    public static Result<IReadOnlyList<PackedPart>> Unpack(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty)
            return new InvalidDataException("A payload must hold at least one entry.");

        List<PackedPart> parts = [];
        int position = 0;
        while (position < payload.Length)
        {
            byte header = payload[position];
            int length = header & LENGTH_MASK;
            if ((header & RESERVED) != 0 || length == 0 || position + HEADER_LENGTH + length > payload.Length)
                return new InvalidDataException($"Invalid entry header 0x{header:X2} at byte {position} of a {payload.Length} byte payload.");
            parts.Add(new PackedPart(payload.Slice(position + HEADER_LENGTH, length).ToArray(), (header & MORE_PARTS) == 0));
            position += HEADER_LENGTH + length;
        }
        return parts;
    }

    /// <summary>
    /// Moves the open frame, if it holds anything, to the closed frames.
    /// </summary>
    /// <param name="openFrame">The payload being filled; emptied.</param>
    /// <param name="closedFrames">Receives it.</param>
    private static void Close(List<byte> openFrame, List<byte[]> closedFrames)
    {
        if (openFrame.Count == 0)
            return;
        closedFrames.Add([.. openFrame]);
        openFrame.Clear();
    }
}
