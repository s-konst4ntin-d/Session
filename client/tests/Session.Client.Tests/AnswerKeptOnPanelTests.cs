using System.Text.Json;
using Session.Client.Core.Abstractions;
using Session.Client.Core.Assistant;
using Session.Client.Core.Audio;
using Session.Client.Core.Protocol;
using Session.Client.Core.Session;
using Session.Client.Core.Transport;

namespace Session.Client.Tests;

/// <summary>Задача 17: ответ не исчезает с панели, пока не пришла замена.</summary>
public class AnswerKeptOnPanelTests
{
    private static readonly OutputSettings Both = new(ShortText: true, Details: true, AutoAnswer: true);
    private static readonly OutputSettings DetailsOnly = new(ShortText: false, Details: true, AutoAnswer: true);

    /// <summary>Q1 с готовым ответом; следом вопрос продолжается, и автоответ на него только начался (дельт нет).</summary>
    private static (Talk Talk, string NewRequest) AnswerThenContinuationStarted()
    {
        var t = new Talk();
        t.AutoAnswer(t.Remote(1, "Расскажите про индексы."), "Ответ 1.");
        string u2 = t.Remote(5, "И про партиционирование.");
        return (t, t.StartAuto(u2));
    }

    [Fact]
    public void Previous_answer_stays_with_a_refreshing_note_until_the_first_delta_of_the_new_one()
    {
        var (t, r2) = AnswerThenContinuationStarted();

        var waiting = t.View();

        Assert.Equal("Ответ 1.", waiting.AnswerText);
        Assert.Equal("Ответ обновляется…", waiting.AnswerStatusText);
        Assert.True(waiting.AnswerIsRefreshing);
        Assert.False(waiting.AnswerIsError);

        t.ShortDelta(r2, "Ответ про");

        var streaming = t.View();
        Assert.Equal("Ответ про", streaming.AnswerText);
        Assert.Equal("", streaming.AnswerStatusText);
        Assert.False(streaming.AnswerIsRefreshing);
    }

    [Fact]
    public void Previous_answer_stays_between_requested_and_started_of_a_hotkey_request()
    {
        var t = new Talk();
        string u = t.Remote(1, "Сколько стоит подписка?");
        t.AutoAnswer(u, "Девятьсот рублей.");

        t.BeginHotkey();                                         // запрос отправлен, сервер ещё не ответил

        var view = t.View();
        Assert.Equal("Девятьсот рублей.", view.AnswerText);
        Assert.Equal("Ответ обновляется…", view.AnswerStatusText);
    }

    [Fact]
    public void Previous_answer_is_replaced_when_the_new_one_is_done()
    {
        var (t, r2) = AnswerThenContinuationStarted();
        t.ShortDelta(r2, "Новый ответ.");
        t.Done(r2, "Новый ответ.");

        var view = t.View();

        Assert.Equal("Новый ответ.", view.AnswerText);
        Assert.Equal("", view.AnswerStatusText);
        Assert.False(view.AnswerIsRefreshing);
    }

    [Fact]
    public void Previous_answer_stays_when_the_new_one_fails()
    {
        var (t, r2) = AnswerThenContinuationStarted();
        t.State.Apply(new ErrorMessage(Talk.Sid, "llm_timeout", "Модель не ответила вовремя", true, r2));

        var view = t.View();

        Assert.Equal("Ответ 1.", view.AnswerText);
        Assert.Equal("Не удалось обновить ответ", view.AnswerStatusText);
        Assert.True(view.AnswerIsError);
    }

    [Fact]
    public void Previous_answer_stays_when_the_new_one_is_cancelled()
    {
        var (t, r2) = AnswerThenContinuationStarted();
        t.Cancel(r2, "stop");

        var view = t.View();

        Assert.Equal("Ответ 1.", view.AnswerText);
        Assert.Equal("Ответ отменён", view.AnswerStatusText);
    }

    [Fact]
    public void Previous_answer_stays_silently_when_the_new_auto_answer_is_not_needed()
    {
        var (t, r2) = AnswerThenContinuationStarted();
        t.Cancel(r2, ProtocolConstants.CancelNotNeeded);

        var view = t.View();

        Assert.Equal("Ответ 1.", view.AnswerText);
        Assert.Equal("", view.AnswerStatusText);
        Assert.False(view.AnswerIsRefreshing);
    }

