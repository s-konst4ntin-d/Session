using Session.Client.Core.Abstractions;
using Session.Client.Core.Audio;
using Session.Client.Core.Protocol;
using Session.Client.Core.Session;
using Session.Client.Core.Transport;

namespace Session.Client.Tests;

internal sealed class FakeClock : ISessionClock
{
    private long _nowUs;
    private int _restarts;

    public long NowUs
    {
        get => Interlocked.Read(ref _nowUs);
        set => Interlocked.Exchange(ref _nowUs, value);
    }

    public int Restarts => Volatile.Read(ref _restarts);

    public void Restart()
    {
        Interlocked.Increment(ref _restarts);
        Interlocked.Exchange(ref _nowUs, 0);
    }
}

internal sealed class FakeAudioSource : IAudioSource
{
    public FakeAudioSource(AudioChannel channel) => Channel = channel;

    public AudioChannel Channel { get; }

    public AudioFormat Format => new(16_000, 1, SampleEncoding.Pcm16);

    public event Action<ReadOnlyMemory<byte>>? DataAvailable;

    public event Action<Exception?>? Stopped;

    public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public void Stop() { }

    public void Dispose() { }

    /// <summary>Подаёт <paramref name="samples"/> отсчётов (rampа) как порцию данных от захвата.</summary>
    public void Push(int samples, short level = 1000)
    {
        var bytes = new byte[samples * 2];
        for (int i = 0; i < samples; i++)
            BitConverter.TryWriteBytes(bytes.AsSpan(i * 2), (short)(level + i % 50));
        DataAvailable?.Invoke(bytes);
    }

    public void Fail(Exception? error) => Stopped?.Invoke(error);
}

public class SessionClientTests
{
    private static readonly Uri ServerUri = new("wss://assistant.example/ws");

    private sealed class Rig : IAsyncDisposable
    {
        private readonly Queue<FakeSocket> _sockets = new();
        public readonly FakeClock Clock = new();
        public readonly CancellationTokenSource Cts = new();
        public SessionClient Client = null!;
        public Task Run = Task.CompletedTask;

        public static Rig Create(params FakeSocket[] sockets)
        {
            var rig = new Rig();
            foreach (var s in sockets) rig._sockets.Enqueue(s);
            var options = new SessionConnectionOptions(ServerUri, () => "tok")
            {
                PingInterval = TimeSpan.FromMinutes(10),
                ServerSilenceTimeout = TimeSpan.FromMinutes(10),
                Reconnect = new ReconnectPolicy(random: () => 0.0),
                Delay = (_, ct) => Task.Delay(1, ct),
            };
            rig.Client = new SessionClient(options, () =>
            {
                lock (rig._sockets)
                {
                    if (rig._sockets.Count > 0) return rig._sockets.Dequeue();
                }
                return new FakeSocket { ConnectError = new SocketConnectException("нет сети") };
            }, rig.Clock);
            return rig;
        }

        public Rig Start()
        {
            Run = Task.Run(() => Client.RunAsync(Cts.Token));
            return this;
        }

        public async ValueTask DisposeAsync()
        {
            Cts.Cancel();
            await Run.WaitAsync(TimeSpan.FromSeconds(5));
            Cts.Dispose();
        }
    }

    private static bool IsConnected(Rig rig) => rig.Client.State.Snapshot.Connection.Phase == ConnectionPhase.Connected;

    private static string TypeOf(string json) =>
        System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("type").GetString()!;

    private static string[] ControlTypes(FakeSocket socket) => socket.SentTexts.Select(TypeOf).ToArray();

    // ---------- запуск и кадры ----------

