using Session.Client.Core.Abstractions;
using Session.Client.Core.Assistant;
using Session.Client.Core.Protocol;
using Session.Client.Core.Session;
using Session.Client.Core.Transport;

namespace Session.Client.Tests;

/// <summary>
/// Задача 08b: ожидание ответа («Готовлю ответ…», «Жду конца вопроса…»), подпись «На вопрос», вытеснение
/// повторным нажатием и защита от устаревших событий. Сценарии прогоняются через настоящие
/// <see cref="SessionState"/> и <see cref="PanelViewBuilder"/>.
/// </summary>
public class AnswerWaitingTests
{
    private const string Sid = "s_A";

    private static SessionState NewState()
    {
        var state = new SessionState();
        state.OnSessionEstablished(new HelloAck(1, Sid, 0, "pcm16_mono_16000", 20, ["request_answer", "set_outputs"], 700, 30, null));
        return state;
    }

    private static PanelView View(SessionState state) =>
        PanelViewBuilder.Build(
            new ControllerSnapshot(RunPhase.Running, new SourceStatus(SourceHealth.Ok), new SourceStatus(SourceHealth.Ok), "Telegram", null),
            state.Snapshot);

    private static void RemotePartial(SessionState state, string id, string text, ulong start) =>
        state.Apply(new TranscriptPartial(Sid, AudioChannel.Remote, id, text, start, start + 500_000));

    private static void RemoteFinal(SessionState state, string id, string text, ulong start) =>
        state.Apply(new TranscriptFinal(Sid, AudioChannel.Remote, id, text, start, start + 900_000));

    private static void Started(SessionState state, string requestId, string utteranceId) =>
        state.Apply(new AnswerStarted(Sid, requestId, utteranceId, "hotkey"));

    private static void Delta(SessionState state, string requestId, long seq, string text) =>
        state.Apply(new AnswerDelta(Sid, requestId, AnswerPart.Short, seq, text));

    // ---------- последовательность Requested → started → дельты → done ----------

    [Fact]
    public void Requested_then_started_then_deltas_then_done_walks_through_all_panel_states()
    {
        var state = NewState();
        RemoteFinal(state, "u_remote_1", "Когда будет готов отчёт?", 1_000_000);

        state.BeginAnswerRequest("r_1");
        var requested = View(state);
        Assert.Equal("Готовлю ответ…", requested.AnswerStatusText);
        Assert.Equal("", requested.AnswerText);
        Assert.Equal("", requested.AnswerQuestionText);          // сервер ещё не назвал реплику

        Started(state, "r_1", "u_remote_1");
        var started = View(state);
        Assert.Equal("Готовлю ответ…", started.AnswerStatusText);   // последняя реплика собеседника финальная
        Assert.Equal("На вопрос: Когда будет готов отчёт?", started.AnswerQuestionText);

        Delta(state, "r_1", 0, "Завтра ");
        var streaming = View(state);
        Assert.Equal("", streaming.AnswerStatusText);
        Assert.Equal("Завтра ", streaming.AnswerText);
        Assert.Equal("На вопрос: Когда будет готов отчёт?", streaming.AnswerQuestionText);

        state.Apply(new AnswerDone(Sid, "r_1", "Завтра к вечеру.", null, false, false));
        var done = View(state);
        Assert.Equal("", done.AnswerStatusText);
        Assert.Equal("Завтра к вечеру.", done.AnswerText);
        Assert.Equal("На вопрос: Когда будет готов отчёт?", done.AnswerQuestionText);
    }

    // ---------- «Жду конца вопроса…» ----------

    [Fact]
    public void Started_while_remote_is_still_speaking_shows_waiting_for_end_of_question()
    {
        var state = NewState();
        RemoteFinal(state, "u_remote_1", "Слушай, у меня вопрос.", 1_000_000);
        RemotePartial(state, "u_remote_2", "а как нам лучше", 3_000_000);     // продолжает говорить

        state.BeginAnswerRequest("r_1");
        Started(state, "r_1", "u_remote_1");                                   // старт на последней доступной реплике

        var view = View(state);
        Assert.True(view.RemoteIsDraft);
        Assert.Equal("Жду конца вопроса…", view.AnswerStatusText);
        Assert.Equal("На вопрос: Слушай, у меня вопрос.", view.AnswerQuestionText);
    }

