namespace Session.Client.Core.Voice;

/// <summary>
/// Планировщик озвучивания: когда говорить и когда замолчать. Без Windows и без собственных потоков — время берёт
/// из <see cref="TimeProvider"/>, уровень канала «Звук звонка» приходит вызовами <see cref="ObserveLevel"/> (раз в
/// 50 мс), сам звук делает <see cref="ISpeechPlayer"/>.
/// <para>
/// Правила (решение пользователя, этап 3):
/// <list type="bullet">
/// <item>говорить начинаем, только когда собеседник молчит (уровень не выше порога) непрерывно не меньше
/// <see cref="QuietBeforeStart"/>;</item>
/// <item>замолкаем, когда собеседник говорит (уровень выше порога) непрерывно не меньше <see cref="LoudBeforeStop"/>;
/// прерванный ответ не повторяется: он остаётся на экране;</item>
/// <item>озвучивается последний ответ: новый ответ прерывает идущее озвучивание и заменяет ожидающий;</item>
/// <item>один и тот же ответ (ключ) дважды не озвучивается — ни дочитанный, ни прерванный, ни ответ, полученный при
/// выключенном голосе.</item>
/// </list>
/// Потокобезопасен. Методы плеера вызываются под блокировкой и не блокируют (см. <see cref="ISpeechPlayer"/>).
/// </para>
/// </summary>
public sealed class SpeechScheduler : IDisposable
{
    public static readonly TimeSpan DefaultQuietBeforeStart = TimeSpan.FromMilliseconds(700);
    public static readonly TimeSpan DefaultLoudBeforeStop = TimeSpan.FromMilliseconds(150);

    /// <summary>Выше этого уровня (RMS, dBFS) канал считается речью собеседника; как порог «активности» записи.</summary>
    public const double DefaultThresholdDbfs = -50.0;

    private const int RememberedKeys = 64;

    private readonly object _gate = new();
    private readonly ISpeechPlayer _player;
    private readonly TimeProvider _time;
    private readonly double _thresholdDbfs;
    private readonly HashSet<string> _seen = [];
    private readonly Queue<string> _seenOrder = new();

    private bool _enabled;
    private (string Key, string Text)? _pending;
    private long _ticketCounter;
    private long _speakingTicket;                   // 0 — не говорим
    private string? _speakingKey;
    private long? _quietSince;
    private long? _loudSince;
    private string? _lastError;

    public SpeechScheduler(
        ISpeechPlayer player,
        TimeProvider? time = null,
        double thresholdDbfs = DefaultThresholdDbfs,
        TimeSpan? quietBeforeStart = null,
        TimeSpan? loudBeforeStop = null)
    {
        _player = player ?? throw new ArgumentNullException(nameof(player));
        _time = time ?? TimeProvider.System;
        _thresholdDbfs = thresholdDbfs;
        QuietBeforeStart = quietBeforeStart ?? DefaultQuietBeforeStart;
        LoudBeforeStop = loudBeforeStop ?? DefaultLoudBeforeStop;
        _player.Finished += OnFinished;
    }

    public TimeSpan QuietBeforeStart { get; }

    public TimeSpan LoudBeforeStop { get; }

    /// <summary>Сейчас идёт озвучивание (синтез или звук).</summary>
    public bool IsSpeaking
    {
        get { lock (_gate) return _speakingTicket != 0; }
    }

    /// <summary>Ответ ждёт паузы собеседника.</summary>
    public bool HasPending
    {
        get { lock (_gate) return _pending is not null; }
    }

    /// <summary>Ошибка последнего озвучивания (нет голоса, устройство недоступно); сбрасывается при следующем успешном запуске.</summary>
    public string? LastError
    {
        get { lock (_gate) return _lastError; }
    }

    public void Dispose() => _player.Finished -= OnFinished;

    /// <summary>
    /// «Голос» включён/выключен. Выключение останавливает идущее озвучивание и убирает ожидающий ответ; ответы,
    /// пришедшие при выключенном голосе, запоминаются как уже виденные и после включения не озвучиваются.
    /// </summary>
    public void SetEnabled(bool enabled)
    {
        lock (_gate)
        {
            if (_enabled == enabled) return;
            _enabled = enabled;
            if (!enabled) StopAll();
        }
    }

