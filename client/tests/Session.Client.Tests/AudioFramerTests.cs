using System.Buffers.Binary;
using Session.Client.Core.Audio;
using Session.Client.Core.Protocol;

namespace Session.Client.Tests;

public class AudioFramerTests
{
    private const long Ms = 1000;   // мкс

    private static (AudioFramer Framer, List<AudioFrame> Frames) Create(
        AudioChannel channel = AudioChannel.Remote, int frameMs = 20, uint firstSeq = 0)
    {
        var frames = new List<AudioFrame>();
        return (new AudioFramer(channel, frameMs, frames.Add, firstSeq: firstSeq), frames);
    }

    private static short[] Ramp(int count, int start = 0) =>
        Enumerable.Range(start, count).Select(i => (short)(i % 20000 - 10000)).ToArray();

    [Fact]
    public void Splits_stream_into_20ms_frames_with_sequential_seq_and_times()
    {
        var (framer, frames) = Create();
        // 100 мс данных одним блоком, пришедших в момент 1 000 мс → якорь 900 мс.
        framer.Push(Ramp(1600), arrivalUs: 1000 * Ms);

        Assert.Equal(5, frames.Count);
        for (int i = 0; i < frames.Count; i++)
        {
            Assert.Equal((uint)i, frames[i].Seq);
            Assert.Equal((ulong)(900 * Ms + i * 20 * Ms), frames[i].CaptureTimeUs);
            Assert.Equal(640, frames[i].Pcm.Length);
            Assert.False(frames[i].Resync);
            Assert.Equal(AudioChannel.Remote, frames[i].Channel);
        }
    }

    [Fact]
    public void Pcm_bytes_are_samples_little_endian_in_order()
    {
        var (framer, frames) = Create();
        var samples = Ramp(640);

        framer.Push(samples, 100 * Ms);

        Assert.Equal(2, frames.Count);
        var all = frames.SelectMany(f => f.Pcm).ToArray();
        for (int i = 0; i < samples.Length; i++)
            Assert.Equal(samples[i], BinaryPrimitives.ReadInt16LittleEndian(all.AsSpan(i * 2)));
    }

    [Fact]
    public void Arbitrary_chunk_boundaries_do_not_change_frames()
    {
        var samples = Ramp(3200);
        var (whole, wholeFrames) = Create();
        whole.Push(samples, 200 * Ms);

        var (chunked, chunkedFrames) = Create();
        int pos = 0;
        long clock = 0;
        foreach (int size in new[] { 100, 333, 1, 640, 17, 1000, 1109 })
        {
            clock += size * 125 / 2;
            chunked.Push(samples.AsSpan(pos, size), clock);
            pos += size;
        }

        Assert.Equal(10, wholeFrames.Count);
        Assert.Equal(wholeFrames.Count, chunkedFrames.Count);
        for (int i = 0; i < wholeFrames.Count; i++)
        {
            Assert.Equal(wholeFrames[i].Pcm, chunkedFrames[i].Pcm);
            Assert.Equal(wholeFrames[i].Seq, chunkedFrames[i].Seq);
        }
    }

    [Fact]
    public void Incomplete_tail_is_held_until_enough_samples()
    {
        var (framer, frames) = Create();

        framer.Push(Ramp(319), 100 * Ms);
        Assert.Empty(frames);

        framer.Push(Ramp(1), 120 * Ms);
        Assert.Single(frames);
    }

    [Fact]
    public void Frames_of_40ms_have_1280_bytes_and_40ms_step()
    {
        var (framer, frames) = Create(frameMs: 40);

        framer.Push(Ramp(1280), 500 * Ms);

        Assert.Equal(2, frames.Count);
        Assert.All(frames, f => Assert.Equal(1280, f.Pcm.Length));
        Assert.Equal(40_000UL, frames[1].CaptureTimeUs - frames[0].CaptureTimeUs);
    }

    [Fact]
    public void Channels_have_independent_sequences_and_share_time_scale()
    {
        var mic = new List<AudioFrame>();
        var remote = new List<AudioFrame>();
        var micFramer = new AudioFramer(AudioChannel.Mic, 20, mic.Add);
        var remoteFramer = new AudioFramer(AudioChannel.Remote, 20, remote.Add);

        remoteFramer.Push(Ramp(960), 1000 * Ms);  // 3 кадра, якорь 940 мс
        micFramer.Push(Ramp(320), 1000 * Ms);     // 1 кадр, якорь 980 мс

        Assert.Equal(3, remote.Count);
        Assert.Single(mic);
        Assert.Equal(0u, mic[0].Seq);
        Assert.Equal(0u, remote[0].Seq);
        Assert.Equal(980UL * Ms, mic[0].CaptureTimeUs);
        Assert.Equal(940UL * Ms, remote[0].CaptureTimeUs);
    }

    [Fact]
    public void First_time_is_clamped_to_zero()
    {
        var (framer, frames) = Create();

        framer.Push(Ramp(320), arrivalUs: 5 * Ms);   // якорь был бы -15 мс

        Assert.Equal(0UL, frames[0].CaptureTimeUs);
    }

