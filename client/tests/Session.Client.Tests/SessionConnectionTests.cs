using Session.Client.Core.Protocol;
using Session.Client.Core.Transport;

namespace Session.Client.Tests;

public class SessionConnectionTests
{
    private static readonly Uri ServerUri = new("wss://assistant.example/ws");

    private sealed class Harness : IAsyncDisposable
    {
        private readonly object _gate = new();
        private readonly Queue<FakeSocket> _sockets = new();
        private readonly List<ConnectionStatus> _statuses = [];
        private readonly List<ServerMessage> _messages = [];
        private readonly List<HelloAck> _established = [];
        private readonly List<TimeSpan> _delays = [];
        private readonly List<string> _diagnostics = [];
        public readonly CancellationTokenSource Cts = new();
        public int FactoryCalls;
        public Task Run = Task.CompletedTask;
        public SessionConnection Connection = null!;

        public IReadOnlyList<ConnectionStatus> Statuses { get { lock (_gate) return _statuses.ToArray(); } }
        public IReadOnlyList<ServerMessage> Messages { get { lock (_gate) return _messages.ToArray(); } }
        public IReadOnlyList<HelloAck> Established { get { lock (_gate) return _established.ToArray(); } }
        public IReadOnlyList<TimeSpan> Delays { get { lock (_gate) return _delays.ToArray(); } }
        public IReadOnlyList<string> Diagnostics { get { lock (_gate) return _diagnostics.ToArray(); } }

        public bool HasStatus(ConnectionPhase phase) => Statuses.Any(s => s.Phase == phase);

        public static Harness Create(
            IEnumerable<FakeSocket> sockets,
            string? token = "secret-token",
            TimeSpan? pingInterval = null,
            TimeSpan? silence = null,
            TimeSpan? helloTimeout = null,
            int queueCapacity = 500,
            Action<Harness, int>? onDelay = null)
        {
            var h = new Harness();
            foreach (var s in sockets) h._sockets.Enqueue(s);

            var options = new SessionConnectionOptions(ServerUri, () => token)
            {
                PingInterval = pingInterval ?? TimeSpan.FromMinutes(10),
                ServerSilenceTimeout = silence ?? TimeSpan.FromMinutes(10),
                HelloAckTimeout = helloTimeout ?? TimeSpan.FromSeconds(10),
                AudioQueueCapacity = queueCapacity,
                Reconnect = new ReconnectPolicy(random: () => 1.0),
                Delay = (delay, ct) =>
                {
                    int count;
                    lock (h._gate)
                    {
                        h._delays.Add(delay);
                        count = h._delays.Count;
                    }
                    onDelay?.Invoke(h, count);
                    // Реальное ожидание не нужно, но 1 мс не даёт циклу переподключения крутиться вхолостую.
                    return Task.Delay(1, ct);
                },
            };
            h.Connection = new SessionConnection(options, () =>
            {
                Interlocked.Increment(ref h.FactoryCalls);
                lock (h._gate)
                {
                    if (h._sockets.Count > 0) return h._sockets.Dequeue();
                }
                return new FakeSocket { ConnectError = new SocketConnectException("нет сети") };
            });
            h.Connection.StatusChanged += s => { lock (h._gate) h._statuses.Add(s); };
            h.Connection.MessageReceived += m => { lock (h._gate) h._messages.Add(m); };
            h.Connection.SessionEstablished += a => { lock (h._gate) h._established.Add(a); };
            h.Connection.Diagnostic += d => { lock (h._gate) h._diagnostics.Add(d); };
            return h;
        }

        public Harness Start()
        {
            Run = Task.Run(() => Connection.RunAsync(Cts.Token));
            return this;
        }

        public async ValueTask DisposeAsync()
        {
            Cts.Cancel();
            await Run.WaitAsync(TimeSpan.FromSeconds(5));
            Cts.Dispose();
        }
    }

    // ---------- рукопожатие ----------

