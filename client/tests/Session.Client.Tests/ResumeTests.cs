using System.Text.Json;
using Session.Client.Core.Assistant;
using Session.Client.Core.Protocol;
using Session.Client.Core.Session;
using Session.Client.Core.Transport;

namespace Session.Client.Tests;

/// <summary>
/// Задача 12b: обрыв связи на несколько секунд — клиент возобновляет ту же сессию и досылает накопленный звук.
/// Фейковый транспорт: каждое подключение — свой <see cref="FakeSocket"/>; переподключение разрешает тест
/// (<see cref="Rig.AllowReconnect"/>), поэтому «обрыв» длится столько, сколько нужно тесту.
/// </summary>
public class ResumeTests
{
    private const string Sid = "s_RESUME_A";
    private static readonly Uri ServerUri = new("wss://assistant.example/ws");

    private sealed class Rig : IAsyncDisposable
    {
        private readonly Queue<FakeSocket> _sockets = new();
        private readonly SemaphoreSlim _permits = new(0);
        private int _delays;
        public readonly FakeClock Clock = new();
        public readonly CancellationTokenSource Cts = new();
        public readonly FakeAudioSource Mic = new(AudioChannel.Mic);
        public readonly FakeAudioSource Remote = new(AudioChannel.Remote);
        public SessionClient Client = null!;
        public Task Run = Task.CompletedTask;

        public int Delays => Volatile.Read(ref _delays);

        public static Rig Create(params FakeSocket[] sockets)
        {
            var rig = new Rig();
            foreach (var s in sockets) rig._sockets.Enqueue(s);
            var options = new SessionConnectionOptions(ServerUri, () => "tok")
            {
                PingInterval = TimeSpan.FromMinutes(10),
                ServerSilenceTimeout = TimeSpan.FromMinutes(10),
                Reconnect = new ReconnectPolicy(random: () => 0.0),
                // Ожидание перед повторным подключением: пока тест не разрешит, связи нет.
                Delay = async (_, ct) =>
                {
                    Interlocked.Increment(ref rig._delays);
                    await rig._permits.WaitAsync(ct);
                },
            };
            rig.Client = new SessionClient(options, () =>
            {
                lock (rig._sockets)
                {
                    if (rig._sockets.Count > 0) return rig._sockets.Dequeue();
                }
                return new FakeSocket { ConnectError = new SocketConnectException("нет сети") };
            }, rig.Clock);
            rig.Client.AttachSource(rig.Mic);
            rig.Client.AttachSource(rig.Remote);
            return rig;
        }

        public Rig Start()
        {
            Run = Task.Run(() => Client.RunAsync(Cts.Token));
            return this;
        }

        /// <summary>Разрешает одну попытку переподключения (конец «обрыва»).</summary>
        public void AllowReconnect() => _permits.Release();

        public async ValueTask DisposeAsync()
        {
            Cts.Cancel();
            await Run.WaitAsync(TimeSpan.FromSeconds(5));
            Cts.Dispose();
        }

        public bool Connected => Client.State.Snapshot.Connection.Phase == ConnectionPhase.Connected;
    }

    private static string TypeOf(string json) => JsonDocument.Parse(json).RootElement.GetProperty("type").GetString()!;

    private static string[] ControlTypes(FakeSocket socket) => socket.SentTexts.Select(TypeOf).ToArray();

    private static JsonElement Hello(FakeSocket socket) => JsonDocument.Parse(socket.SentTexts[0]).RootElement;

    private static string Final(string sessionId, string utterance, string text, ulong start, ulong end, string source = "remote") =>
        $"{{\"type\":\"transcript_final\",\"session_id\":\"{sessionId}\",\"source\":\"{source}\",\"utterance_id\":\"{utterance}\"," +
        $"\"text\":\"{text}\",\"t_start\":{start},\"t_end\":{end}}}";

    private static string Done(string sessionId, string requestId, string text) =>
        $"{{\"type\":\"answer_done\",\"session_id\":\"{sessionId}\",\"request_id\":\"{requestId}\",\"short\":\"{text}\"}}";

