using System.Text.Json;
using Session.Client.Core.Abstractions;
using Session.Client.Core.Assistant;
using Session.Client.Core.Audio;
using Session.Client.Core.Protocol;
using Session.Client.Core.Session;
using Session.Client.Core.Transport;

namespace Session.Client.Tests;

internal sealed class StubSource : IAudioSource
{
    private int _disposed;

    public StubSource(AudioChannel channel, string label) => (Channel, Label) = (channel, label);

    public AudioChannel Channel { get; }

    public string Label { get; }

    public AudioFormat Format => new(16_000, 1, SampleEncoding.Pcm16);

    public Exception? StartError { get; set; }

    public bool Started { get; private set; }

    public bool Disposed => Volatile.Read(ref _disposed) != 0;

    public event Action<ReadOnlyMemory<byte>>? DataAvailable;

    public event Action<Exception?>? Stopped;

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (StartError is not null) throw StartError;
        Started = true;
        return Task.CompletedTask;
    }

    public void Stop() { }

    public void Dispose() => Interlocked.Exchange(ref _disposed, 1);

    public void Push(int samples, short level = 1000)
    {
        var bytes = new byte[samples * 2];
        for (int i = 0; i < samples; i++) BitConverter.TryWriteBytes(bytes.AsSpan(i * 2), (short)(level + i % 50));
        DataAvailable?.Invoke(bytes);
    }

    public void Fail(Exception? error) => Stopped?.Invoke(error);
}

internal sealed class StubAudio : IAudioCatalog, IAudioSourceFactory
{
    private readonly object _gate = new();
    private readonly List<StubSource> _created = [];
    private readonly List<int> _remotePids = [];

    public List<CallProcess> Processes { get; } = [];

    public Exception? MicError { get; set; }

    public IReadOnlyList<MicrophoneChoice> ListMicrophones() => [new("mic-1", "Гарнитура", true)];

    public IReadOnlyList<CallProcess> ListProcesses()
    {
        lock (_gate) return Processes.ToArray();
    }

    public IAudioSource CreateMicrophone(string? deviceId)
    {
        if (MicError is { } error) throw error;
        return Track(new StubSource(AudioChannel.Mic, deviceId ?? "default"));
    }

    /// <summary>Вызывается в начале создания удалённого источника (имитация медленной активации); может блокировать.</summary>
    public Action<int>? OnCreateRemote { get; set; }

    public IAudioSource CreateRemote(int processId)
    {
        lock (_gate) _remotePids.Add(processId);
        OnCreateRemote?.Invoke(processId);
        return Track(new StubSource(AudioChannel.Remote, "pid" + processId));
    }

    public IReadOnlyList<int> RemotePids
    {
        get { lock (_gate) return _remotePids.ToArray(); }
    }

    public StubSource[] Created(AudioChannel channel)
    {
        lock (_gate) return _created.Where(s => s.Channel == channel).ToArray();
    }

    public StubSource? Last(AudioChannel channel) => Created(channel).LastOrDefault();

    public void SetProcesses(params CallProcess[] processes)
    {
        lock (_gate)
        {
            Processes.Clear();
            Processes.AddRange(processes);
        }
    }

    private StubSource Track(StubSource source)
    {
        lock (_gate) _created.Add(source);
        return source;
    }
}

internal sealed class MemoryTokenStore(string? token) : ITokenStore
{
    private string? _token = token;

    public string? Load() => _token;

    public void Save(string value) => _token = value;

    public void Clear() => _token = null;
}

public class CallControllerTests
{
    private static readonly Uri ServerUri = new("wss://assistant.example/ws");

    private static CallProcess Telegram(int pid, bool active = true) => new(pid, "Telegram", "Telegram", active, false);

    private sealed class Rig : IAsyncDisposable
    {
        private readonly Queue<FakeSocket> _sockets = new();
        public readonly StubAudio Audio = new();
        public CallController Controller = null!;
        public readonly List<FakeSocket> Opened = [];

        public static Rig Create(string? token = "tok", params FakeSocket[] sockets) => Create(null, token, sockets);

