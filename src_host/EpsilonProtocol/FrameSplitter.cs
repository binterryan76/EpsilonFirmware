using GenericHelpers;

namespace EpsilonProtocol;

/// <summary>
/// Splits a received byte stream into frames at each <see cref="Framing.DELIMITER"/> and checks them with
/// <see cref="Framing.Decode"/>. One per communicator, used only by that communicator's receive thread, so the
/// I/O thread (EpsilonCore's <c>IoManager</c>) only ever sees checked frames.
/// </summary>
public sealed class FrameSplitter
{
    private readonly byte[] frame = new byte[Framing.MAX_ENCODED_LENGTH];
    private int length;
    private bool overflow;

    /// <summary>
    /// Adds received bytes and reports every frame they complete.
    /// </summary>
    /// <param name="bytes">The bytes, in the order they arrived.</param>
    /// <param name="frameReceived">Called with each complete frame's decoded content, or with an error for a frame
    /// that failed its checks (too long, bad COBS or bad CRC), so the link can ask for a resend. Empty frames (two
    /// delimiters in a row) are skipped.</param>
    public void Push(ReadOnlySpan<byte> bytes, Action<Result<byte[]>> frameReceived)
    {
        foreach (byte value in bytes)
        {
            if (value == Framing.DELIMITER)
            {
                if (overflow)
                    frameReceived(new InvalidDataException($"A frame was longer than {Framing.MAX_ENCODED_LENGTH} bytes."));
                else if (length > 0)
                    frameReceived(Framing.Decode(frame.AsSpan(0, length)));
                length = 0;
                overflow = false;
            }
            else if (length < frame.Length)
                frame[length++] = value;
            else
                overflow = true;
        }
    }
}
