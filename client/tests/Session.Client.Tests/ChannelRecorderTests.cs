using System.Buffers.Binary;
using Session.Client.Core.Audio;

namespace Session.Client.Tests;

public class ChannelRecorderTests
{
    private static readonly AudioFormat Mono16k = new(16000, 1, SampleEncoding.Pcm16);

    private static byte[] Tone(double seconds, double amplitude)
    {
        int n = (int)(16000 * seconds);
        var bytes = new byte[n * 2];
        for (int i = 0; i < n; i++)
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2),
                (short)Math.Round(amplitude * 32767 * Math.Sin(2 * Math.PI * 440 * i / 16000)));
        return bytes;
    }

    private static int DataBytes(MemoryStream ms) =>
        (int)BinaryPrimitives.ReadUInt32LittleEndian(ms.ToArray().AsSpan(40));

    [Fact]
    public void Append_WritesResampledSamples()
    {
        var ms = new MemoryStream();
        var rec = new ChannelRecorder(ms, Mono16k);
        rec.Append(Tone(1.0, 0.5));
        var stats = rec.Complete();

        Assert.Equal(16000, DataBytes(ms) / 2);
        Assert.InRange(stats.Duration.TotalSeconds, 0.999, 1.001);
        Assert.InRange(stats.PeakDbfs, -6.1, -5.9);
    }

    [Fact]
    public void FillSilence_InsertsSilenceWhenNoDataForLongerThanThreshold()
    {
        var ms = new MemoryStream();
        var rec = new ChannelRecorder(ms, Mono16k, TimeSpan.FromMilliseconds(200));

        rec.FillSilence(TimeSpan.FromSeconds(1));   // данных не было целую секунду
        Assert.Equal(1.0, rec.Duration.TotalSeconds, 3);

        rec.Complete();
        Assert.Equal(16000, DataBytes(ms) / 2);
    }

    [Fact]
    public void FillSilence_DoesNothingWithinThreshold()
    {
        var ms = new MemoryStream();
        var rec = new ChannelRecorder(ms, Mono16k, TimeSpan.FromMilliseconds(200));
        rec.Append(Tone(1.0, 0.3));

        rec.FillSilence(TimeSpan.FromSeconds(1.1));   // отставание 100 мс < порога

        Assert.Equal(1.0, rec.Duration.TotalSeconds, 3);
    }

    [Fact]
    public void Complete_PadsToRequestedDuration_SoTracksHaveEqualLength()
    {
        var a = new MemoryStream();
        var b = new MemoryStream();
        var recA = new ChannelRecorder(a, Mono16k);
        var recB = new ChannelRecorder(b, Mono16k);
        recA.Append(Tone(2.0, 0.3));
        recB.Append(Tone(0.5, 0.3));

        var target = TimeSpan.FromSeconds(2);
        recA.Complete(target);
        recB.Complete(target);

        Assert.Equal(DataBytes(a), DataBytes(b));
        Assert.Equal(32000, DataBytes(a) / 2);
    }

    [Fact]
    public void Stats_ActiveFraction_CountsLoudBlocksOnly()
    {
        var ms = new MemoryStream();
        var rec = new ChannelRecorder(ms, Mono16k);
        rec.Append(Tone(1.0, 0.5));
        rec.Append(new byte[16000 * 2]);   // секунда тишины

        var stats = rec.Complete();

        Assert.InRange(stats.ActiveFraction, 0.48, 0.52);
        Assert.Equal(2.0, stats.Duration.TotalSeconds, 3);
    }

    [Fact]
    public void TakeLevel_ReportsRecentSignalThenSilence()
    {
        var rec = new ChannelRecorder(new MemoryStream(), Mono16k);
        rec.Append(Tone(0.1, 0.5));

        Assert.InRange(rec.TakeLevel().PeakDbfs, -6.1, -5.9);
        Assert.Equal(LevelReading.Silence, rec.TakeLevel());
    }

    [Fact]
    public void AppendAfterComplete_IsIgnored()
    {
        var ms = new MemoryStream();
        var rec = new ChannelRecorder(ms, Mono16k);
        rec.Complete();

        rec.Append(Tone(0.1, 0.5));
        rec.FillSilence(TimeSpan.FromSeconds(5));

        Assert.Equal(0, rec.Duration.TotalSeconds);
    }
}
