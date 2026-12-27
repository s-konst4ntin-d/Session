using Session.Client.Core.Protocol;

namespace Session.Client.Core.Audio;

/// <summary>
/// История отправленных кадров канала для досылки после разрыва (этап 3).
/// Сейчас только хранит; досылка и <c>gap</c> реализуются позже поверх этого интерфейса.
/// </summary>
public interface IAudioHistory
{
    AudioChannel Channel { get; }

    int Count { get; }

    /// <summary>Добавляет кадр; при переполнении вытесняет самый старый.</summary>
    void Append(AudioFrame frame);

    /// <summary>Кадры строго после <paramref name="afterSeq"/> (по модулю 2^32) в порядке seq; null — все.</summary>
    IReadOnlyList<AudioFrame> GetFramesAfter(uint? afterSeq);

    /// <summary>Удаляет кадры до <paramref name="ackSeq"/> включительно (подтверждены сервером).</summary>
    void TrimUpTo(uint ackSeq);

    void Clear();
}

/// <summary>Кольцевой буфер последних N кадров одного канала (по умолчанию — 30 с). Потокобезопасен.</summary>
public sealed class AudioRingBuffer : IAudioHistory
{
    private readonly object _gate = new();
    private readonly AudioFrame?[] _items;
    private int _head;     // индекс самого старого
    private int _count;

    public AudioRingBuffer(AudioChannel channel, int capacityFrames)
    {
        if (capacityFrames <= 0) throw new ArgumentOutOfRangeException(nameof(capacityFrames));
        Channel = channel;
        _items = new AudioFrame?[capacityFrames];
    }

    /// <summary>Буфер на <paramref name="seconds"/> секунд кадров по <paramref name="frameMs"/> мс.</summary>
    public static AudioRingBuffer ForDuration(AudioChannel channel, int seconds, int frameMs) =>
        new(channel, Math.Max(1, seconds * 1000 / frameMs));

    public AudioChannel Channel { get; }

    public int Capacity => _items.Length;

    public int Count
    {
        get { lock (_gate) return _count; }
    }

    public void Append(AudioFrame frame)
    {
        if (frame.Channel != Channel)
            throw new ArgumentException("Кадр другого канала", nameof(frame));
        lock (_gate)
        {
            if (_count == _items.Length)
            {
                _items[_head] = frame;
                _head = (_head + 1) % _items.Length;
            }
            else
            {
                _items[(_head + _count) % _items.Length] = frame;
                _count++;
            }
        }
    }

    public IReadOnlyList<AudioFrame> GetFramesAfter(uint? afterSeq)
    {
        lock (_gate)
        {
            var result = new List<AudioFrame>(_count);
            for (int i = 0; i < _count; i++)
            {
                var frame = _items[(_head + i) % _items.Length]!;
                if (afterSeq is null || IsAfter(frame.Seq, afterSeq.Value)) result.Add(frame);
            }
            return result;
        }
    }

    public void TrimUpTo(uint ackSeq)
    {
        lock (_gate)
        {
            while (_count > 0 && !IsAfter(_items[_head]!.Seq, ackSeq))
            {
                _items[_head] = null;
                _head = (_head + 1) % _items.Length;
                _count--;
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            Array.Clear(_items);
            _head = 0;
            _count = 0;
        }
    }

    /// <summary>true, если <paramref name="seq"/> позже <paramref name="reference"/> по модулю 2^32 (окно 2^31).</summary>
    private static bool IsAfter(uint seq, uint reference) => unchecked(seq - reference) is > 0 and < 0x8000_0000;
}
