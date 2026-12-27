namespace Session.Client.Core.Audio;

/// <summary>Уровень сигнала: линейные RMS и пик (0..1 от полной шкалы).</summary>
public readonly record struct LevelReading(double Rms, double Peak)
{
    public static LevelReading Silence => new(0, 0);

    public double RmsDbfs => LevelMeter.ToDbfs(Rms);

    public double PeakDbfs => LevelMeter.ToDbfs(Peak);
}

/// <summary>Измеритель уровня (RMS/peak, dBFS). Экземпляр потокобезопасен и копит данные между вызовами <see cref="Take"/>.</summary>
public sealed class LevelMeter
{
    /// <summary>Значение dBFS для тишины (вместо минус бесконечности).</summary>
    public const double FloorDbfs = -120.0;

    private readonly object _gate = new();
    private double _sumSquares;
    private double _peak;
    private long _count;

    public static double ToDbfs(double linear) =>
        linear <= 1e-6 ? FloorDbfs : Math.Max(FloorDbfs, 20.0 * Math.Log10(linear));

    public static LevelReading Measure(ReadOnlySpan<short> samples)
    {
        if (samples.IsEmpty) return LevelReading.Silence;
        double sum = 0, peak = 0;
        foreach (short s in samples)
        {
            double v = Math.Abs(s / 32768.0);
            sum += v * v;
            if (v > peak) peak = v;
        }
        return new LevelReading(Math.Sqrt(sum / samples.Length), peak);
    }

    public static LevelReading Measure(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty) return LevelReading.Silence;
        double sum = 0, peak = 0;
        foreach (float s in samples)
        {
            double v = Math.Abs((double)s);
            sum += v * v;
            if (v > peak) peak = v;
        }
        return new LevelReading(Math.Sqrt(sum / samples.Length), peak);
    }

    public void Add(ReadOnlySpan<short> samples)
    {
        double sum = 0, peak = 0;
        foreach (short s in samples)
        {
            double v = Math.Abs(s / 32768.0);
            sum += v * v;
            if (v > peak) peak = v;
        }
        lock (_gate)
        {
            _sumSquares += sum;
            _count += samples.Length;
            if (peak > _peak) _peak = peak;
        }
    }

    /// <summary>Уровень накопленного с прошлого вызова; затем сбрасывает накопление.</summary>
    public LevelReading Take()
    {
        lock (_gate)
        {
            var reading = _count == 0
                ? LevelReading.Silence
                : new LevelReading(Math.Sqrt(_sumSquares / _count), _peak);
            _sumSquares = 0;
            _peak = 0;
            _count = 0;
            return reading;
        }
    }
}

/// <summary>Текстовый индикатор уровня для консоли.</summary>
public static class LevelBar
{
    public static string Render(double dbfs, int width = 24, double minDbfs = -60.0)
    {
        double clamped = Math.Clamp(dbfs, minDbfs, 0.0);
        int filled = (int)Math.Round((clamped - minDbfs) / -minDbfs * width);
        return new string('#', filled) + new string('.', width - filled);
    }
}
