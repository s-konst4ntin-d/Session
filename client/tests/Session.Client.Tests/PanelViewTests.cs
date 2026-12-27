using Session.Client.Core.Assistant;
using Session.Client.Core.Protocol;
using Session.Client.Core.Session;
using Session.Client.Core.Transport;

namespace Session.Client.Tests;

public class PanelViewTests
{
    private static ControllerSnapshot Controller(
        RunPhase phase = RunPhase.Running,
        SourceStatus? mic = null,
        SourceStatus? remote = null,
        string? notice = null) =>
        new(phase, mic ?? new SourceStatus(SourceHealth.Ok), remote ?? new SourceStatus(SourceHealth.Ok), "Telegram", notice);

    private static SessionSnapshot Session(
        IReadOnlyList<TranscriptEntry>? transcript = null,
        AnswerSnapshot? answer = null,
        ConnectionStatus? connection = null,
        AsrStatus? asr = null,
        ErrorInfo? error = null) =>
        new(transcript ?? [], answer, connection ?? new ConnectionStatus(ConnectionPhase.Connected), asr, null, error, 0);

    private static TranscriptEntry Entry(AudioChannel source, string text, bool final, ulong start = 0) =>
        new(1, $"u_{source}_{start}", source, text, final, start, start + 1000);

    private static AnswerSnapshot Answer(AnswerStatus status, string text = "", bool incomplete = false, string? reason = null) =>
        new("r_1", "u_1", text, null, status, reason, null, incomplete);

    [Fact]
    public void Initial_state_is_not_started_and_only_start_is_available()
    {
        var view = PanelViewBuilder.Build(ControllerSnapshot.Initial, null);

        Assert.Equal("Не запущено", view.ConnectionText);
        Assert.True(view.CanStart);
        Assert.False(view.CanPause);
        Assert.False(view.CanResume);
        Assert.False(view.CanStop);
        Assert.False(view.CanRequestAnswer);
        Assert.Empty(view.Warnings);
    }

    [Theory]
    [InlineData(RunPhase.Starting, false, false, false, true, false)]
    [InlineData(RunPhase.Running, false, true, false, true, true)]
    [InlineData(RunPhase.Paused, false, false, true, true, true)]
    [InlineData(RunPhase.Stopping, false, false, false, false, false)]
    [InlineData(RunPhase.Stopped, true, false, false, false, false)]
    public void Buttons_follow_phase(RunPhase phase, bool start, bool pause, bool resume, bool stop, bool answer)
    {
        var view = PanelViewBuilder.Build(Controller(phase), Session());

        Assert.Equal(start, view.CanStart);
        Assert.Equal(pause, view.CanPause);
        Assert.Equal(resume, view.CanResume);
        Assert.Equal(stop, view.CanStop);
        Assert.Equal(answer, view.CanRequestAnswer);
    }

    [Fact]
    public void Last_remote_utterance_is_shown_and_draft_is_flagged()
    {
        var transcript = new[]
        {
            Entry(AudioChannel.Remote, "Первая фраза.", true, 1),
            Entry(AudioChannel.Mic, "Моя реплика.", true, 2),
            Entry(AudioChannel.Remote, "Какой срок", false, 3),
        };

        var view = PanelViewBuilder.Build(Controller(), Session(transcript));

        Assert.Equal("Какой срок", view.RemoteText);
        Assert.True(view.RemoteIsDraft);
    }

    [Fact]
    public void Own_utterances_are_never_shown_as_remote_line()
    {
        var view = PanelViewBuilder.Build(Controller(), Session([Entry(AudioChannel.Mic, "Только я.", true)]));

        Assert.Equal("", view.RemoteText);
        Assert.False(view.RemoteIsDraft);
    }

    [Fact]
    public void Streaming_answer_text_is_shown_and_requested_answer_has_status()
    {
        var streaming = PanelViewBuilder.Build(Controller(), Session(answer: Answer(AnswerStatus.Streaming, "Ответ готовим")));
        Assert.Equal("Ответ готовим", streaming.AnswerText);
        Assert.Equal("", streaming.AnswerStatusText);

        var requested = PanelViewBuilder.Build(Controller(), Session(answer: Answer(AnswerStatus.Requested)));
        Assert.Equal("Готовлю ответ…", requested.AnswerStatusText);
    }

    [Fact]
    public void Failed_answer_is_an_error_and_superseded_cancel_is_silent()
    {
        var failed = PanelViewBuilder.Build(Controller(), Session(answer: Answer(AnswerStatus.Failed)));
        Assert.True(failed.AnswerIsError);
        Assert.Contains("Не удалось", failed.AnswerStatusText);

        var superseded = PanelViewBuilder.Build(Controller(), Session(answer: Answer(AnswerStatus.Cancelled, reason: "superseded")));
        Assert.Equal("", superseded.AnswerStatusText);
        Assert.False(superseded.AnswerIsError);
    }