    [Fact]
    public async Task Handshake_sends_bearer_token_then_hello_and_reports_established_session()
    {
        var socket = new FakeSocket();
        await using var h = Harness.Create([socket]).Start();

        await Wait.Until(() => h.HasStatus(ConnectionPhase.Connected), "Connected");

        Assert.Equal(ServerUri, socket.ConnectedUri);
        Assert.Equal("secret-token", socket.Token);   // токен — только заголовок Bearer (адаптер), не JSON
        Assert.Equal(["{\"type\":\"hello\",\"version\":1,\"client\":\"Session.Client/1.0\"}"], socket.SentTexts.Take(1));
        Assert.DoesNotContain(socket.SentTexts, t => t.Contains("secret-token"));
        Assert.Equal(FakeSocket.DefaultSessionId, Assert.Single(h.Established).SessionId);
        Assert.Equal(FakeSocket.DefaultSessionId, h.Connection.SessionId);
        Assert.True(h.Connection.IsConnected);
        Assert.Equal(
            [ConnectionPhase.Connecting, ConnectionPhase.Connected],
            h.Statuses.Select(s => s.Phase).ToArray());
    }

    [Fact]
    public async Task Session_is_established_before_any_server_event_is_dispatched()
    {
        var socket = new FakeSocket();
        await using var h = Harness.Create([socket]).Start();
        await Wait.Until(() => h.HasStatus(ConnectionPhase.Connected), "Connected");

        socket.ServerSends($"{{\"type\":\"asr_status\",\"session_id\":\"{FakeSocket.DefaultSessionId}\",\"status\":\"ready\"}}");
        await Wait.Until(() => h.Messages.Count == 1, "asr_status");

        Assert.IsType<AsrStatusMessage>(h.Messages[0]);
        Assert.Single(h.Established);
    }

    [Fact]
    public async Task Hello_ack_timeout_leads_to_reconnect()
    {
        var silent = new FakeSocket(autoAck: false);
        var good = new FakeSocket();
        await using var h = Harness.Create([silent, good], helloTimeout: TimeSpan.FromMilliseconds(80)).Start();

        await Wait.Until(() => h.HasStatus(ConnectionPhase.Connected), "Connected after retry");

        Assert.Contains(h.Statuses, s => s.Phase == ConnectionPhase.Reconnecting && s.Detail == "Нет hello_ack от сервера");
        Assert.Equal(2, h.FactoryCalls);
    }

