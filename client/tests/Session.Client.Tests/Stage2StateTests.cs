using Session.Client.Core.Assistant;
using Session.Client.Core.Protocol;
using Session.Client.Core.Session;

namespace Session.Client.Tests;

/// <summary>
/// Задача 10: последовательности событий этапа 2 в <see cref="SessionState"/>: автоответ, подробности и
/// источники, вытеснение, горячая клавиша поверх автоответа, <c>not_needed</c>, сбой/пустая выдача и повтор поиска.
/// </summary>
public class Stage2StateTests
{
    private const string Sid = "s_A";

    private static SessionState NewState(string sessionId = Sid)
    {
        var state = new SessionState();
        state.OnSessionEstablished(Ack(sessionId));
        return state;
    }

    private static HelloAck Ack(string sessionId) =>
        new(1, sessionId, 0, "pcm16_mono_16000", 20, FakeSocket.Stage2Features, 700, 30, null);

    private static AnswerSnapshot Answer(SessionState state) => state.Snapshot.Answer!;

    private static void Final(SessionState state, string id, string text, ulong start = 1_000_000) =>
        state.Apply(new TranscriptFinal(Sid, AudioChannel.Remote, id, text, start, start + 900_000));

    private static void Started(SessionState state, string rid, string uid, string trigger) =>
        state.Apply(new AnswerStarted(Sid, rid, uid, trigger));

    private static void Short(SessionState state, string rid, long seq, string text) =>
        state.Apply(new AnswerDelta(Sid, rid, AnswerPart.Short, seq, text));

    private static void Details(SessionState state, string rid, long seq, string text) =>
        state.Apply(new AnswerDelta(Sid, rid, AnswerPart.Details, seq, text));

    private static void Search(SessionState state, string rid, SearchStatusKind kind, string? message = null) =>
        state.Apply(new SearchStatusMessage(Sid, rid, kind, null, message));

    private static void Sources(SessionState state, string rid, params string[] urls) =>
        state.Apply(new SourcesMessage(Sid, rid, urls.Select((u, i) => new SourceItem($"Источник {i + 1}", u, "")).ToArray()));

    private static void Done(SessionState state, string rid, string shortText, string? details = null, bool corrected = false, bool without = false) =>
        state.Apply(new AnswerDone(Sid, rid, shortText, details, corrected, without));

    private static PanelView View(SessionState state, OutputSettings? outputs = null) =>
        PanelViewBuilder.Build(
            new ControllerSnapshot(RunPhase.Running, new SourceStatus(SourceHealth.Ok), new SourceStatus(SourceHealth.Ok), "Telegram", null),
            state.Snapshot,
            outputs ?? new OutputSettings(true, true, true));

    /// <summary>Готовый ответ по горячей клавише с неудавшимся поиском: основа для сценариев повтора.</summary>
    private static SessionState StateWithFailedSearch(string rid = "r_00000001")
    {
        var state = NewState();
        state.BeginAnswerRequest(rid);
        Started(state, rid, "u_remote_1", "hotkey");
        Short(state, rid, 0, "Кратко.");
        Search(state, rid, SearchStatusKind.Started);
        Search(state, rid, SearchStatusKind.Failed, "Поиск временно недоступен");
        Done(state, rid, "Кратко.", without: true);
        return state;
    }

    private static SessionState StateWithEmptySearchAndDetails(string rid = "r_00000001")
    {
        var state = NewState();
        state.BeginAnswerRequest(rid);
        Started(state, rid, "u_remote_1", "hotkey");
        Short(state, rid, 0, "Кратко.");
        Search(state, rid, SearchStatusKind.Started);
        Sources(state, rid);
        Search(state, rid, SearchStatusKind.Empty);
        Details(state, rid, 0, "Старые подробности без источников.");
        Done(state, rid, "Кратко.", "Старые подробности без источников.");
        return state;
    }

    // ---------- автоответ: полная последовательность ----------

