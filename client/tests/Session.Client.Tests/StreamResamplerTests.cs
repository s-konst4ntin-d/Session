using System.Buffers.Binary;
using Session.Client.Core.Audio;

namespace Session.Client.Tests;

public class StreamResamplerTests
{
    private static byte[] FloatSine(int rate, int channels, double freq, double amplitude, double seconds, bool rightSilent = false)
    {
        int frames = (int)(rate * seconds);
        var bytes = new byte[frames * channels * 4];
        for (int i = 0; i < frames; i++)
        {
            float v = (float)(amplitude * Math.Sin(2 * Math.PI * freq * i / rate));
            for (int c = 0; c < channels; c++)
            {
                float sample = rightSilent && c == 1 ? 0f : v;
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan((i * channels + c) * 4), sample);
            }
        }
        return bytes;
    }

    private static byte[] Pcm16Sine(int rate, double freq, double amplitude, double seconds)
    {
        int frames = (int)(rate * seconds);
        var bytes = new byte[frames * 2];
        for (int i = 0; i < frames; i++)
        {
            short v = (short)Math.Round(amplitude * 32767 * Math.Sin(2 * Math.PI * freq * i / rate));
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2), v);
        }
        return bytes;
    }

    /// <summary>Пиковая амплитуда и RMS средней части (края пропускаем: там затухание фильтра).</summary>
    private static (double peak, double rms) MiddleLevels(short[] samples)
    {
        var middle = samples.AsSpan(samples.Length / 10, samples.Length * 8 / 10);
        var level = LevelMeter.Measure(middle);
        return (level.Peak, level.Rms);
    }

    private static int ZeroCrossings(short[] samples)
    {
        int n = 0;
        for (int i = 1; i < samples.Length; i++)
            if (samples[i - 1] < 0 && samples[i] >= 0) n++;
        return n;
    }

    [Fact]
    public void Float48kStereo_To16kMono_KeepsDurationAndAmplitude()
    {
        var input = FloatSine(48000, 2, 1000, 0.5, 1.0);
        var output = StreamResampler.ResampleAll(input, new AudioFormat(48000, 2, SampleEncoding.Float32));

        Assert.InRange(output.Length, 16000 - 2, 16000 + 2);
        var (peak, rms) = MiddleLevels(output);
        Assert.InRange(peak, 0.5 * 0.98, 0.5 * 1.02);
        Assert.InRange(rms, 0.5 / Math.Sqrt(2) * 0.98, 0.5 / Math.Sqrt(2) * 1.02);
        // частота сохранилась: 1000 периодов за секунду
        Assert.InRange(ZeroCrossings(output), 998, 1002);
    }

    [Fact]
    public void Pcm16Mono_44100_To16k_KeepsDurationAndAmplitude()
    {
        var input = Pcm16Sine(44100, 1000, 0.5, 1.0);
        var output = StreamResampler.ResampleAll(input, new AudioFormat(44100, 1, SampleEncoding.Pcm16));

        Assert.InRange(output.Length, 16000 - 2, 16000 + 2);
        var (peak, rms) = MiddleLevels(output);
        Assert.InRange(peak, 0.5 * 0.98, 0.5 * 1.02);
        Assert.InRange(rms, 0.5 / Math.Sqrt(2) * 0.98, 0.5 / Math.Sqrt(2) * 1.02);
        Assert.InRange(ZeroCrossings(output), 998, 1002);
    }

    [Fact]
    public void Stereo_IsDownmixedByAveraging()
    {
        var input = FloatSine(48000, 2, 1000, 0.5, 1.0, rightSilent: true);
        var output = StreamResampler.ResampleAll(input, new AudioFormat(48000, 2, SampleEncoding.Float32));

        var (peak, _) = MiddleLevels(output);
        Assert.InRange(peak, 0.25 * 0.98, 0.25 * 1.02);
    }

    [Fact]
    public void FrequencyAboveOutputNyquist_IsAttenuated()
    {
        // 12 кГц при выходе 16 кГц дал бы алиасинг без фильтра
        var input = FloatSine(48000, 1, 12000, 0.5, 1.0);
        var output = StreamResampler.ResampleAll(input, new AudioFormat(48000, 1, SampleEncoding.Float32));

        var (peak, _) = MiddleLevels(output);
        Assert.True(peak < 0.5 * 0.02, $"Пик {peak} — алиасинг не подавлен");
    }

    [Fact]
    public void Chunking_DoesNotChangeResult_EvenWithPartialFrames()
    {
        var input = FloatSine(48000, 2, 440, 0.4, 0.5);
        var format = new AudioFormat(48000, 2, SampleEncoding.Float32);
        var whole = StreamResampler.ResampleAll(input, format);

        var resampler = new StreamResampler(format);
        var parts = new List<short>();
        int pos = 0, chunk = 1001;   // не кратно размеру кадра (8 байт)
        while (pos < input.Length)
        {
            int take = Math.Min(chunk, input.Length - pos);
            parts.AddRange(resampler.Process(input.AsSpan(pos, take)));
            pos += take;
        }
        parts.AddRange(resampler.Flush());

        Assert.Equal(whole, parts.ToArray());
    }

    [Theory]
    [InlineData(SampleEncoding.Pcm16)]
    [InlineData(SampleEncoding.Pcm24)]
    [InlineData(SampleEncoding.Pcm32)]
    [InlineData(SampleEncoding.Float32)]
    public void AllEncodings_DecodeToSameLevel(SampleEncoding encoding)
    {
        // Постоянное значение 0.25 от полной шкалы: после ресемплинга в середине ≈ 8192
        var format = new AudioFormat(48000, 1, encoding);
        int bps = format.BytesPerSample;
        var input = new byte[48000 * bps];
        for (int i = 0; i < 48000; i++)
        {
            var dst = input.AsSpan(i * bps, bps);
            switch (encoding)
            {
                case SampleEncoding.Pcm16: BinaryPrimitives.WriteInt16LittleEndian(dst, 8192); break;
                case SampleEncoding.Pcm24:
                    int v = 0x200000;
                    dst[0] = (byte)v; dst[1] = (byte)(v >> 8); dst[2] = (byte)(v >> 16);
                    break;
                case SampleEncoding.Pcm32: BinaryPrimitives.WriteInt32LittleEndian(dst, 0x20000000); break;
                default: BinaryPrimitives.WriteSingleLittleEndian(dst, 0.25f); break;
            }
        }

        var output = StreamResampler.ResampleAll(input, format);
        Assert.InRange(output[output.Length / 2], 8192 - 40, 8192 + 40);
    }

    [Fact]
    public void Pcm24_NegativeValue_IsSignExtended()
    {
        var format = new AudioFormat(16000, 1, SampleEncoding.Pcm24);
        // -0.5 в 24 бит = 0xC00000
        byte[] input = [0x00, 0x00, 0xC0];
        var output = StreamResampler.ResampleAll(input, format);
        Assert.Equal(new short[] { -16384 }, output);
    }

    [Fact]
    public void SameRateMono_PassesThroughUnchanged()
    {
        var format = new AudioFormat(16000, 1, SampleEncoding.Pcm16);
        var input = Pcm16Sine(16000, 500, 0.3, 0.1);
        var output = StreamResampler.ResampleAll(input, format);

        Assert.Equal(input.Length / 2, output.Length);
        for (int i = 0; i < output.Length; i++)
            Assert.Equal(BinaryPrimitives.ReadInt16LittleEndian(input.AsSpan(i * 2)), output[i]);
    }

    [Fact]
    public void FloatOverFullScale_IsClipped_NotWrapped()
    {
        var format = new AudioFormat(16000, 1, SampleEncoding.Float32);
        var input = new byte[8];
        BinaryPrimitives.WriteSingleLittleEndian(input, 2.0f);
        BinaryPrimitives.WriteSingleLittleEndian(input.AsSpan(4), -2.0f);
        var output = StreamResampler.ResampleAll(input, format);
        Assert.Equal(new short[] { short.MaxValue, short.MinValue }, output);
    }

    [Fact]
    public void InvalidFormat_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new StreamResampler(new AudioFormat(0, 2, SampleEncoding.Pcm16)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new StreamResampler(new AudioFormat(48000, 0, SampleEncoding.Pcm16)));
    }
}
