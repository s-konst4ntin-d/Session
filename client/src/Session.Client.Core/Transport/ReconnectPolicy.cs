namespace Session.Client.Core.Transport;

/// <summary>
/// Расписание переподключения (shared/protocol.md §6.2): верхняя граница задержки 1, 2, 4, 8, … с, максимум 30 с;
/// реальная задержка — полный jitter, равномерно в [0, граница]. Счётчик попыток сбрасывает вызывающий
/// после успешного <c>hello_ack</c>.
/// </summary>
public sealed class ReconnectPolicy
{
    private readonly Func<double> _random;

    public ReconnectPolicy(TimeSpan? initial = null, TimeSpan? max = null, Func<double>? random = null)
    {
        Initial = initial ?? TimeSpan.FromSeconds(1);
        Max = max ?? TimeSpan.FromSeconds(30);
        if (Initial <= TimeSpan.Zero || Max < Initial)
            throw new ArgumentException("Нужно 0 < initial <= max");
        _random = random ?? Random.Shared.NextDouble;
    }

    public TimeSpan Initial { get; }

    public TimeSpan Max { get; }

    /// <summary>Верхняя граница задержки перед попыткой номер <paramref name="attempt"/> (с нуля).</summary>
    public TimeSpan Ceiling(int attempt)
    {
        if (attempt < 0) throw new ArgumentOutOfRangeException(nameof(attempt));
        double seconds = Initial.TotalSeconds * Math.Pow(2, Math.Min(attempt, 32));
        return TimeSpan.FromSeconds(Math.Min(seconds, Max.TotalSeconds));
    }

    /// <summary>Задержка перед попыткой номер <paramref name="attempt"/> с полным jitter.</summary>
    public TimeSpan NextDelay(int attempt)
    {
        double factor = Math.Clamp(_random(), 0.0, 1.0);
        return TimeSpan.FromTicks((long)(Ceiling(attempt).Ticks * factor));
    }
}