    [Fact]
    public void Auto_answer_walks_short_search_sources_details_and_done()
    {
        var state = NewState();
        Final(state, "u_remote_1", "Какая версия PostgreSQL сейчас актуальна?");

        Started(state, "r_auto_00000001", "u_remote_1", "auto");
        var started = Answer(state);
        Assert.Equal("auto", started.Trigger);
        Assert.Equal(AnswerStatus.Streaming, started.Status);

        Short(state, "r_auto_00000001", 0, "Сейчас ");
        Short(state, "r_auto_00000001", 1, "актуальна 17.");
        Search(state, "r_auto_00000001", SearchStatusKind.Started);
        Assert.Equal(SearchPhase.Searching, Answer(state).Search);

        Sources(state, "r_auto_00000001", "https://postgresql.org/", "https://example.com/news");
        Search(state, "r_auto_00000001", SearchStatusKind.Completed);
        Details(state, "r_auto_00000001", 0, "Версия 17 вышла ");
        Details(state, "r_auto_00000001", 1, "в сентябре 2024.");
        var streaming = Answer(state);
        Assert.Equal("Сейчас актуальна 17.", streaming.Text);
        Assert.Equal("Версия 17 вышла в сентябре 2024.", streaming.Details);
        Assert.Equal(2, streaming.Sources.Count);

        Done(state, "r_auto_00000001", "Сейчас актуальна 17.", "Версия 17 вышла в сентябре 2024.", corrected: true);
        var done = Answer(state);
        Assert.Equal(AnswerStatus.Done, done.Status);
        Assert.Equal(SearchPhase.Completed, done.Search);
        Assert.True(done.Corrected);
        Assert.False(done.WithoutSources);
        Assert.Equal("Версия 17 вышла в сентябре 2024.", done.Details);
        Assert.Equal("На вопрос: Какая версия PostgreSQL сейчас актуальна?", View(state).AnswerQuestionText);
    }

    // ---------- вытеснение автоответа новым финалом той же группы ----------

    [Fact]
    public void New_final_of_the_same_group_supersedes_auto_answer_and_drops_its_late_events()
    {
        var state = NewState();
        Started(state, "r_auto_00000001", "u_remote_1", "auto");
        Short(state, "r_auto_00000001", 0, "Старый ответ ");
        Search(state, "r_auto_00000001", SearchStatusKind.Started);

        // Сервер: сначала отмена старого (и его поиска), затем старт нового.
        Search(state, "r_auto_00000001", SearchStatusKind.Cancelled);
        state.Apply(new AnswerCancelled(Sid, "r_auto_00000001", "superseded"));
        Assert.Equal(AnswerStatus.Cancelled, Answer(state).Status);
        Assert.Equal("", View(state).AnswerStatusText);                       // вытеснение — не «Ответ отменён»

        Started(state, "r_auto_00000002", "u_remote_2", "auto");
        Short(state, "r_auto_00000001", 1, "поздняя дельта");
        Sources(state, "r_auto_00000001", "https://old.example/");
        Search(state, "r_auto_00000001", SearchStatusKind.Completed);
        Details(state, "r_auto_00000001", 0, "старые подробности");
        Done(state, "r_auto_00000001", "Старый ответ целиком.");
        Short(state, "r_auto_00000002", 0, "Полный ответ на весь вопрос.");

        var answer = Answer(state);
        Assert.Equal("r_auto_00000002", answer.RequestId);
        Assert.Equal("Полный ответ на весь вопрос.", answer.Text);
        Assert.Empty(answer.Sources);
        Assert.Null(answer.Details);
        Assert.Equal(SearchPhase.None, answer.Search);
        Assert.Equal(AnswerStatus.Streaming, answer.Status);
    }

    [Fact]
    public void Not_needed_after_a_superseded_auto_answer_brings_back_the_original_ready_answer_not_the_fragment()
    {
        // Готовый ответ A → автоответ №1 (вытеснен) → автоответ №2 (не нужен): возвращается A, не обрывок №1.
        var state = NewState();
        state.BeginAnswerRequest("r_00000001");
        Done(state, "r_00000001", "Ручной.");
        Started(state, "r_auto_00000001", "u_remote_1", "auto");
        Short(state, "r_auto_00000001", 0, "Частично");
        state.Apply(new AnswerCancelled(Sid, "r_auto_00000001", "superseded"));
        Started(state, "r_auto_00000002", "u_remote_2", "auto");

        state.Apply(new AnswerCancelled(Sid, "r_auto_00000002", "not_needed"));

        var answer = Answer(state);
        Assert.Equal("r_00000001", answer.RequestId);
        Assert.Equal("Ручной.", answer.Text);
        Assert.Equal(AnswerStatus.Done, answer.Status);
        Assert.Equal("", View(state).AnswerStatusText);
    }

    [Fact]
    public void Chain_of_three_auto_answers_ending_with_not_needed_brings_back_the_original_ready_answer()
    {
        var state = StateWithEmptySearchAndDetails("r_00000001");
        var original = Answer(state);

        // r1 вытеснен r2 (оба с обрывками), r2 вытеснен r3, r3 не нужен.
        Started(state, "r_auto_00000001", "u_remote_2", "auto");
        Short(state, "r_auto_00000001", 0, "Обрывок 1");
        state.Apply(new AnswerCancelled(Sid, "r_auto_00000001", "superseded"));
        Started(state, "r_auto_00000002", "u_remote_3", "auto");
        Short(state, "r_auto_00000002", 0, "Обрывок 2");
        state.Apply(new AnswerCancelled(Sid, "r_auto_00000002", "superseded"));
        Started(state, "r_auto_00000003", "u_remote_4", "auto");
        Assert.Equal("r_auto_00000003", Answer(state).RequestId);

        state.Apply(new AnswerCancelled(Sid, "r_auto_00000003", "not_needed"));

        Assert.Equal(original, Answer(state));                       // тот же готовый ответ, целиком
        Assert.Equal("Кратко.", View(state).AnswerText);
        Assert.Equal("Старые подробности без источников.", Answer(state).Details);
    }