    private static string Gap(string sessionId, string source, ulong start, ulong end) =>
        $"{{\"type\":\"gap\",\"session_id\":\"{sessionId}\",\"source\":\"{source}\",\"t_start\":{start},\"t_end\":{end},\"reason\":\"buffer_expired\"}}";

    /// <summary>Подключение, запись (<c>start</c>) и по 5 кадров на канал (seq 0–4, время кадра 900 000 + 20 000·seq мкс).</summary>
    private static async Task StartWithFiveFramesAsync(Rig rig, FakeSocket first)
    {
        await Wait.Until(() => rig.Connected, "Connected");
        await rig.Client.StartAsync();
        rig.Clock.NowUs = 1_000_000;
        rig.Mic.Push(1600);
        rig.Remote.Push(1600);
        await Wait.Until(() => first.SentFrames.Count == 10, "5 frames per channel");
    }

    private static async Task BreakAsync(Rig rig, FakeSocket socket)
    {
        socket.BreakConnection();
        await Wait.Until(() => !rig.Client.Connection.IsConnected, "disconnected");
    }

    // ---------- обрыв на несколько секунд ----------

    [Fact]
    public async Task Short_outage_resumes_same_session_and_resends_only_unacked_frames_without_duplicates()
    {
        var first = new FakeSocket(Sid);
        var second = new FakeSocket(Sid) { AcceptResume = true, ResumeAck = (4, 2) };
        await using var rig = Rig.Create(first, second).Start();
        await StartWithFiveFramesAsync(rig, first);

        // Сервер подтвердил mic до seq 4 и remote до seq 2: кадры remote 3 и 4 дошли не все. Подтверждённое из истории уходит.
        first.ServerSends(FakeSocket.PongJson(Sid, 4, 2));
        await Wait.Until(
            () => rig.Client.GetHistory(AudioChannel.Mic)!.Count == 0 && rig.Client.GetHistory(AudioChannel.Remote)!.Count == 2,
            "history trimmed by pong ack_seq");
        int restarts = rig.Clock.Restarts;
        int generation = rig.Client.State.Snapshot.Generation;

        await BreakAsync(rig, first);
        // Обрыв: захват продолжается, кадры 5–14 каждого канала копятся в истории. Время прихода на 1 мкс раньше конца
        // данных: тикер тишины (раз в 100 мс) не успевает дописать тишину между установкой часов и подачей звука.
        rig.Clock.NowUs = 1_199_999;
        rig.Mic.Push(3200);
        rig.Remote.Push(3200);
        Assert.Equal(10, rig.Client.GetHistory(AudioChannel.Mic)!.Count);
        Assert.Equal(12, rig.Client.GetHistory(AudioChannel.Remote)!.Count);

        rig.AllowReconnect();
        await Wait.Until(() => second.SentFrames.Count == 22, "backlog resent");

        // hello возобновляет прежнюю сессию: session_id, последние отправленные seq/время, последний полученный ACK.
        var hello = Hello(second);
        Assert.Equal(Sid, hello.GetProperty("session_id").GetString());
        var resume = hello.GetProperty("resume");
        Assert.Equal(4u, resume.GetProperty("mic_seq").GetUInt32());
        Assert.Equal(980_000UL, resume.GetProperty("mic_time_us").GetUInt64());
        Assert.Equal(4u, resume.GetProperty("remote_seq").GetUInt32());
        Assert.Equal(4u, hello.GetProperty("last_ack").GetProperty("mic").GetUInt32());
        Assert.Equal(2u, hello.GetProperty("last_ack").GetProperty("remote").GetUInt32());

        // start повторно не отправляется: состояние сессии на сервере сохранилось.
        Assert.Equal(["hello", "set_outputs"], ControlTypes(second));
        Assert.Equal(restarts, rig.Clock.Restarts);                                   // шкала времени прежняя
        Assert.Equal(generation, rig.Client.State.Snapshot.Generation);               // сессия та же

        // Досылка: только после серверного ACK, строго по возрастанию seq каждого канала, без повторов.
        var frames = second.SentFrames;
        Assert.Equal(Enumerable.Range(3, 12).Select(i => (uint)i), frames.Where(f => f.Channel == AudioChannel.Remote).Select(f => f.Seq));
        Assert.Equal(Enumerable.Range(5, 10).Select(i => (uint)i), frames.Where(f => f.Channel == AudioChannel.Mic).Select(f => f.Seq));
        Assert.Equal(frames.Select(f => f.CaptureTimeUs).Order(), frames.Select(f => f.CaptureTimeUs));
        Assert.All(frames, f => Assert.False(f.Resync));
        Assert.Equal(22, frames.Select(f => (f.Channel, f.Seq)).Distinct().Count());

        // Дальше живой поток: первый живой кадр каждого канала — RESYNC, нумерация продолжается.
        rig.Clock.NowUs = 1_220_000;
        rig.Mic.Push(320);
        rig.Remote.Push(320);
        await Wait.Until(() => second.SentFrames.Count == 24, "live frames");
        var live = second.SentFrames.Skip(22).OrderBy(f => f.Channel).ToArray();
        Assert.Equal([15u, 15u], live.Select(f => f.Seq));
        Assert.All(live, f => Assert.True(f.Resync));

        rig.Mic.Push(320);
        await Wait.Until(() => second.SentFrames.Count == 25, "second live frame");
        Assert.False(second.SentFrames[^1].Resync);                                   // RESYNC — только первый кадр
        Assert.Equal(1, rig.Delays);
    }