    [Fact]
    public void Waiting_for_end_of_question_turns_into_preparing_when_the_final_arrives()
    {
        var state = NewState();
        RemoteFinal(state, "u_remote_1", "Слушай, у меня вопрос.", 1_000_000);
        RemotePartial(state, "u_remote_2", "а как нам лучше", 3_000_000);
        state.BeginAnswerRequest("r_1");
        Started(state, "r_1", "u_remote_1");
        Assert.Equal("Жду конца вопроса…", View(state).AnswerStatusText);

        RemoteFinal(state, "u_remote_2", "а как нам лучше всё это организовать?", 3_000_000);

        Assert.Equal("Готовлю ответ…", View(state).AnswerStatusText);
    }

    [Fact]
    public void Waiting_text_disappears_with_the_first_delta_even_if_remote_keeps_talking()
    {
        var state = NewState();
        RemoteFinal(state, "u_remote_1", "Вопрос.", 1_000_000);
        RemotePartial(state, "u_remote_2", "ещё", 3_000_000);
        state.BeginAnswerRequest("r_1");
        Started(state, "r_1", "u_remote_1");

        Delta(state, "r_1", 0, "Ответ.");

        var view = View(state);
        Assert.Equal("", view.AnswerStatusText);
        Assert.Equal("Ответ.", view.AnswerText);
    }

    [Fact]
    public void Requested_without_started_always_says_preparing_even_with_remote_draft()
    {
        var state = NewState();
        RemotePartial(state, "u_remote_1", "Какой срок", 1_000_000);

        state.BeginAnswerRequest("r_1");

        Assert.Equal("Готовлю ответ…", View(state).AnswerStatusText);
    }

    [Fact]
    public void Own_utterances_do_not_count_as_remote_speech_for_the_waiting_text()
    {
        var state = NewState();
        RemoteFinal(state, "u_remote_1", "Вопрос.", 1_000_000);
        state.Apply(new TranscriptFinal(Sid, AudioChannel.Mic, "u_mic_1", "Секунду.", 2_000_000, 2_500_000));
        state.BeginAnswerRequest("r_1");
        Started(state, "r_1", "u_remote_1");

        Assert.Equal("Готовлю ответ…", View(state).AnswerStatusText);
    }

    // ---------- «На вопрос: …» ----------

    [Fact]
    public void Question_caption_uses_the_utterance_named_by_answer_started_not_the_latest_one()
    {
        var state = NewState();
        RemoteFinal(state, "u_remote_1", "Первый вопрос.", 1_000_000);
        RemoteFinal(state, "u_remote_2", "Второй вопрос.", 5_000_000);
        state.BeginAnswerRequest("r_1");

        Started(state, "r_1", "u_remote_1");

        Assert.Equal("На вопрос: Первый вопрос.", View(state).AnswerQuestionText);
    }

    [Fact]
    public void Question_caption_is_cut_to_80_characters_in_one_line()
    {
        var state = NewState();
        string longText = "Слово " + new string('а', 100) + "\nвторая строка";
        RemoteFinal(state, "u_remote_1", longText, 1_000_000);
        state.BeginAnswerRequest("r_1");

        Started(state, "r_1", "u_remote_1");

        string caption = View(state).AnswerQuestionText;
        Assert.StartsWith("На вопрос: Слово аааа", caption);
        Assert.EndsWith("…", caption);
        Assert.DoesNotContain('\n', caption);
        Assert.Equal("На вопрос: ".Length + 80 + 1, caption.Length);
    }

    [Fact]
    public void Question_of_exactly_80_characters_is_not_cut()
    {
        var state = NewState();
        string text = new string('б', 80);
        RemoteFinal(state, "u_remote_1", text, 1_000_000);
        state.BeginAnswerRequest("r_1");

        Started(state, "r_1", "u_remote_1");

        Assert.Equal("На вопрос: " + text, View(state).AnswerQuestionText);
    }

    [Fact]
    public void Question_caption_is_empty_for_draft_unknown_or_own_utterance()
    {
        var state = NewState();
        RemotePartial(state, "u_remote_1", "Черновик", 1_000_000);
        state.Apply(new TranscriptFinal(Sid, AudioChannel.Mic, "u_mic_1", "Моя реплика.", 2_000_000, 2_500_000));
        state.BeginAnswerRequest("r_1");

        Started(state, "r_1", "u_remote_1");
        Assert.Equal("", View(state).AnswerQuestionText);          // реплика ещё черновик

        state.BeginAnswerRequest("r_2");
        Started(state, "r_2", "u_mic_1");
        Assert.Equal("", View(state).AnswerQuestionText);          // реплика пользователя не подписывается

        state.BeginAnswerRequest("r_3");
        Started(state, "r_3", "u_remote_999");
        Assert.Equal("", View(state).AnswerQuestionText);          // реплики нет в транскрипте
    }