        public static Rig Create(TimeProvider? time, string? token = "tok", params FakeSocket[] sockets)
        {
            var rig = new Rig();
            foreach (var s in sockets)
            {
                rig._sockets.Enqueue(s);
                rig.Opened.Add(s);
            }
            rig.Controller = new CallController(rig.Audio, rig.Audio, new MemoryTokenStore(token), o =>
                new SessionClient(
                    new SessionConnectionOptions(o.Uri, o.TokenProvider)
                    {
                        PingInterval = TimeSpan.FromMinutes(10),
                        ServerSilenceTimeout = TimeSpan.FromMinutes(10),
                        Reconnect = new ReconnectPolicy(random: () => 0.0),
                        Delay = (_, ct) => Task.Delay(1, ct),
                    },
                    () =>
                    {
                        lock (rig._sockets)
                        {
                            if (rig._sockets.Count > 0) return rig._sockets.Dequeue();
                        }
                        return new FakeSocket { ConnectError = new SocketConnectException("нет сети") };
                    }),
                time);
            return rig;
        }

        public Task<string?> Start(string process = "Telegram", string? micId = null) =>
            Controller.StartAsync(new SessionStartOptions(ServerUri, micId, process));

        public async ValueTask DisposeAsync()
        {
            // Уборка: «сервер» закрывает соединения сам, иначе StopAsync ждал бы его ответа весь тайм-аут.
            foreach (var socket in Opened) socket.ServerCloses(1000);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            try { await Controller.StopAsync().WaitAsync(cts.Token); } catch (OperationCanceledException) { }
            Controller.Dispose();
        }
    }

    private static string TypeOf(string json) => JsonDocument.Parse(json).RootElement.GetProperty("type").GetString()!;

    private static string[] ControlTypes(FakeSocket socket) => socket.SentTexts.Select(TypeOf).ToArray();

    private static bool Connected(CallController c) =>
        c.Client?.State.Snapshot.Connection.Phase == ConnectionPhase.Connected;

    /// <summary>Сервер закрывает соединение, получив stop (как настоящий).</summary>
    private static void CloseOnStop(FakeSocket socket) =>
        _ = Task.Run(async () =>
        {
            await Wait.Until(() => ControlTypes(socket).Contains("stop"), "stop");
            socket.ServerCloses(1000);
        });

    // ---------- запуск ----------

    [Fact]
    public async Task Start_without_token_returns_error_and_creates_nothing()
    {
        await using var rig = Rig.Create(token: null);

        string? error = await rig.Start();

        Assert.Contains("Токен", error);
        Assert.Equal(RunPhase.Stopped, rig.Controller.Snapshot.Phase);
        Assert.Equal(error, rig.Controller.Snapshot.Notice);
        Assert.Null(rig.Controller.Client);
        Assert.Empty(rig.Audio.Created(AudioChannel.Mic));
    }

    [Fact]
    public async Task Start_without_call_application_returns_error()
    {
        await using var rig = Rig.Create();

        string? error = await rig.Start(process: " ");

        Assert.Contains("приложение звонка", error);
        Assert.Equal(RunPhase.Stopped, rig.Controller.Snapshot.Phase);
    }