    [Fact]
    public async Task Acked_frames_are_removed_from_history_and_unacked_ones_stay()
    {
        var first = new FakeSocket(Sid);
        await using var rig = Rig.Create(first).Start();
        await StartWithFiveFramesAsync(rig, first);
        Assert.Equal(5, rig.Client.GetHistory(AudioChannel.Remote)!.Count);

        first.ServerSends(FakeSocket.PongJson(Sid, null, 2));      // mic-ACK нет: mic не трогаем

        await Wait.Until(() => rig.Client.GetHistory(AudioChannel.Remote)!.Count == 2, "remote trimmed");
        Assert.Equal(5, rig.Client.GetHistory(AudioChannel.Mic)!.Count);
        Assert.Equal([3u, 4u], rig.Client.GetHistory(AudioChannel.Remote)!.GetFramesAfter(null).Select(f => f.Seq));
    }

    [Fact]
    public async Task Resume_without_any_sent_frames_sends_empty_resume_and_no_last_ack()
    {
        var first = new FakeSocket(Sid);
        var second = new FakeSocket(Sid) { AcceptResume = true };
        await using var rig = Rig.Create(first, second).Start();
        await Wait.Until(() => rig.Connected, "Connected");

        await BreakAsync(rig, first);
        rig.AllowReconnect();
        await Wait.Until(() => second.SentTexts.Count > 0 && rig.Connected, "resumed");

        var hello = Hello(second);
        Assert.Equal(Sid, hello.GetProperty("session_id").GetString());
        Assert.Empty(hello.GetProperty("resume").EnumerateObject());
        Assert.False(hello.TryGetProperty("last_ack", out _));
    }

    // ---------- обрыв дольше буфера ----------