    [Fact]
    public void Previous_answer_survives_a_chain_of_new_requests_without_content()
    {
        var (t, r2) = AnswerThenContinuationStarted();
        t.Cancel(r2, "superseded");
        t.StartAuto(t.Remote(8, "И ещё про репликацию."));       // третий запрос, дельт тоже нет

        var view = t.View();

        Assert.Equal("Ответ 1.", view.AnswerText);
        Assert.Equal("Ответ обновляется…", view.AnswerStatusText);
    }

    [Fact]
    public void First_answer_of_the_session_has_no_previous_one_to_show()
    {
        var t = new Talk();
        t.StartAuto(t.Remote(1, "Первый вопрос."));

        var view = t.View();

        Assert.Equal("", view.AnswerText);
        Assert.Equal("Готовлю ответ…", view.AnswerStatusText);
        Assert.False(view.AnswerIsRefreshing);
    }

    [Fact]
    public void Previous_details_sources_and_caption_stay_and_search_retry_is_off_while_refreshing()
    {
        var t = new Talk();
        string u1 = t.Remote(1, "Какая версия актуальна?");
        string r1 = t.StartAuto(u1);
        t.ShortDelta(r1, "Семнадцатая.");
        t.State.Apply(new SearchStatusMessage(Talk.Sid, r1, SearchStatusKind.Started, "версия", null));
        t.State.Apply(new SourcesMessage(Talk.Sid, r1, [new SourceItem("PostgreSQL", "https://www.postgresql.org/", "")]));
        t.State.Apply(new SearchStatusMessage(Talk.Sid, r1, SearchStatusKind.Failed, null, "Поиск не удался"));
        t.DetailsDelta(r1, "Подробности про версию.");
        t.Done(r1, "Семнадцатая.", "Подробности про версию.");
        Assert.True(t.View().CanRetrySearch);                    // у готового ответа повтор доступен

        t.StartAuto(t.Remote(5, "А что с поддержкой?"));

        var view = t.View();
        Assert.Equal("Подробности про версию.", view.DetailsText);
        Assert.Equal(["1. PostgreSQL"], view.Sources.Select(s => s.Label).ToArray());
        Assert.Equal(r1, view.AnswerKey);                       // разворот блока подробностей не сбрасывается
        Assert.Equal("На вопрос: Какая версия актуальна?", view.AnswerQuestionText);
        Assert.False(view.CanRetrySearch);                      // сервер уже заменил тот запрос
    }

    [Fact]
    public void In_details_only_mode_previous_answer_stays_until_the_first_details_arrive()
    {
        var t = new Talk();
        string r1 = t.StartAuto(t.Remote(1, "Какая версия актуальна?"));
        t.ShortDelta(r1, "Семнадцатая.");
        t.DetailsDelta(r1, "Подробности про версию.");
        t.Done(r1, "Семнадцатая.", "Подробности про версию.");
        string r2 = t.StartAuto(t.Remote(5, "А что с поддержкой?"));
        t.ShortDelta(r2, "Пять лет.");                           // краткий текст в этом режиме не показывается

        var waiting = t.View(DetailsOnly);
        Assert.Equal("Подробности про версию.", waiting.DetailsText);
        Assert.Equal("Ответ обновляется…", waiting.AnswerStatusText);

        t.DetailsDelta(r2, "Подробности про поддержку.");

        var arrived = t.View(DetailsOnly);
        Assert.Equal("Подробности про поддержку.", arrived.DetailsText);
        Assert.Equal("", arrived.AnswerStatusText);
    }
}

/// <summary>Задача 17 (16b): поле «Собеседник» знает окно продолжения вопроса (4 с) и показывает весь вопрос.</summary>
public class QuestionContinuationTests
{
    [Fact]
    public void Remote_field_shows_the_whole_question_with_the_continuation_after_the_answer()
    {
        var t = new Talk();
        t.AutoAnswer(t.Remote(1, "Расскажите про ваш опыт с PostgreSQL."), "Ответ.");   // конец на 2 с

        Assert.Equal("Расскажите про ваш опыт с PostgreSQL.", t.View().RemoteText);

        t.Remote(5, "Например, как вы настраивали репликацию.");                          // через 3 с — продолжение

        var view = t.View();
        Assert.Equal("Расскажите про ваш опыт с PostgreSQL. Например, как вы настраивали репликацию.", view.RemoteText);
        Assert.False(view.RemoteIsDraft);
    }