    [Fact]
    public async Task Start_records_the_moment_the_session_began()
    {
        var time = new FixedTime(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        var socket = new FakeSocket();
        await using var rig = Rig.Create(time, "tok", socket);
        rig.Audio.SetProcesses(Telegram(4242));
        Assert.Null(rig.Controller.Snapshot.StartedAt);

        Assert.Null(await rig.Start());
        await Wait.Until(() => Connected(rig.Controller), "Connected");

        Assert.Equal(time.Now, rig.Controller.Snapshot.StartedAt);
        Assert.Equal(RunPhase.Running, rig.Controller.Snapshot.Phase);      // фаза меняется, момент старта остаётся
    }

    [Fact]
    public async Task Start_connects_attaches_both_sources_and_streams_frames()
    {
        var socket = new FakeSocket();
        await using var rig = Rig.Create("tok", socket);
        rig.Audio.SetProcesses(Telegram(4242));

        Assert.Null(await rig.Start(micId: "mic-1"));
        await Wait.Until(() => Connected(rig.Controller), "Connected");
        await Wait.Until(() => ControlTypes(socket).Contains("start"), "start");

        var snapshot = rig.Controller.Snapshot;
        Assert.Equal(RunPhase.Running, snapshot.Phase);
        Assert.Equal(SourceHealth.Ok, snapshot.Mic.Health);
        Assert.Equal(SourceHealth.Ok, snapshot.Remote.Health);
        Assert.Equal([4242], rig.Audio.RemotePids);
        Assert.Equal("mic-1", rig.Audio.Last(AudioChannel.Mic)!.Label);
        Assert.Equal(["hello", "set_outputs", "start"], ControlTypes(socket));
        Assert.Equal("tok", socket.Token);

        rig.Audio.Last(AudioChannel.Remote)!.Push(640);
        await Wait.Until(() => socket.SentFrames.Any(f => f.Channel == AudioChannel.Remote), "remote frame");
    }

    [Fact]
    public async Task Process_prefers_active_entry_among_same_name()
    {
        await using var rig = Rig.Create("tok", new FakeSocket());
        rig.Audio.SetProcesses(Telegram(1, active: false), Telegram(2, active: true));

        await rig.Start();

        Assert.Equal([2], rig.Audio.RemotePids);
    }

    [Fact]
    public async Task Microphone_failure_at_start_does_not_stop_the_session()
    {
        var socket = new FakeSocket();
        await using var rig = Rig.Create("tok", socket);
        rig.Audio.SetProcesses(Telegram(10));
        rig.Audio.MicError = new InvalidOperationException("Не удалось открыть микрофон.");

        Assert.Null(await rig.Start());

        var snapshot = rig.Controller.Snapshot;
        Assert.Equal(RunPhase.Running, snapshot.Phase);
        Assert.Equal(SourceHealth.Lost, snapshot.Mic.Health);
        Assert.Contains("микрофон", snapshot.Mic.Detail);
        Assert.Equal(SourceHealth.Ok, snapshot.Remote.Health);
    }

    // ---------- пропажа микрофона ----------

    [Fact]
    public async Task Unplugged_microphone_marks_it_lost_keeps_remote_and_recovers_when_back()
    {
        var socket = new FakeSocket();
        await using var rig = Rig.Create("tok", socket);
        rig.Audio.SetProcesses(Telegram(10));
        await rig.Start();
        var mic = rig.Audio.Last(AudioChannel.Mic)!;

        mic.Fail(new InvalidOperationException("device invalidated"));
        await Wait.Until(() => rig.Controller.Snapshot.Mic.Health == SourceHealth.Lost, "mic lost");

        Assert.True(mic.Disposed);
        Assert.Equal(SourceHealth.Ok, rig.Controller.Snapshot.Remote.Health);
        Assert.Equal(RunPhase.Running, rig.Controller.Snapshot.Phase);

        // Пока микрофона нет, попытки возврата не ломают состояние.
        rig.Audio.MicError = new InvalidOperationException("нет устройства");
        await rig.Controller.TryRecoverAsync();
        Assert.Equal(SourceHealth.Lost, rig.Controller.Snapshot.Mic.Health);

        rig.Audio.MicError = null;
        await rig.Controller.TryRecoverAsync();
        Assert.Equal(SourceHealth.Ok, rig.Controller.Snapshot.Mic.Health);
        Assert.Equal(2, rig.Audio.Created(AudioChannel.Mic).Length);   // исходный и возвращённый; неудачная попытка источник не создала
        Assert.NotSame(mic, rig.Audio.Last(AudioChannel.Mic));
    }

    // ---------- закрытие приложения звонка ----------

    [Fact]
    public async Task Call_application_closing_goes_to_waiting_and_reattaches_new_process()
    {
        var socket = new FakeSocket();
        await using var rig = Rig.Create("tok", socket);
        rig.Audio.SetProcesses(Telegram(100));
        await rig.Start();
        var remote = rig.Audio.Last(AudioChannel.Remote)!;

        rig.Audio.SetProcesses();                 // приложение закрыли
        remote.Fail(null);
        await Wait.Until(() => rig.Controller.Snapshot.Remote.Health == SourceHealth.WaitingForProcess, "waiting");

        Assert.True(remote.Disposed);
        Assert.Contains("Telegram", rig.Controller.Snapshot.Remote.Detail);
        Assert.Equal(SourceHealth.Ok, rig.Controller.Snapshot.Mic.Health);

        await rig.Controller.TryRecoverAsync();   // его ещё нет
        Assert.Equal(SourceHealth.WaitingForProcess, rig.Controller.Snapshot.Remote.Health);
        Assert.Equal([100], rig.Audio.RemotePids);

        rig.Audio.SetProcesses(Telegram(200));    // запустили снова, другой PID
        await rig.Controller.TryRecoverAsync();

        Assert.Equal(SourceHealth.Ok, rig.Controller.Snapshot.Remote.Health);
        Assert.Equal([100, 200], rig.Audio.RemotePids);
        rig.Audio.Last(AudioChannel.Remote)!.Push(640);
        await Wait.Until(() => socket.SentFrames.Any(f => f.Channel == AudioChannel.Remote), "remote frame after reattach");
    }

    [Fact]
    public async Task Start_before_call_application_runs_waits_and_attaches_automatically()
    {
        var socket = new FakeSocket();
        await using var rig = Rig.Create("tok", socket);

        Assert.Null(await rig.Start());
        Assert.Equal(SourceHealth.WaitingForProcess, rig.Controller.Snapshot.Remote.Health);
        Assert.Equal(RunPhase.Running, rig.Controller.Snapshot.Phase);

        rig.Audio.SetProcesses(Telegram(7));
        await rig.Controller.TryRecoverAsync();

        Assert.Equal(SourceHealth.Ok, rig.Controller.Snapshot.Remote.Health);
    }

    [Fact]
    public async Task Selecting_another_application_replaces_remote_source()
    {
        var socket = new FakeSocket();
        await using var rig = Rig.Create("tok", socket);
        rig.Audio.SetProcesses(Telegram(100), new CallProcess(300, "chrome", "Meet", true, true));
        await rig.Start();
        var first = rig.Audio.Last(AudioChannel.Remote)!;

        await rig.Controller.SelectRemoteAsync("chrome");

        Assert.True(first.Disposed);
        Assert.Equal([100, 300], rig.Audio.RemotePids);
        Assert.Equal("chrome", rig.Controller.Snapshot.RemoteName);
        Assert.Equal(SourceHealth.Ok, rig.Controller.Snapshot.Remote.Health);
    }

    // ---------- гонки команд и восстановления ----------

    private static StubSource[] LiveRemote(Rig rig) =>
        rig.Audio.Created(AudioChannel.Remote).Where(s => !s.Disposed).ToArray();

    /// <summary>Сессия, в которой приложение звонка не найдено (ожидание), затем в системе появились Telegram и chrome.</summary>
    private static async Task<Rig> WaitingRigAsync()
    {
        var rig = Rig.Create("tok", new FakeSocket());
        Assert.Null(await rig.Start());
        Assert.Equal(SourceHealth.WaitingForProcess, rig.Controller.Snapshot.Remote.Health);
        rig.Audio.SetProcesses(Telegram(200), new CallProcess(300, "chrome", "Meet", true, true));
        return rig;
    }

    [Fact]
    public async Task Select_waits_for_recovery_in_progress_and_leaves_exactly_one_live_remote_source()
    {
        await using var rig = await WaitingRigAsync();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        rig.Audio.OnCreateRemote = pid =>
        {
            if (pid == 200)
            {
                entered.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(5)));      // медленная активация восстановления
            }
        };