    [Fact]
    public async Task Outage_longer_than_buffer_sends_only_last_30_seconds_and_server_gap_is_shown_in_transcript()
    {
        var first = new FakeSocket(Sid);
        var second = new FakeSocket(Sid) { AcceptResume = true, ResumeAck = (null, 4) };
        await using var rig = Rig.Create(first, second).Start();
        await Wait.Until(() => rig.Connected, "Connected");
        await rig.Client.StartAsync();
        rig.Clock.NowUs = 1_000_000;
        rig.Remote.Push(1600);                                   // seq 0–4
        await Wait.Until(() => first.SentFrames.Count == 5, "5 frames");
        first.ServerSends(Final(Sid, "u_remote_00000001", "Скажите про сроки", 100_000, 900_000));
        await Wait.Until(() => rig.Client.State.Snapshot.Transcript.Count == 1, "final before outage");

        await BreakAsync(rig, first);
        rig.Clock.NowUs = 40_999_999;                            // см. комментарий в тесте короткого обрыва
        rig.Remote.Push(640_000);                                // 40 с без связи: seq 5–2004
        var history = rig.Client.GetHistory(AudioChannel.Remote)!;
        Assert.Equal(1500, history.Count);                       // 30 с на канал; самое старое вытеснено

        rig.AllowReconnect();
        await Wait.Until(() => second.SentFrames.Count == 1500, "30 s resent");

        // Досылаются только сохранившиеся кадры (seq 505–2004): сервер сам увидит дыру перед первым и пришлёт gap.
        var remote = second.SentFrames;
        Assert.Equal(505u, remote[0].Seq);
        Assert.Equal(Enumerable.Range(505, 1500).Select(i => (uint)i), remote.Select(f => f.Seq));

        // Сервер: gap [1,0 с; 11,0 с) и реплика после дыры; gap второго канала на тот же интервал отметку не дублирует.
        second.ServerSends(Gap(Sid, "remote", 1_000_000, 11_000_000));
        second.ServerSends(Gap(Sid, "mic", 1_000_000, 11_000_000));
        second.ServerSends(Final(Sid, "u_remote_00000002", "Вы меня слышите", 11_200_000, 12_000_000));
        await Wait.Until(() => rig.Client.State.Snapshot.Transcript.Count == 2, "final after gap");

        var snapshot = rig.Client.State.Snapshot;
        var mark = Assert.Single(snapshot.Marks);
        Assert.Equal("— пропуск 10 с —", mark.Text);
        Assert.Equal(MarkKind.Gap, mark.Kind);
        var lines = TranscriptLines.Build(snapshot);
        Assert.Equal(["Скажите про сроки", "— пропуск 10 с —", "Вы меня слышите"], lines.Select(l => l.Text));
        Assert.Equal([false, true, false], lines.Select(l => l.IsMark));
        Assert.Equal(0, snapshot.AudioGapNotices);               // error audio_gap при досылке не приходит
    }

    // ---------- 4404 ----------

    [Fact]
    public async Task Session_not_found_on_resume_starts_new_session_immediately_with_note_in_transcript()
    {
        var first = new FakeSocket(Sid);
        var rejected = new FakeSocket(Sid) { CloseOnHello = 4404 };
        var fresh = new FakeSocket("s_RESUME_B");
        await using var rig = Rig.Create(first, rejected, fresh).Start();
        await StartWithFiveFramesAsync(rig, first);
        first.ServerSends(Final(Sid, "u_remote_00000001", "Старая фраза", 100_000, 900_000));
        await Wait.Until(() => rig.Client.State.Snapshot.Transcript.Count == 1, "final");
        int restarts = rig.Clock.Restarts;

        await BreakAsync(rig, first);
        rig.AllowReconnect();                                    // одно разрешение: после 4404 задержки быть не должно
        await Wait.Until(() => ControlTypes(fresh).Contains("start"), "new session started");

        // Второе подключение пыталось возобновить; третье — обычный hello без session_id и resume.
        Assert.Equal(Sid, Hello(rejected).GetProperty("session_id").GetString());
        var plain = Hello(fresh);
        Assert.False(plain.TryGetProperty("session_id", out _));
        Assert.False(plain.TryGetProperty("resume", out _));
        Assert.False(plain.TryGetProperty("last_ack", out _));
        Assert.Equal(["hello", "set_outputs", "start"], ControlTypes(fresh));
        Assert.Equal(1, rig.Delays);

        // Новая шкала времени и нумерация с нуля; звук обрыва не досылается.
        Assert.True(rig.Clock.Restarts > restarts);
        rig.Clock.NowUs = 300_000;
        rig.Remote.Push(320);
        await Wait.Until(() => fresh.SentFrames.Count == 1, "frame in new session");
        Assert.Equal(0u, fresh.SentFrames[0].Seq);
        Assert.False(fresh.SentFrames[0].Resync);

        // В расшифровке прежний текст остался, а новая сессия начинается с пометки.
        var snapshot = rig.Client.State.Snapshot;
        Assert.Equal(2, snapshot.Generation);
        var lines = TranscriptLines.Build(snapshot);
        Assert.Equal(["Старая фраза", "Связь восстановлена, начата новая сессия"], lines.Select(l => l.Text));
        Assert.True(lines[1].IsMark);
    }

