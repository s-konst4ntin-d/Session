using Session.Client.Core.Protocol;
using Session.Client.Core.Session;
using Session.Client.Core.Transport;

namespace Session.Client.Tests;

public class SessionStateTests
{
    private const string Sid = "s_A";

    private static HelloAck Ack(string sessionId = Sid) =>
        new(1, sessionId, 0, "pcm16_mono_16000", 20, ["request_answer", "set_outputs"], 700, 30, null);

    private static SessionState NewState(string sessionId = Sid)
    {
        var state = new SessionState();
        state.OnSessionEstablished(Ack(sessionId));
        return state;
    }

    private static TranscriptPartial Partial(string id, string text, ulong start = 1_000_000, string sid = Sid) =>
        new(sid, AudioChannel.Remote, id, text, start, start + 500_000);

    private static TranscriptFinal Final(string id, string text, AudioChannel source = AudioChannel.Remote, ulong start = 1_000_000, string sid = Sid) =>
        new(sid, source, id, text, start, start + 900_000);

    // ---------- транскрипт ----------

    [Fact]
    public void Draft_is_replaced_by_each_new_draft_and_then_by_final_with_same_utterance_id()
    {
        var state = NewState();

        state.Apply(Partial("u_remote_1", "Какой"));
        state.Apply(Partial("u_remote_1", "Какой срок"));
        var draft = Assert.Single(state.Snapshot.Transcript);
        Assert.False(draft.IsFinal);
        Assert.Equal("Какой срок", draft.Text);       // полный текущий вариант, не дельта

        state.Apply(Final("u_remote_1", "Какой срок готовности?"));
        var final = Assert.Single(state.Snapshot.Transcript);
        Assert.True(final.IsFinal);
        Assert.Equal("Какой срок готовности?", final.Text);
        Assert.Equal("Собеседник", final.Speaker);
    }

    [Fact]
    public void Late_draft_after_final_is_ignored()
    {
        var state = NewState();
        state.Apply(Final("u_remote_1", "Готово."));

        state.Apply(Partial("u_remote_1", "Гото"));

        var entry = Assert.Single(state.Snapshot.Transcript);
        Assert.True(entry.IsFinal);
        Assert.Equal("Готово.", entry.Text);
    }

    [Fact]
    public void Duplicate_final_is_deduplicated_and_does_not_notify()
    {
        var state = NewState();
        state.Apply(Final("u_remote_1", "Привет."));
        int notifications = 0;
        state.Changed += () => notifications++;

        state.Apply(Final("u_remote_1", "Привет."));
        state.Apply(Final("u_remote_1", "Совсем другой текст."));   // повтор по ID не перезаписывает финал

        Assert.Single(state.Snapshot.Transcript);
        Assert.Equal("Привет.", state.Snapshot.Transcript[0].Text);
        Assert.Equal(0, notifications);
    }

    [Fact]
    public void Both_speakers_are_kept_ordered_by_start_time_and_labelled()
    {
        var state = NewState();
        state.Apply(Final("u_mic_1", "Здравствуйте.", AudioChannel.Mic, start: 2_000_000));
        state.Apply(Final("u_remote_1", "Добрый день.", AudioChannel.Remote, start: 1_000_000));

        var entries = state.Snapshot.Transcript;
        Assert.Equal(["Собеседник", "Вы"], entries.Select(e => e.Speaker).ToArray());
        Assert.Equal(["Добрый день.", "Здравствуйте."], entries.Select(e => e.Text).ToArray());
    }

    [Fact]
    public void Draft_of_remote_does_not_disturb_final_of_mic_with_overlapping_speech()
    {
        var state = NewState();
        state.Apply(Partial("u_remote_2", "Давайте", start: 5_000_000));
        state.Apply(Final("u_mic_1", "Да.", AudioChannel.Mic, start: 5_200_000));
        state.Apply(Partial("u_remote_2", "Давайте обсудим", start: 5_000_000));

        var entries = state.Snapshot.Transcript;
        Assert.Equal(2, entries.Count);
        Assert.Equal("Давайте обсудим", entries[0].Text);
        Assert.False(entries[0].IsFinal);
        Assert.True(entries[1].IsFinal);
    }

    [Fact]
    public void Events_of_a_foreign_session_are_ignored()
    {
        var state = NewState("s_A");

        state.Apply(Final("u_remote_1", "Чужое.", sid: "s_B"));
        state.Apply(new AsrStatusMessage("s_B", AsrStatus.Ready, null));

        Assert.Empty(state.Snapshot.Transcript);
        Assert.Null(state.Snapshot.Asr);
    }

