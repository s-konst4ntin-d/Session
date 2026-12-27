using Session.Client.Core.Assistant;
using Session.Client.Core.Protocol;
using Session.Client.Core.Session;
using Session.Client.Core.Transport;

namespace Session.Client.Tests;

/// <summary>Задача 10: что панель показывает при разных сочетаниях «Краткий текст» / «Подробности» / «Автоответ».</summary>
public class PanelOutputsTests
{
    private const string Sid = "s_A";

    private static readonly OutputSettings ShortOnly = new(ShortText: true, Details: false, AutoAnswer: true);
    private static readonly OutputSettings DetailsOnly = new(ShortText: false, Details: true, AutoAnswer: true);
    private static readonly OutputSettings Both = new(ShortText: true, Details: true, AutoAnswer: false);

    private static SessionState NewState(string[]? features = null)
    {
        var state = new SessionState();
        state.OnSessionEstablished(
            new HelloAck(1, Sid, 0, "pcm16_mono_16000", 20, features ?? FakeSocket.Stage2Features, 700, 30, null));
        return state;
    }

    private static PanelView View(SessionState state, OutputSettings? outputs, RunPhase phase = RunPhase.Running) =>
        PanelViewBuilder.Build(
            new ControllerSnapshot(phase, new SourceStatus(SourceHealth.Ok), new SourceStatus(SourceHealth.Ok), "Telegram", null),
            state.Snapshot,
            outputs);

    /// <summary>Готовый ответ с источниками и подробностями со ссылками (автоответ).</summary>
    private static SessionState ReadyWithDetails()
    {
        var state = NewState();
        state.Apply(new TranscriptFinal(Sid, AudioChannel.Remote, "u_remote_1", "Какая версия актуальна?", 1_000_000, 1_900_000));
        state.Apply(new AnswerStarted(Sid, "r_auto_00000001", "u_remote_1", "auto"));
        state.Apply(new AnswerDelta(Sid, "r_auto_00000001", AnswerPart.Short, 0, "Версия 17."));
        state.Apply(new SearchStatusMessage(Sid, "r_auto_00000001", SearchStatusKind.Started, "версия", null));
        state.Apply(new SourcesMessage(Sid, "r_auto_00000001",
        [
            new SourceItem("Официальный сайт PostgreSQL", "https://www.postgresql.org/", ""),
            new SourceItem("Новости", "http://example.com/news", ""),
        ]));
        state.Apply(new SearchStatusMessage(Sid, "r_auto_00000001", SearchStatusKind.Completed, null, null));
        const string details = "Вышла в 2024, см. [релиз](https://www.postgresql.org/about/news/) и далее.";
        state.Apply(new AnswerDelta(Sid, "r_auto_00000001", AnswerPart.Details, 0, details));
        state.Apply(new AnswerDone(Sid, "r_auto_00000001", "Версия 17.", details, true, false));
        return state;
    }

    // ---------- сочетания переключателей ----------

    [Fact]
    public void Short_only_shows_the_short_text_and_hides_details_sources_tags_and_search()
    {
        var view = View(ReadyWithDetails(), ShortOnly);

        Assert.Equal("Версия 17.", view.AnswerText);
        Assert.False(view.HasDetails);
        Assert.Equal("", view.DetailsText);
        Assert.Empty(view.Sources);
        Assert.Empty(view.AnswerTags);
        Assert.Equal("", view.SearchStatusText);
        Assert.False(view.CanRetrySearch);
        Assert.False(view.DetailsStartExpanded);
    }

    [Fact]
    public void Both_outputs_show_short_text_collapsible_details_sources_and_tags()
    {
        var view = View(ReadyWithDetails(), Both);

        Assert.Equal("Версия 17.", view.AnswerText);
        Assert.True(view.HasDetails);
        Assert.StartsWith("Вышла в 2024", view.DetailsText);
        Assert.False(view.DetailsStartExpanded);                      // сворачиваемый блок, свёрнут по умолчанию
        Assert.Equal(["1. Официальный сайт PostgreSQL", "2. Новости"], view.Sources.Select(s => s.Label).ToArray());
        Assert.Equal(new Uri("https://www.postgresql.org/"), view.Sources[0].Uri);
        Assert.Equal(["уточнено"], view.AnswerTags);
        Assert.Equal("На вопрос: Какая версия актуальна?", view.AnswerQuestionText);   // «На вопрос» и для автоответа
    }

