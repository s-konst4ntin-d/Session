using System.Diagnostics;

namespace Session.Client.Core.Abstractions;

/// <summary>
/// Монотонные часы сессии: микросекунды от начала сессии, общий ноль для обоих каналов
/// (shared/protocol.md §2.2). При новой сессии (новый <c>hello_ack</c>) шкала начинается заново.
/// </summary>
public interface ISessionClock
{
    long NowUs { get; }

    /// <summary>Начинает шкалу заново (текущий момент = 0).</summary>
    void Restart();
}

public sealed class SessionClock : ISessionClock
{
    private long _startTimestamp = Stopwatch.GetTimestamp();

    public long NowUs => (long)(Stopwatch.GetElapsedTime(Interlocked.Read(ref _startTimestamp)).TotalMicroseconds);

    public void Restart() => Interlocked.Exchange(ref _startTimestamp, Stopwatch.GetTimestamp());
}