    [Fact]
    public void Auto_answer_started_without_the_preceding_cancel_still_keeps_the_original_ready_answer()
    {
        // Отмена предыдущего автоответа могла не дойти до клиента раньше нового старта.
        var state = NewState();
        state.BeginAnswerRequest("r_00000001");
        Done(state, "r_00000001", "Ручной.");
        Started(state, "r_auto_00000001", "u_remote_1", "auto");
        Short(state, "r_auto_00000001", 0, "Обрывок");
        Started(state, "r_auto_00000002", "u_remote_2", "auto");

        state.Apply(new AnswerCancelled(Sid, "r_auto_00000002", "not_needed"));

        Assert.Equal("Ручной.", Answer(state).Text);
        Assert.Equal(AnswerStatus.Done, Answer(state).Status);
    }

    [Fact]
    public void Auto_answer_that_finished_becomes_the_new_answer_to_restore_in_the_next_chain()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_00000001");
        Done(state, "r_00000001", "Старый ручной.");
        Started(state, "r_auto_00000001", "u_remote_1", "auto");
        Short(state, "r_auto_00000001", 0, "Авто 1.");
        Done(state, "r_auto_00000001", "Авто 1.");

        Started(state, "r_auto_00000002", "u_remote_2", "auto");
        state.Apply(new AnswerCancelled(Sid, "r_auto_00000002", "not_needed"));