    [Fact]
    public void Draft_of_the_continuation_is_appended_to_the_answered_question()
    {
        var t = new Talk();
        t.AutoAnswer(t.Remote(1, "Расскажите про репликацию."), "Ответ.");

        t.RemoteDraft(4, "А ещё про");

        var view = t.View();
        Assert.Equal("Расскажите про репликацию. А ещё про", view.RemoteText);
        Assert.True(view.RemoteIsDraft);
    }

    [Theory]
    [InlineData(6.0, "Первый вопрос. Второй вопрос.")]      // ровно 4 с после конца первой реплики
    [InlineData(6.1, "Второй вопрос.")]                     // 4,1 с — новый вопрос
    public void Continuation_window_on_the_panel_is_four_seconds(double secondStart, string expected)
    {
        var t = new Talk();
        t.AutoAnswer(t.Remote(1, "Первый вопрос."), "Ответ.");

        t.Remote(secondStart, "Второй вопрос.");

        Assert.Equal(expected, t.View().RemoteText);
    }

    [Fact]
    public void Short_reply_after_the_answer_does_not_change_the_field_or_prolong_the_window()
    {
        var t = new Talk();
        t.AutoAnswer(t.Remote(1, "Первый вопрос."), "Ответ.");

        t.Remote(3, "Ага.");
        Assert.Equal("Первый вопрос.", t.View().RemoteText);

        t.Remote(9, "Второй вопрос.");                       // 7 с после конца первой: «ага» окно не продлило
        Assert.Equal("Второй вопрос.", t.View().RemoteText);
    }

    [Fact]
    public void Short_reply_inside_the_continuation_is_left_out_of_the_question_text()
    {
        var t = new Talk();
        t.AutoAnswer(t.Remote(1, "Первый вопрос."), "Ответ.");
        t.Remote(2.5, "Ага.");
        t.Remote(4, "Продолжение вопроса.");

        Assert.Equal("Первый вопрос. Продолжение вопроса.", t.View().RemoteText);
    }

    [Fact]
    public void Significant_own_reply_after_the_answer_closes_the_window()
    {
        var t = new Talk();
        t.AutoAnswer(t.Remote(1, "Первый вопрос."), "Ответ.");
        t.Me(2.2, "Сейчас отвечу на это подробно");

        t.Remote(4, "Второй вопрос.");

        Assert.Equal("Второй вопрос.", t.View().RemoteText);
    }

    [Fact]
    public void Chain_of_continuations_keeps_the_whole_question_in_the_field()
    {
        var t = new Talk();
        t.AutoAnswer(t.Remote(1, "Первая фраза."), "Ответ 1.");
        t.AutoAnswer(t.Remote(4, "Вторая фраза."), "Ответ 2.");

        Assert.Equal("Первая фраза. Вторая фраза.", t.View().RemoteText);

        t.Remote(7, "Третья фраза.");                        // продолжает уже продолженный вопрос

        Assert.Equal("Первая фраза. Вторая фраза. Третья фраза.", t.View().RemoteText);
    }

    [Fact]
    public void Answered_continued_question_stays_in_the_field_after_the_answer_is_done()
    {
        var t = new Talk();
        t.AutoAnswer(t.Remote(1, "Первая фраза."), "Ответ 1.");
        string u2 = t.Remote(4, "Вторая фраза.");
        t.AutoAnswer(u2, "Ответ 2.");

        t.Remote(5.5, "Ага.");

        Assert.Equal("Первая фраза. Вторая фраза.", t.View().RemoteText);
        Assert.Equal(new AnsweredMarks(u2, null, "u_remote_1"), t.State.Snapshot.Answered);
    }

    [Fact]
    public void Question_after_a_pause_following_a_continued_one_starts_from_its_own_phrase()
    {
        var t = new Talk();
        t.AutoAnswer(t.Remote(1, "Первая фраза."), "Ответ 1.");
        t.AutoAnswer(t.Remote(4, "Вторая фраза."), "Ответ 2.");

        t.Remote(20, "Новый вопрос.");

        Assert.Equal("Новый вопрос.", t.View().RemoteText);
    }
}

/// <summary>Задача 17: история переживает «Стоп» → «Запуск» (принадлежит контроллеру звонка).</summary>
public class AnswerHistoryControllerTests
{
    private static readonly Uri ServerUri = new("wss://assistant.example/ws");

    private sealed class Rig : IAsyncDisposable
    {
        private readonly Queue<FakeSocket> _sockets = new();
        private readonly List<FakeSocket> _opened = [];
        public readonly StubAudio Audio = new();
        public CallController Controller = null!;

