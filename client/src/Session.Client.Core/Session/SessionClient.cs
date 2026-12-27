using Session.Client.Core.Abstractions;
using Session.Client.Core.Audio;
using Session.Client.Core.Protocol;
using Session.Client.Core.Transport;

namespace Session.Client.Core.Session;

/// <summary>Желаемое состояние записи; после каждого переподключения сервер получает его заново.</summary>
public enum RecordingMode
{
    Idle,
    Active,
    Paused,
    Stopped,
}

/// <summary>
/// Композиция ядра клиента: источники звука → ресемплинг → кадры → очередь отправки и история (30 с);
/// WSS-соединение; события сервера → <see cref="SessionState"/>. Сам захват не запускает — это делает
/// владелец источников (<see cref="IAudioSource.StartAsync"/>).
/// <para>
/// После разрыва связи захват продолжается: кадры копятся в истории (30 с на канал, <see cref="GetHistory"/>).
/// Клиент возобновляет прежнюю серверную сессию (<c>hello</c> с <c>session_id</c> и <c>resume</c>): время и
/// нумерация не меняются, <c>start</c> повторно не отправляется, после согласования состояния (<c>set_outputs</c>,
/// <c>pause</c>/<c>resume</c>) досылаются кадры после серверного ACK, затем идёт живой поток (первый живой кадр —
/// <c>RESYNC</c>). Подтверждённые сервером кадры удаляются из истории. Если сессия на сервере истекла (4404),
/// сервер создаёт новую: клиент пересоздаёт кадровщики, перезапускает часы и повторяет <c>set_outputs</c>/<c>start</c>
/// согласно <see cref="Mode"/>; звук, накопленный за обрыв, не досылается.
/// </para>
/// </summary>
public sealed class SessionClient
{
    private static readonly TimeSpan SilenceTick = TimeSpan.FromMilliseconds(100);

    private readonly ISessionClock _clock;
    private readonly SemaphoreSlim _commandLock = new(1, 1);
    private readonly SemaphoreSlim _requestLock = new(1, 1);
    private readonly Dictionary<AudioChannel, Pipeline> _pipelines = [];
    private readonly Dictionary<AudioChannel, IAudioHistory> _history = [];
    private readonly object _pipelineGate = new();

    // Атомарность «кадр → история и очередь» относительно сборки досылки при возобновлении: кадр, поставленный
    // после снимка истории, не попадает в досылку дважды и не теряется. Вложенных блокировок кадровщика нет.
    private readonly object _resendGate = new();
    private readonly bool[] _resyncNext = new bool[2];

    private volatile bool _accepting;
    private int _frameMs;
    private RecordingMode _mode = RecordingMode.Idle;
    private string? _startedSessionId;

    // Что считает сервер (по успешно отправленным командам): пауза в активной сессии. Нужно, чтобы после
    // возобновления связи согласовать состояние, если пользователь нажал «Пауза»/«Продолжить» во время обрыва.
    private volatile bool _serverPaused;
    // AutoAnswer: null — поле не передаётся (сервер оставляет автоответ выключенным, как в этапе 1).
    private (bool Short, bool Details, bool Voice, bool? AutoAnswer) _outputs = (true, false, false, null);
    private volatile IReadOnlyList<string> _features = [];
    private long _requestCounter;

    public SessionClient(SessionConnectionOptions options, Func<IMessageSocket>? socketFactory = null, ISessionClock? clock = null)
    {
        _clock = clock ?? new SessionClock();
        State = new SessionState();
        Connection = new SessionConnection(options, socketFactory);
        Connection.SessionEstablished += OnSessionEstablished;
        Connection.SessionResumed += OnSessionResumed;
        Connection.ResumeFailed += State.OnResumeFailed;
        Connection.MessageReceived += OnServerMessage;
        Connection.StatusChanged += State.SetConnection;
    }

    public SessionState State { get; }

    public SessionConnection Connection { get; }

    public RecordingMode Mode
    {
        get { lock (_pipelineGate) return _mode; }
    }

    /// <summary>Источник перестал работать (отключён микрофон, закрыт процесс звонка): null — штатно.</summary>
    public event Action<AudioChannel, Exception?>? SourceStopped;