    [Fact]
    public async Task Start_sends_set_outputs_then_start_and_then_frames_flow_from_seq_zero()
    {
        var socket = new FakeSocket();
        await using var rig = Rig.Create(socket).Start();
        var remote = new FakeAudioSource(AudioChannel.Remote);
        rig.Client.AttachSource(remote);
        await Wait.Until(() => IsConnected(rig), "Connected");

        await rig.Client.StartAsync();
        Assert.Equal(["hello", "set_outputs", "start"], ControlTypes(socket));

        rig.Clock.NowUs = 1_000_000;
        remote.Push(960);                 // 60 мс = 3 кадра, якорь 940 мс
        await Wait.Until(() => socket.SentFrames.Count == 3, "3 frames");

        var frames = socket.SentFrames;
        Assert.Equal([0u, 1u, 2u], frames.Select(f => f.Seq).ToArray());
        Assert.All(frames, f => Assert.Equal(AudioChannel.Remote, f.Channel));
        Assert.All(frames, f => Assert.False(f.Resync));
        Assert.Equal(940_000UL, frames[0].CaptureTimeUs);
        Assert.Equal(980_000UL, frames[2].CaptureTimeUs);
    }

    [Fact]
    public async Task Audio_before_start_is_not_sent_and_does_not_consume_sequence_numbers()
    {
        var socket = new FakeSocket();
        await using var rig = Rig.Create(socket).Start();
        var remote = new FakeAudioSource(AudioChannel.Remote);
        rig.Client.AttachSource(remote);
        await Wait.Until(() => IsConnected(rig), "Connected");

        rig.Clock.NowUs = 500_000;
        remote.Push(1600);
        await Task.Delay(50);
        Assert.Empty(socket.SentFrames);

        await rig.Client.StartAsync();
        rig.Clock.NowUs = 2_000_000;
        remote.Push(320);
        await Wait.Until(() => socket.SentFrames.Count == 1, "frame");

        Assert.Equal(0u, socket.SentFrames[0].Seq);
    }

    [Fact]
    public async Task Both_channels_are_numbered_independently_and_share_clock()
    {
        var socket = new FakeSocket();
        await using var rig = Rig.Create(socket).Start();
        var mic = new FakeAudioSource(AudioChannel.Mic);
        var remote = new FakeAudioSource(AudioChannel.Remote);
        rig.Client.AttachSource(mic);
        rig.Client.AttachSource(remote);
        await Wait.Until(() => IsConnected(rig), "Connected");
        await rig.Client.StartAsync();

        rig.Clock.NowUs = 1_000_000;
        mic.Push(640);
        remote.Push(320);
        await Wait.Until(() => socket.SentFrames.Count == 3, "3 frames");

        var frames = socket.SentFrames;
        Assert.Equal([0u, 1u], frames.Where(f => f.Channel == AudioChannel.Mic).Select(f => f.Seq).ToArray());
        Assert.Equal([0u], frames.Where(f => f.Channel == AudioChannel.Remote).Select(f => f.Seq).ToArray());
    }

    [Fact]
    public async Task Start_before_connection_is_applied_right_after_hello_ack()
    {
        var socket = new FakeSocket();
        var rig = Rig.Create(socket);
        await rig.Client.StartAsync();             // соединения ещё нет
        rig.Start();
        await using var _ = rig;

        await Wait.Until(() => ControlTypes(socket).Contains("start"), "start after connect");

        Assert.Equal(["hello", "set_outputs", "start"], ControlTypes(socket));
    }

    [Fact]
    public async Task History_keeps_sent_frames_for_future_resend()
    {
        var socket = new FakeSocket();
        await using var rig = Rig.Create(socket).Start();
        var remote = new FakeAudioSource(AudioChannel.Remote);
        rig.Client.AttachSource(remote);
        await Wait.Until(() => IsConnected(rig), "Connected");
        await rig.Client.StartAsync();

        rig.Clock.NowUs = 1_000_000;
        remote.Push(1600);
        await Wait.Until(() => socket.SentFrames.Count == 5, "5 frames");

        var history = rig.Client.GetHistory(AudioChannel.Remote)!;
        Assert.Equal(5, history.Count);
        Assert.Equal([3u, 4u], history.GetFramesAfter(2).Select(f => f.Seq).ToArray());
        Assert.Equal(0, rig.Client.GetHistory(AudioChannel.Mic)!.Count);
    }