    [Fact]
    public async Task Server_that_answers_resume_with_another_session_is_treated_as_new_session()
    {
        var first = new FakeSocket(Sid);
        var other = new FakeSocket("s_RESUME_C");                // не принимает возобновление: обычный hello_ack другой сессии
        await using var rig = Rig.Create(first, other).Start();
        await StartWithFiveFramesAsync(rig, first);

        await BreakAsync(rig, first);
        rig.AllowReconnect();
        await Wait.Until(() => ControlTypes(other).Contains("start"), "start in new session");

        Assert.Equal(2, rig.Client.State.Snapshot.Generation);
        Assert.Contains(rig.Client.State.Snapshot.Marks, m => m.Kind == MarkKind.NewSession);
        Assert.Equal(0, rig.Client.GetHistory(AudioChannel.Remote)!.Count);
    }

    [Fact]
    public async Task First_connection_and_plain_reconnect_after_stop_are_not_resumes()
    {
        var socket = new FakeSocket(Sid);
        await using var rig = Rig.Create(socket).Start();
        await Wait.Until(() => rig.Connected, "Connected");

        // Первое подключение: обычный hello; метки «новая сессия» нет.
        var hello = Hello(socket);
        Assert.False(hello.TryGetProperty("session_id", out _));
        Assert.Empty(rig.Client.State.Snapshot.Marks);
        Assert.Null(rig.Client.State.Snapshot.ConnectionLostAt);
    }

    // ---------- состояние сервера и команды пользователя во время обрыва ----------

    [Fact]
    public async Task Pause_pressed_during_outage_is_sent_after_resume_and_no_audio_is_resent()
    {
        var first = new FakeSocket(Sid);
        var second = new FakeSocket(Sid) { AcceptResume = true, ResumeAck = (4, 4) };
        await using var rig = Rig.Create(first, second).Start();
        await StartWithFiveFramesAsync(rig, first);

        await BreakAsync(rig, first);
        await rig.Client.PauseAsync();                           // связи нет: сервер об этом ещё не знает
        rig.AllowReconnect();
        await Wait.Until(() => ControlTypes(second).Contains("pause"), "pause after resume");

        Assert.Equal(["hello", "set_outputs", "pause"], ControlTypes(second));
        rig.Remote.Push(640);
        await Task.Delay(80);
        Assert.Empty(second.SentFrames);                         // сервер в paused кадры отвергает
        Assert.Equal(RecordingMode.Paused, rig.Client.Mode);
    }

    [Fact]
    public async Task Continue_pressed_during_outage_is_sent_after_resume_then_frames_flow_with_resync()
    {
        var first = new FakeSocket(Sid);
        var second = new FakeSocket(Sid) { AcceptResume = true, ResumeAck = (4, 4) };
        await using var rig = Rig.Create(first, second).Start();
        await StartWithFiveFramesAsync(rig, first);
        await rig.Client.PauseAsync();                           // pause дошла до сервера
        Assert.Equal("pause", ControlTypes(first)[^1]);

        await BreakAsync(rig, first);
        await rig.Client.ResumeAsync();                          // «Продолжить» без связи
        rig.AllowReconnect();
        await Wait.Until(() => ControlTypes(second).Contains("resume"), "resume after reconnect");

        Assert.Equal(["hello", "set_outputs", "resume"], ControlTypes(second));
        // Кадры принимаются, как только resume ушёл серверу; пока не принимаются — звук не копится и seq не расходуется.
        rig.Clock.NowUs = 9_000_000;
        await Wait.Until(() =>
        {
            rig.Remote.Push(320);
            return second.SentFrames.Count >= 2;
        }, "frames after continue");
        var frames = second.SentFrames;
        Assert.Equal(Enumerable.Range(5, frames.Count).Select(i => (uint)i), frames.Select(f => f.Seq));
        Assert.True(frames[0].Resync);                           // первый кадр после паузы
        Assert.All(frames.Skip(1), f => Assert.False(f.Resync));
        Assert.Equal(RecordingMode.Active, rig.Client.Mode);
    }