    [Fact]
    public void Answer_with_dropped_delta_says_text_will_be_completed()
    {
        var view = PanelViewBuilder.Build(Controller(), Session(answer: Answer(AnswerStatus.Streaming, "Ответ", incomplete: true)));

        Assert.Contains("дополнен", view.AnswerStatusText);
    }

    [Fact]
    public void Reconnecting_is_a_warning_with_attempt_and_delay()
    {
        var connection = new ConnectionStatus(ConnectionPhase.Reconnecting, "разрыв", 3, TimeSpan.FromSeconds(4));

        var view = PanelViewBuilder.Build(Controller(), Session(connection: connection));

        Assert.Equal(Tone.Warning, view.ConnectionTone);
        Assert.Contains("3", view.ConnectionText);
        Assert.Contains("4 с", view.ConnectionText);
    }

    [Fact]
    public void Connected_is_good_and_connecting_is_neutral()
    {
        Assert.Equal(Tone.Good, PanelViewBuilder.Build(Controller(), Session()).ConnectionTone);
        var connecting = Session(connection: new ConnectionStatus(ConnectionPhase.Connecting));
        Assert.Equal(Tone.Neutral, PanelViewBuilder.Build(Controller(), connecting).ConnectionTone);
    }

    [Theory]
    [InlineData(AsrStatus.Ready, Tone.Good)]
    [InlineData(AsrStatus.Starting, Tone.Neutral)]
    [InlineData(AsrStatus.Degraded, Tone.Warning)]
    [InlineData(AsrStatus.Unavailable, Tone.Bad)]
    public void Asr_status_has_matching_tone(AsrStatus status, Tone tone)
    {
        var view = PanelViewBuilder.Build(Controller(), Session(asr: status));

        Assert.Equal(tone, view.AsrTone);
    }

    [Fact]
    public void Lost_sources_and_notice_become_warnings()
    {
        var controller = Controller(
            mic: new SourceStatus(SourceHealth.Lost, "Микрофон отключён."),
            remote: new SourceStatus(SourceHealth.WaitingForProcess, "Приложение закрыто."),
            notice: "Токен не задан.");

        var view = PanelViewBuilder.Build(controller, Session());

        Assert.Equal(["Токен не задан.", "Микрофон отключён.", "Приложение закрыто."], view.Warnings);
    }

    [Theory]
    [InlineData("chrome", RunPhase.Running, true)]
    [InlineData("msedge", RunPhase.Paused, true)]
    [InlineData("Telegram", RunPhase.Running, false)]
    [InlineData("chrome", RunPhase.Stopped, false)]
    public void Browser_selection_shows_all_tabs_warning_only_while_active(string app, RunPhase phase, bool expected)
    {
        var controller = Controller(phase) with { RemoteName = app };

        var view = PanelViewBuilder.Build(controller, Session());

        Assert.Equal(expected, view.Warnings.Any(w => w.Contains("всех его вкладок")));
    }

    [Fact]
    public void Server_error_is_shown_while_running_but_hidden_after_stop()
    {
        var error = new ErrorInfo("asr_unavailable", "Распознаватель недоступен", true, null);

        var running = PanelViewBuilder.Build(Controller(), Session(error: error));
        Assert.Contains("Распознаватель недоступен", running.Warnings);

        var stopped = PanelViewBuilder.Build(Controller(RunPhase.Stopped), Session(error: error));
        Assert.DoesNotContain("Распознаватель недоступен", stopped.Warnings);
    }

    [Theory]
    [InlineData(ConnectionPhase.AuthFailed, "Токен")]
    [InlineData(ConnectionPhase.Failed, "Ошибка соединения")]
    public void Fatal_connection_outcome_stays_visible_after_the_session_stopped(ConnectionPhase phase, string expected)
    {
        var session = Session(connection: new ConnectionStatus(phase, "версия"));

        var view = PanelViewBuilder.Build(Controller(RunPhase.Stopped), session);

        Assert.Equal(Tone.Bad, view.ConnectionTone);
        Assert.Contains(expected, view.ConnectionText);
    }

    [Fact]
    public void Normal_stop_shows_stopped_not_an_error()
    {
        var session = Session(connection: new ConnectionStatus(ConnectionPhase.Stopped, "Остановлено"));

        var view = PanelViewBuilder.Build(Controller(RunPhase.Stopped), session);

        Assert.Equal("Остановлено", view.ConnectionText);
        Assert.Equal(Tone.Neutral, view.ConnectionTone);
    }
}