        var recover = Task.Run(() => rig.Controller.TryRecoverAsync());
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)), "восстановление не дошло до создания источника");
        var select = Task.Run(() => rig.Controller.SelectRemoteAsync("chrome"));
        await Task.Delay(100);
        Assert.False(select.IsCompleted, "выбор должен ждать окончания восстановления");
        release.Set();
        await Task.WhenAll(recover, select).WaitAsync(TimeSpan.FromSeconds(5));

        var live = LiveRemote(rig);
        Assert.Single(live);
        Assert.Equal("pid300", live[0].Label);
        Assert.Equal("chrome", rig.Controller.Snapshot.RemoteName);
        Assert.Equal(SourceHealth.Ok, rig.Controller.Snapshot.Remote.Health);
        Assert.Equal(2, rig.Audio.Created(AudioChannel.Remote).Length);
        Assert.True(rig.Audio.Created(AudioChannel.Remote).Single(s => s.Label == "pid200").Disposed);
    }

    [Fact]
    public async Task Recovery_tick_is_skipped_while_select_is_running()
    {
        await using var rig = await WaitingRigAsync();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        rig.Audio.OnCreateRemote = pid =>
        {
            if (pid == 300)
            {
                entered.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
            }
        };

        var select = Task.Run(() => rig.Controller.SelectRemoteAsync("chrome"));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)), "выбор не дошёл до создания источника");

        await rig.Controller.TryRecoverAsync().WaitAsync(TimeSpan.FromSeconds(2));   // не ждёт и ничего не создаёт
        Assert.Equal([300], rig.Audio.RemotePids);

        release.Set();
        await select.WaitAsync(TimeSpan.FromSeconds(5));

        var live = LiveRemote(rig);
        Assert.Single(live);
        Assert.Equal("pid300", live[0].Label);
        Assert.Equal("chrome", rig.Controller.Snapshot.RemoteName);
    }

    [Fact]
    public async Task Concurrent_select_and_recovery_never_leak_a_source()
    {
        for (int round = 0; round < 15; round++)
        {
            await using var rig = await WaitingRigAsync();
            rig.Audio.OnCreateRemote = _ => Thread.Sleep(Random.Shared.Next(1, 15));
            string chosen = round % 2 == 0 ? "chrome" : "Telegram";

            var tasks = new List<Task> { Task.Run(() => rig.Controller.SelectRemoteAsync(chosen)) };
            for (int i = 0; i < 4; i++)
                tasks.Add(Task.Run(async () =>
                {
                    await Task.Delay(Random.Shared.Next(0, 10));
                    await rig.Controller.TryRecoverAsync();
                }));
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));

            var live = LiveRemote(rig);
            Assert.Single(live);
            Assert.Equal(chosen == "chrome" ? "pid300" : "pid200", live[0].Label);
            Assert.Equal(chosen, rig.Controller.Snapshot.RemoteName);
            Assert.Equal(SourceHealth.Ok, rig.Controller.Snapshot.Remote.Health);
        }
    }

    [Fact]
    public async Task Stale_stop_event_of_replaced_source_does_not_touch_the_new_source()
    {
        var socket = new FakeSocket();
        await using var rig = Rig.Create("tok", socket);
        rig.Audio.SetProcesses(Telegram(100), new CallProcess(300, "chrome", "Meet", true, true));
        await rig.Start();
        var old = rig.Audio.Last(AudioChannel.Remote)!;

        await rig.Controller.SelectRemoteAsync("chrome");
        var current = rig.Audio.Last(AudioChannel.Remote)!;
        old.Fail(new InvalidOperationException("поздняя ошибка старого источника"));
        await Task.Delay(100);

        Assert.False(current.Disposed);
        Assert.Equal(SourceHealth.Ok, rig.Controller.Snapshot.Remote.Health);
        Assert.Single(LiveRemote(rig));
    }

    // ---------- пауза, остановка, ответ ----------

    [Fact]
    public async Task Pause_and_resume_are_sent_and_reflected_in_phase()
    {
        var socket = new FakeSocket();
        await using var rig = Rig.Create("tok", socket);
        rig.Audio.SetProcesses(Telegram(1));
        await rig.Start();
        await Wait.Until(() => ControlTypes(socket).Contains("start"), "start");

        await rig.Controller.PauseAsync();
        Assert.Equal(RunPhase.Paused, rig.Controller.Snapshot.Phase);
        Assert.Equal("pause", ControlTypes(socket)[^1]);

        await rig.Controller.ResumeAsync();
        Assert.Equal(RunPhase.Running, rig.Controller.Snapshot.Phase);
        Assert.Equal("resume", ControlTypes(socket)[^1]);
    }

    [Fact]
    public async Task Stop_sends_stop_waits_for_close_and_releases_sources()
    {
        var socket = new FakeSocket();
        await using var rig = Rig.Create("tok", socket);
        rig.Audio.SetProcesses(Telegram(1));
        await rig.Start();
        await Wait.Until(() => ControlTypes(socket).Contains("start"), "start");
        var mic = rig.Audio.Last(AudioChannel.Mic)!;
        var remote = rig.Audio.Last(AudioChannel.Remote)!;
        CloseOnStop(socket);

        await rig.Controller.StopAsync();

        Assert.Equal(RunPhase.Stopped, rig.Controller.Snapshot.Phase);
        Assert.Contains("stop", ControlTypes(socket));
        Assert.True(mic.Disposed);
        Assert.True(remote.Disposed);
        Assert.Equal(SourceHealth.Idle, rig.Controller.Snapshot.Mic.Health);
    }

    [Fact]
    public async Task Stop_while_server_unreachable_ends_without_waiting_for_the_server()
    {
        await using var rig = Rig.Create("tok");     // сокетов нет: все попытки подключения падают
        rig.Audio.SetProcesses(Telegram(1));
        await rig.Start();

        await rig.Controller.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(RunPhase.Stopped, rig.Controller.Snapshot.Phase);
        Assert.True(rig.Audio.Last(AudioChannel.Remote)!.Disposed);
    }

    [Fact]
    public async Task Rejected_token_stops_the_session_and_keeps_reason_visible()
    {
        var rejected = new FakeSocket { ConnectError = new SocketConnectException("отказ", 401) };
        await using var rig = Rig.Create("bad", rejected);
        rig.Audio.SetProcesses(Telegram(1));

        await rig.Start();
        await Wait.Until(() => rig.Controller.Snapshot.Phase == RunPhase.Stopped, "stopped after auth failure");

        Assert.Equal(ConnectionPhase.AuthFailed, rig.Controller.Client!.State.Snapshot.Connection.Phase);
        Assert.True(rig.Audio.Last(AudioChannel.Remote)!.Disposed);
        var view = PanelViewBuilder.Build(rig.Controller.Snapshot, rig.Controller.Client.State.Snapshot);
        Assert.Equal(Tone.Bad, view.ConnectionTone);
        Assert.Contains("Токен", view.ConnectionText);
        Assert.True(view.CanStart);
    }

    [Fact]
    public async Task Can_start_again_after_stop_with_fresh_session()
    {
        var first = new FakeSocket();
        var second = new FakeSocket("s_SECOND0000000000000000000");
        await using var rig = Rig.Create("tok", first, second);
        rig.Audio.SetProcesses(Telegram(1));
        await rig.Start();
        await Wait.Until(() => ControlTypes(first).Contains("start"), "start #1");
        CloseOnStop(first);
        await rig.Controller.StopAsync();
        var firstClient = rig.Controller.Client;

        Assert.Null(await rig.Start());
        await Wait.Until(() => ControlTypes(second).Contains("start"), "start #2");

        Assert.NotSame(firstClient, rig.Controller.Client);
        Assert.Equal(RunPhase.Running, rig.Controller.Snapshot.Phase);
        Assert.Equal(SourceHealth.Ok, rig.Controller.Snapshot.Remote.Health);
    }

    [Fact]
    public async Task Second_start_while_running_is_refused()
    {
        await using var rig = Rig.Create("tok", new FakeSocket());
        rig.Audio.SetProcesses(Telegram(1));
        await rig.Start();

        string? error = await rig.Start();

        Assert.Contains("уже запущена", error);
        Assert.Equal([1], rig.Audio.RemotePids);
    }

    [Fact]
    public async Task Request_answer_sends_request_to_server_and_returns_request_id()
    {
        var socket = new FakeSocket();
        await using var rig = Rig.Create("tok", socket);
        rig.Audio.SetProcesses(Telegram(1));
        await rig.Start();
        await Wait.Until(() => ControlTypes(socket).Contains("start"), "start");

        string? requestId = await rig.Controller.RequestAnswerAsync();

        Assert.NotNull(requestId);
        Assert.Contains(socket.SentTexts, t => TypeOf(t) == "request_answer" && t.Contains(requestId!));
    }

    [Fact]
    public async Task Commands_before_start_are_harmless_noops()
    {
        await using var rig = Rig.Create();

        await rig.Controller.PauseAsync();
        await rig.Controller.ResumeAsync();
        await rig.Controller.StopAsync();
        await rig.Controller.TryRecoverAsync();
        await rig.Controller.SelectRemoteAsync("chrome");

        Assert.Equal(ControllerSnapshot.Initial, rig.Controller.Snapshot);
    }

    [Fact]
    public async Task Request_answer_without_session_does_nothing()
    {
        await using var rig = Rig.Create();
        Assert.Null(await rig.Controller.RequestAnswerAsync());
    }

    [Fact]
    public async Task Changed_is_raised_for_controller_and_session_state_changes()
    {
        var socket = new FakeSocket();
        await using var rig = Rig.Create("tok", socket);
        rig.Audio.SetProcesses(Telegram(1));
        int changes = 0;
        rig.Controller.Changed += () => Interlocked.Increment(ref changes);

        await rig.Start();
        await Wait.Until(() => Connected(rig.Controller), "Connected");
        int afterConnect = Volatile.Read(ref changes);
        socket.ServerSends("{\"type\":\"transcript_final\",\"session_id\":\"" + FakeSocket.DefaultSessionId +
                           "\",\"source\":\"remote\",\"utterance_id\":\"u_remote_1\",\"text\":\"Привет\",\"t_start\":1000,\"t_end\":2000}");
        await Wait.Until(() => Volatile.Read(ref changes) > afterConnect, "Changed on transcript");

        Assert.True(afterConnect > 0);
    }
}