        Assert.Equal("r_auto_00000001", Answer(state).RequestId);       // вернулся последний готовый, не самый первый
        Assert.Equal("Авто 1.", Answer(state).Text);
    }

    [Fact]
    public void Chain_after_a_stopped_auto_answer_does_not_bring_back_an_older_answer()
    {
        // Автоответ отменён не вытеснением (остановка): цепочка прервана, к старому ответу не возвращаемся.
        var state = NewState();
        state.BeginAnswerRequest("r_00000001");
        Done(state, "r_00000001", "Ручной.");
        Started(state, "r_auto_00000001", "u_remote_1", "auto");
        state.Apply(new AnswerCancelled(Sid, "r_auto_00000001", "stop"));
        Started(state, "r_auto_00000002", "u_remote_2", "auto");

        state.Apply(new AnswerCancelled(Sid, "r_auto_00000002", "not_needed"));

        Assert.Equal(AnswerStatus.Cancelled, Answer(state).Status);
        Assert.Equal("", Answer(state).Text);
    }

    [Fact]
    public void Disabling_auto_answer_mid_generation_marks_the_fragment_and_ignores_late_events()
    {
        var state = NewState();
        Started(state, "r_auto_00000001", "u_remote_1", "auto");
        Short(state, "r_auto_00000001", 0, "Обрывок");

        state.CancelActiveAutoAnswer();
        Short(state, "r_auto_00000001", 1, " поздно");                                   // дельта ещё летела
        state.Apply(new AnswerCancelled(Sid, "r_auto_00000001", "superseded"));          // отмена сервером после set_outputs

        var view = View(state);
        Assert.Equal(AnswerStatus.Cancelled, Answer(state).Status);
        Assert.Equal("Обрывок", view.AnswerText);
        Assert.Equal("Автоответ выключен, ответ прерван", view.AnswerStatusText);
    }

    [Fact]
    public void Disabling_auto_answer_before_any_text_leaves_no_trace_and_does_not_touch_other_answers()
    {
        var empty = NewState();
        Started(empty, "r_auto_00000001", "u_remote_1", "auto");
        empty.CancelActiveAutoAnswer();
        Assert.Equal("", View(empty).AnswerStatusText);
        Assert.Equal("", View(empty).AnswerQuestionText);

        var hotkey = NewState();
        hotkey.BeginAnswerRequest("r_00000001");
        Short(hotkey, "r_00000001", 0, "Мой ответ");
        hotkey.CancelActiveAutoAnswer();                                              // клавиша от автоответа не зависит
        Assert.Equal(AnswerStatus.Streaming, Answer(hotkey).Status);

        var done = NewState();
        done.BeginAnswerRequest("r_00000001");
        Done(done, "r_00000001", "Готов.");
        done.CancelActiveAutoAnswer();
        Assert.Equal(AnswerStatus.Done, Answer(done).Status);
    }

    // ---------- горячая клавиша поверх автоответа ----------

    [Fact]
    public void Hotkey_over_a_streaming_auto_answer_replaces_it_and_ignores_the_late_auto_events()
    {
        var state = NewState();
        Started(state, "r_auto_00000001", "u_remote_1", "auto");
        Short(state, "r_auto_00000001", 0, "Автоответ ");

        state.BeginAnswerRequest("r_00000001");
        Short(state, "r_auto_00000001", 1, "дальше");                              // дельта ещё летела
        state.Apply(new AnswerCancelled(Sid, "r_auto_00000001", "superseded"));      // отмена автоответа сервером
        Assert.Equal("r_00000001", Answer(state).RequestId);
        Assert.Equal(AnswerStatus.Requested, Answer(state).Status);

        Started(state, "r_00000001", "u_remote_1", "hotkey");
        Short(state, "r_00000001", 0, "Ответ на клавишу.");
        Done(state, "r_00000001", "Ответ на клавишу.");

        var answer = Answer(state);
        Assert.Equal("r_00000001", answer.RequestId);
        Assert.Equal("Ответ на клавишу.", answer.Text);
        Assert.Equal(AnswerStatus.Done, answer.Status);
        Assert.Equal("hotkey", answer.Trigger);
    }

    [Fact]
    public void Auto_answer_started_by_the_server_before_it_saw_the_hotkey_does_not_replace_the_pending_request()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_00000001");                                     // нажатие: запрос отправлен

        // Автоответ был начат сервером раньше, чем пришёл запрос клавиши: его события доходят уже после нажатия.
        Started(state, "r_auto_00000001", "u_remote_1", "auto");
        Short(state, "r_auto_00000001", 0, "Автоответ");
        state.Apply(new AnswerCancelled(Sid, "r_auto_00000001", "superseded"));
        Assert.Equal("r_00000001", Answer(state).RequestId);
        Assert.Equal(AnswerStatus.Requested, Answer(state).Status);
        Assert.Equal("", Answer(state).Text);

        Started(state, "r_00000001", "u_remote_1", "hotkey");
        Short(state, "r_00000001", 0, "Ответ.");

        Assert.Equal("r_00000001", Answer(state).RequestId);
        Assert.Equal("Ответ.", Answer(state).Text);
    }

    [Fact]
    public void Auto_answer_does_not_replace_a_streaming_hotkey_answer()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_00000001");
        Started(state, "r_00000001", "u_remote_1", "hotkey");
        Short(state, "r_00000001", 0, "Мой ответ ");

        Started(state, "r_auto_00000001", "u_remote_2", "auto");
        Short(state, "r_auto_00000001", 0, "Чужой");

        Assert.Equal("r_00000001", Answer(state).RequestId);
        Assert.Equal("Мой ответ ", Answer(state).Text);
    }

    [Fact]
    public void Auto_answer_may_replace_a_finished_hotkey_answer()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_00000001");
        Done(state, "r_00000001", "Ручной.");

        Started(state, "r_auto_00000001", "u_remote_5", "auto");

        Assert.Equal("r_auto_00000001", Answer(state).RequestId);
    }

    // ---------- not_needed ----------

    [Fact]
    public void Not_needed_without_previous_answer_shows_nothing_and_is_not_an_error()
    {
        var state = NewState();
        Final(state, "u_remote_1", "Ага, понятно.");
        Started(state, "r_auto_00000001", "u_remote_1", "auto");
        Assert.Equal("Готовлю ответ…", View(state).AnswerStatusText);

        state.Apply(new AnswerCancelled(Sid, "r_auto_00000001", "not_needed"));

        var view = View(state);
        Assert.Equal(AnswerStatus.Cancelled, Answer(state).Status);
        Assert.Equal("", view.AnswerText);
        Assert.Equal("", view.AnswerStatusText);          // не «Ответ отменён»
        Assert.False(view.AnswerIsError);
        Assert.Equal("", view.AnswerQuestionText);        // и подпись «На вопрос» не остаётся одна
        Assert.Null(state.Snapshot.LastError);
    }

    [Fact]
    public void Not_needed_brings_back_the_previous_ready_answer_with_its_details_and_sources()
    {
        var state = StateWithEmptySearchAndDetails("r_00000001");
        Final(state, "u_remote_1", "Первый вопрос.");
        Started(state, "r_auto_00000001", "u_remote_2", "auto");
        Assert.Equal("r_auto_00000001", Answer(state).RequestId);

        state.Apply(new AnswerCancelled(Sid, "r_auto_00000001", "not_needed"));

        var answer = Answer(state);
        Assert.Equal("r_00000001", answer.RequestId);
        Assert.Equal(AnswerStatus.Done, answer.Status);
        Assert.Equal("Кратко.", answer.Text);
        Assert.Equal("Старые подробности без источников.", answer.Details);
        Assert.Equal("", View(state).AnswerStatusText);
        Assert.True(answer.CanRetrySearch);               // прежний ответ полностью восстановлен
    }

    [Fact]
    public void Not_needed_of_an_old_request_does_not_touch_the_current_answer()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_00000001");
        Short(state, "r_00000001", 0, "Текущий");

        state.Apply(new AnswerCancelled(Sid, "r_auto_00000009", "not_needed"));

        Assert.Equal("Текущий", Answer(state).Text);
        Assert.Equal(AnswerStatus.Streaming, Answer(state).Status);
    }

    // ---------- сбой и пустая выдача ----------

    [Fact]
    public void Search_failure_marks_without_sources_and_does_not_fail_the_short_answer()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_00000001");
        Started(state, "r_00000001", "u_remote_1", "hotkey");
        Short(state, "r_00000001", 0, "Кратко.");
        Search(state, "r_00000001", SearchStatusKind.Started);

        Search(state, "r_00000001", SearchStatusKind.Failed, "Поиск временно недоступен");
        state.Apply(new ErrorMessage(Sid, "search_unavailable", "Поиск временно недоступен", true, "r_00000001"));

        var duringFailure = Answer(state);
        Assert.Equal(AnswerStatus.Streaming, duringFailure.Status);
        Assert.Equal(SearchPhase.Failed, duringFailure.Search);
        Assert.True(duringFailure.WithoutSources);
        Assert.Equal("Кратко.", duringFailure.Text);
        Assert.Null(state.Snapshot.LastError);            // сбой поиска — не общая ошибка

        Done(state, "r_00000001", "Кратко.", without: true);
        var done = Answer(state);
        Assert.Equal(AnswerStatus.Done, done.Status);
        Assert.True(done.WithoutSources);
        Assert.True(done.CanRetrySearch);
        Assert.Equal(["без источников"], View(state).AnswerTags);
        Assert.Equal("Поиск не удался", View(state).SearchStatusText);
        Assert.True(View(state).CanRetrySearch);
    }

    [Fact]
    public void Empty_search_is_stated_explicitly_but_is_not_without_sources()
    {
        var state = StateWithEmptySearchAndDetails();

        var answer = Answer(state);
        var view = View(state);
        Assert.Equal(SearchPhase.Empty, answer.Search);
        Assert.False(answer.WithoutSources);
        Assert.Empty(answer.Sources);
        Assert.Equal("По запросу ничего не найдено", view.SearchStatusText);
        Assert.Empty(view.AnswerTags);
        Assert.True(view.CanRetrySearch);
    }

    [Fact]
    public void Error_in_details_keeps_the_short_text_and_the_following_done_completes_the_answer()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_00000001");
        Started(state, "r_00000001", "u_remote_1", "hotkey");
        Short(state, "r_00000001", 0, "Кратко.");

        state.Apply(new ErrorMessage(Sid, "llm_timeout", "Модель не ответила вовремя", true, "r_00000001"));
        Assert.Equal(AnswerStatus.Failed, Answer(state).Status);
        Assert.Equal("Ответ получен не полностью", View(state).AnswerStatusText);

        Done(state, "r_00000001", "Кратко.");

        Assert.Equal(AnswerStatus.Done, Answer(state).Status);
        Assert.Null(Answer(state).ErrorCode);
        Assert.Equal("", View(state).AnswerStatusText);
    }

    [Fact]
    public void Done_after_a_send_failure_is_ignored()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_00000001");
        state.FailAnswerRequest("r_00000001", "Нет соединения");

        Done(state, "r_00000001", "Не должно появиться.");

        Assert.Equal(AnswerStatus.Failed, Answer(state).Status);
        Assert.Equal("", Answer(state).Text);
    }

    // ---------- повтор поиска ----------

    [Fact]
    public void Retry_search_replaces_details_sources_and_flags_with_the_final_done()
    {
        var state = StateWithFailedSearch();
        Assert.Equal("r_00000001", state.TryBeginSearchRetry());

        var retrying = Answer(state);
        Assert.True(retrying.RetryingSearch);
        Assert.Equal(SearchPhase.Searching, retrying.Search);
        Assert.Equal(AnswerStatus.Done, retrying.Status);
        Assert.Equal("Повторяю поиск…", View(state).SearchStatusText);
        Assert.False(View(state).CanRetrySearch);            // пока повтор идёт, кнопки нет

        Search(state, "r_00000001", SearchStatusKind.Started);
        Sources(state, "r_00000001", "https://example.com/a");
        Search(state, "r_00000001", SearchStatusKind.Completed);
        Assert.False(Answer(state).WithoutSources);
        Details(state, "r_00000001", 0, "Нашлось: ");
        Details(state, "r_00000001", 1, "17 версия.");
        Assert.Equal("Нашлось: 17 версия.", Answer(state).Details);
        Assert.Equal(AnswerStatus.Done, Answer(state).Status);       // готовый ответ не «оживает»
        Done(state, "r_00000001", "Кратко.", "Нашлось: 17 версия.", corrected: true, without: false);

        var done = Answer(state);
        Assert.False(done.RetryingSearch);
        Assert.Equal("Кратко.", done.Text);                           // краткий ответ не пересоздаётся
        Assert.Equal("Нашлось: 17 версия.", done.Details);
        Assert.Single(done.Sources);
        Assert.True(done.Corrected);
        Assert.False(done.WithoutSources);
        Assert.Equal(SearchPhase.Completed, done.Search);
        Assert.False(done.CanRetrySearch);
        Assert.Equal(["уточнено"], View(state).AnswerTags);
    }

    [Fact]
    public void Retry_after_empty_search_shows_new_details_instead_of_old_ones()
    {
        var state = StateWithEmptySearchAndDetails();
        state.TryBeginSearchRetry();
        Assert.Equal("Старые подробности без источников.", Answer(state).Details);   // до первых новых остаются прежние

        Search(state, "r_00000001", SearchStatusKind.Started);
        Details(state, "r_00000001", 0, "Новые ");
        Assert.Equal("Новые ", Answer(state).Details);
        Details(state, "r_00000001", 1, "подробности.");
        Done(state, "r_00000001", "Кратко.", "Новые подробности.");

        Assert.Equal("Новые подробности.", Answer(state).Details);
    }

    [Fact]
    public void Retry_that_fails_again_removes_the_old_details_via_done_without_them()
    {
        var state = StateWithEmptySearchAndDetails();
        state.TryBeginSearchRetry();
        Search(state, "r_00000001", SearchStatusKind.Started);
        Search(state, "r_00000001", SearchStatusKind.Failed, "Поиск временно недоступен");
        state.Apply(new ErrorMessage(Sid, "search_unavailable", "Поиск временно недоступен", true, "r_00000001"));

        Done(state, "r_00000001", "Кратко.", without: true);

        var answer = Answer(state);
        Assert.Null(answer.Details);
        Assert.True(answer.WithoutSources);
        Assert.Equal(SearchPhase.Failed, answer.Search);
        Assert.True(answer.CanRetrySearch);                           // можно повторить ещё раз
        Assert.Null(state.Snapshot.LastError);
    }

    [Fact]
    public void Retry_is_possible_only_for_a_ready_answer_with_failed_or_empty_search()
    {
        // нет ответа
        Assert.Null(NewState().TryBeginSearchRetry());

        // ответ ещё в процессе
        var active = NewState();
        active.BeginAnswerRequest("r_00000001");
        Search(active, "r_00000001", SearchStatusKind.Failed);
        Assert.Null(active.TryBeginSearchRetry());
        Assert.False(Answer(active).RetryingSearch);

        // поиск завершился успешно
        var completed = NewState();
        completed.BeginAnswerRequest("r_00000001");
        Search(completed, "r_00000001", SearchStatusKind.Completed);
        Done(completed, "r_00000001", "Кратко.", "Подробно.");
        Assert.Null(completed.TryBeginSearchRetry());

        // поиск не запускался
        var noSearch = NewState();
        noSearch.BeginAnswerRequest("r_00000001");
        Done(noSearch, "r_00000001", "Кратко.");
        Assert.Null(noSearch.TryBeginSearchRetry());

        // ответ отменён
        var cancelled = StateWithFailedSearch();
        cancelled.BeginAnswerRequest("r_00000002");
        cancelled.Apply(new AnswerCancelled(Sid, "r_00000002", "stop"));
        Assert.Null(cancelled.TryBeginSearchRetry());

        // ответ закончился ошибкой
        var failed = NewState();
        failed.BeginAnswerRequest("r_00000001");
        failed.Apply(new ErrorMessage(Sid, "llm_timeout", "Модель не ответила вовремя", true, "r_00000001"));
        Assert.Null(failed.TryBeginSearchRetry());
    }

    [Fact]
    public void Second_retry_request_while_the_first_is_running_is_refused()
    {
        var state = StateWithFailedSearch();

        Assert.NotNull(state.TryBeginSearchRetry());
        Assert.Null(state.TryBeginSearchRetry());
    }

    [Fact]
    public void Cancelled_retry_restores_original_details_sources_and_flags_and_drops_the_partial_repeat()
    {
        var state = StateWithEmptySearchAndDetails();
        var before = Answer(state);
        state.TryBeginSearchRetry();
        Search(state, "r_00000001", SearchStatusKind.Started);
        Sources(state, "r_00000001", "https://partial.example/");
        Search(state, "r_00000001", SearchStatusKind.Completed);
        Details(state, "r_00000001", 0, "Недочитанный повтор");
        Assert.Equal("Недочитанный повтор", Answer(state).Details);

        // Сервер: cancelled, затем прежний полный answer_done.
        Search(state, "r_00000001", SearchStatusKind.Cancelled);
        var restored = Answer(state);
        Assert.Equal(before, restored);
        Assert.Equal("Старые подробности без источников.", restored.Details);
        Assert.Empty(restored.Sources);
        Assert.Equal(SearchPhase.Empty, restored.Search);
        Assert.False(restored.RetryingSearch);

        Done(state, "r_00000001", "Кратко.", "Старые подробности без источников.");
        Details(state, "r_00000001", 1, "поздний хвост повтора");       // позднее событие повтора
        Sources(state, "r_00000001", "https://late.example/");

        var final = Answer(state);
        Assert.Equal("Старые подробности без источников.", final.Details);
        Assert.Empty(final.Sources);
        Assert.Equal(AnswerStatus.Done, final.Status);
        Assert.True(final.CanRetrySearch);                          // повтор снова доступен
    }

    [Fact]
    public void Prior_done_after_a_partial_retry_overrides_the_partial_details_even_without_the_cancelled_event()
    {
        var state = StateWithFailedSearch();                        // у прежнего ответа подробностей не было
        state.TryBeginSearchRetry();
        Details(state, "r_00000001", 0, "Обрезок повтора");

        Done(state, "r_00000001", "Кратко.", without: true);          // сервер повторил прежний терминал

        var answer = Answer(state);
        Assert.Null(answer.Details);
        Assert.True(answer.WithoutSources);
        Assert.False(answer.RetryingSearch);
    }

    [Fact]
    public void Retry_cancelled_by_a_new_auto_question_leaves_no_partial_details_on_the_old_answer()
    {
        var state = StateWithFailedSearch();
        state.TryBeginSearchRetry();
        Details(state, "r_00000001", 0, "Часть");

        // Новый вопрос: сервер отменяет повтор и возвращает прежний терминал, затем стартует автоответ.
        Search(state, "r_00000001", SearchStatusKind.Cancelled);
        Done(state, "r_00000001", "Кратко.", without: true);
        Started(state, "r_auto_00000001", "u_remote_2", "auto");
        Assert.Equal("r_auto_00000001", Answer(state).RequestId);

        // Новый вопрос оказался не нужен: возвращается прежний ответ в состоянии «до повтора».
        state.Apply(new AnswerCancelled(Sid, "r_auto_00000001", "not_needed"));

        var answer = Answer(state);
        Assert.Equal("r_00000001", answer.RequestId);
        Assert.Null(answer.Details);
        Assert.True(answer.WithoutSources);
        Assert.False(answer.RetryingSearch);
    }

    [Fact]
    public void Auto_answer_started_during_a_retry_keeps_the_pre_retry_answer_as_the_one_to_restore()
    {
        var state = StateWithFailedSearch();
        state.TryBeginSearchRetry();
        Details(state, "r_00000001", 0, "Часть");

        Started(state, "r_auto_00000001", "u_remote_2", "auto");       // отмена повтора ещё не дошла
        state.Apply(new AnswerCancelled(Sid, "r_auto_00000001", "not_needed"));

        var answer = Answer(state);
        Assert.Equal("r_00000001", answer.RequestId);
        Assert.Null(answer.Details);
        Assert.False(answer.RetryingSearch);
    }

    [Fact]
    public void Hotkey_during_a_retry_starts_a_new_answer_and_late_retry_events_are_ignored()
    {
        var state = StateWithFailedSearch();
        state.TryBeginSearchRetry();

        state.BeginAnswerRequest("r_00000002");
        Sources(state, "r_00000001", "https://late.example/");
        Details(state, "r_00000001", 0, "Хвост");
        Search(state, "r_00000001", SearchStatusKind.Cancelled);
        Done(state, "r_00000001", "Кратко.", without: true);

        var answer = Answer(state);
        Assert.Equal("r_00000002", answer.RequestId);
        Assert.Equal(AnswerStatus.Requested, answer.Status);
        Assert.Empty(answer.Sources);
        Assert.Null(answer.Details);
    }

    [Fact]
    public void Failed_send_of_the_retry_restores_the_answer()
    {
        var state = StateWithFailedSearch();
        string rid = state.TryBeginSearchRetry()!;

        state.FailSearchRetry(rid);

        var answer = Answer(state);
        Assert.False(answer.RetryingSearch);
        Assert.Equal(SearchPhase.Failed, answer.Search);
        Assert.True(answer.CanRetrySearch);
    }

    [Fact]
    public void Failed_send_of_a_foreign_retry_does_not_touch_the_current_state()
    {
        var state = StateWithFailedSearch();
        state.TryBeginSearchRetry();

        state.FailSearchRetry("r_00000099");

        Assert.True(Answer(state).RetryingSearch);
    }

    [Fact]
    public void Server_refusal_of_the_retry_restores_the_answer_and_keeps_the_error()
    {
        var state = StateWithFailedSearch();
        state.TryBeginSearchRetry();

        state.Apply(new ErrorMessage(Sid, "invalid_state", "Повтор поиска недоступен", false, "r_00000001"));

        var answer = Answer(state);
        Assert.False(answer.RetryingSearch);
        Assert.Equal(SearchPhase.Failed, answer.Search);
        Assert.Equal("invalid_state", state.Snapshot.LastError!.Code);
    }

    [Fact]
    public void Server_reporting_request_in_progress_for_the_retry_also_restores_the_answer()
    {
        var state = StateWithFailedSearch();
        state.TryBeginSearchRetry();
        Details(state, "r_00000001", 0, "Часть");

        state.Apply(new ErrorMessage(Sid, "request_in_progress", "Поиск уже выполняется", true, "r_00000001"));

        var answer = Answer(state);
        Assert.False(answer.RetryingSearch);
        Assert.Null(answer.Details);
        Assert.Equal(SearchPhase.Failed, answer.Search);
        Assert.True(answer.CanRetrySearch);
        Assert.Equal("request_in_progress", state.Snapshot.LastError!.Code);
    }

    [Fact]
    public void Error_with_other_code_during_a_retry_does_not_roll_it_back()
    {
        var state = StateWithFailedSearch();
        state.TryBeginSearchRetry();

        state.Apply(new ErrorMessage(Sid, "llm_timeout", "Модель не ответила вовремя", true, "r_00000001"));

        Assert.True(Answer(state).RetryingSearch);                    // за ошибкой подробностей придёт answer_done
    }

    [Fact]
    public void New_server_session_cancels_a_retry_and_removes_the_retry_possibility()
    {
        var state = StateWithFailedSearch();
        state.TryBeginSearchRetry();
        Details(state, "r_00000001", 0, "Часть");

        state.OnSessionEstablished(Ack("s_B"));

        var answer = Answer(state);
        Assert.False(answer.RetryingSearch);
        Assert.Null(answer.Details);
        Assert.Equal(SearchPhase.None, answer.Search);
        Assert.False(answer.CanRetrySearch);                       // новая сессия не знает прежнего запроса
        Assert.Equal(AnswerStatus.Done, answer.Status);
    }

    [Fact]
    public void Late_search_events_after_done_without_a_retry_are_ignored()
    {
        var state = StateWithEmptySearchAndDetails();
        var before = Answer(state);

        Sources(state, "r_00000001", "https://late.example/");
        Details(state, "r_00000001", 1, "поздно");
        Search(state, "r_00000001", SearchStatusKind.Failed);
        Search(state, "r_00000001", SearchStatusKind.Started);

        Assert.Equal(before, Answer(state));
    }

    [Fact]
    public void Search_events_of_a_foreign_request_are_ignored()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_00000002");

        Search(state, "r_00000001", SearchStatusKind.Failed);
        Sources(state, "r_00000001", "https://other.example/");

        var answer = Answer(state);
        Assert.Equal(SearchPhase.None, answer.Search);
        Assert.Empty(answer.Sources);
        Assert.False(answer.WithoutSources);
    }

    [Fact]
    public void Search_cancelled_for_an_active_answer_is_recorded_without_touching_text()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_00000001");
        Short(state, "r_00000001", 0, "Кратко");
        Search(state, "r_00000001", SearchStatusKind.Started);

        Search(state, "r_00000001", SearchStatusKind.Cancelled);          // например, «Подробности» выключили на ходу

        var answer = Answer(state);
        Assert.Equal(SearchPhase.Cancelled, answer.Search);
        Assert.Equal("Кратко", answer.Text);
        Assert.Equal("", PanelViewBuilder.Build(
            new ControllerSnapshot(RunPhase.Running, new SourceStatus(SourceHealth.Ok), new SourceStatus(SourceHealth.Ok), "T", null),
            state.Snapshot, new OutputSettings(true, true, true)).SearchStatusText);
    }

    [Fact]
    public void Snapshot_exposes_server_features_of_the_current_session()
    {
        var state = NewState();
        Assert.Contains("search", state.Snapshot.Features);
        Assert.Contains("auto_answer", state.Snapshot.Features);

        state.OnSessionEstablished(new HelloAck(1, "s_B", 0, "pcm16_mono_16000", 20, FakeSocket.Stage1Features, 700, 30, null));

        Assert.DoesNotContain("search", state.Snapshot.Features);
    }
}