    [Fact]
    public void Transcript_is_capped_dropping_oldest()
    {
        var state = new SessionState(maxTranscriptEntries: 3);
        state.OnSessionEstablished(Ack());
        for (int i = 0; i < 5; i++)
            state.Apply(Final($"u_remote_{i}", $"Фраза {i}", start: (ulong)(1 + i) * 1_000_000));

        Assert.Equal(["Фраза 2", "Фраза 3", "Фраза 4"], state.Snapshot.Transcript.Select(e => e.Text).ToArray());
    }

    // ---------- сессии и переподключение ----------

    [Fact]
    public void New_session_drops_drafts_keeps_finals_and_separates_reused_utterance_ids()
    {
        var state = NewState("s_A");
        state.Apply(Final("u_remote_1", "Первая сессия.", start: 9_000_000));
        state.Apply(Partial("u_remote_2", "Недосказанное", start: 10_000_000));

        state.OnSessionEstablished(Ack("s_B"));
        state.Apply(Final("u_remote_1", "Вторая сессия.", start: 1_000_000, sid: "s_B"));   // тот же ID, другая сессия

        Assert.Equal(["Первая сессия.", "Вторая сессия."], state.Snapshot.Transcript.Select(e => e.Text).ToArray());
        Assert.All(state.Snapshot.Transcript, e => Assert.True(e.IsFinal));
    }

    [Fact]
    public void Reestablishing_same_session_keeps_everything()
    {
        var state = NewState("s_A");
        state.Apply(Partial("u_remote_1", "Черновик"));

        state.OnSessionEstablished(Ack("s_A"));

        Assert.Single(state.Snapshot.Transcript);
    }

    [Fact]
    public void New_session_cancels_active_answer()
    {
        var state = NewState("s_A");
        state.BeginAnswerRequest("r_1");

        state.OnSessionEstablished(Ack("s_B"));

        Assert.Equal(AnswerStatus.Cancelled, state.Snapshot.Answer!.Status);
        Assert.Equal("session_changed", state.Snapshot.Answer.CancelReason);
    }

    // ---------- ответ ----------

    [Fact]
    public void Answer_accumulates_deltas_and_done_gives_final_text()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_1");
        Assert.Equal(AnswerStatus.Requested, state.Snapshot.Answer!.Status);

        state.Apply(new AnswerStarted(Sid, "r_1", "u_remote_1", "hotkey"));
        Assert.Equal(AnswerStatus.Streaming, state.Snapshot.Answer!.Status);
        Assert.Equal("u_remote_1", state.Snapshot.Answer.UtteranceId);

        state.Apply(new AnswerDelta(Sid, "r_1", AnswerPart.Short, 0, "Ответ готовим "));
        state.Apply(new AnswerDelta(Sid, "r_1", AnswerPart.Short, 1, "к завтрашнему дню."));
        Assert.Equal("Ответ готовим к завтрашнему дню.", state.Snapshot.Answer!.Text);

