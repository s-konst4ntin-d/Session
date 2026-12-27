using System.Buffers;
using System.Diagnostics;
using Session.Client.Core.Protocol;

namespace Session.Client.Core.Transport;

public enum ConnectionPhase
{
    /// <summary>Идёт подключение и рукопожатие.</summary>
    Connecting,

    /// <summary>Получен <c>hello_ack</c>, соединение рабочее.</summary>
    Connected,

    /// <summary>Соединение потеряно, ожидание перед очередной попыткой.</summary>
    Reconnecting,

    /// <summary>Токен отклонён (HTTP 401/403 или закрытие 4401). Автоповтор с тем же токеном запрещён.</summary>
    AuthFailed,

    /// <summary>Неустранимая ошибка (например, неподдерживаемая версия протокола).</summary>
    Failed,

    /// <summary>Остановлено клиентом или штатно закрыто сервером (1000).</summary>
    Stopped,
}

/// <param name="Attempt">Для <see cref="ConnectionPhase.Reconnecting"/> — номер попытки подряд (с 1).</param>
/// <param name="RetryIn">Для <see cref="ConnectionPhase.Reconnecting"/> — задержка до следующей попытки.</param>
/// <param name="Detail">Короткая причина без секретов и содержимого разговора.</param>
public sealed record ConnectionStatus(ConnectionPhase Phase, string? Detail = null, int Attempt = 0, TimeSpan RetryIn = default);