    [Fact]
    public async Task Silence_is_filled_by_clock_when_source_sends_nothing()
    {
        var socket = new FakeSocket();
        await using var rig = Rig.Create(socket).Start();
        var remote = new FakeAudioSource(AudioChannel.Remote);
        rig.Client.AttachSource(remote);
        await Wait.Until(() => IsConnected(rig), "Connected");
        await rig.Client.StartAsync();

        rig.Clock.NowUs = 1_000_000;
        remote.Push(320);                   // один кадр, дальше процесс звонка молчит
        await Wait.Until(() => socket.SentFrames.Count == 1, "first frame");

        rig.Clock.NowUs = 1_500_000;        // +500 мс без данных: тикер дописывает тишину
        await Wait.Until(() => socket.SentFrames.Count >= 20, "silence frames");

        var frames = socket.SentFrames;
        Assert.Equal(Enumerable.Range(0, frames.Count).Select(i => (uint)i), frames.Select(f => f.Seq));
        Assert.All(frames.Skip(1), f => Assert.All(f.Pcm, b => Assert.Equal(0, b)));
        Assert.Equal(980_000UL + 20_000UL, frames[1].CaptureTimeUs);
    }

    // ---------- пауза, продолжение, стоп ----------

    [Fact]
    public async Task Pause_stops_frames_and_resume_marks_first_frame_resync_with_continuing_seq()
    {
        var socket = new FakeSocket();
        await using var rig = Rig.Create(socket).Start();
        var remote = new FakeAudioSource(AudioChannel.Remote);
        rig.Client.AttachSource(remote);
        await Wait.Until(() => IsConnected(rig), "Connected");
        await rig.Client.StartAsync();
        rig.Clock.NowUs = 1_000_000;
        remote.Push(640);                   // кадры 0, 1
        await Wait.Until(() => socket.SentFrames.Count == 2, "2 frames");

        await rig.Client.PauseAsync();
        Assert.Equal(RecordingMode.Paused, rig.Client.Mode);
        remote.Push(640);                   // во время паузы не отправляется
        await Task.Delay(80);
        Assert.Equal(2, socket.SentFrames.Count);
        Assert.Equal("pause", ControlTypes(socket)[^1]);

        await rig.Client.ResumeAsync();
        Assert.Equal("resume", ControlTypes(socket)[^1]);
        rig.Clock.NowUs = 9_000_000;
        remote.Push(640);                   // кадры 2, 3
        await Wait.Until(() => socket.SentFrames.Count == 4, "frames after resume");

        var frames = socket.SentFrames;
        Assert.Equal([0u, 1u, 2u, 3u], frames.Select(f => f.Seq).ToArray());
        Assert.Equal([false, false, true, false], frames.Select(f => f.Resync).ToArray());
        Assert.Equal(9_000_000UL - 40_000UL, frames[2].CaptureTimeUs);
    }

    [Fact]
    public async Task Stop_sends_stop_and_no_more_frames()
    {
        var socket = new FakeSocket();
        await using var rig = Rig.Create(socket).Start();
        var remote = new FakeAudioSource(AudioChannel.Remote);
        rig.Client.AttachSource(remote);
        await Wait.Until(() => IsConnected(rig), "Connected");
        await rig.Client.StartAsync();

        await rig.Client.StopAsync();
        remote.Push(640);
        await Task.Delay(80);

        Assert.Equal("stop", ControlTypes(socket)[^1]);
        Assert.Empty(socket.SentFrames);
        Assert.Equal(RecordingMode.Stopped, rig.Client.Mode);
    }