    [Fact]
    public void Details_only_hides_the_short_text_and_expands_the_details_block()
    {
        var view = View(ReadyWithDetails(), DetailsOnly);

        Assert.Equal("", view.AnswerText);
        Assert.True(view.HasDetails);
        Assert.True(view.DetailsStartExpanded);
        Assert.Equal(2, view.Sources.Count);
    }

    [Fact]
    public void Details_only_falls_back_to_short_text_when_the_answer_has_no_details()
    {
        // Вопрос без фактов: поиска и подробностей нет — пользователь не остаётся без ответа.
        var state = NewState();
        state.BeginAnswerRequest("r_00000001");
        state.Apply(new AnswerStarted(Sid, "r_00000001", "u_remote_1", "hotkey"));
        state.Apply(new AnswerDone(Sid, "r_00000001", "Завтра.", null, false, false));

        Assert.Equal("Завтра.", View(state, DetailsOnly).AnswerText);
    }

    [Fact]
    public void Details_only_does_not_show_a_half_ready_short_text_while_the_answer_is_streaming()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_00000001");
        state.Apply(new AnswerStarted(Sid, "r_00000001", "u_remote_1", "hotkey"));

        var view = View(state, DetailsOnly);

        Assert.Equal("", view.AnswerText);
        Assert.Equal("Готовлю ответ…", view.AnswerStatusText);
    }

    [Fact]
    public void Details_only_keeps_showing_the_wait_until_the_first_details_even_with_short_text_already_received()
    {
        // «Краткий текст» выключили на ходу: уже накопленный краткий текст скрыт, но пустое поле без ожидания — нет.
        var state = NewState();
        state.BeginAnswerRequest("r_00000001");
        state.Apply(new AnswerStarted(Sid, "r_00000001", "u_remote_1", "hotkey"));
        state.Apply(new AnswerDelta(Sid, "r_00000001", AnswerPart.Short, 0, "Уже пришло."));

        var waiting = View(state, DetailsOnly);
        Assert.Equal("", waiting.AnswerText);
        Assert.Equal("Готовлю ответ…", waiting.AnswerStatusText);

        state.Apply(new AnswerDelta(Sid, "r_00000001", AnswerPart.Details, 0, "Первые подробности."));
        var detailed = View(state, DetailsOnly);
        Assert.Equal("", detailed.AnswerStatusText);
        Assert.Equal("Первые подробности.", detailed.DetailsText);

        // В режиме с коротким текстом ожидания нет: он уже показан.
        Assert.Equal("", View(state, Both).AnswerStatusText);
    }

    [Fact]
    public void Default_outputs_are_short_text_without_details()
    {
        var view = View(ReadyWithDetails(), null);

        Assert.Equal("Версия 17.", view.AnswerText);
        Assert.False(view.HasDetails);
        Assert.Empty(view.Sources);
    }

    [Fact]
    public void Both_text_outputs_disabled_are_treated_as_short_text()
    {
        var view = View(ReadyWithDetails(), new OutputSettings(false, false, true));

        Assert.Equal("Версия 17.", view.AnswerText);
        Assert.False(view.HasDetails);
    }

    // ---------- ссылки ----------

    [Fact]
    public void Details_links_become_segments_with_safe_addresses()
    {
        var view = View(ReadyWithDetails(), Both);

        var link = Assert.Single(view.DetailsSegments, s => s.Link is not null);
        Assert.Equal("релиз", link.Text);
        Assert.Equal(new Uri("https://www.postgresql.org/about/news/"), link.Link);
        Assert.Equal(view.DetailsText, string.Concat(view.DetailsSegments.Select(s => s.Link is null ? s.Text : $"[{s.Text}]({s.Link})")));
    }

    [Fact]
    public void Source_with_an_unsafe_address_is_not_shown_even_if_it_reached_the_state()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_00000001");
        state.Apply(new SourcesMessage(Sid, "r_00000001",
        [
            new SourceItem("Опасный", "javascript:alert(1)", ""),
            new SourceItem("Нормальный", "https://example.com/ok", ""),
        ]));

        var view = View(state, Both);

        var source = Assert.Single(view.Sources);
        Assert.Equal("1. Нормальный", source.Label);
    }

    [Fact]
    public void Long_source_titles_are_cut_in_the_label()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_00000001");
        state.Apply(new SourcesMessage(Sid, "r_00000001", [new SourceItem(new string('я', 200), "https://example.com/", "")]));

        string label = View(state, Both).Sources[0].Label;

        Assert.EndsWith("…", label);
        Assert.True(label.Length <= 70);
    }

    // ---------- состояние поиска ----------

    [Theory]
    [InlineData(SearchStatusKind.Started, "Ищу источники…")]
    [InlineData(SearchStatusKind.Failed, "Поиск не удался")]
    [InlineData(SearchStatusKind.Empty, "По запросу ничего не найдено")]
    [InlineData(SearchStatusKind.Completed, "Готовлю подробности…")]
    [InlineData(SearchStatusKind.Cancelled, "")]
    public void Search_status_text_follows_the_server_status_while_the_answer_streams(SearchStatusKind kind, string expected)
    {
        var state = NewState();
        state.BeginAnswerRequest("r_00000001");
        state.Apply(new AnswerStarted(Sid, "r_00000001", "u_remote_1", "hotkey"));
        state.Apply(new AnswerDelta(Sid, "r_00000001", AnswerPart.Short, 0, "Кратко."));

        state.Apply(new SearchStatusMessage(Sid, "r_00000001", kind, null, null));

        Assert.Equal(expected, View(state, Both).SearchStatusText);
    }

    [Fact]
    public void Hotkey_answer_with_details_on_shows_the_search_status_then_the_sources()
    {
        var state = NewState();
        state.Apply(new TranscriptFinal(Sid, AudioChannel.Remote, "u_remote_1", "Какой срок исковой давности?", 1_000_000, 2_000_000));
        state.BeginAnswerRequest("r_00000001");
        state.Apply(new AnswerStarted(Sid, "r_00000001", "u_remote_1", "hotkey"));
        state.Apply(new AnswerDelta(Sid, "r_00000001", AnswerPart.Short, 0, "Три года."));
        state.Apply(new SearchStatusMessage(Sid, "r_00000001", SearchStatusKind.Started, null, null));

        var searching = View(state, Both);
        Assert.Equal("Ищу источники…", searching.SearchStatusText);
        Assert.Empty(searching.Sources);

        state.Apply(new SourcesMessage(Sid, "r_00000001", [new SourceItem("Гражданский кодекс", "https://example.com/gk", "")]));
        state.Apply(new SearchStatusMessage(Sid, "r_00000001", SearchStatusKind.Completed, null, null));
        state.Apply(new AnswerDelta(Sid, "r_00000001", AnswerPart.Details, 0, "Общий срок — три года."));
        state.Apply(new AnswerDone(Sid, "r_00000001", "Три года.", "Общий срок — три года.", false, false));

        var done = View(state, Both);
        Assert.Equal("", done.SearchStatusText);
        Assert.Equal("1. Гражданский кодекс", Assert.Single(done.Sources).Label);
        Assert.Equal("Общий срок — три года.", done.DetailsText);
    }

    [Fact]
    public void Answer_without_search_shows_no_search_status_sources_or_details_even_with_details_on()
    {
        // needs_search=false: сервер не присылает ни search_status, ни sources, ни подробности.
        var state = NewState();
        state.Apply(new AnswerStarted(Sid, "r_auto_00000001", "u_remote_1", "auto"));
        state.Apply(new AnswerDelta(Sid, "r_auto_00000001", AnswerPart.Short, 0, "Завтра."));
        var streaming = View(state, Both);
        state.Apply(new AnswerDone(Sid, "r_auto_00000001", "Завтра.", null, false, false));
        var done = View(state, Both);

        foreach (var view in new[] { streaming, done })
        {
            Assert.Equal("", view.SearchStatusText);
            Assert.False(view.HasDetails);
            Assert.Empty(view.Sources);
            Assert.Empty(view.AnswerTags);
            Assert.False(view.CanRetrySearch);
        }
        Assert.Equal("Завтра.", done.AnswerText);
    }

    [Fact]
    public void Failed_search_is_a_warning_and_empty_search_is_neutral()
    {
        var failed = NewState();
        failed.BeginAnswerRequest("r_00000001");
        failed.Apply(new SearchStatusMessage(Sid, "r_00000001", SearchStatusKind.Failed, null, "Поиск временно недоступен"));
        var empty = NewState();
        empty.BeginAnswerRequest("r_00000001");
        empty.Apply(new SearchStatusMessage(Sid, "r_00000001", SearchStatusKind.Empty, null, null));

        Assert.Equal(Tone.Warning, View(failed, Both).SearchTone);
        Assert.Equal(Tone.Neutral, View(empty, Both).SearchTone);
    }

    [Fact]
    public void Search_state_is_hidden_when_details_are_off()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_00000001");
        state.Apply(new SearchStatusMessage(Sid, "r_00000001", SearchStatusKind.Started, null, null));

        Assert.Equal("", View(state, ShortOnly).SearchStatusText);
    }

    // ---------- «Повторить поиск» ----------

    private static SessionState ReadyWithFailedSearch(string[]? features = null)
    {
        var state = NewState(features);
        state.BeginAnswerRequest("r_00000001");
        state.Apply(new AnswerStarted(Sid, "r_00000001", "u_remote_1", "hotkey"));
        state.Apply(new SearchStatusMessage(Sid, "r_00000001", SearchStatusKind.Started, null, null));
        state.Apply(new SearchStatusMessage(Sid, "r_00000001", SearchStatusKind.Failed, null, "Поиск временно недоступен"));
        state.Apply(new AnswerDone(Sid, "r_00000001", "Кратко.", null, false, true));
        return state;
    }

    [Fact]
    public void Retry_button_is_offered_after_failed_search_with_details_on_and_search_supported()
    {
        var view = View(ReadyWithFailedSearch(), Both);

        Assert.True(view.CanRetrySearch);
        Assert.Equal(["без источников"], view.AnswerTags);
        Assert.Equal("Поиск не удался", view.SearchStatusText);
    }

    [Fact]
    public void Retry_button_requires_details_search_feature_and_a_running_session()
    {
        Assert.False(View(ReadyWithFailedSearch(), ShortOnly).CanRetrySearch);                           // подробности выключены
        Assert.False(View(ReadyWithFailedSearch(FakeSocket.Stage1Features), Both).CanRetrySearch);       // сервер без поиска
        Assert.False(View(ReadyWithFailedSearch(), Both, RunPhase.Stopped).CanRetrySearch);              // сессия остановлена
        Assert.True(View(ReadyWithFailedSearch(), Both, RunPhase.Paused).CanRetrySearch);                // пауза — можно
    }

    [Fact]
    public void Retry_button_is_hidden_while_a_retry_runs_and_after_it_succeeded()
    {
        var state = ReadyWithFailedSearch();
        state.TryBeginSearchRetry();
        Assert.False(View(state, Both).CanRetrySearch);
        Assert.Equal("Повторяю поиск…", View(state, Both).SearchStatusText);

        state.Apply(new SearchStatusMessage(Sid, "r_00000001", SearchStatusKind.Completed, null, null));
        state.Apply(new AnswerDone(Sid, "r_00000001", "Кратко.", "Нашлось.", false, false));

        Assert.False(View(state, Both).CanRetrySearch);
        Assert.Empty(View(state, Both).AnswerTags);
    }

    // ---------- пометки и сообщения об ответе ----------

    [Fact]
    public void Corrected_and_without_sources_tags_are_independent_of_each_other()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_00000001");
        state.Apply(new AnswerDone(Sid, "r_00000001", "Кратко.", "Подробно.", true, true));

        Assert.Equal(["уточнено", "без источников"], View(state, Both).AnswerTags);
    }

    [Fact]
    public void Cancelled_not_needed_is_silent_but_other_cancel_reasons_are_reported()
    {
        var notNeeded = NewState();
        notNeeded.Apply(new AnswerStarted(Sid, "r_auto_00000001", "u_remote_1", "auto"));
        notNeeded.Apply(new AnswerCancelled(Sid, "r_auto_00000001", "not_needed"));
        var stopped = NewState();
        stopped.BeginAnswerRequest("r_00000001");
        stopped.Apply(new AnswerCancelled(Sid, "r_00000001", "stop"));

        Assert.Equal("", View(notNeeded, Both).AnswerStatusText);
        Assert.Equal("Ответ отменён", View(stopped, Both).AnswerStatusText);
    }

    [Fact]
    public void Failed_answer_without_text_still_says_the_answer_failed()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_00000001");
        state.Apply(new ErrorMessage(Sid, "llm_timeout", "Модель не ответила вовремя", true, "r_00000001"));

        var view = View(state, Both);

        Assert.True(view.AnswerIsError);
        Assert.Equal("Не удалось получить ответ", view.AnswerStatusText);
    }

    [Fact]
    public void Answer_key_changes_with_each_new_answer()
    {
        var state = NewState();
        Assert.Equal("", View(state, Both).AnswerKey);

        state.BeginAnswerRequest("r_00000001");
        string first = View(state, Both).AnswerKey;
        state.BeginAnswerRequest("r_00000002");

        Assert.Equal("r_00000001", first);
        Assert.Equal("r_00000002", View(state, Both).AnswerKey);
    }
}
