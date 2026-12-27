namespace Session.Client.Core.Audio;

/// <summary>Итоги записи канала.</summary>
public readonly record struct RecorderStats(TimeSpan Duration, double PeakDbfs, double RmsDbfs, double ActiveFraction);

/// <summary>
/// Один канал записи: входные данные → 16 кГц mono PCM16 → WAV, живой уровень и статистика.
/// Если данных нет дольше порога (process loopback не присылает пакеты при тишине), вставляется тишина
/// по часам, чтобы дорожки микрофона и процесса оставались синхронными.
/// </summary>
public sealed class ChannelRecorder : IDisposable
{
    private const int SampleRate = StreamResampler.OutputSampleRate;
    private const int BlockSamples = SampleRate / 10;     // блок статистики 100 мс
    private const double ActiveThresholdDbfs = -50.0;

    private readonly object _gate = new();
    private readonly WavWriter _wav;
    private readonly StreamResampler _resampler;
    private readonly LevelMeter _meter = new();
    private readonly long _gapThresholdSamples;
    private long _written;
    private bool _completed;

    private double _sumSquares;
    private int _peakRaw;
    private int _blockCount;
    private double _blockSum;
    private long _blocks;
    private long _activeBlocks;

    public ChannelRecorder(Stream output, AudioFormat inputFormat, TimeSpan? gapThreshold = null)
    {
        _wav = new WavWriter(output, SampleRate, 1);
        _resampler = new StreamResampler(inputFormat);
        _gapThresholdSamples = (long)((gapThreshold ?? TimeSpan.FromMilliseconds(200)).TotalSeconds * SampleRate);
    }

    public TimeSpan Duration
    {
        get { lock (_gate) return TimeSpan.FromSeconds((double)_written / SampleRate); }
    }

    /// <summary>Принимает порцию данных в формате входа.</summary>
    public void Append(ReadOnlySpan<byte> data)
    {
        lock (_gate)
        {
            if (_completed) return;
            Emit(_resampler.Process(data));
        }
    }

    /// <summary>Если данных нет дольше порога, дописывает тишину до <paramref name="elapsed"/> от старта записи.</summary>
    public void FillSilence(TimeSpan elapsed)
    {
        lock (_gate)
        {
            if (_completed) return;
            long deficit = (long)(elapsed.TotalSeconds * SampleRate) - _written;
            if (deficit >= _gapThresholdSamples) EmitSilence(deficit);
        }
    }

    /// <summary>Уровень с прошлого вызова (для индикатора).</summary>
    public LevelReading TakeLevel() => _meter.Take();

    public void FlushHeader()
    {
        lock (_gate)
        {
            if (!_completed) _wav.Flush();
        }
    }

    public RecorderStats GetStats()
    {
        lock (_gate) return BuildStats();
    }

    /// <summary>Завершает запись; при <paramref name="padTo"/> дополняет тишиной до этой длительности.</summary>
    public RecorderStats Complete(TimeSpan? padTo = null)
    {
        lock (_gate)
        {
            if (_completed) return BuildStats();
            Emit(_resampler.Flush());
            if (padTo is TimeSpan target)
            {
                long deficit = (long)(target.TotalSeconds * SampleRate) - _written;
                if (deficit > 0) EmitSilence(deficit);
            }
            _wav.Complete();
            _completed = true;
            return BuildStats();
        }
    }

    public void Dispose() => Complete();

    private void EmitSilence(long samples)
    {
        var zeros = new short[SampleRate];
        while (samples > 0)
        {
            int n = (int)Math.Min(samples, zeros.Length);
            Emit(zeros.AsSpan(0, n));
            samples -= n;
        }
    }

    private void Emit(ReadOnlySpan<short> samples)
    {
        if (samples.IsEmpty) return;
        _wav.Write(samples);
        _meter.Add(samples);
        _written += samples.Length;

        foreach (short s in samples)
        {
            double v = s / 32768.0;
            _sumSquares += v * v;
            int abs = Math.Abs((int)s);
            if (abs > _peakRaw) _peakRaw = abs;
            _blockSum += v * v;
            if (++_blockCount == BlockSamples) CloseBlock();
        }
    }

    private void CloseBlock()
    {
        _blocks++;
        if (LevelMeter.ToDbfs(Math.Sqrt(_blockSum / _blockCount)) > ActiveThresholdDbfs) _activeBlocks++;
        _blockSum = 0;
        _blockCount = 0;
    }

    private RecorderStats BuildStats()
    {
        long blocks = _blocks;
        long active = _activeBlocks;
        if (_blockCount > 0)
        {
            blocks++;
            if (LevelMeter.ToDbfs(Math.Sqrt(_blockSum / _blockCount)) > ActiveThresholdDbfs) active++;
        }
        double rms = _written == 0 ? 0 : Math.Sqrt(_sumSquares / _written);
        return new RecorderStats(
            TimeSpan.FromSeconds((double)_written / SampleRate),
            LevelMeter.ToDbfs(_peakRaw / 32768.0),
            LevelMeter.ToDbfs(rms),
            blocks == 0 ? 0 : (double)active / blocks);
    }
}
