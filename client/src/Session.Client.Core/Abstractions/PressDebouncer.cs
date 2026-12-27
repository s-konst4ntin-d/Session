namespace Session.Client.Core.Abstractions;

/// <summary>
/// Антидребезг нажатий: повтор в течение <see cref="Interval"/> после последнего принятого нажатия игнорируется.
/// Отсчёт идёт от принятого нажатия, а не от проигнорированного: иначе частые нажатия блокировали бы клавишу навсегда.
/// Потокобезопасно.
/// </summary>
public sealed class PressDebouncer
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMilliseconds(300);

    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private long _lastAccepted;
    private bool _hasAccepted;

    public PressDebouncer(TimeSpan? interval = null, TimeProvider? time = null)
    {
        Interval = interval ?? DefaultInterval;
        if (Interval < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval));
        _time = time ?? TimeProvider.System;
    }

    public TimeSpan Interval { get; }

    /// <summary>true — нажатие надо обработать; false — это повтор, его нужно проигнорировать.</summary>
    public bool TryAccept()
    {
        long now = _time.GetTimestamp();
        lock (_gate)
        {
            if (_hasAccepted && _time.GetElapsedTime(_lastAccepted, now) < Interval) return false;
            _lastAccepted = now;
            _hasAccepted = true;
            return true;
        }
    }
}