    [Fact]
    public async Task Pause_and_continue_both_pressed_during_outage_resume_live_audio_with_resync_and_contiguous_seq()
    {
        var first = new FakeSocket(Sid);
        var second = new FakeSocket(Sid) { AcceptResume = true, ResumeAck = (4, 4) };
        await using var rig = Rig.Create(first, second).Start();
        await StartWithFiveFramesAsync(rig, first);
        first.ServerSends(FakeSocket.PongJson(Sid, 4, 4));
        await Wait.Until(() => rig.Client.GetHistory(AudioChannel.Remote)!.Count == 0, "history trimmed");

        await BreakAsync(rig, first);
        rig.Clock.NowUs = 1_099_999;
        rig.Mic.Push(1600);                                      // seq 5–9 до паузы: накоплены в истории
        rig.Remote.Push(1600);
        await rig.Client.PauseAsync();                           // связи нет: сервер о паузе не знает
        await rig.Client.ResumeAsync();                          // и о продолжении тоже
        Assert.Equal(RecordingMode.Active, rig.Client.Mode);

        rig.AllowReconnect();
        await Wait.Until(() => second.SentFrames.Count == 10, "frames recorded before the pause are resent");

        // Звук должен снова приниматься: раньше _accepting оставался false и живые кадры не уходили вовсе.
        rig.Clock.NowUs = 5_000_000;
        await Wait.Until(() =>
        {
            rig.Remote.Push(320);
            return second.SentFrames.Count(f => f.Channel == AudioChannel.Remote) >= 8;
        }, "live frames after pause and continue");

        var remote = second.SentFrames.Where(f => f.Channel == AudioChannel.Remote).ToArray();
        Assert.Equal(Enumerable.Range(5, remote.Length).Select(i => (uint)i), remote.Select(f => f.Seq));   // нумерация подряд
        Assert.Equal([10u], remote.Where(f => f.Resync).Select(f => f.Seq));       // RESYNC — только первый живой кадр
        Assert.Equal(["hello", "set_outputs"], ControlTypes(second));              // pause/resume серверу не нужны: он не знал о паузе
    }

    [Fact]
    public async Task Stop_pressed_while_resume_is_in_progress_ends_the_resumed_session_and_it_is_not_resumable_again()
    {
        var first = new FakeSocket(Sid);
        var second = new FakeSocket(Sid, autoAck: false);        // hello_ack держим: «Стоп» нажимается, пока сервер не ответил
        var third = new FakeSocket("s_RESUME_E");
        await using var rig = Rig.Create(first, second, third).Start();
        await StartWithFiveFramesAsync(rig, first);

        await BreakAsync(rig, first);
        rig.AllowReconnect();
        await Wait.Until(() => second.SentTexts.Count == 1, "resume hello sent");
        await rig.Client.StopAsync();                            // SessionId ещё null: stop отправить некуда
        Assert.DoesNotContain("stop", ControlTypes(second));

        second.ServerSends(FakeSocket.HelloAckJson(Sid, 20, [.. FakeSocket.Stage1Features, "resume"], (4, 4)));
        await Wait.Until(() => ControlTypes(second).Contains("stop"), "stop sent to the resumed session");
        Assert.Equal(["hello", "stop"], ControlTypes(second));

        // Сессия завершена: обрыв до закрытия сервером — это не возобновление.
        second.BreakConnection();
        rig.AllowReconnect();
        await Wait.Until(() => third.SentTexts.Count > 0, "hello after stop");
        Assert.False(Hello(third).TryGetProperty("session_id", out _));
    }

