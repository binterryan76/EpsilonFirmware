using GenericHelpers;

namespace EpsilonCore.Communication;

/// <summary>
/// VLQ integers, as in <c>src_mcu/core/include/epsilon/vlq.hpp</c>: unsigned LEB128 (7 bits per byte, least
/// significant group first, top bit set on every byte but the last), and zigzag for signed values, so small
/// magnitudes of either sign take 1 or 2 bytes.
/// </summary>
public static class Vlq
{
    /// <summary>
    /// The most bytes a 64-bit VLQ takes.
    /// </summary>
    public const int MAX_LENGTH = 10;

    /// <summary>
    /// Maps a signed value to an unsigned one so small magnitudes stay small: 0, -1, 1, -2, ... become 0, 1, 2, 3, ...
    /// </summary>
    /// <param name="value">The signed value.</param>
    /// <returns>The zigzag-encoded value.</returns>
    public static ulong ZigzagEncode(long value) => ((ulong)value << 1) ^ (ulong)(value >> 63);

    /// <summary>
    /// Reverses <see cref="ZigzagEncode"/>.
    /// </summary>
    /// <param name="value">The zigzag-encoded value.</param>
    /// <returns>The signed value.</returns>
    public static long ZigzagDecode(ulong value) => (long)(value >> 1) ^ -(long)(value & 1);

    /// <summary>
    /// Appends a VLQ.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="output">The bytes to append to.</param>
    public static void Write(ulong value, List<byte> output)
    {
        do
        {
            byte group = (byte)(value & 0x7F);
            value >>= 7;
            output.Add(value != 0 ? (byte)(group | 0x80) : group);
        } while (value != 0);
    }

    /// <summary>
    /// Reads a VLQ.
    /// </summary>
    /// <param name="input">The bytes to read from.</param>
    /// <param name="position">Where to read in <paramref name="input"/>; advanced past the VLQ on success.</param>
    /// <returns>The value, or an error if the bytes end first, or the VLQ is longer than <see cref="MAX_LENGTH"/> or
    /// doesn't fit 64 bits.</returns>
    public static Result<ulong> Read(ReadOnlySpan<byte> input, ref int position)
    {
        ulong result = 0;
        int at = position;
        for (int i = 0; i < MAX_LENGTH; i++)
        {
            if (at >= input.Length)
                return new FormatException("The bytes end in the middle of a VLQ.");

            byte group = input[at++];
            ulong bits = (ulong)(group & 0x7F);
            // The 10th byte may only hold the 64th bit.
            if (i == MAX_LENGTH - 1 && bits > 1)
                return new FormatException("A VLQ doesn't fit 64 bits.");

            result |= bits << (7 * i);
            if ((group & 0x80) == 0)
            {
                position = at;
                return result;
            }
        }

        return new FormatException($"A VLQ is longer than {MAX_LENGTH} bytes.");
    }
}
