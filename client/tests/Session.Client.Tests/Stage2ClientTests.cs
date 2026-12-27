using System.Text.Json;
using Session.Client.Core.Assistant;
using Session.Client.Core.Processes;
using Session.Client.Core.Protocol;
using Session.Client.Core.Session;
using Session.Client.Core.Transport;

namespace Session.Client.Tests;

/// <summary>
/// Задача 10: отправка <c>set_outputs</c> (с <c>auto_answer</c>) и <c>retry_search</c> клиентом и контроллером;
/// горячая клавиша при любом значении «Автоответа».
/// </summary>
public class Stage2ClientTests
{
    private static readonly Uri ServerUri = new("wss://assistant.example/ws");
    private static readonly string Sid = FakeSocket.DefaultSessionId;

    private sealed class Rig : IAsyncDisposable
    {
        private readonly Queue<FakeSocket> _sockets = new();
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
            }, new FakeClock());
            rig.Run = Task.Run(() => rig.Client.RunAsync(rig.Cts.Token));
            return rig;
        }

        public async ValueTask DisposeAsync()
        {
            Cts.Cancel();
            await Run.WaitAsync(TimeSpan.FromSeconds(5));
            Cts.Dispose();
        }
    }

    private static string TypeOf(string json) => JsonDocument.Parse(json).RootElement.GetProperty("type").GetString()!;

    private static string[] SentOfType(FakeSocket socket, string type) =>
        socket.SentTexts.Where(t => TypeOf(t) == type).ToArray();

    private static async Task Connected(Rig rig) =>
        await Wait.Until(() => rig.Client.State.Snapshot.Connection.Phase == ConnectionPhase.Connected, "Connected");

    private static void Server(FakeSocket socket, string body) => socket.ServerSends($"{{\"session_id\":\"{Sid}\",{body}}}");

    /// <summary>Ответ готов, поиск не удался: условие для «Повторить поиск».</summary>
    private static async Task ReadyWithFailedSearch(Rig rig, FakeSocket socket)
    {
        string? id = await rig.Client.RequestAnswerAsync();
        Assert.Equal("r_00000001", id);
        Server(socket, "\"type\":\"answer_started\",\"request_id\":\"r_00000001\",\"utterance_id\":\"u_remote_1\",\"trigger\":\"hotkey\"");
        Server(socket, "\"type\":\"search_status\",\"request_id\":\"r_00000001\",\"status\":\"started\",\"query\":\"запрос\"");
        Server(socket, "\"type\":\"search_status\",\"request_id\":\"r_00000001\",\"status\":\"failed\",\"message\":\"Поиск временно недоступен\"");
        Server(socket, "\"type\":\"error\",\"code\":\"search_unavailable\",\"message\":\"Поиск временно недоступен\",\"retryable\":true,\"request_id\":\"r_00000001\"");
        Server(socket, "\"type\":\"answer_done\",\"request_id\":\"r_00000001\",\"short\":\"Кратко.\",\"without_sources\":true");
        await Wait.Until(() => rig.Client.State.Snapshot.Answer!.Status == AnswerStatus.Done, "answer done");
    }

    // ---------- set_outputs с auto_answer ----------

    [Fact]
    public async Task Start_sends_auto_answer_and_details_when_the_server_advertises_auto_answer()
    {
        var socket = new FakeSocket(features: FakeSocket.Stage2Features);
        await using var rig = Rig.Create(socket);
        await Connected(rig);

        await rig.Client.SetOutputsAsync(shortText: true, details: true, voice: false, autoAnswer: true);
        await rig.Client.StartAsync();

        Assert.Equal(
            $"{{\"type\":\"set_outputs\",\"session_id\":\"{Sid}\",\"short\":true,\"details\":true,\"voice\":false,\"auto_answer\":true}}",
            socket.SentTexts[1]);
        Assert.Equal(["hello", "set_outputs", "start"], socket.SentTexts.Select(TypeOf).ToArray());
    }

    [Fact]
    public async Task Auto_answer_is_not_sent_to_a_server_without_the_feature()
    {
        var socket = new FakeSocket(features: FakeSocket.Stage1Features);
        await using var rig = Rig.Create(socket);
        await Connected(rig);

        await rig.Client.SetOutputsAsync(true, false, false, autoAnswer: true);
        await rig.Client.StartAsync();

        Assert.DoesNotContain("auto_answer", socket.SentTexts[1]);
    }

    [Fact]
    public async Task Auto_answer_is_omitted_when_not_set()
    {
        var socket = new FakeSocket(features: FakeSocket.Stage2Features);
        await using var rig = Rig.Create(socket);
        await Connected(rig);

        await rig.Client.StartAsync();

        Assert.DoesNotContain("auto_answer", socket.SentTexts[1]);       // поведение клиента этапа 1 сохраняется
    }

    [Fact]
    public async Task Changing_outputs_during_a_session_is_sent_immediately_including_auto_answer_off()
    {
        var socket = new FakeSocket(features: FakeSocket.Stage2Features);
        await using var rig = Rig.Create(socket);
        await Connected(rig);
        await rig.Client.SetOutputsAsync(true, false, false, true);
        await rig.Client.StartAsync();

        await rig.Client.SetOutputsAsync(false, true, false, false);

        Assert.Equal(
            $"{{\"type\":\"set_outputs\",\"session_id\":\"{Sid}\",\"short\":false,\"details\":true,\"voice\":false,\"auto_answer\":false}}",
            SentOfType(socket, "set_outputs")[^1]);
    }

    [Fact]
    public async Task Outputs_with_auto_answer_are_repeated_in_the_new_session_after_reconnect()
    {
        var first = new FakeSocket(sessionId: "s_FIRST", features: FakeSocket.Stage2Features);
        var second = new FakeSocket(sessionId: "s_SECOND", features: FakeSocket.Stage2Features);
        await using var rig = Rig.Create(first, second);
        await Connected(rig);
        await rig.Client.SetOutputsAsync(true, true, false, true);
        await rig.Client.StartAsync();

        first.BreakConnection();
        await Wait.Until(() => SentOfType(second, "start").Length == 1, "start in second session");

        Assert.Equal(
            "{\"type\":\"set_outputs\",\"session_id\":\"s_SECOND\",\"short\":true,\"details\":true,\"voice\":false,\"auto_answer\":true}",
            SentOfType(second, "set_outputs")[0]);
    }

    // ---------- горячая клавиша при любом «Автоответе» ----------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Hotkey_request_is_sent_regardless_of_the_auto_answer_setting(bool autoAnswer)
    {
        var socket = new FakeSocket(features: FakeSocket.Stage2Features);
        await using var rig = Rig.Create(socket);
        await Connected(rig);
        await rig.Client.SetOutputsAsync(true, false, false, autoAnswer);
        await rig.Client.StartAsync();

        string? id = await rig.Client.RequestAnswerAsync();

        Assert.Equal("r_00000001", id);
        Assert.Single(SentOfType(socket, "request_answer"));
        Assert.Equal(AnswerStatus.Requested, rig.Client.State.Snapshot.Answer!.Status);
    }

    [Fact]
    public async Task Hotkey_pressed_over_an_auto_answer_is_not_lost_when_the_server_events_arrive_late()
    {
        var socket = new FakeSocket(features: FakeSocket.Stage2Features);
        await using var rig = Rig.Create(socket);
        await Connected(rig);
        await rig.Client.SetOutputsAsync(true, false, false, true);
        await rig.Client.StartAsync();

        await rig.Client.RequestAnswerAsync();
        // Автоответ был начат раньше, чем сервер получил запрос клавиши: сначала его события, потом ответ на клавишу.
        Server(socket, "\"type\":\"answer_started\",\"request_id\":\"r_auto_00000001\",\"utterance_id\":\"u_remote_1\",\"trigger\":\"auto\"");
        Server(socket, "\"type\":\"answer_delta\",\"request_id\":\"r_auto_00000001\",\"part\":\"short\",\"seq\":0,\"delta\":\"Автоответ\"");
        Server(socket, "\"type\":\"answer_cancelled\",\"request_id\":\"r_auto_00000001\",\"reason\":\"superseded\"");
        Server(socket, "\"type\":\"answer_started\",\"request_id\":\"r_00000001\",\"utterance_id\":\"u_remote_1\",\"trigger\":\"hotkey\"");
        Server(socket, "\"type\":\"answer_delta\",\"request_id\":\"r_00000001\",\"part\":\"short\",\"seq\":0,\"delta\":\"Ответ на клавишу.\"");
        await Wait.Until(() => rig.Client.State.Snapshot.Answer!.Text == "Ответ на клавишу.", "hotkey answer text");

        var answer = rig.Client.State.Snapshot.Answer!;
        Assert.Equal("r_00000001", answer.RequestId);
        Assert.Equal(AnswerStatus.Streaming, answer.Status);
    }

    [Fact]
    public async Task Turning_auto_answer_off_marks_the_running_auto_fragment_but_leaves_hotkey_answers_alone()
    {
        var socket = new FakeSocket(features: FakeSocket.Stage2Features);
        await using var rig = Rig.Create(socket);
        await Connected(rig);
        await rig.Client.SetOutputsAsync(true, false, false, true);
        await rig.Client.StartAsync();
        Server(socket, "\"type\":\"answer_started\",\"request_id\":\"r_auto_00000001\",\"utterance_id\":\"u_remote_1\",\"trigger\":\"auto\"");
        Server(socket, "\"type\":\"answer_delta\",\"request_id\":\"r_auto_00000001\",\"part\":\"short\",\"seq\":0,\"delta\":\"Обрывок\"");
        await Wait.Until(() => rig.Client.State.Snapshot.Answer?.Text == "Обрывок", "auto fragment");

        await rig.Client.SetOutputsAsync(true, false, false, false);

        var answer = rig.Client.State.Snapshot.Answer!;
        Assert.Equal(AnswerStatus.Cancelled, answer.Status);
        Assert.Equal(SessionState.AutoDisabledReason, answer.CancelReason);

        // Ответ по клавише после выключения автоответа не затрагивается повторным выключением.
        await rig.Client.RequestAnswerAsync();
        await rig.Client.SetOutputsAsync(true, false, false, false);
        Assert.Equal(AnswerStatus.Requested, rig.Client.State.Snapshot.Answer!.Status);
    }

    // ---------- retry_search ----------

    [Fact]
    public async Task Retry_search_is_sent_for_the_ready_answer_and_state_follows_the_repeat()
    {
        var socket = new FakeSocket(features: FakeSocket.Stage2Features);
        await using var rig = Rig.Create(socket);
        await Connected(rig);
        await rig.Client.SetOutputsAsync(true, true, false, true);
        await rig.Client.StartAsync();
        await ReadyWithFailedSearch(rig, socket);
        Assert.True(rig.Client.State.Snapshot.Answer!.CanRetrySearch);

        bool sent = await rig.Client.RetrySearchAsync();

        Assert.True(sent);
        Assert.Equal(
            $"{{\"type\":\"retry_search\",\"session_id\":\"{Sid}\",\"request_id\":\"r_00000001\"}}",
            SentOfType(socket, "retry_search")[0]);
        Assert.True(rig.Client.State.Snapshot.Answer!.RetryingSearch);
        Assert.Single(SentOfType(socket, "request_answer"));            // краткий ответ заново не запрашивается

        Server(socket, "\"type\":\"search_status\",\"request_id\":\"r_00000001\",\"status\":\"started\",\"query\":\"запрос\"");
        Server(socket, "\"type\":\"sources\",\"request_id\":\"r_00000001\",\"items\":[{\"title\":\"Док\",\"url\":\"https://example.com/d\",\"snippet\":\"s\"}]");
        Server(socket, "\"type\":\"search_status\",\"request_id\":\"r_00000001\",\"status\":\"completed\"");
        Server(socket, "\"type\":\"answer_delta\",\"request_id\":\"r_00000001\",\"part\":\"details\",\"seq\":0,\"delta\":\"Подробно.\"");
        Server(socket, "\"type\":\"answer_done\",\"request_id\":\"r_00000001\",\"short\":\"Кратко.\",\"details\":\"Подробно.\"");
        await Wait.Until(() => !rig.Client.State.Snapshot.Answer!.RetryingSearch, "retry finished");

        var answer = rig.Client.State.Snapshot.Answer!;
        Assert.Equal("Подробно.", answer.Details);
        Assert.Single(answer.Sources);
        Assert.False(answer.WithoutSources);
        Assert.Equal("Кратко.", answer.Text);
    }

    [Fact]
    public async Task Second_retry_press_while_the_first_runs_sends_nothing()
    {
        var socket = new FakeSocket(features: FakeSocket.Stage2Features);
        await using var rig = Rig.Create(socket);
        await Connected(rig);
        await rig.Client.StartAsync();
        await ReadyWithFailedSearch(rig, socket);

        Assert.True(await rig.Client.RetrySearchAsync());
        Assert.False(await rig.Client.RetrySearchAsync());

        Assert.Single(SentOfType(socket, "retry_search"));
    }

    [Fact]
    public async Task Retry_search_is_refused_without_a_ready_answer_and_nothing_is_sent()
    {
        var socket = new FakeSocket(features: FakeSocket.Stage2Features);
        await using var rig = Rig.Create(socket);
        await Connected(rig);
        await rig.Client.StartAsync();

        Assert.False(await rig.Client.RetrySearchAsync());                 // ответа нет

        await rig.Client.RequestAnswerAsync();
        Assert.False(await rig.Client.RetrySearchAsync());                 // ответ в процессе

        Assert.Empty(SentOfType(socket, "retry_search"));
    }

    [Fact]
    public async Task Retry_search_is_not_sent_to_a_server_without_the_search_feature()
    {
        var socket = new FakeSocket(features: FakeSocket.Stage1Features);
        await using var rig = Rig.Create(socket);
        await Connected(rig);
        await rig.Client.StartAsync();
        await ReadyWithFailedSearch(rig, socket);

        Assert.False(await rig.Client.RetrySearchAsync());

        Assert.Empty(SentOfType(socket, "retry_search"));
        Assert.False(rig.Client.State.Snapshot.Answer!.RetryingSearch);
    }

    [Fact]
    public async Task Retry_search_is_refused_before_start_and_after_stop()
    {
        var socket = new FakeSocket(features: FakeSocket.Stage2Features);
        await using var rig = Rig.Create(socket);
        await Connected(rig);
        Assert.False(await rig.Client.RetrySearchAsync());                 // запись не запущена

        await rig.Client.StartAsync();
        await ReadyWithFailedSearch(rig, socket);
        await rig.Client.StopAsync();

        Assert.False(await rig.Client.RetrySearchAsync());
        Assert.Empty(SentOfType(socket, "retry_search"));
    }

    // ---------- контроллер: выводы и повтор ----------

    private sealed class ControllerRig : IAsyncDisposable
    {
        public readonly StubAudio Audio = new();
        public readonly FakeSocket Socket;
        public readonly CallController Controller;

        public ControllerRig(FakeSocket socket)
        {
            Socket = socket;
            Audio.SetProcesses(new CallProcess(4242, "Telegram", "Telegram", true, false));
            Controller = new CallController(Audio, Audio, new MemoryTokenStore("tok"), o =>
                new SessionClient(
                    new SessionConnectionOptions(o.Uri, o.TokenProvider)
                    {
                        PingInterval = TimeSpan.FromMinutes(10),
                        ServerSilenceTimeout = TimeSpan.FromMinutes(10),
                        Reconnect = new ReconnectPolicy(random: () => 0.0),
                        Delay = (_, ct) => Task.Delay(1, ct),
                    },
                    () => socket));
        }

        public async Task StartAsync(OutputSettings? outputs)
        {
            Assert.Null(await Controller.StartAsync(new SessionStartOptions(ServerUri, null, "Telegram", outputs)));
            await Wait.Until(() => SentOfType(Socket, "start").Length == 1, "start");
        }

        public async ValueTask DisposeAsync()
        {
            Socket.ServerCloses(1000);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            try { await Controller.StopAsync().WaitAsync(cts.Token); } catch (OperationCanceledException) { }
            Controller.Dispose();
        }
    }

    [Fact]
    public async Task Controller_start_sends_the_outputs_from_the_options_before_start()
    {
        await using var rig = new ControllerRig(new FakeSocket(features: FakeSocket.Stage2Features));

        await rig.StartAsync(new OutputSettings(ShortText: false, Details: true, AutoAnswer: false));

        Assert.Equal(["hello", "set_outputs", "start"], rig.Socket.SentTexts.Select(TypeOf).ToArray());
        Assert.Equal(
            $"{{\"type\":\"set_outputs\",\"session_id\":\"{Sid}\",\"short\":false,\"details\":true,\"voice\":false,\"auto_answer\":false}}",
            rig.Socket.SentTexts[1]);
    }

    [Fact]
    public async Task Controller_defaults_are_short_text_with_auto_answer_and_without_details()
    {
        await using var rig = new ControllerRig(new FakeSocket(features: FakeSocket.Stage2Features));

        await rig.StartAsync(outputs: null);

        Assert.Equal(
            $"{{\"type\":\"set_outputs\",\"session_id\":\"{Sid}\",\"short\":true,\"details\":false,\"voice\":false,\"auto_answer\":true}}",
            rig.Socket.SentTexts[1]);
    }

    [Fact]
    public async Task Controller_never_sends_an_invalid_combination_even_if_both_text_outputs_are_off()
    {
        await using var rig = new ControllerRig(new FakeSocket(features: FakeSocket.Stage2Features));

        await rig.StartAsync(new OutputSettings(false, false, true));

        Assert.Contains("\"short\":true", rig.Socket.SentTexts[1]);
    }

    [Fact]
    public async Task Controller_applies_changed_outputs_to_the_running_session()
    {
        await using var rig = new ControllerRig(new FakeSocket(features: FakeSocket.Stage2Features));
        await rig.StartAsync(OutputSettings.Default);

        await rig.Controller.SetOutputsAsync(new OutputSettings(true, true, false));

        Assert.Equal(
            $"{{\"type\":\"set_outputs\",\"session_id\":\"{Sid}\",\"short\":true,\"details\":true,\"voice\":false,\"auto_answer\":false}}",
            SentOfType(rig.Socket, "set_outputs")[^1]);
    }

    [Fact]
    public async Task Details_click_through_the_applier_reaches_the_running_session_at_once()
    {
        await using var rig = new ControllerRig(new FakeSocket(features: FakeSocket.Stage2Features));
        await rig.StartAsync(OutputSettings.Default);
        var stored = OutputSettings.Default;
        var applier = new OutputsApplier(() => stored, outputs => { stored = outputs; return null; }, rig.Controller);

        var change = await applier.SetDetailsAsync(true);

        Assert.Null(change.Error);
        Assert.True(stored.Details);
        Assert.Equal(
            $"{{\"type\":\"set_outputs\",\"session_id\":\"{Sid}\",\"short\":true,\"details\":true,\"voice\":false,\"auto_answer\":true}}",
            SentOfType(rig.Socket, "set_outputs")[^1]);
    }

    [Fact]
    public async Task Voice_only_is_sent_to_the_server_as_a_valid_combination()
    {
        await using var rig = new ControllerRig(new FakeSocket(features: FakeSocket.Stage2Features));

        await rig.StartAsync(new OutputSettings(ShortText: false, Details: false, AutoAnswer: true, Voice: true));

        Assert.Equal(
            $"{{\"type\":\"set_outputs\",\"session_id\":\"{Sid}\",\"short\":false,\"details\":false,\"voice\":true,\"auto_answer\":true}}",
            rig.Socket.SentTexts[1]);
    }

    [Fact]
    public async Task Voice_click_through_the_applier_reaches_the_running_session_at_once()
    {
        await using var rig = new ControllerRig(new FakeSocket(features: FakeSocket.Stage2Features));
        await rig.StartAsync(OutputSettings.Default);
        var stored = OutputSettings.Default;
        var applier = new OutputsApplier(() => stored, outputs => { stored = outputs; return null; }, rig.Controller);

        var change = await applier.SetVoiceAsync(true);

        Assert.Null(change.Error);
        Assert.True(stored.Voice);
        Assert.Equal(
            $"{{\"type\":\"set_outputs\",\"session_id\":\"{Sid}\",\"short\":true,\"details\":false,\"voice\":true,\"auto_answer\":true}}",
            SentOfType(rig.Socket, "set_outputs")[^1]);
    }

    [Fact]
    public async Task Controller_remembers_outputs_set_before_start_for_the_next_start()
    {
        await using var rig = new ControllerRig(new FakeSocket(features: FakeSocket.Stage2Features));

        await rig.Controller.SetOutputsAsync(new OutputSettings(false, true, false));
        await rig.StartAsync(outputs: null);

        Assert.Contains("\"short\":false,\"details\":true", rig.Socket.SentTexts[1]);
        Assert.Contains("\"auto_answer\":false", rig.Socket.SentTexts[1]);
    }

    [Fact]
    public async Task Controller_retry_without_a_session_returns_false()
    {
        var controller = new CallController(new StubAudio(), new StubAudio(), new MemoryTokenStore("tok"));

        Assert.False(await controller.RetrySearchAsync());
    }

    [Fact]
    public async Task Controller_retry_search_sends_retry_for_the_ready_answer()
    {
        await using var rig = new ControllerRig(new FakeSocket(features: FakeSocket.Stage2Features));
        await rig.StartAsync(new OutputSettings(true, true, true));
        string? id = await rig.Controller.RequestAnswerAsync();
        Assert.Equal("r_00000001", id);
        Server(rig.Socket, "\"type\":\"search_status\",\"request_id\":\"r_00000001\",\"status\":\"empty\"");
        Server(rig.Socket, "\"type\":\"answer_done\",\"request_id\":\"r_00000001\",\"short\":\"Кратко.\"");
        await Wait.Until(() => rig.Controller.Client!.State.Snapshot.Answer!.CanRetrySearch, "retry possible");

        Assert.True(await rig.Controller.RetrySearchAsync());

        Assert.Single(SentOfType(rig.Socket, "retry_search"));
    }
}