    [Fact]
    public void Seq_wraps_around_uint32()
    {
        var (framer, frames) = Create(firstSeq: uint.MaxValue - 1);

        framer.Push(Ramp(960), 100 * Ms);

        Assert.Equal([uint.MaxValue - 1, uint.MaxValue, 0u], frames.Select(f => f.Seq).ToArray());
    }

    // ---------- тишина, когда блоки не приходят (process loopback) ----------

    [Fact]
    public void Tick_fills_silence_when_no_data_longer_than_threshold()
    {
        var (framer, frames) = Create();
        framer.Push(Ramp(320), 1000 * Ms);   // якорь 980 мс, один кадр до 1000 мс
        frames.Clear();

        framer.Tick(1100 * Ms);              // дефицит 100 мс < 200 мс → ничего
        Assert.Empty(frames);

        framer.Tick(1300 * Ms);              // дефицит 300 мс → 15 кадров тишины
        Assert.Equal(15, frames.Count);
        Assert.All(frames, f => Assert.All(f.Pcm, b => Assert.Equal(0, b)));
        Assert.Equal(1000UL * Ms, frames[0].CaptureTimeUs);
        Assert.Equal(1u, frames[0].Seq);
        Assert.False(frames[0].Resync);
    }

    [Fact]
    public void Data_after_silence_continues_contiguously()
    {
        var (framer, frames) = Create();
        framer.Push(Ramp(320), 1000 * Ms);
        framer.Tick(1400 * Ms);              // тишина до 1400 мс → кадры 1..20
        frames.Clear();

        framer.Push(Ramp(320, 7), 1420 * Ms);  // блок [1400, 1420) мс

        Assert.Single(frames);
        Assert.Equal(21u, frames[0].Seq);
        Assert.Equal(1400UL * Ms, frames[0].CaptureTimeUs);
    }

    [Fact]
    public void Late_chunk_after_pause_in_delivery_inserts_silence_for_the_hole()
    {
        var (framer, frames) = Create();
        framer.Push(Ramp(320), 1000 * Ms);    // [980,1000)
        frames.Clear();

        framer.Push(Ramp(320), 2020 * Ms);    // блок [2000,2020): дыра [1000,2000) = 1 с

        Assert.Equal(51, frames.Count);       // 50 кадров тишины + кадр данных
        Assert.Equal(2000UL * Ms, frames[^1].CaptureTimeUs);
        Assert.Equal(Enumerable.Range(1, 51).Select(i => (uint)i), frames.Select(f => f.Seq));
        Assert.All(frames.Take(50), f => Assert.All(f.Pcm, b => Assert.Equal(0, b)));
    }

    [Fact]
    public void Small_jitter_below_threshold_does_not_insert_silence()
    {
        var (framer, frames) = Create();
        framer.Push(Ramp(160), 1000 * Ms);        // [990,1000)
        framer.Push(Ramp(160), 1060 * Ms);        // блок [1050,1060): дыра 50 мс < 200 мс

        Assert.Single(frames);                    // 320 сэмплов — один кадр, тишины нет
    }

    [Fact]
    public void Huge_gap_is_not_filled_but_marked_resync()
    {
        var (framer, frames) = Create();
        framer.Push(Ramp(320), 1000 * Ms);
        frames.Clear();

        framer.Push(Ramp(320), 600_000 * Ms);     // 10 минут тишины/сна

        Assert.Single(frames);
        Assert.True(frames[0].Resync);
        Assert.Equal(1u, frames[0].Seq);
        Assert.Equal(600_000UL * Ms - 20 * Ms, frames[0].CaptureTimeUs);
    }

    [Fact]
    public void Resync_after_pause_marks_only_first_frame_and_keeps_seq()
    {
        var (framer, frames) = Create();
        framer.Push(Ramp(640), 100 * Ms);          // кадры 0, 1
        frames.Clear();

        framer.Resync();
        framer.Push(Ramp(960), 5000 * Ms);         // кадры 2, 3, 4

        Assert.Equal(3, frames.Count);
        Assert.Equal([2u, 3u, 4u], frames.Select(f => f.Seq).ToArray());
        Assert.Equal([true, false, false], frames.Select(f => f.Resync).ToArray());
        Assert.Equal(5000UL * Ms - 60 * Ms, frames[0].CaptureTimeUs);
    }

    [Fact]
    public void Resync_drops_incomplete_tail()
    {
        var (framer, frames) = Create();
        framer.Push(Ramp(100), 100 * Ms);

        framer.Resync();
        framer.Push(Ramp(320), 1000 * Ms);

        Assert.Single(frames);
        Assert.Equal(0u, frames[0].Seq);   // кадр из «хвоста» не вышел, seq не потрачен
    }

    [Fact]
    public void Rejects_invalid_frame_length()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioFramer(AudioChannel.Mic, 30, _ => { }));
    }
}
