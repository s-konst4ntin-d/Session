using System.Threading.Channels;
using Session.Client.Core.Protocol;

namespace Session.Client.Core.Transport;

/// <summary>
/// Ограниченная очередь отправки кадров. Захват только кладёт кадр и никогда не ждёт: при переполнении
/// отбрасывается <b>самый старый</b> кадр, <c>seq</c> оставшихся не меняется (пропуск — штатный сигнал потери,
/// shared/protocol.md §2.2). Потери считаются по каналам.
/// <para>
/// Возобновление после обрыва (этап 3): очередь можно <see cref="Hold">придержать</see> — отправка не начинается,
/// пока владелец не доставит <see cref="ReplaceWithBacklog">досылку</see> (кадры из истории после серверного ACK) и не
/// <see cref="Release">отпустит</see> очередь. Досылка не ограничена ёмкостью очереди (30 с двух каналов — тысячи
/// кадров), уходит раньше живых кадров и в порядке, в котором передана.
/// </para>
/// </summary>
public sealed class AudioSendQueue
{
    private readonly Channel<AudioFrame> _channel;
    private readonly object _gate = new();
    private readonly Queue<AudioFrame> _backlog = new();
    private bool _held;
    private int _holdToken;
    private TaskCompletionSource _released = NewReleased(completed: true);
    private long _droppedMic;
    private long _droppedRemote;

    public AudioSendQueue(int capacity)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        Capacity = capacity;
        _channel = Channel.CreateBounded<AudioFrame>(
            new BoundedChannelOptions(capacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            },
            OnDropped);
    }

    public int Capacity { get; }

    public long DroppedMic => Interlocked.Read(ref _droppedMic);

    public long DroppedRemote => Interlocked.Read(ref _droppedRemote);

    public long TotalDropped => DroppedMic + DroppedRemote;

    public long Dropped(AudioChannel channel) => channel == AudioChannel.Mic ? DroppedMic : DroppedRemote;

    /// <summary>Кадры, ожидающие отправки: досылка и живая очередь.</summary>
    public int Count
    {
        get
        {
            lock (_gate) return _backlog.Count + _channel.Reader.Count;
        }
    }

    /// <summary>Не блокирует; при переполнении вытесняет самый старый кадр.</summary>
    public void Enqueue(AudioFrame frame)
    {
        // В режиме DropOldest TryWrite всегда успешен; вытесненный кадр учитывается в OnDropped.
        _channel.Writer.TryWrite(frame);
    }

    /// <summary>Следующий кадр: сначала досылка, затем живая очередь. Пока очередь придержана, кадров нет.</summary>
    public bool TryDequeue(out AudioFrame? frame)
    {
        lock (_gate)
        {
            if (_held)
            {
                frame = null;
                return false;
            }
            if (_backlog.Count > 0)
            {
                frame = _backlog.Dequeue();
                return true;
            }
        }
        return _channel.Reader.TryRead(out frame);
    }

    public async ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task releasedWait;
            lock (_gate)
            {
                if (!_held)
                {
                    if (_backlog.Count > 0) return true;
                    releasedWait = Task.CompletedTask;
                }
                else
                {
                    releasedWait = _released.Task;
                }
            }

            if (!releasedWait.IsCompleted)
            {
                await releasedWait.WaitAsync(cancellationToken).ConfigureAwait(false);
                continue;                      // состояние могло измениться: проверяем заново
            }
            return await _channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Придерживает отправку (возобновление после обрыва, пока идёт согласование состояния). Возвращает
    /// метку для <see cref="Release"/>: освободить очередь может только тот, кто её придержал последним.
    /// </summary>
    public int Hold()
    {
        lock (_gate)
        {
            if (!_held)
            {
                _held = true;
                _released = NewReleased(completed: false);
            }
            return ++_holdToken;
        }
    }

    /// <summary>Очередь всё ещё придержана именно этой меткой: возобновление не устарело (после него не было нового разрыва).</summary>
    public bool IsHeldBy(int token)
    {
        lock (_gate) return _held && token == _holdToken;
    }

    /// <summary>Отпускает очередь, если <paramref name="token"/> — метка последнего <see cref="Hold"/>.</summary>
    public void Release(int token)
    {
        TaskCompletionSource? toComplete = null;
        lock (_gate)
        {
            if (!_held || token != _holdToken) return;
            _held = false;
            toComplete = _released;
        }
        toComplete.TrySetResult();
    }

    /// <summary>Снимает любую блокировку: начинается новая сессия, прежнее согласование состояния уже не нужно.</summary>
    public void ForceRelease()
    {
        TaskCompletionSource? toComplete = null;
        lock (_gate)
        {
            if (!_held) return;
            _held = false;
            toComplete = _released;
        }
        toComplete.TrySetResult();
    }

    /// <summary>
    /// Заменяет всё накопленное (живая очередь и прежняя досылка) досылкой <paramref name="frames"/>: кадры,
    /// поставленные в очередь раньше, берутся из истории заново. Счётчики потерь не меняются.
    /// </summary>
    public void ReplaceWithBacklog(IEnumerable<AudioFrame> frames)
    {
        ArgumentNullException.ThrowIfNull(frames);
        lock (_gate)
        {
            _backlog.Clear();
            while (_channel.Reader.TryRead(out _)) { }
            foreach (var frame in frames) _backlog.Enqueue(frame);
        }
    }

    /// <summary>Удаляет всё накопленное (кадры старой сессии нельзя слать в новую). Счётчики потерь не меняются.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _backlog.Clear();
            while (_channel.Reader.TryRead(out _)) { }
        }
    }

    private void OnDropped(AudioFrame frame)
    {
        if (frame.Channel == AudioChannel.Mic) Interlocked.Increment(ref _droppedMic);
        else Interlocked.Increment(ref _droppedRemote);
    }

    private static TaskCompletionSource NewReleased(bool completed)
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (completed) source.SetResult();
        return source;
    }
}
