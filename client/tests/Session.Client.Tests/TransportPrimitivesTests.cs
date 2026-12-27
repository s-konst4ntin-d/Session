using Session.Client.Core.Audio;
using Session.Client.Core.Protocol;
using Session.Client.Core.Transport;

namespace Session.Client.Tests;

public class AudioSendQueueTests
{
    private static AudioFrame Frame(AudioChannel channel, uint seq) =>
        new(channel, seq, seq * 20_000UL, false, new byte[640]);

    [Fact]
    public void Preserves_order_under_capacity()
    {
        var queue = new AudioSendQueue(10);
        for (uint i = 0; i < 5; i++) queue.Enqueue(Frame(AudioChannel.Remote, i));

        var seqs = new List<uint>();
        while (queue.TryDequeue(out var f)) seqs.Add(f!.Seq);

        Assert.Equal([0u, 1u, 2u, 3u, 4u], seqs);
        Assert.Equal(0, queue.TotalDropped);
    }

    [Fact]
    public void Overflow_drops_oldest_frames_keeps_seq_of_survivors_and_counts_losses()
    {
        var queue = new AudioSendQueue(4);
        for (uint i = 0; i < 10; i++) queue.Enqueue(Frame(AudioChannel.Remote, i));

        var seqs = new List<uint>();
        while (queue.TryDequeue(out var f)) seqs.Add(f!.Seq);

        Assert.Equal([6u, 7u, 8u, 9u], seqs);   // самые новые, seq не перенумерованы
        Assert.Equal(6, queue.DroppedRemote);
        Assert.Equal(0, queue.DroppedMic);
        Assert.Equal(6, queue.TotalDropped);
    }

    [Fact]
    public void Losses_are_counted_per_channel()
    {
        var queue = new AudioSendQueue(2);
        queue.Enqueue(Frame(AudioChannel.Mic, 0));
        queue.Enqueue(Frame(AudioChannel.Remote, 0));
        queue.Enqueue(Frame(AudioChannel.Remote, 1));   // вытесняет mic 0
        queue.Enqueue(Frame(AudioChannel.Remote, 2));   // вытесняет remote 0

        Assert.Equal(1, queue.Dropped(AudioChannel.Mic));
        Assert.Equal(1, queue.Dropped(AudioChannel.Remote));
    }

    [Fact]
    public async Task Enqueue_never_blocks_even_without_reader()
    {
        var queue = new AudioSendQueue(8);

        await Task.Run(() =>
        {
            for (uint i = 0; i < 100_000; i++) queue.Enqueue(Frame(AudioChannel.Mic, i));
        }).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(8, queue.Count);
        Assert.Equal(100_000 - 8, queue.DroppedMic);
    }

    [Fact]
    public void Clear_empties_queue_without_resetting_counters()
    {
        var queue = new AudioSendQueue(2);
        for (uint i = 0; i < 5; i++) queue.Enqueue(Frame(AudioChannel.Mic, i));

        queue.Clear();

        Assert.Equal(0, queue.Count);
        Assert.Equal(3, queue.DroppedMic);
    }

    [Fact]
    public async Task WaitToRead_completes_when_frame_arrives()
    {
        var queue = new AudioSendQueue(2);
        var wait = queue.WaitToReadAsync(CancellationToken.None).AsTask();
        Assert.False(wait.IsCompleted);

        queue.Enqueue(Frame(AudioChannel.Mic, 0));

        Assert.True(await wait.WaitAsync(TimeSpan.FromSeconds(5)));
    }
}

public class ReconnectPolicyTests
{
    [Fact]
    public void Ceiling_follows_1_2_4_8_16_then_capped_at_30_seconds()
    {
        var policy = new ReconnectPolicy();

        var seconds = Enumerable.Range(0, 8).Select(i => policy.Ceiling(i).TotalSeconds).ToArray();

        Assert.Equal([1.0, 2.0, 4.0, 8.0, 16.0, 30.0, 30.0, 30.0], seconds);
    }

    [Fact]
    public void Ceiling_does_not_overflow_for_large_attempt_numbers()
    {
        Assert.Equal(30, new ReconnectPolicy().Ceiling(100_000).TotalSeconds);
    }

    [Theory]
    [InlineData(0.0, 0.0)]
    [InlineData(0.5, 4.0)]     // попытка 3: граница 8 с
    [InlineData(1.0, 8.0)]
    public void Delay_is_full_jitter_within_zero_and_ceiling(double random, double expectedSeconds)
    {
        var policy = new ReconnectPolicy(random: () => random);

        Assert.Equal(expectedSeconds, policy.NextDelay(3).TotalSeconds, precision: 6);
    }

