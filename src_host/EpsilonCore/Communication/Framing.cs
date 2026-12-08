using GenericHelpers;

namespace EpsilonCore.Communication;

/// <summary>
/// Framing, as in <c>src_mcu/core/include/epsilon/framing.hpp</c>: turns a frame's content (link header and
/// messages) into bytes for a byte stream and back. The content is followed by a CRC-16/CCITT-FALSE in little
/// endian, COBS-encoded so it contains no <c>0x00</c>, and ended with one <see cref="DELIMITER"/>. A receiver splits
/// the stream at <c>0x00</c> and drops any frame whose COBS or CRC is wrong, so it resynchronizes after any corruption.
/// </summary>
public static class Framing
{
    /// <summary>
    /// The most bytes of an encoded frame, delimiter included: one USB full-speed packet.
    /// </summary>
    public const int MAX_ENCODED_LENGTH = 64;

    /// <summary>
    /// The most content bytes in one frame: <see cref="MAX_ENCODED_LENGTH"/> less the delimiter, the COBS byte and
    /// the CRC.
    /// </summary>
    public const int MAX_CONTENT_LENGTH = MAX_ENCODED_LENGTH - 4;

    /// <summary>
    /// The byte that ends every frame.
    /// </summary>
    public const byte DELIMITER = 0x00;

    /// <summary>
    /// Calculates a CRC-16/CCITT-FALSE (polynomial 0x1021, initial value 0xFFFF, not reflected, no final XOR).
    /// The check value of "123456789" is 0x29B1.
    /// </summary>
    /// <param name="bytes">The bytes.</param>
    /// <returns>The CRC.</returns>
    public static ushort Crc16(ReadOnlySpan<byte> bytes)
    {
        ushort crc = 0xFFFF;
        foreach (byte value in bytes)
        {
            crc ^= (ushort)(value << 8);
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ 0x1021) : (ushort)(crc << 1);
        }

        return crc;
    }

    /// <summary>
    /// Encodes a frame: content, CRC, COBS, delimiter.
    /// </summary>
    /// <param name="content">The frame's content, at most <see cref="MAX_CONTENT_LENGTH"/> bytes.</param>
    /// <returns>The encoded frame, delimiter included, or an error if the content is too long.</returns>
    public static Result<byte[]> Encode(ReadOnlySpan<byte> content)
    {
        if (content.Length > MAX_CONTENT_LENGTH)
            return new ArgumentException($"A frame holds at most {MAX_CONTENT_LENGTH} content bytes, not {content.Length}.");

        ushort crc = Crc16(content);
        byte[] raw = [.. content, (byte)(crc & 0xFF), (byte)(crc >> 8)];

        // Fewer than 254 bytes, so COBS adds exactly one code byte; plus the delimiter.
        byte[] output = new byte[raw.Length + 2];
        int codeAt = 0;
        int position = 1;
        byte code = 1;
        foreach (byte value in raw)
        {
            if (value == 0)
            {
                output[codeAt] = code;
                codeAt = position++;
                code = 1;
            }
            else
            {
                output[position++] = value;
                code++;
            }
        }

        output[codeAt] = code;
        output[position] = DELIMITER;
        return output;
    }

    /// <summary>
    /// Decodes a frame: undoes COBS and checks the CRC.
    /// </summary>
    /// <param name="encoded">The frame's bytes without the delimiter.</param>
    /// <returns>The frame's content, or an error if it is empty, too long, or its COBS or CRC is wrong.</returns>
    public static Result<byte[]> Decode(ReadOnlySpan<byte> encoded)
    {
        if (encoded.Length == 0)
            return new FormatException("The frame is empty.");
        if (encoded.Length > MAX_ENCODED_LENGTH - 1)
            return new FormatException($"The frame is {encoded.Length} bytes, more than {MAX_ENCODED_LENGTH - 1} without its delimiter.");

        List<byte> raw = new(encoded.Length);
        int position = 0;
        while (position < encoded.Length)
        {
            byte code = encoded[position++];
            if (code == 0 || position + code - 1 > encoded.Length)
                return new FormatException("The frame's COBS encoding is invalid.");

            for (int i = 1; i < code; i++)
            {
                byte value = encoded[position++];
                if (value == 0)
                    return new FormatException("The frame's COBS encoding is invalid.");
                raw.Add(value);
            }

            // A code below 0xFF stands for a zero, except after the last block.
            if (code < 0xFF && position < encoded.Length)
                raw.Add(0);
        }

        if (raw.Count < 2)
            return new FormatException("The frame is too short to hold a CRC.");

        int contentLength = raw.Count - 2;
        ushort received = (ushort)(raw[contentLength] | (raw[contentLength + 1] << 8));
        byte[] content = [.. raw.Take(contentLength)];
        if (Crc16(content) != received)
            return new FormatException("The frame's CRC doesn't match.");

        return content;
    }
}