    /// <summary>
    /// Какой ответ сейчас актуален на панели (ключ последнего запроса ответа; null — ответа нет). Если актуальным
    /// стал другой ответ (продолжение вопроса, новый вопрос, горячая клавиша), идущее озвучивание устаревшего
    /// прерывается сразу, не дожидаясь готовности нового, а ожидающий устаревший ответ убирается.
    /// </summary>
    public void SetCurrentAnswer(string? key)
    {
        lock (_gate)
        {
            if (key is null) return;
            if (_speakingTicket != 0 && _speakingKey != key) CancelSpeaking();
            if (_pending is { } pending && pending.Key != key) _pending = null;
        }
    }

    /// <summary>
    /// Предлагает готовый краткий ответ. <paramref name="key"/> один и тот же для всех обновлений одного ответа
    /// (запрос ответа в рамках серверной сессии). Уже озвученный, прерванный или виденный при выключенном голосе
    /// ответ игнорируется; ожидающий ответ с тем же ключом получает обновлённый текст.
    /// </summary>
    public void Offer(string key, string text)
    {
        ArgumentNullException.ThrowIfNull(key);
        string spoken = (text ?? "").Trim();
        if (spoken.Length == 0) return;

        lock (_gate)
        {
            if (_seen.Contains(key)) return;
            if (!_enabled)
            {
                Remember(key);
                return;
            }

            if (_pending is { } pending && pending.Key == key)
            {
                _pending = (key, spoken);
            }
            else
            {
                if (_speakingTicket != 0) CancelSpeaking();       // заменён ответом: говорим последний
                _pending = (key, spoken);
            }
            TryStart();
        }
    }

    /// <summary>
    /// Очередной замер уровня канала «Звук звонка» (RMS, dBFS). Вызывать регулярно, примерно раз в 50 мс; тишина
    /// без данных — это минимальный уровень.
    /// </summary>
    public void ObserveLevel(double rmsDbfs)
    {
        lock (_gate)
        {
            long now = _time.GetTimestamp();
            if (rmsDbfs > _thresholdDbfs)
            {
                _quietSince = null;
                _loudSince ??= now;
                if (_speakingTicket != 0 && _time.GetElapsedTime(_loudSince.Value, now) >= LoudBeforeStop)
                {
                    // Собеседник заговорил: замолкаем и не повторяем — ответ остаётся на экране.
                    CancelSpeaking();
                    _pending = null;
                }
            }
            else
            {
                _loudSince = null;
                _quietSince ??= now;
                TryStart();
            }
        }
    }

    /// <summary>Остановка пользователем («Стоп голоса»): прерывает озвучивание и убирает ожидающий ответ.</summary>
    public void Stop()
    {
        lock (_gate) StopAll();
    }

    /// <summary>Новая сессия: идентификаторы запросов начинаются заново, память об озвученных ответах сбрасывается.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            StopAll();
            _seen.Clear();
            _seenOrder.Clear();
        }
    }

    // ---------- внутреннее (под блокировкой) ----------

    private void TryStart()
    {
        if (!_enabled || _speakingTicket != 0 || _pending is not { } pending) return;
        if (_quietSince is not { } quietSince) return;
        if (_time.GetElapsedTime(quietSince, _time.GetTimestamp()) < QuietBeforeStart) return;

        _pending = null;
        _speakingTicket = ++_ticketCounter;
        _speakingKey = pending.Key;
        _lastError = null;
        Remember(pending.Key);
        _player.Start(_speakingTicket, pending.Text);
    }

    private void CancelSpeaking()
    {
        if (_speakingTicket == 0) return;
        _speakingTicket = 0;                      // запоздавшее Finished прерванного озвучивания будет проигнорировано
        _speakingKey = null;
        _player.Cancel();
    }

    private void StopAll()
    {
        CancelSpeaking();
        _pending = null;
    }

    private void Remember(string key)
    {
        if (!_seen.Add(key)) return;
        _seenOrder.Enqueue(key);
        while (_seenOrder.Count > RememberedKeys) _seen.Remove(_seenOrder.Dequeue());
    }

    private void OnFinished(long ticket, string? error)
    {
        lock (_gate)
        {
            if (ticket != _speakingTicket) return;       // завершение прерванного или устаревшего озвучивания
            _speakingTicket = 0;
            _speakingKey = null;
            if (error is not null) _lastError = error;
        }
    }
}