    [Fact]
    public async Task Resume_that_flaps_again_does_not_resend_twice_or_repeat_commands()
    {
        var first = new FakeSocket(Sid);
        var second = new FakeSocket(Sid) { AcceptResume = true, ResumeAck = (4, 4) };
        var third = new FakeSocket(Sid) { AcceptResume = true, ResumeAck = (4, 4) };
        await using var rig = Rig.Create(first, second, third).Start();
        await StartWithFiveFramesAsync(rig, first);

        await BreakAsync(rig, first);
        rig.Clock.NowUs = 1_199_999;
        rig.Mic.Push(3200);
        rig.Remote.Push(3200);
        rig.AllowReconnect();
        await Wait.Until(() => second.SentTexts.Count > 0, "second hello");
        second.BreakConnection();                                // возобновление не успело отработать: новый разрыв
        await Wait.Until(() => !rig.Client.Connection.IsConnected, "disconnected again");
        rig.AllowReconnect();
        await Wait.Until(() => third.SentFrames.Count == 20, "backlog on third connection");
        await Task.Delay(100);

        var frames = third.SentFrames;
        Assert.Equal(20, frames.Select(f => (f.Channel, f.Seq)).Distinct().Count());       // досылка ушла один раз
        Assert.Equal(Enumerable.Range(5, 10).Select(i => (uint)i), frames.Where(f => f.Channel == AudioChannel.Remote).Select(f => f.Seq));
        Assert.Equal(["hello", "set_outputs"], ControlTypes(third));                      // команды устаревшей задачи сюда не попали
    }

    [Fact]
    public async Task Outputs_changed_during_outage_are_sent_after_resume()
    {
        var first = new FakeSocket(Sid);
        var second = new FakeSocket(Sid) { AcceptResume = true, ResumeAck = (4, 4) };
        await using var rig = Rig.Create(first, second).Start();
        await StartWithFiveFramesAsync(rig, first);

        await BreakAsync(rig, first);
        await rig.Client.SetOutputsAsync(shortText: true, details: true, voice: true);
        rig.AllowReconnect();
        await Wait.Until(() => ControlTypes(second).Contains("set_outputs"), "set_outputs after resume");

        Assert.Contains("\"details\":true", second.SentTexts[1]);
        Assert.Contains("\"voice\":true", second.SentTexts[1]);
    }

    [Fact]
    public async Task Start_pressed_during_outage_is_applied_after_resume()
    {
        // Обрыв до start: сессия на сервере idle, после возобновления выполняется обычный запуск.
        var first = new FakeSocket(Sid);
        var second = new FakeSocket(Sid) { AcceptResume = true };
        await using var rig = Rig.Create(first, second).Start();
        await Wait.Until(() => rig.Connected, "Connected");

        await BreakAsync(rig, first);
        await rig.Client.StartAsync();
        rig.AllowReconnect();
        await Wait.Until(() => ControlTypes(second).Contains("start"), "start after resume");

        Assert.Equal(["hello", "set_outputs", "start"], ControlTypes(second));
    }

    [Fact]
    public async Task Stop_forgets_session_so_later_connection_is_not_a_resume()
    {
        var first = new FakeSocket(Sid);
        var second = new FakeSocket("s_RESUME_D");
        await using var rig = Rig.Create(first, second).Start();
        await Wait.Until(() => rig.Connected, "Connected");
        await rig.Client.StartAsync();

        await rig.Client.StopAsync();
        await BreakAsync(rig, first);                            // сервер не успел закрыть соединение 1000
        rig.AllowReconnect();
        await Wait.Until(() => second.SentTexts.Count > 0, "hello");

        Assert.False(Hello(second).TryGetProperty("session_id", out _));
    }

    // ---------- повторы сервера после возобновления ----------

