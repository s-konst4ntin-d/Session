using Session.Client.Core.Assistant;
using Session.Client.Core.Protocol;
using Session.Client.Core.Session;
using Session.Client.Core.Transport;

namespace Session.Client.Tests;

/// <summary>Задача 13: поля представления для нового окна «Разговор» и правки по рекомендациям ревью 17.</summary>
public class RedesignTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    private static ControllerSnapshot Controller(RunPhase phase) =>
        new(phase, new SourceStatus(SourceHealth.Ok), new SourceStatus(SourceHealth.Ok), "Telegram", null);

    private static SessionSnapshot Session(ConnectionPhase connection) =>
        new([], null, new ConnectionStatus(connection), null, null, null, 0);

    // ---------- строка «Состояние» ----------

    [Theory]
    [InlineData(RunPhase.Stopped, ConnectionPhase.Stopped, StateKind.Stopped, "остановлено")]
    [InlineData(RunPhase.Starting, ConnectionPhase.Connecting, StateKind.Connecting, "подключение…")]
    [InlineData(RunPhase.Running, ConnectionPhase.Connecting, StateKind.Connecting, "подключение…")]
    [InlineData(RunPhase.Running, ConnectionPhase.Reconnecting, StateKind.Connecting, "подключение…")]
    [InlineData(RunPhase.Running, ConnectionPhase.Connected, StateKind.Running, "работает")]
    [InlineData(RunPhase.Paused, ConnectionPhase.Connected, StateKind.Paused, "пауза")]
    [InlineData(RunPhase.Paused, ConnectionPhase.Reconnecting, StateKind.Connecting, "подключение…")]
    [InlineData(RunPhase.Stopping, ConnectionPhase.Connected, StateKind.Stopping, "остановка…")]
    [InlineData(RunPhase.Running, ConnectionPhase.AuthFailed, StateKind.Error, "ошибка")]
    [InlineData(RunPhase.Running, ConnectionPhase.Failed, StateKind.Error, "ошибка")]
    [InlineData(RunPhase.Stopped, ConnectionPhase.AuthFailed, StateKind.Error, "ошибка")]
    public void State_is_described_by_phase_and_connection(RunPhase phase, ConnectionPhase connection, StateKind kind, string text)
    {
        var view = PanelViewBuilder.Build(Controller(phase), Session(connection));

        Assert.Equal(kind, view.State);
        Assert.Equal(text, view.StateText);
    }

    [Fact]
    public void Before_the_first_start_the_state_is_stopped()
    {
        var view = PanelViewBuilder.Build(ControllerSnapshot.Initial, null);

        Assert.Equal(StateKind.Stopped, view.State);
        Assert.Equal("остановлено", view.StateText);
    }

    [Fact]
    public void Running_without_session_snapshot_is_connecting()
    {
        var view = PanelViewBuilder.Build(Controller(RunPhase.Running), null);

        Assert.Equal(StateKind.Connecting, view.State);
    }

    [Fact]
    public void States_have_distinct_labels()
    {
        var labels = new[]
        {
            PanelViewBuilder.Build(Controller(RunPhase.Running), Session(ConnectionPhase.Connected)).StateText,
            PanelViewBuilder.Build(Controller(RunPhase.Paused), Session(ConnectionPhase.Connected)).StateText,
            PanelViewBuilder.Build(Controller(RunPhase.Stopped), Session(ConnectionPhase.Stopped)).StateText,
            PanelViewBuilder.Build(Controller(RunPhase.Running), Session(ConnectionPhase.Failed)).StateText,
            PanelViewBuilder.Build(Controller(RunPhase.Starting), Session(ConnectionPhase.Connecting)).StateText,
        };

        Assert.Equal(labels.Length, labels.Distinct().Count());
    }

    // ---------- длительность сеанса ----------

    [Theory]
    [InlineData(0, "00:00")]
    [InlineData(5, "00:05")]
    [InlineData(65, "01:05")]
    [InlineData(59 * 60 + 59, "59:59")]
    [InlineData(3600, "1:00:00")]
    [InlineData(3600 + 125, "1:02:05")]
    [InlineData(10 * 3600 + 7, "10:00:07")]
    public void Duration_is_minutes_and_seconds_and_hours_from_one_hour(int seconds, string expected)
    {
        Assert.Equal(expected, PanelViewBuilder.FormatDuration(T0, T0.AddSeconds(seconds)));
    }

    [Fact]
    public void Duration_without_start_or_with_clock_going_back_is_zero()
    {
        Assert.Equal("00:00", PanelViewBuilder.FormatDuration(null, T0));
        Assert.Equal("00:00", PanelViewBuilder.FormatDuration(T0, T0.AddSeconds(-30)));
    }

    [Fact]
    public void Session_start_is_exposed_while_running_and_dropped_when_stopped()
    {
        var running = Controller(RunPhase.Running) with { StartedAt = T0 };
        var stopped = Controller(RunPhase.Stopped) with { StartedAt = T0 };

        Assert.Equal(T0, PanelViewBuilder.Build(running, Session(ConnectionPhase.Connected)).SessionStartedAt);
        Assert.Null(PanelViewBuilder.Build(stopped, Session(ConnectionPhase.Stopped)).SessionStartedAt);
    }

    // ---------- время последней реплики ----------

    private static SessionState StateWithClock(FixedTime time)
    {
        var state = new SessionState(time: time);
        state.OnSessionEstablished(new HelloAck(1, "s_A", 0, "pcm16_mono_16000", 20, FakeSocket.Stage2Features, 700, 30, null));
        return state;
    }

    [Fact]
    public void Remote_caption_shows_the_time_of_the_last_utterance()
    {
        var time = new FixedTime(new DateTimeOffset(2026, 11, 28, 14, 5, 9, TimeSpan.Zero));
        var state = StateWithClock(time);
        state.Apply(new TranscriptFinal("s_A", AudioChannel.Remote, "u1", "Первая фраза.", 1_000_000, 2_000_000));
        time.Now = time.Now.AddSeconds(7);
        state.Apply(new TranscriptFinal("s_A", AudioChannel.Remote, "u2", "Вторая фраза.", 5_000_000, 6_000_000));

        var view = PanelViewBuilder.Build(Controller(RunPhase.Running), state.Snapshot);

        Assert.Equal("Первая фраза. Вторая фраза.", view.RemoteText);
        Assert.Equal("14:05:16", view.RemoteTimeText);
    }

    [Fact]
    public void Remote_caption_time_follows_the_draft_update()
    {
        var time = new FixedTime(new DateTimeOffset(2026, 11, 28, 14, 5, 9, TimeSpan.Zero));
        var state = StateWithClock(time);
        state.Apply(new TranscriptPartial("s_A", AudioChannel.Remote, "u1", "Какой", 1_000_000, 1_500_000));
        time.Now = time.Now.AddSeconds(2);
        state.Apply(new TranscriptPartial("s_A", AudioChannel.Remote, "u1", "Какой срок", 1_000_000, 2_000_000));

        var view = PanelViewBuilder.Build(Controller(RunPhase.Running), state.Snapshot);

        Assert.True(view.RemoteIsDraft);
        Assert.Equal("14:05:11", view.RemoteTimeText);
    }

    [Fact]
    public void Remote_caption_time_is_empty_without_remote_utterances()
    {
        var time = new FixedTime(T0);
        var state = StateWithClock(time);
        state.Apply(new TranscriptFinal("s_A", AudioChannel.Mic, "m1", "Моя реплика.", 1_000_000, 2_000_000));

        var view = PanelViewBuilder.Build(Controller(RunPhase.Running), state.Snapshot);

        Assert.Equal("", view.RemoteText);
        Assert.Equal("", view.RemoteTimeText);
        Assert.Equal("", PanelViewBuilder.Build(ControllerSnapshot.Initial, null).RemoteTimeText);
    }

    // ---------- рекомендации ревью 17 ----------

    [Fact]
    public void Superseded_answer_that_ends_with_a_full_sentence_is_not_marked_unfinished()
    {
        var t = new Talk();
        string r1 = t.StartAuto(t.Remote(1, "Первая фраза."));
        t.ShortDelta(r1, "Индексы ускоряют поиск.");                     // текст законченный
        t.Cancel(r1, "superseded");
        string r2 = t.StartAuto(t.Remote(4, "Вторая фраза."));
        t.ShortDelta(r2, "Второй ответ.");
        t.Done(r2, "Второй ответ.");

        var item = Assert.Single(HistoryViewBuilder.Build(t.History.Entries));

        var previous = Assert.Single(item.Previous);
        Assert.Equal("Прежний ответ (заменён уточнённым)", previous.Title);
        Assert.Equal("Индексы ускоряют поиск.", previous.AnswerText);
    }

    [Fact]
    public void Superseded_answer_cut_in_the_middle_is_marked_unfinished()
    {
        var t = new Talk();
        string r1 = t.StartAuto(t.Remote(1, "Первая фраза."));
        t.ShortDelta(r1, "Индексы ускоряют");
        t.Cancel(r1, "superseded");
        string r2 = t.StartAuto(t.Remote(4, "Вторая фраза."));
        t.ShortDelta(r2, "Второй ответ.");
        t.Done(r2, "Второй ответ.");

        var item = Assert.Single(HistoryViewBuilder.Build(t.History.Entries));

        Assert.Equal("Прежний ответ (заменён уточнённым), не дописан", Assert.Single(item.Previous).Title);
    }

    [Theory]
    [InlineData("Готово.", true)]
    [InlineData("Правда?", true)]
    [InlineData("Да!", true)]
    [InlineData("Ну…", true)]
    [InlineData("Он сказал: «Хорошо.»", true)]
    [InlineData("Это (почти все.)", true)]
    [InlineData("Готово.  \n", true)]
    [InlineData("Индексы ускоряют", false)]
    [InlineData("Список:", false)]
    [InlineData("Вот пример,", false)]
    [InlineData("", false)]
    [InlineData("«", false)]
    public void Complete_sentence_detection(string text, bool expected)
    {
        Assert.Equal(expected, HistoryViewBuilder.EndsWithCompleteSentence(text));
    }

    [Fact]
    public void Previous_answer_is_dropped_when_the_server_session_changes()
    {
        var state = new SessionState();
        state.OnSessionEstablished(new HelloAck(1, "s_A", 0, "pcm16_mono_16000", 20, FakeSocket.Stage2Features, 700, 30, null));
        state.Apply(new TranscriptFinal("s_A", AudioChannel.Remote, "u1", "Первый вопрос.", 1_000_000, 2_000_000));
        state.Apply(new AnswerStarted("s_A", "r_1", "u1", "auto"));
        state.Apply(new AnswerDelta("s_A", "r_1", AnswerPart.Short, 0, "Старый ответ."));
        state.Apply(new AnswerDone("s_A", "r_1", "Старый ответ.", null, false, false));
        state.Apply(new AnswerStarted("s_A", "r_2", "u1", "auto"));          // новый ответ вытеснил старый
        Assert.Equal("r_1", state.Snapshot.PreviousAnswer?.RequestId);

        state.OnSessionEstablished(new HelloAck(1, "s_B", 0, "pcm16_mono_16000", 20, FakeSocket.Stage2Features, 700, 30, null));

        Assert.Null(state.Snapshot.PreviousAnswer);
        var view = PanelViewBuilder.Build(Controller(RunPhase.Running), state.Snapshot);
        Assert.DoesNotContain("Старый ответ.", view.AnswerText);
        Assert.False(view.AnswerIsRefreshing);
    }

    [Fact]
    public void Previous_answer_is_kept_on_reconnect_into_the_same_server_session()
    {
        var state = new SessionState();
        var ack = new HelloAck(1, "s_A", 0, "pcm16_mono_16000", 20, FakeSocket.Stage2Features, 700, 30, null);
        state.OnSessionEstablished(ack);
        state.Apply(new TranscriptFinal("s_A", AudioChannel.Remote, "u1", "Первый вопрос.", 1_000_000, 2_000_000));
        state.Apply(new AnswerStarted("s_A", "r_1", "u1", "auto"));
        state.Apply(new AnswerDelta("s_A", "r_1", AnswerPart.Short, 0, "Ответ."));
        state.Apply(new AnswerDone("s_A", "r_1", "Ответ.", null, false, false));
        state.Apply(new AnswerStarted("s_A", "r_2", "u1", "auto"));

        state.OnSessionEstablished(ack);                                      // тот же идентификатор: сессия продолжается

        Assert.Equal("r_1", state.Snapshot.PreviousAnswer?.RequestId);
    }

    // ---------- настройки окна ----------

    [Fact]
    public void Window_size_round_trips_through_settings_file()
    {
        using var dir = new TempDir();
        var store = new JsonSettingsStore(dir.File("settings.json"));
        var saved = new AppSettings { PanelLeft = 10, PanelTop = 20, PanelWidth = 480, PanelHeight = 640 };

        store.Save(saved);

        var loaded = store.Load();
        Assert.Equal(480, loaded.PanelWidth);
        Assert.Equal(640, loaded.PanelHeight);
    }

    [Fact]
    public void Settings_from_older_version_have_no_window_size()
    {
        using var dir = new TempDir();
        string path = dir.File("settings.json");
        File.WriteAllText(path, """{ "PanelLeft": 5, "PanelTop": 6 }""");

        var loaded = new JsonSettingsStore(path).Load();

        Assert.Null(loaded.PanelWidth);
        Assert.Null(loaded.PanelHeight);
        Assert.Equal(5, loaded.PanelLeft);
    }
}
