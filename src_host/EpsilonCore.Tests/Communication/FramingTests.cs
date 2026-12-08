using EpsilonCore.Communication;
using EpsilonCore.Tests.Fakes;
using GenericHelpers;
using System.Text;

namespace EpsilonCore.Tests.Communication;

/// <summary>
/// Tests for <see cref="Framing"/> (COBS + CRC16 + delimiter), on its own and against the firmware's framing in the
/// desktop DLL.
/// </summary>
public class FramingTests
{
    /// <summary>
    /// Frame contents that cover the COBS edge cases: empty, zeros at either end, only zeros, no zeros, and full length.
    /// </summary>
    public static TheoryData<string> Contents => new()
    {
        "",
        "00",
        "0000",
        "11",
        "0011",
        "1100",
        "112200334400",
        "FF00FF00FF",
        Convert.ToHexString([.. Enumerable.Range(1, Framing.MAX_CONTENT_LENGTH).Select(i => (byte)i)]),
        Convert.ToHexString(new byte[Framing.MAX_CONTENT_LENGTH]),
    };

    /// <summary>
    /// The CRC is CRC-16/CCITT-FALSE: its check value is 0x29B1, on both sides.
    /// </summary>
    [Fact]
    public void Crc16HasTheCcittFalseCheckValue()
    {
        byte[] check = Encoding.ASCII.GetBytes("123456789");

        Assert.Equal(0x29B1, Framing.Crc16(check));
        Assert.Equal(0x29B1, NativeBoard.Crc16(check, (nuint)check.Length));
    }

    /// <summary>
    /// An encoded frame ends with the only zero byte, fits <see cref="Framing.MAX_ENCODED_LENGTH"/>, and decodes back.
    /// </summary>
    /// <param name="hex">The content in hex.</param>
    [Theory]
    [MemberData(nameof(Contents))]
    public void FramesRoundTrip(string hex)
    {
        byte[] content = Convert.FromHexString(hex);

        byte[] frame = Framing.Encode(content).Value!;

        Assert.Equal(content.Length + 4, frame.Length);
        Assert.True(frame.Length <= Framing.MAX_ENCODED_LENGTH);
        Assert.Equal(Framing.DELIMITER, frame[^1]);
        Assert.DoesNotContain((byte)0, frame[..^1]);
        Assert.Equal(content, Framing.Decode(frame[..^1]).Value);
    }

    /// <summary>
    /// C# and the firmware encode every frame to the same bytes, and each decodes the other's frames.
    /// </summary>
    /// <param name="hex">The content in hex.</param>
    [Theory]
    [MemberData(nameof(Contents))]
    public void FramesMatchTheFirmware(string hex)
    {
        byte[] content = Convert.FromHexString(hex);
        byte[] frame = Framing.Encode(content).Value!;

        byte[] native = new byte[Framing.MAX_ENCODED_LENGTH];
        int nativeLength = NativeBoard.FrameEncode(content, (nuint)content.Length, native, (nuint)native.Length);
        Assert.Equal(frame, native[..nativeLength]);

        byte[] decoded = new byte[Framing.MAX_CONTENT_LENGTH];
        int decodedLength = NativeBoard.FrameDecode(frame, (nuint)(frame.Length - 1), decoded, (nuint)decoded.Length);
        Assert.Equal(content, decoded[..decodedLength]);
    }

    /// <summary>
    /// Content longer than <see cref="Framing.MAX_CONTENT_LENGTH"/> is refused on both sides.
    /// </summary>
    [Fact]
    public void RefusesContentThatIsTooLong()
    {
        byte[] content = new byte[Framing.MAX_CONTENT_LENGTH + 1];

        Assert.True(Framing.Encode(content).IsError);
        byte[] native = new byte[100];
        Assert.True(NativeBoard.FrameEncode(content, (nuint)content.Length, native, (nuint)native.Length) < 0);
    }

    /// <summary>
    /// Changing any one bit of a frame makes both sides drop it (a bad CRC or bad COBS), and an empty frame is dropped.
    /// </summary>
    [Fact]
    public void DropsCorruptedFrames()
    {
        byte[] frame = Framing.Encode(Convert.FromHexString("01020300040506"))!.Value![..^1];
        byte[] output = new byte[Framing.MAX_CONTENT_LENGTH];

        for (int index = 0; index < frame.Length; index++)
        {
            for (int bit = 0; bit < 8; bit++)
            {
                byte[] corrupted = [.. frame];
                corrupted[index] ^= (byte)(1 << bit);

                Assert.True(Framing.Decode(corrupted).IsError, $"byte {index} bit {bit}");
                Assert.True(NativeBoard.FrameDecode(corrupted, (nuint)corrupted.Length, output, (nuint)output.Length) < 0,
                    $"byte {index} bit {bit}");
            }
        }

        Assert.True(Framing.Decode([]).IsError);
    }

    /// <summary>
    /// A frame cut short is dropped.
    /// </summary>
    [Fact]
    public void DropsTruncatedFrames()
    {
        byte[] frame = Framing.Encode(Convert.FromHexString("0102030405"))!.Value![..^1];

        for (int length = 1; length < frame.Length; length++)
        {
            Result<byte[]> decoded = Framing.Decode(frame[..length]);
            Assert.True(decoded.IsError, $"length {length}");
        }
    }
}