        public static Rig Create(params FakeSocket[] sockets)
        {
            var rig = new Rig();
            foreach (var s in sockets)
            {
                rig._sockets.Enqueue(s);
                rig._opened.Add(s);
            }
            rig.Audio.SetProcesses(new CallProcess(1, "Telegram", "Telegram", true, false));
            rig.Controller = new CallController(rig.Audio, rig.Audio, new MemoryTokenStore("tok"), o =>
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
                    }));
            return rig;
        }

        public Task<string?> Start() => Controller.StartAsync(new SessionStartOptions(ServerUri, null, "Telegram"));

        public async ValueTask DisposeAsync()
        {
            foreach (var socket in _opened) socket.ServerCloses(1000);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            try { await Controller.StopAsync().WaitAsync(cts.Token); } catch (OperationCanceledException) { }
            Controller.Dispose();
        }
    }

    private static string TypeOf(string json) => JsonDocument.Parse(json).RootElement.GetProperty("type").GetString()!;

    private static bool Sent(FakeSocket socket, string type) => socket.SentTexts.Any(t => TypeOf(t) == type);

    /// <summary>Сервер отправляет вопрос собеседника, автоответ и его завершение.</summary>
    private static void ServerAnswers(FakeSocket socket, string question, string answer)
    {
        string sid = socket.SessionId;
        socket.ServerSends(
            $"{{\"type\":\"transcript_final\",\"session_id\":\"{sid}\",\"source\":\"remote\",\"utterance_id\":\"u_remote_00000001\"," +
            $"\"text\":\"{question}\",\"t_start\":1000000,\"t_end\":2000000}}");
        socket.ServerSends(
            $"{{\"type\":\"answer_started\",\"session_id\":\"{sid}\",\"request_id\":\"r_auto_00000001\"," +
            "\"utterance_id\":\"u_remote_00000001\",\"trigger\":\"auto\"}");
        socket.ServerSends(
            $"{{\"type\":\"answer_delta\",\"session_id\":\"{sid}\",\"request_id\":\"r_auto_00000001\"," +
            $"\"part\":\"short\",\"seq\":0,\"delta\":\"{answer}\"}}");
        socket.ServerSends(
            $"{{\"type\":\"answer_done\",\"session_id\":\"{sid}\",\"request_id\":\"r_auto_00000001\",\"short\":\"{answer}\"}}");
    }

    private static void CloseOnStop(FakeSocket socket) =>
        _ = Task.Run(async () =>
        {
            await Wait.Until(() => Sent(socket, "stop"), "stop");
            socket.ServerCloses(1000);
        });

    [Fact]
    public async Task History_survives_stop_and_the_next_start_and_is_cleared_only_by_clear()
    {
        var first = new FakeSocket("s_first", features: FakeSocket.Stage2Features);
        var second = new FakeSocket("s_second", features: FakeSocket.Stage2Features);
        await using var rig = Rig.Create(first, second);

        Assert.Null(await rig.Start());
        await Wait.Until(() => Sent(first, "start"), "start #1");
        ServerAnswers(first, "Какой срок исковой давности?", "Три года.");
        await Wait.Until(() => rig.Controller.History.Count == 1, "запись #1");

        CloseOnStop(first);
        await rig.Controller.StopAsync();
        Assert.Equal(RunPhase.Stopped, rig.Controller.Snapshot.Phase);
        Assert.Equal("Три года.", Assert.Single(rig.Controller.History.Entries).Current.Answer);   // «Стоп» историю не трогает

        Assert.Null(await rig.Start());                                                           // новый запуск, новая сессия сервера
        await Wait.Until(() => Sent(second, "start"), "start #2");
        Assert.Single(rig.Controller.History.Entries);                                            // запись прошлого запуска на месте
        ServerAnswers(second, "Как называется столица Франции?", "Париж.");                        // те же идентификаторы реплик
        await Wait.Until(() => rig.Controller.History.Count == 2, "запись #2");

        var entries = rig.Controller.History.Entries;
        Assert.Equal(["Какой срок исковой давности?", "Как называется столица Франции?"], entries.Select(e => e.Question).ToArray());

        rig.Controller.History.Clear();
        Assert.Empty(rig.Controller.History.Entries);
    }

    [Fact]
    public void New_controller_starts_with_an_empty_history()
    {
        // Закрытие приложения уничтожает контроллер вместе с историей: на диск она не пишется, поднимать её не из чего.
        var audio = new StubAudio();
        using var controller = new CallController(audio, audio, new MemoryTokenStore("tok"));

        Assert.Empty(controller.History.Entries);
    }
}