    /// <summary>
    /// Основной цикл: соединение с переподключением и заполнение тишиной по часам. Возвращается при отмене,
    /// после <see cref="StopAsync"/> (сервер закрыл сессию) или при неустранимой ошибке подключения.
    /// После возврата сессия считается завершённой; для новой вызовите метод снова.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ticker = Task.Run(() => SilenceTickerAsync(cts.Token), CancellationToken.None);
        try
        {
            await Connection.RunAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            cts.Cancel();
            try { await ticker.ConfigureAwait(false); } catch (OperationCanceledException) { }
            _accepting = false;
            _startedSessionId = null;
            Connection.AbandonSession();           // сессия завершена: новый RunAsync начнёт новую, а не возобновит эту
        }
    }

    // ---------- источники звука ----------

    /// <summary>Подключает источник к его каналу (<see cref="IAudioSource.Channel"/>); прежний источник канала отключается.</summary>
    public void AttachSource(IAudioSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var pipeline = new Pipeline(source, _clock, () => _accepting, e => SourceStopped?.Invoke(source.Channel, e));

        Pipeline? previous;
        lock (_pipelineGate)
        {
            _pipelines.TryGetValue(source.Channel, out previous);
            _pipelines[source.Channel] = pipeline;
            if (_frameMs != 0) pipeline.Configure(_frameMs, OnFrame);
        }
        previous?.Dispose();
    }

    public void DetachSource(AudioChannel channel)
    {
        Pipeline? removed;
        lock (_pipelineGate)
        {
            _pipelines.Remove(channel, out removed);
        }
        removed?.Dispose();
    }

    /// <summary>Уровень канала с прошлого вызова (для индикатора).</summary>
    public LevelReading TakeLevel(AudioChannel channel)
    {
        lock (_pipelineGate)
            return _pipelines.TryGetValue(channel, out var p) ? p.Level.Take() : LevelReading.Silence;
    }

    /// <summary>
    /// Уровень канала с прошлого вызова для озвучивания (когда собеседник молчит). Отдельный счётчик от
    /// <see cref="TakeLevel"/>: индикатор и планировщик голоса читают уровень независимо, каждый со своим шагом.
    /// </summary>
    public LevelReading TakeActivityLevel(AudioChannel channel)
    {
        lock (_pipelineGate)
            return _pipelines.TryGetValue(channel, out var p) ? p.Activity.Take() : LevelReading.Silence;
    }

    /// <summary>История отправленных кадров канала текущей сессии (для досылки на этапе 3); null до первого hello_ack.</summary>
    public IAudioHistory? GetHistory(AudioChannel channel)
    {
        lock (_pipelineGate)
            return _history.GetValueOrDefault(channel);
    }

    // ---------- команды ----------

    /// <summary>Начинает запись. Если соединения ещё нет, команда будет выполнена сразу после подключения.</summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _commandLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SetMode(RecordingMode.Active);
            await ApplyModeAsync(Connection.SessionId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _commandLock.Release();
        }
    }

    public async Task PauseAsync(CancellationToken cancellationToken = default)
    {
        await _commandLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Mode != RecordingMode.Active) return;
            SetMode(RecordingMode.Paused);
            _accepting = false;
            Connection.AudioQueue.Clear();          // кадры, поставленные до паузы, не должны уйти после pause
            if (Connection.SessionId is { } sid && _startedSessionId == sid
                && await Connection.SendAsync(new PauseMessage(sid), cancellationToken).ConfigureAwait(false))
                _serverPaused = true;
            // Нет связи: пауза уйдёт серверу после возобновления сессии (ReconcileAfterResumeAsync).
        }
        finally
        {
            _commandLock.Release();
        }
    }

    public async Task ResumeAsync(CancellationToken cancellationToken = default)
    {
        await _commandLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Mode != RecordingMode.Paused) return;
            SetMode(RecordingMode.Active);
            if (Connection.SessionId is { } sid && _startedSessionId == sid)
            {
                if (!await Connection.SendAsync(new ResumeMessage(sid), cancellationToken).ConfigureAwait(false)) return;
                _serverPaused = false;
                ResyncPipelines();                   // первый кадр после паузы — RESYNC
                _accepting = true;
            }
            else
            {
                await ApplyModeAsync(Connection.SessionId, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _commandLock.Release();
        }
    }

    /// <summary>Останавливает запись: отправляет <c>stop</c>; сервер закрывает соединение, <see cref="RunAsync"/> завершается.</summary>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _commandLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SetMode(RecordingMode.Stopped);
            _accepting = false;
            Connection.AudioQueue.Clear();
            Connection.AbandonSession();             // после stop сессию не возобновляют (4404): разрыв — уже новая сессия
            if (Connection.SessionId is { } sid)
                await Connection.SendAsync(new StopMessage(sid), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _commandLock.Release();
        }
    }

    /// <summary>
    /// Запрашивает краткий ответ на последнюю реплику собеседника (или на <paramref name="utteranceId"/>).
    /// Возвращает идентификатор запроса; при невозможности отправить — null, ошибка видна в <see cref="State"/>.
    /// </summary>
    public async Task<string?> RequestAnswerAsync(string? utteranceId = null, CancellationToken cancellationToken = default)
    {
        // Регистрация запроса в состоянии и отправка идут под одной блокировкой: при быстрых повторных нажатиях
        // сервер получает запросы в том же порядке, в каком клиент считает их текущими. Иначе более старый запрос,
        // отправленный позже, вытеснил бы новый на сервере, а клиент ждал бы ответ на новый до бесконечности.
        await _requestLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string requestId = ProtocolIds.NewRequestId(Interlocked.Increment(ref _requestCounter));
            string? sid = Connection.SessionId;
            State.BeginAnswerRequest(requestId, utteranceId);

            if (sid is null || Mode is not (RecordingMode.Active or RecordingMode.Paused))
            {
                State.FailAnswerRequest(requestId, sid is null ? "Нет соединения с сервером" : "Запись не запущена");
                return null;
            }
            if (!await Connection.SendAsync(new RequestAnswerMessage(sid, requestId, utteranceId), cancellationToken).ConfigureAwait(false))
            {
                State.FailAnswerRequest(requestId, "Не удалось отправить запрос");
                return null;
            }
            return requestId;
        }
        finally
        {
            _requestLock.Release();
        }
    }

    /// <summary>
    /// Повторяет поиск и подробности для текущего готового ответа (тот же <c>request_id</c>, краткий ответ не
    /// пересоздаётся). Возвращает false, если повтор сейчас невозможен: сервер без поиска, нет соединения,
    /// ответ не готов или поиск не завершился сбоем/пустой выдачей, повтор уже идёт, либо отправка не удалась.
    /// </summary>
    public async Task<bool> RetrySearchAsync(CancellationToken cancellationToken = default)
    {
        // Под той же блокировкой, что и request_answer: повтор не обгонит более новый запрос ответа.
        await _requestLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string? sid = Connection.SessionId;
            if (sid is null || Mode is not (RecordingMode.Active or RecordingMode.Paused)) return false;
            if (!_features.Contains(ProtocolConstants.FeatureSearch)) return false;

            string? requestId = State.TryBeginSearchRetry();
            if (requestId is null) return false;
            if (!await Connection.SendAsync(new RetrySearchMessage(sid, requestId), cancellationToken).ConfigureAwait(false))
            {
                State.FailSearchRetry(requestId);
                return false;
            }
            return true;
        }
        catch (OperationCanceledException)
        {
            if (State.Snapshot.Answer is { RetryingSearch: true } retrying) State.FailSearchRetry(retrying.RequestId);
            throw;
        }
        finally
        {
            _requestLock.Release();
        }
    }

    /// <summary>
    /// Выбор выводов (хотя бы один). Запоминается, уходит серверу перед <c>start</c> и сразу, если запись уже
    /// идёт; повторяется после переподключения.
    /// <paramref name="autoAnswer"/> передаётся серверу только если он объявил возможность <c>auto_answer</c>.
    /// </summary>
    public async Task SetOutputsAsync(
        bool shortText, bool details, bool voice, bool? autoAnswer = null, CancellationToken cancellationToken = default)
    {
        if (!(shortText || details || voice))
            throw new ArgumentException("Нужен хотя бы один вывод");
        await _commandLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _outputs = (shortText, details, voice, autoAnswer);
            if (autoAnswer == false) State.CancelActiveAutoAnswer();     // сервер тоже отменит идущий автоответ
            // До start выбор только запоминается: его отправит ApplyModeAsync перед start (одно сообщение, а не два).
            if (Connection.SessionId is { } sid && _startedSessionId == sid)
                await Connection.SendAsync(OutputsMessage(sid), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _commandLock.Release();
        }
    }

    // ---------- внутреннее ----------

    private void SetMode(RecordingMode mode)
    {
        lock (_pipelineGate) _mode = mode;
    }

    /// <summary>Приводит новую/текущую серверную сессию к желаемому режиму. Вызывать под <see cref="_commandLock"/>.</summary>
    private async Task ApplyModeAsync(string? sessionId, CancellationToken ct)
    {
        if (sessionId is null || Connection.SessionId != sessionId) return;          // нет соединения: выполнится после hello_ack
        if (Mode is RecordingMode.Idle or RecordingMode.Stopped) return;
        if (_startedSessionId == sessionId) return;                                   // эта сессия уже запущена

        if (!await Connection.SendAsync(OutputsMessage(sessionId), ct).ConfigureAwait(false)) return;
        if (!await Connection.SendAsync(new StartMessage(sessionId), ct).ConfigureAwait(false)) return;
        _startedSessionId = sessionId;
        _serverPaused = false;

        if (Mode == RecordingMode.Paused)
        {
            if (await Connection.SendAsync(new PauseMessage(sessionId), ct).ConfigureAwait(false)) _serverPaused = true;
            return;
        }
        _accepting = true;                    // кадры пойдут только после того, как start ушёл на сервер
    }

    /// <summary>Текущий выбор выводов; <c>auto_answer</c> — только если сервер его поддерживает (иначе поле отвергается).</summary>
    private SetOutputsMessage OutputsMessage(string sessionId)
    {
        bool? auto = _features.Contains(ProtocolConstants.FeatureAutoAnswer) ? _outputs.AutoAnswer : null;
        return new SetOutputsMessage(sessionId, _outputs.Short, _outputs.Details, _outputs.Voice, auto);
    }

    private void OnSessionEstablished(HelloAck ack)
    {
        Connection.AudioQueue.ForceRelease();  // новая сессия: согласование прежней уже не нужно
        _features = ack.Features;
        _accepting = false;
        _startedSessionId = null;
        _serverPaused = false;
        _clock.Restart();                     // новая сессия — новая шкала времени и нумерация

        lock (_pipelineGate)
        {
            _frameMs = ack.FrameMs;
            _history.Clear();
            foreach (var channel in new[] { AudioChannel.Mic, AudioChannel.Remote })
                _history[channel] = AudioRingBuffer.ForDuration(channel, ack.MaxAudioBufferS, ack.FrameMs);
            foreach (var pipeline in _pipelines.Values)
                pipeline.Configure(ack.FrameMs, OnFrame);
        }
        lock (_resendGate) Array.Clear(_resyncNext);

        State.OnSessionEstablished(ack);
        _ = ApplyDesiredModeAfterReconnectAsync(ack.SessionId);
    }

    /// <summary>
    /// Прежняя серверная сессия возобновлена: шкала времени, нумерация, кадровщики и история остаются. Очередь
    /// придерживается, пока не согласовано состояние (иначе кадры могли бы прийти в паузу сервера), затем уходит досылка.
    /// </summary>
    private void OnSessionResumed(HelloAck ack)
    {
        int hold = Connection.AudioQueue.Hold();
        _features = ack.Features;
        State.OnSessionResumed(ack);
        TrimHistory(ack.AckSeq);               // всё, что сервер уже принял, досылать не нужно
        _ = ResumeAfterReconnectAsync(ack, hold);
    }

    private async Task ResumeAfterReconnectAsync(HelloAck ack, int hold)
    {
        try
        {
            await _commandLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!IsStale(ack.SessionId, hold))
                    await ReconcileAfterResumeAsync(ack.SessionId, ack.AckSeq, hold, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                _commandLock.Release();
            }
        }
        catch (Exception)
        {
            // Сбой отправки означает новый разрыв: цикл соединения возобновит сессию снова.
        }
        finally
        {
            Connection.AudioQueue.Release(hold);
        }
    }

    /// <summary>
    /// Приводит возобновлённую сессию к желаемому состоянию и готовит досылку. Состояние на сервере сохранилось, поэтому
    /// <c>start</c> не повторяется. Порядок: <c>set_outputs</c> (выбор мог измениться за время обрыва); <c>pause</c> или
    /// <c>resume</c>, если пользователь нажал «Пауза»/«Продолжить» без связи; досылка кадров после серверного ACK.
    /// В паузе звук не досылается: сервер в <c>paused</c> кадры отвергает. Под <see cref="_commandLock"/>.
    /// </summary>
    private async Task ReconcileAfterResumeAsync(string sessionId, ChannelAck? ack, int hold, CancellationToken ct)
    {
        if (Mode == RecordingMode.Idle) return;
        if (Mode == RecordingMode.Stopped)
        {
            // «Стоп» нажат, пока шло возобновление (AbandonSession уже не помог): сервер вернул сессию, её надо завершить.
            await Connection.SendAsync(new StopMessage(sessionId), ct).ConfigureAwait(false);
            return;
        }
        if (_startedSessionId != sessionId)
        {
            // Обрыв случился до start: сессия на сервере в idle, как после обычного подключения.
            await ApplyModeAsync(sessionId, ct).ConfigureAwait(false);
            return;
        }

        // Каждая отправка идёт в текущее подключение: если за время согласования был новый разрыв и возобновление,
        // устаревшая задача ничего не шлёт (команды ушли бы в новое подключение второй раз).
        if (!await Connection.SendAsync(OutputsMessage(sessionId), ct).ConfigureAwait(false)) return;
        if (IsStale(sessionId, hold)) return;

        if (Mode == RecordingMode.Paused)
        {
            if (!_serverPaused)
            {
                if (!await Connection.SendAsync(new PauseMessage(sessionId), ct).ConfigureAwait(false)) return;
                _serverPaused = true;
            }
            return;                           // в паузе досылать нечего
        }

        bool resyncNeeded = false;
        if (_serverPaused)
        {
            if (!await Connection.SendAsync(new ResumeMessage(sessionId), ct).ConfigureAwait(false)) return;
            _serverPaused = false;
            resyncNeeded = true;              // сервер был в паузе: первый кадр после неё — RESYNC
        }
        if (IsStale(sessionId, hold)) return;

        // «Пауза» и «Продолжить» без связи: _accepting остался false, сервер о паузе не знал. Звук снова принимается.
        if (!_accepting) resyncNeeded = true;
        if (resyncNeeded) ResyncPipelines();
        QueueBacklog(ack);
        _accepting = true;                    // после сборки досылки: живые кадры встают за ней по порядку
    }

    /// <summary>
    /// Возобновление устарело: соединение уже другое или очередь придержана более новым возобновлением.
    /// </summary>
    private bool IsStale(string sessionId, int hold) =>
        Connection.SessionId != sessionId || !Connection.AudioQueue.IsHeldBy(hold);

    /// <summary>
    /// Собирает досылку: кадры каждого канала после серверного ACK (в порядке seq), каналы — по времени захвата. Всё,
    /// что уже стояло в очереди, заменяется (оно есть в истории). Первый живой кадр канала после досылки получает RESYNC.
    /// </summary>
    private void QueueBacklog(ChannelAck? ack)
    {
        lock (_resendGate)
        {
            var frames = new List<AudioFrame>();
            foreach (var channel in new[] { AudioChannel.Mic, AudioChannel.Remote })
            {
                if (GetHistory(channel) is { } history)
                    frames.AddRange(history.GetFramesAfter(ack?.For(channel)));
            }
            Connection.AudioQueue.ReplaceWithBacklog(frames.OrderBy(f => f.CaptureTimeUs));
            _resyncNext[(int)AudioChannel.Mic] = true;
            _resyncNext[(int)AudioChannel.Remote] = true;
        }
    }

    /// <summary>Удаляет из истории кадры, подтверждённые сервером (<c>pong.ack_seq</c>, <c>hello_ack.ack_seq</c>).</summary>
    private void TrimHistory(ChannelAck? ack)
    {
        if (ack is null) return;
        foreach (var channel in new[] { AudioChannel.Mic, AudioChannel.Remote })
        {
            if (ack.For(channel) is { } seq) GetHistory(channel)?.TrimUpTo(seq);
        }
    }

    private void OnServerMessage(ServerMessage message)
    {
        if (message is Pong { AckSeq: { } ack }) TrimHistory(ack);
        State.Apply(message);
    }

    private async Task ApplyDesiredModeAfterReconnectAsync(string sessionId)
    {
        try
        {
            await _commandLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await ApplyModeAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                _commandLock.Release();
            }
        }
        catch (Exception)
        {
            // Сбой отправки означает разрыв: цикл соединения переподключится и вызовет это снова.
        }
    }

    /// <summary>Вызывается под блокировкой кадровщика из потока захвата: не блокируется.</summary>
    private void OnFrame(AudioFrame frame)
    {
        if (!_accepting) return;
        IAudioHistory? history;
        lock (_pipelineGate) history = _history.GetValueOrDefault(frame.Channel);
        lock (_resendGate)
        {
            // Первый живой кадр после досылки — RESYNC (§1.2); кадр с флагом остаётся в истории как был отправлен.
            if (_resyncNext[(int)frame.Channel])
            {
                _resyncNext[(int)frame.Channel] = false;
                frame = frame with { Resync = true };
            }
            history?.Append(frame);                 // история ведётся и без связи: оттуда берётся досылка
            if (Connection.IsConnected) Connection.AudioQueue.Enqueue(frame);
        }
    }

    private void ResyncPipelines()
    {
        // Кадровщик вызывает OnFrame под своей блокировкой, поэтому его нельзя вызывать под _pipelineGate.
        Pipeline[] pipelines;
        lock (_pipelineGate) pipelines = _pipelines.Values.ToArray();
        foreach (var p in pipelines) p.Resync();
    }

    private async Task SilenceTickerAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(SilenceTick);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (!_accepting) continue;
                Pipeline[] pipelines;
                lock (_pipelineGate) pipelines = _pipelines.Values.ToArray();
                long now = _clock.NowUs;
                foreach (var p in pipelines) p.Tick(now);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Канал: источник → ресемплер → кадровщик. Данные приходят из потока захвата источника.</summary>
    private sealed class Pipeline : IDisposable
    {
        private readonly IAudioSource _source;
        private readonly ISessionClock _clock;
        private readonly Func<bool> _accepting;
        private readonly StreamResampler _resampler;
        private readonly Action<ReadOnlyMemory<byte>> _onData;
        private readonly Action<Exception?> _onStopped;
        private volatile AudioFramer? _framer;

        public Pipeline(IAudioSource source, ISessionClock clock, Func<bool> accepting, Action<Exception?> onStopped)
        {
            _source = source;
            _clock = clock;
            _accepting = accepting;
            _resampler = new StreamResampler(source.Format);
            _onData = OnData;
            _onStopped = onStopped;
            source.DataAvailable += _onData;
            source.Stopped += _onStopped;
        }

        public LevelMeter Level { get; } = new();

        /// <summary>Тот же уровень, но для планировщика озвучивания (его читают с другим шагом, чем индикатор).</summary>
        public LevelMeter Activity { get; } = new();

        public void Configure(int frameMs, Action<AudioFrame> onFrame) =>
            _framer = new AudioFramer(_source.Channel, frameMs, onFrame);

        public void Resync() => _framer?.Resync();

        public void Tick(long nowUs) => _framer?.Tick(nowUs);

        public void Dispose()
        {
            _source.DataAvailable -= _onData;
            _source.Stopped -= _onStopped;
        }

        private void OnData(ReadOnlyMemory<byte> data)
        {
            // Ресемплер работает всегда (держит состояние фильтра, даёт уровень). Кадровщик получает звук только
            // пока сессия принимает аудио: иначе seq и время уходили бы вперёд, а первая отправка не начиналась бы с seq 0.
            short[] samples = _resampler.Process(data.Span);
            if (samples.Length == 0) return;
            Level.Add(samples);
            Activity.Add(samples);
            if (_accepting()) _framer?.Push(samples, _clock.NowUs);
        }
    }
}