    [Fact]
    public async Task Missing_token_is_auth_failure_without_connecting()
    {
        await using var h = Harness.Create([new FakeSocket()], token: " ").Start();

        await h.Run.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, h.FactoryCalls);
        Assert.Equal(ConnectionPhase.AuthFailed, h.Statuses[^1].Phase);
    }

    [Fact]
    public void Plain_ws_is_rejected_unless_explicitly_allowed()
    {
        Assert.Throws<ArgumentException>(() =>
            new SessionConnection(new SessionConnectionOptions(new Uri("ws://host/ws"), () => "t")));
        Assert.Throws<ArgumentException>(() =>
            new SessionConnection(new SessionConnectionOptions(new Uri("http://host/ws"), () => "t")));

        _ = new SessionConnection(new SessionConnectionOptions(new Uri("ws://host/ws"), () => "t") { AllowInsecureWebSocket = true });
    }

    // ---------- авторизация и закрытие ----------

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task Rejected_upgrade_stops_without_retry(int status)
    {
        var rejected = new FakeSocket { ConnectError = new SocketConnectException("отказ", status) };
        await using var h = Harness.Create([rejected]).Start();

        await h.Run.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, h.FactoryCalls);
        Assert.Equal(ConnectionPhase.AuthFailed, h.Statuses[^1].Phase);
        Assert.Empty(h.Delays);
        Assert.DoesNotContain("secret-token", h.Statuses[^1].Detail ?? "");
    }

    [Fact]
    public async Task Close_4401_after_hello_is_auth_failure_without_retry()
    {
        var socket = new FakeSocket();
        await using var h = Harness.Create([socket]).Start();
        await Wait.Until(() => h.HasStatus(ConnectionPhase.Connected), "Connected");

        socket.ServerCloses(4401);
        await h.Run.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(ConnectionPhase.AuthFailed, h.Statuses[^1].Phase);
        Assert.Equal(1, h.FactoryCalls);
    }

    [Fact]
    public async Task Close_4402_is_fatal_version_error()
    {
        var socket = new FakeSocket();
        await using var h = Harness.Create([socket]).Start();
        await Wait.Until(() => h.HasStatus(ConnectionPhase.Connected), "Connected");

        socket.ServerCloses(4402);
        await h.Run.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(ConnectionPhase.Failed, h.Statuses[^1].Phase);
        Assert.Equal(1, h.FactoryCalls);
    }

    [Fact]
    public async Task Normal_close_1000_stops_without_reconnect()
    {
        var socket = new FakeSocket();
        await using var h = Harness.Create([socket]).Start();
        await Wait.Until(() => h.HasStatus(ConnectionPhase.Connected), "Connected");

        socket.ServerCloses(1000);
        await h.Run.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(ConnectionPhase.Stopped, h.Statuses[^1].Phase);
        Assert.Equal(1, h.FactoryCalls);
        Assert.False(h.Connection.IsConnected);
        Assert.Null(h.Connection.SessionId);
    }

    [Fact]
    public async Task Cancellation_stops_loop_and_releases_socket()
    {
        var socket = new FakeSocket();
        var h = Harness.Create([socket]).Start();
        await Wait.Until(() => h.HasStatus(ConnectionPhase.Connected), "Connected");

        await h.DisposeAsync();

        Assert.Equal(ConnectionPhase.Stopped, h.Statuses[^1].Phase);
        Assert.True(socket.Disposed);
        Assert.False(h.Connection.IsConnected);
    }

    // ---------- переподключение ----------

    [Fact]
    public async Task Reconnect_delays_follow_exponential_schedule_for_consecutive_failures()
    {
        // Подключений нет вообще: фабрика отдаёт сокеты с ошибкой. Останавливаемся после 7 задержек.
        await using var h = Harness.Create([], onDelay: (self, count) => { if (count == 7) self.Cts.Cancel(); }).Start();

        await h.Run.WaitAsync(TimeSpan.FromSeconds(10));

        // random = 1.0 → задержка равна границе: 1, 2, 4, 8, 16, 30, 30.
        Assert.Equal([1.0, 2.0, 4.0, 8.0, 16.0, 30.0, 30.0], h.Delays.Select(d => d.TotalSeconds).ToArray());
        var reconnecting = h.Statuses.Where(s => s.Phase == ConnectionPhase.Reconnecting).ToArray();
        Assert.Equal([1, 2, 3, 4, 5, 6, 7], reconnecting.Select(s => s.Attempt).ToArray());
    }

    [Fact]
    public async Task Successful_hello_ack_resets_backoff()
    {
        var failed1 = new FakeSocket { ConnectError = new SocketConnectException("нет сети") };
        var failed2 = new FakeSocket { ConnectError = new SocketConnectException("нет сети") };
        var good = new FakeSocket();
        // Две неудачи, затем успех и разрыв; сразу после этого цикл останавливается на третьей задержке.
        await using var h = Harness.Create([failed1, failed2, good], onDelay: (self, count) =>
        {
            if (count == 3) self.Cts.Cancel();
        }).Start();

        await Wait.Until(() => h.HasStatus(ConnectionPhase.Connected), "Connected");
        good.BreakConnection();
        await h.Run.WaitAsync(TimeSpan.FromSeconds(10));

        // Две неудачи подряд: 1, 2 с; после успешного hello_ack и разрыва счётчик сброшен — снова 1 с.
        Assert.Equal([1.0, 2.0, 1.0], h.Delays.Select(d => d.TotalSeconds).ToArray());
    }

    [Fact]
    public async Task Connection_loss_creates_new_session_and_drops_stale_audio()
    {
        var first = new FakeSocket(sessionId: "s_FIRST");
        var second = new FakeSocket(sessionId: "s_SECOND");
        await using var h = Harness.Create([first, second]).Start();
        await Wait.Until(() => h.HasStatus(ConnectionPhase.Connected), "Connected");

        first.BreakConnection();
        await Wait.Until(() => h.Established.Count == 2, "second session");

        Assert.Equal(["s_FIRST", "s_SECOND"], h.Established.Select(a => a.SessionId).ToArray());
        Assert.Equal("s_SECOND", h.Connection.SessionId);
        Assert.Contains(h.Statuses, s => s.Phase == ConnectionPhase.Reconnecting);
        Assert.Equal(ConnectionPhase.Connected, h.Statuses[^1].Phase);
    }

    [Fact]
    public async Task Frames_queued_while_disconnected_are_not_sent_into_the_new_session()
    {
        var first = new FakeSocket(sessionId: "s_FIRST");
        var second = new FakeSocket(sessionId: "s_SECOND");
        bool allowSecond = false;
        await using var h = Harness.Create([first, second], onDelay: (_, _) => SpinWait.SpinUntil(() => Volatile.Read(ref allowSecond), 5000)).Start();
        await Wait.Until(() => h.HasStatus(ConnectionPhase.Connected), "Connected");

        first.BreakConnection();
        await Wait.Until(() => h.Delays.Count == 1, "reconnect pending");
        for (uint i = 0; i < 10; i++) h.Connection.AudioQueue.Enqueue(Frame(AudioChannel.Remote, i));
        Volatile.Write(ref allowSecond, true);
        await Wait.Until(() => h.Established.Count == 2, "second session");
        await Task.Delay(100);

        Assert.Empty(second.SentFrames);
        Assert.Equal(0, h.Connection.AudioQueue.Count);
    }

    [Fact]
    public async Task Silent_server_triggers_4000_close_and_reconnect()
    {
        var first = new FakeSocket(sessionId: "s_FIRST");
        var second = new FakeSocket(sessionId: "s_SECOND");
        await using var h = Harness.Create([first, second], silence: TimeSpan.FromMilliseconds(200)).Start();

        await Wait.Until(() => h.Established.Count == 2, "reconnect after silence");

        Assert.Equal(4000, first.ClosedWith);
        Assert.Contains(h.Statuses, s => s.Phase == ConnectionPhase.Reconnecting && s.Detail == "Сервер не отвечает");
    }

    [Fact]
    public async Task Any_valid_server_message_resets_the_silence_timer()
    {
        var socket = new FakeSocket();
        await using var h = Harness.Create([socket], silence: TimeSpan.FromMilliseconds(400)).Start();
        await Wait.Until(() => h.HasStatus(ConnectionPhase.Connected), "Connected");

        for (int i = 0; i < 6; i++)
        {
            await Task.Delay(100);
            socket.ServerSends($"{{\"type\":\"asr_status\",\"session_id\":\"{FakeSocket.DefaultSessionId}\",\"status\":\"ready\"}}");
        }

        Assert.Equal(1, h.FactoryCalls);
        Assert.Null(socket.ClosedWith);
    }

    // ---------- приём ----------

    [Fact]
    public async Task Server_events_are_dispatched_in_order()
    {
        var socket = new FakeSocket();
        await using var h = Harness.Create([socket]).Start();
        await Wait.Until(() => h.HasStatus(ConnectionPhase.Connected), "Connected");

        socket.ServerSends(Fixtures.Json("02_transcript_final.json"));
        socket.ServerSends(Fixtures.Json("03_answer_started.json"));
        socket.ServerSends(Fixtures.Json("04_answer_delta.json"));
        await Wait.Until(() => h.Messages.Count == 3, "3 messages");

        Assert.IsType<TranscriptFinal>(h.Messages[0]);
        Assert.IsType<AnswerStarted>(h.Messages[1]);
        Assert.IsType<AnswerDelta>(h.Messages[2]);
    }

    [Fact]
    public async Task Protocol_violation_is_counted_but_does_not_break_the_connection()
    {
        var socket = new FakeSocket();
        await using var h = Harness.Create([socket]).Start();
        await Wait.Until(() => h.HasStatus(ConnectionPhase.Connected), "Connected");

        socket.ServerSends("{\"type\":\"asr_status\",\"session_id\":\"s_A\",\"status\":\"ready\",\"extra\":1}");
        socket.ServerSends("не json");
        socket.ServerSendsBinary([1, 2, 3]);
        socket.ServerSends($"{{\"type\":\"asr_status\",\"session_id\":\"{FakeSocket.DefaultSessionId}\",\"status\":\"ready\"}}");
        await Wait.Until(() => h.Messages.Count == 1, "valid message after violations");

        Assert.Equal(3, h.Connection.ProtocolViolations);
        Assert.Equal(1, h.FactoryCalls);
        Assert.True(h.Connection.IsConnected);
    }

    [Fact]
    public async Task Second_hello_ack_is_ignored_as_violation()
    {
        var socket = new FakeSocket();
        await using var h = Harness.Create([socket]).Start();
        await Wait.Until(() => h.HasStatus(ConnectionPhase.Connected), "Connected");

        socket.ServerSends(FakeSocket.HelloAckJson("s_OTHER"));
        socket.ServerSends($"{{\"type\":\"asr_status\",\"session_id\":\"{FakeSocket.DefaultSessionId}\",\"status\":\"ready\"}}");
        await Wait.Until(() => h.Messages.Count == 1, "message");

        Assert.Equal(1, h.Connection.ProtocolViolations);
        Assert.Equal(FakeSocket.DefaultSessionId, h.Connection.SessionId);
    }

    [Fact]
    public async Task Throwing_subscriber_does_not_kill_the_connection()
    {
        var socket = new FakeSocket();
        await using var h = Harness.Create([socket]).Start();
        h.Connection.MessageReceived += _ => throw new InvalidOperationException("ошибка подписчика");
        await Wait.Until(() => h.HasStatus(ConnectionPhase.Connected), "Connected");

        socket.ServerSends($"{{\"type\":\"asr_status\",\"session_id\":\"{FakeSocket.DefaultSessionId}\",\"status\":\"ready\"}}");
        await Wait.Until(() => h.Diagnostics.Any(d => d.Contains("MessageReceived")), "diagnostic");

        Assert.True(h.Connection.IsConnected);
    }

    // ---------- отправка ----------

    [Fact]
    public async Task Audio_frames_are_sent_as_binary_in_order_and_byte_exact()
    {
        var socket = new FakeSocket();
        await using var h = Harness.Create([socket]).Start();
        await Wait.Until(() => h.HasStatus(ConnectionPhase.Connected), "Connected");

        var frames = Enumerable.Range(0, 20).Select(i => Frame(i % 2 == 0 ? AudioChannel.Mic : AudioChannel.Remote, (uint)i)).ToArray();
        foreach (var f in frames) h.Connection.AudioQueue.Enqueue(f);
        await Wait.Until(() => socket.SentFrames.Count == 20, "20 frames");

        var binary = socket.Sent.Where(s => !s.Text).ToArray();
        for (int i = 0; i < frames.Length; i++)
            Assert.Equal(AudioFrameCodec.Pack(frames[i]), binary[i].Data);
    }

    [Fact]
    public async Task Fixture_frame_goes_to_the_wire_unchanged()
    {
        var socket = new FakeSocket();
        await using var h = Harness.Create([socket]).Start();
        await Wait.Until(() => h.HasStatus(ConnectionPhase.Connected), "Connected");
        var reference = Fixtures.Bytes("08_audio_remote_resync_20ms.bin");

        h.Connection.AudioQueue.Enqueue(AudioFrameCodec.Unpack(reference));
        await Wait.Until(() => socket.Sent.Count(s => !s.Text) == 1, "frame");

        Assert.Equal(reference, socket.Sent.Single(s => !s.Text).Data);
    }

    [Fact]
    public async Task Overflow_while_sender_is_blocked_drops_oldest_and_counts()
    {
        // Сервер ещё не ответил hello_ack, отправителя нет: очередь копит и вытесняет.
        var socket = new FakeSocket(autoAck: false);
        await using var h = Harness.Create([socket], queueCapacity: 5).Start();
        await Wait.Until(() => socket.SentTexts.Count == 1, "hello sent");

        for (uint i = 0; i < 12; i++) h.Connection.AudioQueue.Enqueue(Frame(AudioChannel.Remote, i));

        Assert.Equal(7, h.Connection.AudioQueue.DroppedRemote);
        Assert.Equal(5, h.Connection.AudioQueue.Count);
    }

    [Fact]
    public async Task Pings_are_sent_periodically_with_increasing_ids()
    {
        var socket = new FakeSocket();
        await using var h = Harness.Create([socket], pingInterval: TimeSpan.FromMilliseconds(40)).Start();

        await Wait.Until(() => socket.SentTexts.Count(t => t.Contains("\"type\":\"ping\"")) >= 3, "3 pings");

        var pings = socket.SentTexts.Where(t => t.Contains("\"type\":\"ping\"")).Take(3).ToArray();
        Assert.Equal("{\"type\":\"ping\",\"ping_id\":\"p_00000001\"}", pings[0]);
        Assert.Equal("{\"type\":\"ping\",\"ping_id\":\"p_00000002\"}", pings[1]);
        Assert.Equal("{\"type\":\"ping\",\"ping_id\":\"p_00000003\"}", pings[2]);
    }

    [Fact]
    public async Task Pong_ack_is_merged_per_channel_into_last_ack()
    {
        var socket = new FakeSocket();
        await using var h = Harness.Create([socket]).Start();
        await Wait.Until(() => h.HasStatus(ConnectionPhase.Connected), "Connected");
        Assert.Null(h.Connection.LastAck);

        socket.ServerSends($"{{\"type\":\"pong\",\"session_id\":\"{FakeSocket.DefaultSessionId}\",\"ping_id\":\"p_1\",\"ack_seq\":{{\"remote\":80}}}}");
        await Wait.Until(() => h.Connection.LastAck is not null, "ack remote");
        Assert.Null(h.Connection.LastAck!.Mic);
        Assert.Equal(80u, h.Connection.LastAck.Remote);

        socket.ServerSends($"{{\"type\":\"pong\",\"session_id\":\"{FakeSocket.DefaultSessionId}\",\"ping_id\":\"p_2\",\"ack_seq\":{{\"mic\":12}}}}");
        await Wait.Until(() => h.Connection.LastAck!.Mic == 12u, "ack mic");
        Assert.Equal(80u, h.Connection.LastAck.Remote);   // remote не затёрт
    }

    [Fact]
    public async Task SendAsync_returns_false_when_not_connected_and_true_when_sent()
    {
        var socket = new FakeSocket();
        await using var h = Harness.Create([socket]).Start();
        var msg = new StartMessage(FakeSocket.DefaultSessionId);

        // Пока рукопожатия не было, соединения нет.
        Assert.False(await new SessionConnection(new SessionConnectionOptions(ServerUri, () => "t")).SendAsync(msg));

        await Wait.Until(() => h.HasStatus(ConnectionPhase.Connected), "Connected");
        Assert.True(await h.Connection.SendAsync(msg));
        Assert.Contains($"{{\"type\":\"start\",\"session_id\":\"{FakeSocket.DefaultSessionId}\"}}", socket.SentTexts);
    }

    [Fact]
    public async Task Control_message_sent_after_queue_clear_is_not_overtaken_by_old_frames()
    {
        var socket = new FakeSocket();
        await using var h = Harness.Create([socket]).Start();
        await Wait.Until(() => h.HasStatus(ConnectionPhase.Connected), "Connected");

        // Имитация pause: очередь очищается, затем уходит pause; кадров после неё быть не должно.
        for (uint i = 0; i < 50; i++) h.Connection.AudioQueue.Enqueue(Frame(AudioChannel.Remote, i));
        h.Connection.AudioQueue.Clear();
        await h.Connection.SendAsync(new PauseMessage(FakeSocket.DefaultSessionId));
        await Task.Delay(100);

        var sent = socket.Sent;
        int pauseIndex = sent.ToList().FindIndex(s => s.Text && System.Text.Encoding.UTF8.GetString(s.Data).Contains("\"pause\""));
        Assert.True(pauseIndex >= 0);
        Assert.DoesNotContain(sent.Skip(pauseIndex + 1), s => !s.Text);
    }

    private static AudioFrame Frame(AudioChannel channel, uint seq) =>
        new(channel, seq, seq * 20_000UL, false, new byte[640]);
}