    // ---------- вытеснение повторным нажатием ----------

    [Fact]
    public void Second_press_during_streaming_replaces_the_answer_and_old_cancel_is_silent()
    {
        var state = NewState();
        RemoteFinal(state, "u_remote_1", "Первый вопрос.", 1_000_000);
        state.BeginAnswerRequest("r_1");
        Started(state, "r_1", "u_remote_1");
        Delta(state, "r_1", 0, "Старый ответ ");

        state.BeginAnswerRequest("r_2");                                        // повторное нажатие
        // Задача 17: ответ не исчезает до прихода замены. До первой дельты нового запроса на панели остаётся
        // прежний текст с пометкой; раньше поле очищалось и показывалось «Готовлю ответ…».
        var pending = View(state);
        Assert.Equal("Ответ обновляется…", pending.AnswerStatusText);
        Assert.Equal("Старый ответ ", pending.AnswerText);
        Assert.Equal("На вопрос: Первый вопрос.", pending.AnswerQuestionText);   // подпись относится к прежнему ответу
        Assert.True(pending.AnswerIsRefreshing);

        state.Apply(new AnswerCancelled(Sid, "r_1", "superseded"));
        Delta(state, "r_1", 1, "хвост");                                        // поздняя дельта вытесненного — не показывается
        var afterLate = View(state);
        Assert.Equal("Ответ обновляется…", afterLate.AnswerStatusText);
        Assert.Equal("Старый ответ ", afterLate.AnswerText);

        Started(state, "r_2", "u_remote_1");
        Delta(state, "r_2", 0, "Новый ответ.");
        var view = View(state);
        Assert.Equal("Новый ответ.", view.AnswerText);
        Assert.Equal("", view.AnswerStatusText);
        Assert.Equal("На вопрос: Первый вопрос.", view.AnswerQuestionText);
    }

    [Fact]
    public void Second_press_while_requested_ends_the_old_wait_even_if_old_started_never_came()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_1");                                        // первый вопрос сессии, started ещё нет
        state.BeginAnswerRequest("r_2");

        state.Apply(new AnswerCancelled(Sid, "r_1", "superseded"));             // cancelled без предшествующего started