    [Fact]
    public async Task Replayed_final_and_answer_done_do_not_duplicate_text_or_history_and_do_not_change_shown_text()
    {
        var first = new FakeSocket(Sid);
        var second = new FakeSocket(Sid) { AcceptResume = true, ResumeAck = (4, 4) };
        await using var rig = Rig.Create(first, second).Start();
        var history = new AnswerHistory();
        rig.Client.State.AttachHistory(history);
        await StartWithFiveFramesAsync(rig, first);

        first.ServerSends(Final(Sid, "u_remote_00000001", "Какой срок готовности?", 1_000_000, 2_000_000));
        await Wait.Until(() => rig.Client.State.Snapshot.Transcript.Count == 1, "final");
        string? requestId = await rig.Client.RequestAnswerAsync();
        first.ServerSends(Done(Sid, requestId!, "Ответ готовим к завтрашнему дню."));
        await Wait.Until(() => rig.Client.State.Snapshot.Answer!.Status == AnswerStatus.Done, "answer done");
        Assert.Equal(1, history.Count);
        var entries = history.Entries;
        var answer = rig.Client.State.Snapshot.Answer;
        int changes = 0;
        rig.Client.State.Changed += () => Interlocked.Increment(ref changes);

        await BreakAsync(rig, first);
        rig.AllowReconnect();
        await Wait.Until(() => rig.Connected && second.SentTexts.Count >= 2, "resumed");

        // Сервер повторяет финал (с другим текстом — показанный не меняется) и терминал ответа.
        int before = Volatile.Read(ref changes);
        second.ServerSends(Final(Sid, "u_remote_00000001", "ПОДМЕНА", 1_000_000, 2_000_000));
        second.ServerSends(Done(Sid, requestId!, "Ответ готовим к завтрашнему дню."));
        second.ServerSends($"{{\"type\":\"asr_status\",\"session_id\":\"{Sid}\",\"status\":\"degraded\"}}");   // метка: повторы уже обработаны
        await Wait.Until(() => rig.Client.State.Snapshot.Asr == AsrStatus.Degraded, "marker event");

        var snapshot = rig.Client.State.Snapshot;
        Assert.Equal("Какой срок готовности?", Assert.Single(snapshot.Transcript).Text);
        Assert.Same(answer, snapshot.Answer);                    // ответ не пересоздан
        Assert.Equal(1, history.Count);
        Assert.Same(entries, history.Entries);                   // история не менялась: повтор не дублирует запись
        Assert.Equal(before + 1, Volatile.Read(ref changes));    // изменился только asr_status
    }

    [Fact]
    public async Task Replayed_final_that_client_never_saw_is_added_in_its_place()
    {
        var first = new FakeSocket(Sid);
        var second = new FakeSocket(Sid) { AcceptResume = true, ResumeAck = (4, 4) };
        await using var rig = Rig.Create(first, second).Start();
        await StartWithFiveFramesAsync(rig, first);
        first.ServerSends(Final(Sid, "u_remote_00000002", "Вторая фраза", 5_000_000, 6_000_000));
        await Wait.Until(() => rig.Client.State.Snapshot.Transcript.Count == 1, "second phrase");

        await BreakAsync(rig, first);
        rig.AllowReconnect();
        await Wait.Until(() => rig.Connected && second.SentTexts.Count >= 2, "resumed");
        // Фраза, сказанная до второй, но не дошедшая до клиента, повторяется и встаёт на своё место по времени.
        second.ServerSends(Final(Sid, "u_remote_00000001", "Первая фраза", 1_000_000, 2_000_000));
        await Wait.Until(() => rig.Client.State.Snapshot.Transcript.Count == 2, "missed phrase");

        Assert.Equal(["Первая фраза", "Вторая фраза"], rig.Client.State.Snapshot.Transcript.Select(e => e.Text));
    }

    [Fact]
    public async Task Answer_done_of_request_started_during_outage_is_shown_after_resume()
    {
        var first = new FakeSocket(Sid);
        var second = new FakeSocket(Sid) { AcceptResume = true, ResumeAck = (4, 4) };
        await using var rig = Rig.Create(first, second).Start();
        await StartWithFiveFramesAsync(rig, first);

        await BreakAsync(rig, first);
        rig.AllowReconnect();
        await Wait.Until(() => rig.Connected && second.SentTexts.Count >= 2, "resumed");
        // Автоответ r_auto_… начался и закончился без связи: answer_started клиент не видел, answer_done повторяется.
        second.ServerSends(Done(Sid, "r_auto_00000001", "Пропущенный ответ."));
        await Wait.Until(() => rig.Client.State.Snapshot.Answer is not null, "adopted");

        var answer = rig.Client.State.Snapshot.Answer!;
        Assert.Equal("r_auto_00000001", answer.RequestId);
        Assert.Equal(AnswerStatus.Done, answer.Status);
        Assert.Equal("Пропущенный ответ.", answer.Text);
        Assert.Equal("auto", answer.Trigger);
    }
}