public sealed class SessionConnectionOptions
{
    public SessionConnectionOptions(Uri uri, Func<string?> tokenProvider)
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentNullException.ThrowIfNull(tokenProvider);
        Uri = uri;
        TokenProvider = tokenProvider;
    }

    public Uri Uri { get; }

    /// <summary>Вызывается перед каждой попыткой; null/пусто — токен не задан (подключение не выполняется).</summary>
    public Func<string?> TokenProvider { get; }

    public string ClientName { get; init; } = ProtocolConstants.DefaultClientName;

    /// <summary>Разрешить <c>ws://</c> (только для разработки: токен пойдёт без шифрования). По умолчанию только <c>wss://</c>.</summary>
    public bool AllowInsecureWebSocket { get; init; }

    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan HelloAckTimeout { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan PingInterval { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Нет ни одного корректного сообщения от сервера — закрытие 4000 и переподключение (§6.2).</summary>
    public TimeSpan ServerSilenceTimeout { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>Ёмкость очереди отправки (оба канала вместе): 500 кадров по 20 мс — 5 с аудио двух каналов.</summary>
    public int AudioQueueCapacity { get; init; } = 500;

    public ReconnectPolicy Reconnect { get; init; } = new();

    /// <summary>Ожидание между попытками переподключения; подменяется в тестах.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    internal void Validate()
    {
        bool secure = Uri.Scheme == "wss";
        bool insecure = Uri.Scheme == "ws";
        if (!secure && !(insecure && AllowInsecureWebSocket))
            throw new ArgumentException("Адрес сервера должен быть wss:// (ws:// допустим только с AllowInsecureWebSocket)", nameof(Uri));
        if (AudioQueueCapacity <= 0) throw new ArgumentOutOfRangeException(nameof(AudioQueueCapacity));
    }
}

/// <summary>
/// Одно авторизованное WSS-соединение с сервером: подключение с токеном, <c>hello</c>/<c>hello_ack</c>,
/// ping, отправка аудиокадров из ограниченной очереди (захват не блокируется), приём событий в обработчики,
/// переподключение с экспоненциальной задержкой. Какие сообщения слать (<c>start</c>, <c>set_outputs</c>…)
/// решает вызывающий — после каждого <see cref="SessionEstablished"/> сессия на сервере новая.
/// <para>
/// Возобновление (этап 3): после разрыва <c>hello</c> содержит прежний <c>session_id</c> и <c>resume</c> (последние
/// отправленные seq/время по каналам) и последний полученный ACK. Успех (<c>hello_ack</c> с тем же
/// <c>session_id</c> и признаком <c>resume</c>) — <see cref="SessionResumed"/>: сессия на сервере прежняя, досылка и
/// согласование состояния — на вызывающем. Закрытие 4404 или новая сессия вместо прежней — <see cref="ResumeFailed"/>,
/// затем новое подключение с обычным <c>hello</c> (без задержки), то есть <see cref="SessionEstablished"/>.
/// </para>
/// <para>События вызываются из потоков соединения и не должны блокироваться.</para>
/// </summary>
public sealed class SessionConnection
{
    private const int CloseNormal = 1000;
    private const int CloseTimeout = 4000;
    private const int CloseUnauthorized = 4401;
    private const int CloseUnsupportedVersion = 4402;

    private readonly SessionConnectionOptions _options;
    private readonly Func<IMessageSocket> _socketFactory;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly object _stateGate = new();
    private volatile IMessageSocket? _activeSocket;
    private long _lastReceivedTimestamp;
    private long _pingCounter;
    private long _protocolViolations;
    private string? _sessionId;
    private ChannelAck? _lastAck;

    // Сессия, к которой можно вернуться после разрыва (сохраняется между подключениями), и последний
    // кадр каждого канала, записанный в сокет (seq, время захвата): точка возобновления для hello.
    private string? _resumableSessionId;

    // Растёт при каждом «забыть сессию»: подключение, начатое до этого (например, «Стоп» во время ожидания
    // hello_ack), не должно снова сделать сессию возобновляемой.
    private int _forgetEpoch;
    private readonly Dictionary<AudioChannel, (uint Seq, ulong TimeUs)> _lastSent = [];

    public SessionConnection(SessionConnectionOptions options, Func<IMessageSocket>? socketFactory = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _options = options;
        _socketFactory = socketFactory ?? (() => new ClientWebSocketAdapter());
        AudioQueue = new AudioSendQueue(options.AudioQueueCapacity);
    }

    /// <summary>Очередь кадров на отправку. Кладёт захват; пустеет при каждой новой сессии.</summary>
    public AudioSendQueue AudioQueue { get; }

    /// <summary>Идентификатор текущей серверной сессии; null, пока нет соединения.</summary>
    public string? SessionId
    {
        get { lock (_stateGate) return _sessionId; }
    }

    /// <summary>Последний ACK от сервера по каналам (из <c>pong</c>/<c>hello_ack</c>), независимо по каналам. Для досылки (этап 3).</summary>
    public ChannelAck? LastAck
    {
        get { lock (_stateGate) return _lastAck; }
    }

    public long ProtocolViolations => Interlocked.Read(ref _protocolViolations);

    public bool IsConnected => _activeSocket is not null;

    /// <summary>Новая серверная сессия (<c>hello_ack</c> обычного <c>hello</c> или вместо прежней сессии). Вызывается до приёма других событий.</summary>
    public event Action<HelloAck>? SessionEstablished;

    /// <summary>
    /// Прежняя серверная сессия возобновлена (<c>hello_ack</c> с тем же <c>session_id</c> и признаком <c>resume</c>;
    /// <see cref="HelloAck.AckSeq"/> — что сервер уже принял). Очередь отправки очищена; до приёма других событий и до
    /// начала отправки аудио. Вызывающий придерживает очередь (<see cref="AudioSendQueue.Hold"/>), если ей нужно
    /// согласовать состояние до досылки.
    /// </summary>
    public event Action<HelloAck>? SessionResumed;

    /// <summary>
    /// Прежнюю сессию вернуть не удалось (закрытие 4404 или сервер создал другую): дальше будет новая сессия.
    /// Вызывается до <see cref="SessionEstablished"/> новой сессии.
    /// </summary>
    public event Action? ResumeFailed;

    /// <summary>Любое событие сервера после <c>hello_ack</c> (включая <c>pong</c>, <c>error</c>).</summary>
    public event Action<ServerMessage>? MessageReceived;

    public event Action<ConnectionStatus>? StatusChanged;

    /// <summary>Нефатальные замечания (нарушение протокола, сбой обработчика) без содержимого разговора.</summary>
    public event Action<string>? Diagnostic;

    /// <summary>
    /// Основной цикл: подключение, работа, переподключение. Возвращается при отмене, при штатном закрытии (1000)
    /// или при неустранимой ошибке (<see cref="ConnectionPhase.AuthFailed"/>/<see cref="ConnectionPhase.Failed"/>).
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        int failures = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            var outcome = await RunOnceAsync(cancellationToken, () => failures = 0).ConfigureAwait(false);

            if (outcome.Kind == OutcomeKind.SessionNotFound)
            {
                // 4404: сессия на сервере истекла или завершена. Если возобновление и было причиной — сразу новое
                // подключение с обычным hello (без задержки: сервер исправен). Иначе — обычный повтор по расписанию.
                if (ForgetResumableSession())
                {
                    Invoke(() => ResumeFailed?.Invoke(), "ResumeFailed");
                    continue;
                }
                outcome = new Outcome(OutcomeKind.Retry, outcome.Detail);
            }

            if (outcome.Kind != OutcomeKind.Retry)
            {
                Raise(outcome.Kind switch
                {
                    OutcomeKind.AuthFailed => new ConnectionStatus(ConnectionPhase.AuthFailed, outcome.Detail),
                    OutcomeKind.Fatal => new ConnectionStatus(ConnectionPhase.Failed, outcome.Detail),
                    _ => new ConnectionStatus(ConnectionPhase.Stopped, outcome.Detail),
                });
                return;
            }
            if (cancellationToken.IsCancellationRequested) break;

            var delay = _options.Reconnect.NextDelay(failures);
            failures++;
            Raise(new ConnectionStatus(ConnectionPhase.Reconnecting, outcome.Detail, failures, delay));
            try
            {
                await _options.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
        Raise(new ConnectionStatus(ConnectionPhase.Stopped, "Остановлено"));
    }

    /// <summary>
    /// Отправляет управляющее сообщение. false — нет активного соединения или отправка не удалась
    /// (разрыв будет обработан циклом приёма и вызовет переподключение).
    /// </summary>
    public async Task<bool> SendAsync(ClientMessage message, CancellationToken cancellationToken = default)
    {
        var socket = _activeSocket;
        if (socket is null) return false;
        byte[] payload = ClientMessageWriter.Serialize(message);
        try
        {
            await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!ReferenceEquals(socket, _activeSocket)) return false;
                await socket.SendAsync(payload, text: true, cancellationToken).ConfigureAwait(false);
                return true;
            }
            finally
            {
                _sendLock.Release();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Note("Не удалось отправить сообщение: " + ex.GetType().Name);
            return false;
        }
    }

    /// <summary>
    /// Забыть прежнюю сессию: следующее подключение (после разрыва) — новая сессия с обычным <c>hello</c>.
    /// Вызывается при остановке записи: завершённую сессию возобновлять нельзя.
    /// </summary>
    public void AbandonSession()
    {
        ForgetResumableSession();
    }

    /// <summary>Возвращает, была ли прежняя сессия (то есть пытались ли возобновить).</summary>
    private bool ForgetResumableSession()
    {
        lock (_stateGate)
        {
            bool had = _resumableSessionId is not null;
            _resumableSessionId = null;
            _forgetEpoch++;
            _lastSent.Clear();
            return had;
        }
    }

    // ---------- одно соединение ----------

    private enum OutcomeKind { Retry, Stopped, AuthFailed, Fatal, SessionNotFound }

    private readonly record struct Outcome(OutcomeKind Kind, string? Detail = null);

    private async Task<Outcome> RunOnceAsync(CancellationToken ct, Action onEstablished)
    {
        string? token = _options.TokenProvider();
        if (string.IsNullOrWhiteSpace(token))
            return new Outcome(OutcomeKind.AuthFailed, "Токен не задан");

        Raise(new ConnectionStatus(ConnectionPhase.Connecting));
        IMessageSocket socket = _socketFactory();
        await using (socket.ConfigureAwait(false))
        {
            try
            {
                using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    connectCts.CancelAfter(_options.ConnectTimeout);
                    try
                    {
                        await socket.ConnectAsync(_options.Uri, token, connectCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        return new Outcome(OutcomeKind.Retry, "Тайм-аут подключения");
                    }
                }

                var (hello, resumeId, epoch) = BuildHello();
                await socket.SendAsync(ClientMessageWriter.Serialize(hello), text: true, ct).ConfigureAwait(false);

                var (ack, early) = await AwaitHelloAckAsync(socket, ct).ConfigureAwait(false);
                if (ack is null)
                {
                    // Сервер отклонил возобновляющий hello ошибкой: не зацикливаемся на нём, начинаем новую сессию.
                    bool rejected = early.Kind == OutcomeKind.Retry && early.Detail?.StartsWith(HelloRejectedPrefix, StringComparison.Ordinal) == true;
                    return resumeId is not null && rejected ? new Outcome(OutcomeKind.SessionNotFound, early.Detail) : early;
                }

                return await RunEstablishedAsync(socket, ack, resumeId, epoch, onEstablished, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await TryCloseAsync(socket, CloseNormal).ConfigureAwait(false);
                return new Outcome(OutcomeKind.Stopped, "Остановлено");
            }
            catch (SocketConnectException ex) when (ex.HttpStatus is 401 or 403)
            {
                return new Outcome(OutcomeKind.AuthFailed, "Сервер не принял токен");
            }
            catch (SocketConnectException ex)
            {
                return new Outcome(OutcomeKind.Retry, ex.Message);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Любая сетевая/протокольная ошибка при рукопожатии — повтор по расписанию.
                Note("Сбой соединения: " + ex.GetType().Name);
                return new Outcome(OutcomeKind.Retry, "Соединение потеряно");
            }
        }
    }

    /// <summary>
    /// <c>hello</c> этого подключения: обычный или возобновление прежней сессии (с точкой возобновления и последним ACK).
    /// Второй результат — идентификатор сессии, которую пытаемся возобновить (null — обычный <c>hello</c>), третий —
    /// эпоха «забыть сессию» на момент отправки.
    /// </summary>
    private (HelloMessage Hello, string? ResumeId, int Epoch) BuildHello()
    {
        lock (_stateGate)
        {
            if (_resumableSessionId is not { } sessionId) return (new HelloMessage(_options.ClientName), null, _forgetEpoch);

            var mic = _lastSent.TryGetValue(AudioChannel.Mic, out var m) ? m : ((uint, ulong)?)null;
            var remote = _lastSent.TryGetValue(AudioChannel.Remote, out var r) ? r : ((uint, ulong)?)null;
            var resume = new ResumeInfo(mic?.Item1, mic?.Item2, remote?.Item1, remote?.Item2);
            return (new HelloMessage(_options.ClientName, SessionId: sessionId, Resume: resume, LastAck: _lastAck), sessionId, _forgetEpoch);
        }
    }

    private async Task<(HelloAck? Ack, Outcome Early)> AwaitHelloAckAsync(IMessageSocket socket, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_options.HelloAckTimeout);
        SocketMessage first;
        try
        {
            first = await socket.ReceiveAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, new Outcome(OutcomeKind.Retry, "Нет hello_ack от сервера"));
        }

        if (first.Kind == SocketMessageKind.Close)
            return (null, OutcomeForClose(first.CloseCode));
        if (first.Kind != SocketMessageKind.Text)
            return (null, new Outcome(OutcomeKind.Retry, "Ожидался hello_ack"));

        ServerMessage message;
        try
        {
            message = ServerMessageParser.Parse(first.Data);
        }
        catch (ProtocolException)
        {
            return (null, new Outcome(OutcomeKind.Retry, "Некорректный ответ сервера на hello"));
        }

        return message switch
        {
            HelloAck ack => (ack, default),
            ErrorMessage error => (null, new Outcome(OutcomeKind.Retry, $"{HelloRejectedPrefix}{error.Code}")),
            _ => (null, new Outcome(OutcomeKind.Retry, "Ожидался hello_ack")),
        };
    }

    private const string HelloRejectedPrefix = "Сервер отклонил hello: ";

    private async Task<Outcome> RunEstablishedAsync(
        IMessageSocket socket, HelloAck ack, string? resumeId, int epoch, Action onEstablished, CancellationToken ct)
    {
        // Возобновление признано, только если сервер вернул ту же сессию и пометил ответ признаком resume.
        bool resumed = resumeId is not null
            && ack.SessionId == resumeId
            && ack.Features.Contains(ProtocolConstants.FeatureResume);

        lock (_stateGate)
        {
            _sessionId = ack.SessionId;
            // Сессию, от которой отказались за время подключения («Стоп»), заново возобновляемой не делаем.
            if (epoch == _forgetEpoch) _resumableSessionId = ack.SessionId;
            _lastAck = ack.AckSeq;
            if (!resumed) _lastSent.Clear();     // новая сессия: нумерация и шкала времени с нуля
        }
        AudioQueue.Clear();                      // кадры старой сессии в новую не уходят; при возобновлении досылка — из истории
        Volatile.Write(ref _lastReceivedTimestamp, Stopwatch.GetTimestamp());
        onEstablished();
        _activeSocket = socket;

        if (resumed)
        {
            Invoke(() => SessionResumed?.Invoke(ack), "SessionResumed");
        }
        else
        {
            if (resumeId is not null) Invoke(() => ResumeFailed?.Invoke(), "ResumeFailed");   // сервер создал другую сессию
            Invoke(() => SessionEstablished?.Invoke(ack), "SessionEstablished");
        }
        Raise(new ConnectionStatus(ConnectionPhase.Connected));

        using var loops = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var tasks = new Task<Outcome>[]
        {
            Task.Run(() => ReceiveLoopAsync(socket, loops.Token), CancellationToken.None),
            Task.Run(() => AudioSendLoopAsync(socket, loops.Token), CancellationToken.None),
            Task.Run(() => PingLoopAsync(socket, loops.Token), CancellationToken.None),
            Task.Run(() => WatchdogLoopAsync(socket, loops.Token), CancellationToken.None),
        };

        Task<Outcome> first = await Task.WhenAny(tasks).ConfigureAwait(false);
        Outcome outcome;
        try
        {
            outcome = await first.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            outcome = new Outcome(OutcomeKind.Stopped, "Остановлено");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Note("Сбой соединения: " + ex.GetType().Name);
            outcome = new Outcome(OutcomeKind.Retry, "Соединение потеряно");
        }

        _activeSocket = null;
        lock (_stateGate) _sessionId = null;
        loops.Cancel();
        if (outcome.Kind == OutcomeKind.Stopped && ct.IsCancellationRequested)
            await TryCloseAsync(socket, CloseNormal).ConfigureAwait(false);
        else if (outcome.Detail == SilenceDetail)
            await TryCloseAsync(socket, CloseTimeout).ConfigureAwait(false);

        foreach (var task in tasks)
        {
            try { await task.ConfigureAwait(false); }
            catch { /* остальные циклы завершились из-за отмены или разрыва */ }
        }
        return outcome;
    }

    private const string SilenceDetail = "Сервер не отвечает";

    private async Task<Outcome> ReceiveLoopAsync(IMessageSocket socket, CancellationToken ct)
    {
        while (true)
        {
            var message = await socket.ReceiveAsync(ct).ConfigureAwait(false);
            switch (message.Kind)
            {
                case SocketMessageKind.Close:
                    return OutcomeForClose(message.CloseCode);
                case SocketMessageKind.Binary:
                    CountViolation("Неожиданное бинарное сообщение от сервера");
                    continue;
            }

            ServerMessage parsed;
            try
            {
                parsed = ServerMessageParser.Parse(message.Data);
            }
            catch (ProtocolException ex)
            {
                // Текст сообщения в замечание не включаем: он может содержать содержимое разговора.
                CountViolation("Нарушение протокола: " + ex.Message);
                continue;
            }

            Volatile.Write(ref _lastReceivedTimestamp, Stopwatch.GetTimestamp());
            if (parsed is HelloAck)
            {
                CountViolation("Повторный hello_ack");
                continue;
            }
            if (parsed is Pong { AckSeq: { } ack })
            {
                lock (_stateGate)
                    _lastAck = new ChannelAck(ack.Mic ?? _lastAck?.Mic, ack.Remote ?? _lastAck?.Remote);
            }
            Invoke(() => MessageReceived?.Invoke(parsed), "MessageReceived");
        }
    }

    private async Task<Outcome> AudioSendLoopAsync(IMessageSocket socket, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(AudioFrameCodec.MaxMessageSize);
        try
        {
            while (true)
            {
                await AudioQueue.WaitToReadAsync(ct).ConfigureAwait(false);
                await _sendLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    // Кадр берётся уже под замком отправки: pause/stop, отправленные после Clear(),
                    // не обгоняются кадрами, оставшимися в очереди.
                    if (!AudioQueue.TryDequeue(out var frame) || frame is null) continue;
                    int length = AudioFrameCodec.Pack(frame, buffer);
                    await socket.SendAsync(buffer.AsMemory(0, length), text: false, ct).ConfigureAwait(false);
                    NoteSent(frame);
                }
                finally
                {
                    _sendLock.Release();
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Запоминает последний записанный в сокет кадр канала (только вперёд: досылка старых кадров его не отодвигает).</summary>
    private void NoteSent(AudioFrame frame)
    {
        lock (_stateGate)
        {
            if (_lastSent.TryGetValue(frame.Channel, out var last) && unchecked(frame.Seq - last.Seq) is 0 or >= 0x8000_0000) return;
            _lastSent[frame.Channel] = (frame.Seq, frame.CaptureTimeUs);
        }
    }

    private async Task<Outcome> PingLoopAsync(IMessageSocket socket, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_options.PingInterval);
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            var ping = new PingMessage(ProtocolIds.NewPingId(Interlocked.Increment(ref _pingCounter)));
            byte[] payload = ClientMessageWriter.Serialize(ping);
            await _sendLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await socket.SendAsync(payload, text: true, ct).ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }
        }
        return new Outcome(OutcomeKind.Stopped);
    }

    private async Task<Outcome> WatchdogLoopAsync(IMessageSocket socket, CancellationToken ct)
    {
        var step = TimeSpan.FromTicks(Math.Max(TimeSpan.TicksPerMillisecond * 10, _options.ServerSilenceTimeout.Ticks / 5));
        step = step > TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : step;
        using var timer = new PeriodicTimer(step);
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            var silent = Stopwatch.GetElapsedTime(Volatile.Read(ref _lastReceivedTimestamp));
            if (silent > _options.ServerSilenceTimeout)
                return new Outcome(OutcomeKind.Retry, SilenceDetail);
        }
        return new Outcome(OutcomeKind.Stopped);
    }

    private static Outcome OutcomeForClose(int? code) => code switch
    {
        CloseNormal => new Outcome(OutcomeKind.Stopped, "Сервер завершил сессию"),
        CloseUnauthorized => new Outcome(OutcomeKind.AuthFailed, "Сервер не принял токен"),
        CloseUnsupportedVersion => new Outcome(OutcomeKind.Fatal, "Версия протокола не поддерживается сервером"),
        ProtocolConstants.CloseSessionNotFound => new Outcome(OutcomeKind.SessionNotFound, "Сессия не найдена на сервере"),
        _ => new Outcome(OutcomeKind.Retry, "Соединение закрыто сервером"),
    };

    private static async Task TryCloseAsync(IMessageSocket socket, int code)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await socket.CloseAsync(code, cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Закрытие best-effort: соединение всё равно освобождается через DisposeAsync.
        }
    }

    private void Raise(ConnectionStatus status) => Invoke(() => StatusChanged?.Invoke(status), "StatusChanged");

    private void CountViolation(string note)
    {
        Interlocked.Increment(ref _protocolViolations);
        Note(note);
    }

    private void Note(string note) => Invoke(() => Diagnostic?.Invoke(note), "Diagnostic");

    /// <summary>Исключение подписчика не должно ронять соединение.</summary>
    private void Invoke(Action action, string name)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            try { Diagnostic?.Invoke($"Обработчик {name} завершился ошибкой: {ex.GetType().Name}"); }
            catch { /* ошибка в самом обработчике диагностики игнорируется */ }
        }
    }
}