    [Fact]
    public void Random_delays_never_exceed_ceiling()
    {
        var policy = new ReconnectPolicy();

        for (int attempt = 0; attempt < 12; attempt++)
        for (int i = 0; i < 200; i++)
        {
            var delay = policy.NextDelay(attempt);
            Assert.InRange(delay, TimeSpan.Zero, policy.Ceiling(attempt));
        }
    }

    [Fact]
    public void Out_of_range_random_is_clamped()
    {
        Assert.Equal(1.0, new ReconnectPolicy(random: () => 7.0).NextDelay(0).TotalSeconds);
        Assert.Equal(0.0, new ReconnectPolicy(random: () => -3.0).NextDelay(0).TotalSeconds);
    }

    [Fact]
    public void Invalid_bounds_are_rejected()
    {
        Assert.Throws<ArgumentException>(() => new ReconnectPolicy(TimeSpan.Zero));
        Assert.Throws<ArgumentException>(() => new ReconnectPolicy(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1)));
    }
}

public class AudioRingBufferTests
{
    private static AudioFrame Frame(uint seq, AudioChannel channel = AudioChannel.Remote) =>
        new(channel, seq, seq * 20_000UL, false, new byte[640]);

    [Fact]
    public void Thirty_seconds_of_20ms_frames_is_1500_frames_and_older_are_evicted()
    {
        var buffer = AudioRingBuffer.ForDuration(AudioChannel.Remote, 30, 20);
        Assert.Equal(1500, buffer.Capacity);

        for (uint i = 0; i < 1600; i++) buffer.Append(Frame(i));

        Assert.Equal(1500, buffer.Count);
        var all = buffer.GetFramesAfter(null);
        Assert.Equal(100u, all[0].Seq);
        Assert.Equal(1599u, all[^1].Seq);
    }

    [Fact]
    public void Forty_ms_frames_halve_the_frame_count()
    {
        Assert.Equal(750, AudioRingBuffer.ForDuration(AudioChannel.Mic, 30, 40).Capacity);
    }

    [Fact]
    public void GetFramesAfter_returns_only_newer_frames_in_order()
    {
        var buffer = new AudioRingBuffer(AudioChannel.Remote, 10);
        for (uint i = 0; i < 6; i++) buffer.Append(Frame(i));

        Assert.Equal([3u, 4u, 5u], buffer.GetFramesAfter(2).Select(f => f.Seq).ToArray());
        Assert.Empty(buffer.GetFramesAfter(5));
        Assert.Equal(6, buffer.GetFramesAfter(null).Count);
    }

    [Fact]
    public void Works_across_uint32_wraparound()
    {
        var buffer = new AudioRingBuffer(AudioChannel.Remote, 10);
        foreach (uint seq in new[] { uint.MaxValue - 1, uint.MaxValue, 0u, 1u })
            buffer.Append(Frame(seq));

        Assert.Equal([0u, 1u], buffer.GetFramesAfter(uint.MaxValue).Select(f => f.Seq).ToArray());

        buffer.TrimUpTo(0);
        Assert.Equal([1u], buffer.GetFramesAfter(null).Select(f => f.Seq).ToArray());
    }

    [Fact]
    public void TrimUpTo_removes_acknowledged_frames_inclusive()
    {
        var buffer = new AudioRingBuffer(AudioChannel.Remote, 10);
        for (uint i = 0; i < 6; i++) buffer.Append(Frame(i));

        buffer.TrimUpTo(3);

        Assert.Equal([4u, 5u], buffer.GetFramesAfter(null).Select(f => f.Seq).ToArray());
        buffer.TrimUpTo(100);   // ACK из будущего не ломает буфер
        Assert.Equal(0, buffer.Count);
    }

    [Fact]
    public void Rejects_frames_of_another_channel_and_supports_clear()
    {
        var buffer = new AudioRingBuffer(AudioChannel.Remote, 4);

        Assert.Throws<ArgumentException>(() => buffer.Append(Frame(0, AudioChannel.Mic)));

        buffer.Append(Frame(0));
        buffer.Clear();
        Assert.Equal(0, buffer.Count);
        buffer.Append(Frame(7));
        Assert.Equal(7u, buffer.GetFramesAfter(null)[0].Seq);
    }
}
