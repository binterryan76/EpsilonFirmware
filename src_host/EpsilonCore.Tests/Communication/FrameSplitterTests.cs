using EpsilonCore.Communication;
using GenericHelpers;

namespace EpsilonCore.Tests.Communication;

/// <summary>
/// Tests for <see cref="FrameSplitter"/>, which splits a received byte stream into checked frames.
/// </summary>
public class FrameSplitterTests
{
    /// <summary>
    /// Frames are found wherever the stream is cut, and empty frames between delimiters are skipped.
    /// </summary>
    [Fact]
    public void SplitsFramesAcrossChunks()
    {
        byte[] stream = [0, .. Framing.Encode([1, 2, 3]).Value, 0, .. Framing.Encode([0, 4]).Value];
        for (int cut = 0; cut <= stream.Length; cut++)
        {
            FrameSplitter splitter = new();
            List<Result<byte[]>> frames = [];
            splitter.Push(stream.AsSpan(0, cut), frames.Add);
            splitter.Push(stream.AsSpan(cut), frames.Add);

            Assert.Equal(2, frames.Count);
            Assert.Equal([1, 2, 3], frames[0].Value);
            Assert.Equal([0, 4], frames[1].Value);
        }
    }

    /// <summary>
    /// A corrupted frame is reported as an error, and the next frame is still found.
    /// </summary>
    [Fact]
    public void ReportsCorruptedFramesAndRecovers()
    {
        byte[] bad = Framing.Encode([1, 2, 3]).Value;
        bad[1] ^= 0x10;
        FrameSplitter splitter = new();
        List<Result<byte[]>> frames = [];

        splitter.Push([.. bad, .. Framing.Encode([9]).Value], frames.Add);

        Assert.Equal(2, frames.Count);
        Assert.True(frames[0].IsError);
        Assert.Equal([9], frames[1].Value);
    }

    /// <summary>
    /// A frame longer than <see cref="Framing.MAX_ENCODED_LENGTH"/> is reported as an error.
    /// </summary>
    [Fact]
    public void ReportsOverlongFrames()
    {
        FrameSplitter splitter = new();
        List<Result<byte[]>> frames = [];

        splitter.Push([.. Enumerable.Repeat((byte)1, Framing.MAX_ENCODED_LENGTH + 5), 0], frames.Add);

        Assert.True(Assert.Single(frames).IsError);
    }
}
