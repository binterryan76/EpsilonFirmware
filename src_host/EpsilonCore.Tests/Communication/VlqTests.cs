using EpsilonCore.Communication;
using GenericHelpers;

namespace EpsilonCore.Tests.Communication;

/// <summary>
/// Tests for <see cref="Vlq"/>, whose byte layout the firmware's <c>vlq.hpp</c> must match.
/// </summary>
public class VlqTests
{
    /// <summary>
    /// Known LEB128 encodings: 7 bits per byte, least significant group first.
    /// </summary>
    /// <param name="value">The value.</param>
    /// <param name="hex">Its encoding in hex.</param>
    [Theory]
    [InlineData(0ul, "00")]
    [InlineData(1ul, "01")]
    [InlineData(127ul, "7F")]
    [InlineData(128ul, "8001")]
    [InlineData(300ul, "AC02")]
    [InlineData(16383ul, "FF7F")]
    [InlineData(16384ul, "808001")]
    [InlineData(ulong.MaxValue, "FFFFFFFFFFFFFFFFFF01")]
    public void WritesKnownEncodings(ulong value, string hex)
    {
        List<byte> bytes = [];
        Vlq.Write(value, bytes);

        Assert.Equal(hex, Convert.ToHexString([.. bytes]));
        int position = 0;
        Assert.Equal(value, Vlq.Read([.. bytes], ref position).Value);
        Assert.Equal(bytes.Count, position);
    }

    /// <summary>
    /// Zigzag keeps small magnitudes of either sign small, and round trips the extremes.
    /// </summary>
    /// <param name="value">The signed value.</param>
    /// <param name="zigzag">Its zigzag encoding.</param>
    [Theory]
    [InlineData(0L, 0ul)]
    [InlineData(-1L, 1ul)]
    [InlineData(1L, 2ul)]
    [InlineData(-2L, 3ul)]
    [InlineData(long.MaxValue, ulong.MaxValue - 1)]
    [InlineData(long.MinValue, ulong.MaxValue)]
    public void ZigzagMapsSignedValues(long value, ulong zigzag)
    {
        Assert.Equal(zigzag, Vlq.ZigzagEncode(value));
        Assert.Equal(value, Vlq.ZigzagDecode(zigzag));
    }

    /// <summary>
    /// Reading fails, without moving the position, if the bytes end mid-VLQ, the VLQ is longer than 10 bytes, or it
    /// doesn't fit 64 bits.
    /// </summary>
    /// <param name="hex">The bytes in hex.</param>
    [Theory]
    [InlineData("")]
    [InlineData("80")]
    [InlineData("FFFF")]
    [InlineData("8080808080808080808001")]
    [InlineData("FFFFFFFFFFFFFFFFFF02")]
    public void RejectsInvalidVlqs(string hex)
    {
        int position = 0;
        Result<ulong> value = Vlq.Read(Convert.FromHexString(hex), ref position);

        Assert.True(value.IsError);
        Assert.Equal(0, position);
    }
}
