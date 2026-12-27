using System.Buffers.Binary;
using System.Text;
using Session.Client.Core.Audio;

namespace Session.Client.Tests;

public class WavWriterTests
{
    private static void AssertHeader(byte[] wav, int sampleRate, int channels, int dataBytes)
    {
        Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal((uint)(36 + dataBytes), BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(4)));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(wav, 8, 4));
        Assert.Equal("fmt ", Encoding.ASCII.GetString(wav, 12, 4));
        Assert.Equal(16u, BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(16)));
        Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(20)));
        Assert.Equal((ushort)channels, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(22)));
        Assert.Equal((uint)sampleRate, BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(24)));
        Assert.Equal((uint)(sampleRate * channels * 2), BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(28)));
        Assert.Equal((ushort)(channels * 2), BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(32)));
        Assert.Equal((ushort)16, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(34)));
        Assert.Equal("data", Encoding.ASCII.GetString(wav, 36, 4));
        Assert.Equal((uint)dataBytes, BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(40)));
        Assert.Equal(WavWriter.HeaderSize + dataBytes, wav.Length);
    }

    [Fact]
    public void Header_IsCorrectForMono16k()
    {
        var ms = new MemoryStream();
        var wav = new WavWriter(ms, 16000, 1, leaveOpen: true);
        wav.Write(new short[] { 1, -2, 300, short.MinValue, short.MaxValue });
        wav.Complete();

        var bytes = ms.ToArray();
        AssertHeader(bytes, 16000, 1, dataBytes: 10);
        Assert.Equal(5, wav.SamplesWritten);
        Assert.Equal(-2, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(46)));
        Assert.Equal(short.MinValue, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(50)));
        Assert.Equal(short.MaxValue, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(52)));
    }

    [Fact]
    public void EmptyFile_HasValidHeaderWithZeroData()
    {
        var ms = new MemoryStream();
        new WavWriter(ms, leaveOpen: true).Complete();

        AssertHeader(ms.ToArray(), 16000, 1, dataBytes: 0);
    }

    [Fact]
    public void Flush_MakesPartialFileValid_AndWritingContinues()
    {
        var ms = new MemoryStream();
        var wav = new WavWriter(ms, leaveOpen: true);
        wav.Write(new short[100]);
        wav.Flush();

        AssertHeader(ms.ToArray(), 16000, 1, dataBytes: 200);

        wav.Write(new short[50]);
        wav.Complete();
        AssertHeader(ms.ToArray(), 16000, 1, dataBytes: 300);
    }

    [Fact]
    public void Complete_IsIdempotent_AndWriteAfterCompleteThrows()
    {
        var ms = new MemoryStream();
        var wav = new WavWriter(ms, leaveOpen: true);
        wav.Complete();
        wav.Complete();

        Assert.Throws<ObjectDisposedException>(() => wav.Write(new short[1]));
    }

    [Fact]
    public void NonSeekableStream_IsRejected()
    {
        Assert.Throws<ArgumentException>(() => new WavWriter(new NonSeekableStream()));
    }

    private sealed class NonSeekableStream : MemoryStream
    {
        public override bool CanSeek => false;
    }
}