        state.Apply(new AnswerDone(Sid, "r_1", "Ответ готовим к завтрашнему дню.", null, false, false));
        var answer = state.Snapshot.Answer!;
        Assert.Equal(AnswerStatus.Done, answer.Status);
        Assert.Equal("Ответ готовим к завтрашнему дню.", answer.Text);
        Assert.False(answer.IsActive);
    }

    [Fact]
    public void Delta_before_started_is_accepted_for_the_requested_id()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_1");

        state.Apply(new AnswerDelta(Sid, "r_1", AnswerPart.Short, 0, "Да."));

        Assert.Equal("Да.", state.Snapshot.Answer!.Text);
        Assert.Equal(AnswerStatus.Streaming, state.Snapshot.Answer.Status);
    }

    [Fact]
    public void Duplicate_delta_is_not_appended_twice()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_1");
        state.Apply(new AnswerDelta(Sid, "r_1", AnswerPart.Short, 0, "Раз "));
        state.Apply(new AnswerDelta(Sid, "r_1", AnswerPart.Short, 0, "Раз "));
        state.Apply(new AnswerDelta(Sid, "r_1", AnswerPart.Short, 1, "два."));

        Assert.Equal("Раз два.", state.Snapshot.Answer!.Text);
    }

    [Fact]
    public void Missing_delta_marks_incomplete_and_done_repairs_the_text()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_1");
        state.Apply(new AnswerDelta(Sid, "r_1", AnswerPart.Short, 0, "Раз "));
        state.Apply(new AnswerDelta(Sid, "r_1", AnswerPart.Short, 2, "три."));    // seq 1 потерян

        Assert.True(state.Snapshot.Answer!.Incomplete);
        Assert.Equal("Раз ", state.Snapshot.Answer.Text);

        state.Apply(new AnswerDone(Sid, "r_1", "Раз два три.", null, false, false));
        Assert.False(state.Snapshot.Answer!.Incomplete);
        Assert.Equal("Раз два три.", state.Snapshot.Answer.Text);
    }

    [Fact]
    public void Cancelled_answer_ignores_late_deltas_and_done()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_1");
        state.Apply(new AnswerDelta(Sid, "r_1", AnswerPart.Short, 0, "Начало "));

        state.Apply(new AnswerCancelled(Sid, "r_1", "stop"));
        state.Apply(new AnswerDelta(Sid, "r_1", AnswerPart.Short, 1, "поздно"));
        state.Apply(new AnswerDone(Sid, "r_1", "Начало поздно", null, false, false));

        var answer = state.Snapshot.Answer!;
        Assert.Equal(AnswerStatus.Cancelled, answer.Status);
        Assert.Equal("stop", answer.CancelReason);
        Assert.Equal("Начало ", answer.Text);
    }

    [Fact]
    public void Local_cancel_ignores_later_server_deltas()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_1");
        state.Apply(new AnswerDelta(Sid, "r_1", AnswerPart.Short, 0, "Часть "));

        state.CancelAnswerLocally();
        state.Apply(new AnswerDelta(Sid, "r_1", AnswerPart.Short, 1, "остаток"));

        Assert.Equal(AnswerStatus.Cancelled, state.Snapshot.Answer!.Status);
        Assert.Equal("local", state.Snapshot.Answer.CancelReason);
        Assert.Equal("Часть ", state.Snapshot.Answer.Text);
    }

    [Fact]
    public void New_request_supersedes_old_one_and_old_events_are_ignored()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_1");
        state.Apply(new AnswerDelta(Sid, "r_1", AnswerPart.Short, 0, "Старый "));

        state.BeginAnswerRequest("r_2");
        state.Apply(new AnswerCancelled(Sid, "r_1", "superseded"));          // отмена старого — на текущий не влияет
        state.Apply(new AnswerDelta(Sid, "r_1", AnswerPart.Short, 1, "хвост"));
        state.Apply(new AnswerStarted(Sid, "r_2", "u_remote_2", "hotkey"));
        state.Apply(new AnswerDelta(Sid, "r_2", AnswerPart.Short, 0, "Новый."));

        var answer = state.Snapshot.Answer!;
        Assert.Equal("r_2", answer.RequestId);
        Assert.Equal("Новый.", answer.Text);
        Assert.Equal(AnswerStatus.Streaming, answer.Status);
    }

    [Fact]
    public void Stale_hotkey_start_of_an_older_request_does_not_replace_pending_request()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_1");
        state.BeginAnswerRequest("r_2");

        state.Apply(new AnswerStarted(Sid, "r_1", "u_remote_1", "hotkey"));

        Assert.Equal("r_2", state.Snapshot.Answer!.RequestId);
        Assert.Equal(AnswerStatus.Requested, state.Snapshot.Answer.Status);
    }

    [Fact]
    public void Server_initiated_auto_answer_replaces_current_answer()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_1");
        state.Apply(new AnswerDone(Sid, "r_1", "Ручной.", null, false, false));

        state.Apply(new AnswerStarted(Sid, "r_auto_1", "u_remote_5", "auto"));
        state.Apply(new AnswerDelta(Sid, "r_auto_1", AnswerPart.Short, 0, "Авто."));

        Assert.Equal("r_auto_1", state.Snapshot.Answer!.RequestId);
        Assert.Equal("Авто.", state.Snapshot.Answer.Text);
    }

    [Fact]
    public void Duplicate_answer_started_does_not_reset_accumulated_text()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_1");
        state.Apply(new AnswerStarted(Sid, "r_1", "u_remote_1", "hotkey"));
        state.Apply(new AnswerDelta(Sid, "r_1", AnswerPart.Short, 0, "Текст"));

        state.Apply(new AnswerStarted(Sid, "r_1", "u_remote_1", "hotkey"));

        Assert.Equal("Текст", state.Snapshot.Answer!.Text);
    }

    [Fact]
    public void Details_accumulate_separately_from_short_text()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_1");
        state.Apply(new AnswerDelta(Sid, "r_1", AnswerPart.Short, 0, "Кратко."));
        state.Apply(new AnswerDelta(Sid, "r_1", AnswerPart.Details, 0, "Подробно, "));
        state.Apply(new AnswerDelta(Sid, "r_1", AnswerPart.Details, 1, "со ссылками."));

        Assert.Equal("Кратко.", state.Snapshot.Answer!.Text);
        Assert.Equal("Подробно, со ссылками.", state.Snapshot.Answer.Details);
    }

    [Fact]
    public void Error_with_request_id_fails_that_answer_and_is_recorded()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_1");

        state.Apply(new ErrorMessage(Sid, "llm_timeout", "Модель не ответила вовремя", true, "r_1"));

        Assert.Equal(AnswerStatus.Failed, state.Snapshot.Answer!.Status);
        Assert.Equal("llm_timeout", state.Snapshot.Answer.ErrorCode);
        Assert.Equal("llm_timeout", state.Snapshot.LastError!.Code);
        Assert.True(state.Snapshot.LastError.Retryable);
    }

    [Fact]
    public void Error_of_a_foreign_request_does_not_fail_current_answer()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_2");

        state.Apply(new ErrorMessage(Sid, "llm_timeout", "Старый запрос", true, "r_1"));

        Assert.Equal(AnswerStatus.Requested, state.Snapshot.Answer!.Status);
        Assert.NotNull(state.Snapshot.LastError);
    }

    [Fact]
    public void Failed_send_marks_answer_failed_and_keeps_message()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_1");

        state.FailAnswerRequest("r_1", "Нет соединения");

        Assert.Equal(AnswerStatus.Failed, state.Snapshot.Answer!.Status);
        Assert.Equal("Нет соединения", state.Snapshot.LastError!.Message);
    }

    // ---------- статусы и ошибки ----------

    [Fact]
    public void Statuses_and_last_error_are_tracked_and_error_can_be_cleared()
    {
        var state = NewState();

        state.SetConnection(new ConnectionStatus(ConnectionPhase.Connected));
        state.Apply(new AsrStatusMessage(Sid, AsrStatus.Degraded, "Очередь"));
        state.Apply(new ErrorMessage(Sid, "asr_unavailable", "Распознаватель недоступен", true, null));

        var s = state.Snapshot;
        Assert.Equal(ConnectionPhase.Connected, s.Connection.Phase);
        Assert.Equal(AsrStatus.Degraded, s.Asr);
        Assert.Equal("Очередь", s.AsrMessage);
        Assert.Equal("asr_unavailable", s.LastError!.Code);

        state.ClearError();
        Assert.Null(state.Snapshot.LastError);
    }

    [Fact]
    public void Audio_gap_notice_is_counted_not_reported_as_error()
    {
        var state = NewState();

        state.Apply(new ErrorMessage(Sid, "audio_gap", "Пропуск аудио", false, null));
        state.Apply(new ErrorMessage(Sid, "audio_gap", "Пропуск аудио", false, null));

        Assert.Equal(2, state.Snapshot.AudioGapNotices);
        Assert.Null(state.Snapshot.LastError);
    }

    [Fact]
    public void Error_without_session_id_is_accepted()
    {
        var state = NewState();

        state.Apply(new ErrorMessage(null, "rate_limited", "Слишком часто", true, null));

        Assert.Equal("rate_limited", state.Snapshot.LastError!.Code);
    }

    // ---------- уведомления и потокобезопасность ----------

    [Fact]
    public void Changed_fires_on_changes_only_and_snapshots_are_immutable()
    {
        var state = NewState();
        int count = 0;
        state.Changed += () => count++;

        state.Apply(Partial("u_remote_1", "Привет"));
        var before = state.Snapshot;
        state.Apply(Partial("u_remote_1", "Привет, мир"));

        Assert.Equal(2, count);
        Assert.Equal("Привет", before.Transcript[0].Text);              // старый срез не изменился
        Assert.Equal("Привет, мир", state.Snapshot.Transcript[0].Text);

        state.ClearError();                                              // ошибки нет — изменений нет
        Assert.Equal(2, count);
    }

    [Fact]
    public async Task Concurrent_updates_do_not_corrupt_state()
    {
        var state = NewState();
        var writers = Enumerable.Range(0, 4).Select(w => Task.Run(() =>
        {
            for (int i = 0; i < 500; i++)
            {
                string id = $"u_remote_{w}_{i}";
                state.Apply(Partial(id, "…", start: (ulong)(i + 1) * 1000));
                state.Apply(Final(id, "готово", start: (ulong)(i + 1) * 1000));
                _ = state.Snapshot.Transcript.Count;
            }
        }));

        await Task.WhenAll(writers).WaitAsync(TimeSpan.FromSeconds(20));

        var entries = state.Snapshot.Transcript;
        Assert.Equal(2000, entries.Count);
        Assert.All(entries, e => Assert.True(e.IsFinal));
        Assert.Equal(entries.OrderBy(e => e.TStartUs).Select(e => e.TStartUs), entries.Select(e => e.TStartUs));
    }
}