        var answer = state.Snapshot.Answer!;
        Assert.Equal("r_2", answer.RequestId);
        Assert.Equal(AnswerStatus.Requested, answer.Status);
        Assert.Equal("Готовлю ответ…", View(state).AnswerStatusText);
    }

    [Fact]
    public void Cancel_without_started_for_the_current_request_finishes_the_wait()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_1");

        state.Apply(new AnswerCancelled(Sid, "r_1", "superseded"));

        Assert.Equal(AnswerStatus.Cancelled, state.Snapshot.Answer!.Status);
        Assert.False(state.Snapshot.Answer.IsActive);
        Assert.Equal("", View(state).AnswerStatusText);
    }

    [Fact]
    public void Late_started_of_a_superseded_request_does_not_replace_a_streaming_answer()
    {
        var state = NewState();
        RemoteFinal(state, "u_remote_1", "Вопрос.", 1_000_000);
        state.BeginAnswerRequest("r_1");
        state.BeginAnswerRequest("r_2");
        Started(state, "r_2", "u_remote_1");
        Delta(state, "r_2", 0, "Правильный ");

        Started(state, "r_1", "u_remote_1");                                    // опоздавший старт вытесненного запроса

        var answer = state.Snapshot.Answer!;
        Assert.Equal("r_2", answer.RequestId);
        Assert.Equal("Правильный ", answer.Text);
        Assert.Equal(AnswerStatus.Streaming, answer.Status);
    }

    [Fact]
    public void Late_started_of_a_superseded_request_does_not_replace_a_finished_answer()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_1");
        state.BeginAnswerRequest("r_2");
        state.Apply(new AnswerDone(Sid, "r_2", "Готовый ответ.", null, false, false));

        Started(state, "r_1", "u_remote_1");

        Assert.Equal("r_2", state.Snapshot.Answer!.RequestId);
        Assert.Equal(AnswerStatus.Done, state.Snapshot.Answer.Status);
    }

    [Fact]
    public void Deltas_and_done_of_a_superseded_request_never_reach_the_panel()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_1");
        Started(state, "r_1", "u_remote_1");
        state.BeginAnswerRequest("r_2");

        Delta(state, "r_1", 0, "Старое");
        state.Apply(new AnswerDone(Sid, "r_1", "Старое целиком.", null, false, false));

        var view = View(state);
        Assert.Equal("", view.AnswerText);
        Assert.Equal("Готовлю ответ…", view.AnswerStatusText);
    }

    [Fact]
    public void Auto_answer_started_by_the_server_still_replaces_a_finished_answer()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_1");
        state.Apply(new AnswerDone(Sid, "r_1", "Ручной.", null, false, false));

        state.Apply(new AnswerStarted(Sid, "r_auto_1", "u_remote_5", "auto"));

        Assert.Equal("r_auto_1", state.Snapshot.Answer!.RequestId);
    }

    // ---------- клиент: порядок запросов ----------

    [Fact]
    public async Task Concurrent_presses_reach_the_server_in_the_same_order_the_client_treats_them_as_current()
    {
        var socket = new FakeSocket();
        var options = new SessionConnectionOptions(new Uri("wss://assistant.example/ws"), () => "tok")
        {
            PingInterval = TimeSpan.FromMinutes(10),
            ServerSilenceTimeout = TimeSpan.FromMinutes(10),
        };
        var client = new SessionClient(options, () => socket);
        using var cts = new CancellationTokenSource();
        var run = Task.Run(() => client.RunAsync(cts.Token));
        try
        {
            await Wait.Until(() => client.State.Snapshot.Connection.Phase == ConnectionPhase.Connected, "Connected");
            await client.StartAsync();

            var presses = Enumerable.Range(0, 30).Select(_ => Task.Run(() => client.RequestAnswerAsync())).ToArray();
            await Task.WhenAll(presses).WaitAsync(TimeSpan.FromSeconds(10));

            var sent = socket.SentTexts
                .Where(t => t.Contains("\"type\":\"request_answer\""))
                .Select(t => System.Text.Json.JsonDocument.Parse(t).RootElement.GetProperty("request_id").GetString())
                .ToArray();
            Assert.Equal(30, sent.Length);
            Assert.Equal(sent[^1], client.State.Snapshot.Answer!.RequestId);          // последний отправленный = текущий
            Assert.Equal(sent.OrderBy(id => id, StringComparer.Ordinal), sent);       // номера растут: r_00000001, r_00000002…
        }
        finally
        {
            cts.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    // ---------- антидребезг горячей клавиши ----------

    private sealed class ManualTime : TimeProvider
    {
        private long _ms;

        public override long TimestampFrequency => 1000;

        public override long GetTimestamp() => Interlocked.Read(ref _ms);

        public void Advance(int ms) => Interlocked.Add(ref _ms, ms);
    }

    [Fact]
    public void Debouncer_accepts_first_press_and_ignores_repeat_within_300_ms()
    {
        var time = new ManualTime();
        var debouncer = new PressDebouncer(time: time);

        Assert.True(debouncer.TryAccept());
        time.Advance(100);
        Assert.False(debouncer.TryAccept());
        time.Advance(199);                                   // всего 299 мс от принятого нажатия
        Assert.False(debouncer.TryAccept());
    }

    [Fact]
    public void Debouncer_accepts_press_at_300_ms_and_later()
    {
        var time = new ManualTime();
        var debouncer = new PressDebouncer(time: time);

        Assert.True(debouncer.TryAccept());
        time.Advance(300);
        Assert.True(debouncer.TryAccept());
        time.Advance(1000);
        Assert.True(debouncer.TryAccept());
    }

    [Fact]
    public void Debouncer_counts_from_the_last_accepted_press_so_frequent_presses_do_not_block_forever()
    {
        var time = new ManualTime();
        var debouncer = new PressDebouncer(time: time);

        Assert.True(debouncer.TryAccept());                  // t=0
        time.Advance(200);
        Assert.False(debouncer.TryAccept());                 // t=200, игнор
        time.Advance(150);
        Assert.True(debouncer.TryAccept());                  // t=350: от принятого нажатия прошло 350 мс
    }

    [Fact]
    public void Debouncer_default_interval_is_300_ms_and_negative_interval_is_rejected()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(300), new PressDebouncer().Interval);
        Assert.Throws<ArgumentOutOfRangeException>(() => new PressDebouncer(TimeSpan.FromMilliseconds(-1)));
    }

    [Fact]
    public async Task Debouncer_lets_exactly_one_of_many_simultaneous_presses_through()
    {
        var debouncer = new PressDebouncer(TimeSpan.FromMinutes(1));
        int accepted = 0;

        await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => Task.Run(() =>
        {
            if (debouncer.TryAccept()) Interlocked.Increment(ref accepted);
        })));

        Assert.Equal(1, accepted);
    }
}