    [Fact]
    public async Task Server_close_after_stop_ends_run_without_reconnect()
    {
        var socket = new FakeSocket();
        var rig = Rig.Create(socket).Start();
        await Wait.Until(() => IsConnected(rig), "Connected");
        await rig.Client.StartAsync();

        await rig.Client.StopAsync();
        socket.ServerCloses(1000);

        await rig.Run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ConnectionPhase.Stopped, rig.Client.State.Snapshot.Connection.Phase);
        await rig.DisposeAsync();
    }

    // ---------- переподключение ----------

    [Fact]
    public async Task Reconnect_creates_fresh_session_restarts_clock_and_repeats_start_and_outputs()
    {
        var first = new FakeSocket(sessionId: "s_FIRST");
        var second = new FakeSocket(sessionId: "s_SECOND");
        await using var rig = Rig.Create(first, second).Start();
        var remote = new FakeAudioSource(AudioChannel.Remote);
        rig.Client.AttachSource(remote);
        await Wait.Until(() => IsConnected(rig), "Connected");
        await rig.Client.SetOutputsAsync(shortText: true, details: false, voice: true);
        await rig.Client.StartAsync();
        rig.Clock.NowUs = 1_000_000;
        remote.Push(1600);
        await Wait.Until(() => first.SentFrames.Count == 5, "frames in first session");
        int restartsBefore = rig.Clock.Restarts;

        first.BreakConnection();
        await Wait.Until(() => ControlTypes(second).Contains("start"), "start in second session");

        Assert.True(rig.Clock.Restarts > restartsBefore);                    // шкала времени новой сессии
        Assert.Equal(["hello", "set_outputs", "start"], ControlTypes(second));
        Assert.Contains("\"voice\":true", second.SentTexts[1]);              // выбор выводов сохранён
        Assert.Equal(0, rig.Client.GetHistory(AudioChannel.Remote)!.Count);   // история новой сессии пуста

        rig.Clock.NowUs = 300_000;
        remote.Push(320);
        await Wait.Until(() => second.SentFrames.Count == 1, "frame in second session");
        Assert.Equal(0u, second.SentFrames[0].Seq);                          // нумерация с нуля
        Assert.False(second.SentFrames[0].Resync);
        Assert.Equal(280_000UL, second.SentFrames[0].CaptureTimeUs);
    }

    [Fact]
    public async Task Reconnect_while_paused_restores_paused_state_on_server()
    {
        var first = new FakeSocket(sessionId: "s_FIRST");
        var second = new FakeSocket(sessionId: "s_SECOND");
        await using var rig = Rig.Create(first, second).Start();
        var remote = new FakeAudioSource(AudioChannel.Remote);
        rig.Client.AttachSource(remote);
        await Wait.Until(() => IsConnected(rig), "Connected");
        await rig.Client.StartAsync();
        await rig.Client.PauseAsync();

        first.BreakConnection();
        await Wait.Until(() => ControlTypes(second).Contains("pause"), "pause in second session");

        Assert.Equal(["hello", "set_outputs", "start", "pause"], ControlTypes(second));
        remote.Push(640);
        await Task.Delay(80);
        Assert.Empty(second.SentFrames);

        await rig.Client.ResumeAsync();
        Assert.Equal("resume", ControlTypes(second)[^1]);
    }

    // ---------- ответ ----------

    [Fact]
    public async Task RequestAnswer_sends_request_and_state_follows_server_events()
    {
        var socket = new FakeSocket();
        await using var rig = Rig.Create(socket).Start();
        await Wait.Until(() => IsConnected(rig), "Connected");
        await rig.Client.StartAsync();

        string? id = await rig.Client.RequestAnswerAsync();
        Assert.Equal("r_00000001", id);
        Assert.Contains(
            $"{{\"type\":\"request_answer\",\"session_id\":\"{FakeSocket.DefaultSessionId}\",\"request_id\":\"r_00000001\"}}",
            socket.SentTexts);
        Assert.Equal(AnswerStatus.Requested, rig.Client.State.Snapshot.Answer!.Status);

        socket.ServerSends(Fixtures.Json("03_answer_started.json"));   // r_00000001 / hotkey
        socket.ServerSends(Fixtures.Json("04_answer_delta.json"));
        await Wait.Until(() => rig.Client.State.Snapshot.Answer!.Text == "Ответ будет ", "delta");

        socket.ServerSends($"{{\"type\":\"answer_done\",\"session_id\":\"{FakeSocket.DefaultSessionId}\",\"request_id\":\"r_00000001\",\"short\":\"Ответ будет готов завтра.\"}}");
        await Wait.Until(() => rig.Client.State.Snapshot.Answer!.Status == AnswerStatus.Done, "done");
        Assert.Equal("Ответ будет готов завтра.", rig.Client.State.Snapshot.Answer!.Text);
    }

    [Fact]
    public async Task RequestAnswer_with_utterance_id_and_unique_ids_for_each_request()
    {
        var socket = new FakeSocket();
        await using var rig = Rig.Create(socket).Start();
        await Wait.Until(() => IsConnected(rig), "Connected");
        await rig.Client.StartAsync();

        string? first = await rig.Client.RequestAnswerAsync("u_remote_00000007");
        string? second = await rig.Client.RequestAnswerAsync();

        Assert.Equal("r_00000001", first);
        Assert.Equal("r_00000002", second);
        Assert.Contains(
            $"{{\"type\":\"request_answer\",\"session_id\":\"{FakeSocket.DefaultSessionId}\",\"request_id\":\"r_00000001\",\"utterance_id\":\"u_remote_00000007\"}}",
            socket.SentTexts);
        Assert.Equal("r_00000002", rig.Client.State.Snapshot.Answer!.RequestId);   // новый запрос вытеснил старый
    }

    [Fact]
    public async Task RequestAnswer_without_connection_or_before_start_fails_visibly()
    {
        var rig = Rig.Create();                       // подключения нет вообще
        string? offline = await rig.Client.RequestAnswerAsync();
        Assert.Null(offline);
        Assert.Equal(AnswerStatus.Failed, rig.Client.State.Snapshot.Answer!.Status);
        Assert.Equal("Нет соединения с сервером", rig.Client.State.Snapshot.LastError!.Message);

        var socket = new FakeSocket();
        await using var connected = Rig.Create(socket).Start();
        await Wait.Until(() => IsConnected(connected), "Connected");
        string? notStarted = await connected.Client.RequestAnswerAsync();
        Assert.Null(notStarted);
        Assert.Equal("Запись не запущена", connected.Client.State.Snapshot.LastError!.Message);
        Assert.DoesNotContain(socket.SentTexts, t => t.Contains("request_answer"));
    }

    [Fact]
    public async Task SetOutputs_requires_at_least_one_output()
    {
        var rig = Rig.Create();

        await Assert.ThrowsAsync<ArgumentException>(() => rig.Client.SetOutputsAsync(false, false, false));
    }

    // ---------- источники ----------

    [Fact]
    public async Task Source_levels_are_available_even_before_start_and_source_stop_is_reported()
    {
        await using var rig = Rig.Create(new FakeSocket()).Start();
        var mic = new FakeAudioSource(AudioChannel.Mic);
        rig.Client.AttachSource(mic);
        var stops = new List<(AudioChannel, Exception?)>();
        rig.Client.SourceStopped += (c, e) => stops.Add((c, e));

        mic.Push(1600, level: 8000);
        var level = rig.Client.TakeLevel(AudioChannel.Mic);
        mic.Fail(new InvalidOperationException("микрофон отключён"));

        Assert.True(level.Peak > 0.2);
        Assert.Equal(0, rig.Client.TakeLevel(AudioChannel.Remote).Rms);
        var stop = Assert.Single(stops);
        Assert.Equal(AudioChannel.Mic, stop.Item1);
        Assert.Equal("микрофон отключён", stop.Item2!.Message);
    }

    [Fact]
    public async Task Detached_source_no_longer_feeds_the_session()
    {
        var socket = new FakeSocket();
        await using var rig = Rig.Create(socket).Start();
        var remote = new FakeAudioSource(AudioChannel.Remote);
        rig.Client.AttachSource(remote);
        await Wait.Until(() => IsConnected(rig), "Connected");
        await rig.Client.StartAsync();

        rig.Client.DetachSource(AudioChannel.Remote);
        remote.Push(640);
        await Task.Delay(80);

        Assert.Empty(socket.SentFrames);
    }
}
