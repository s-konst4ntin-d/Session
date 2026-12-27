using Session.Client.Core.Assistant;
using Session.Client.Core.Protocol;
using Session.Client.Core.Session;
using Session.Client.Core.Transport;
using Session.Client.Core.Voice;

namespace Session.Client.Tests;

/// <summary>Время, которым управляет тест (<see cref="SessionState"/> берёт его из <see cref="TimeProvider"/>).</summary>
internal sealed class SteppingTime : TimeProvider
{
    private DateTimeOffset _now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    public DateTimeOffset Now => _now;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>Задача 12b: протокол возобновления, очередь досылки, состояние и подписи панели.</summary>
public class ResumeViewTests
{
    private const string Sid = "s_01JZK7F4N4E7Q3N2F7X5J4N5YV";

    private static HelloAck Ack(string sessionId = "s_A", int bufferS = 30, params string[] extra) =>
        new(1, sessionId, 0, "pcm16_mono_16000", 20, [.. FakeSocket.Stage2Features, .. extra], 700, bufferS, null);

    // ---------- протокол ----------

    [Fact]
    public void Hello_with_resume_matches_spec_example()
    {
        var hello = new HelloMessage(
            "Session.Client/1.0",
            SessionId: Sid,
            Resume: new ResumeInfo(900, 18_000_000, 1500, 30_000_000),
            LastAck: new ChannelAck(950, 1550));

        Assert.Equal(
            "{\"type\":\"hello\",\"version\":1,\"client\":\"Session.Client/1.0\"," +
            $"\"session_id\":\"{Sid}\"," +
            "\"resume\":{\"mic_seq\":900,\"mic_time_us\":18000000,\"remote_seq\":1500,\"remote_time_us\":30000000}," +
            "\"last_ack\":{\"mic\":950,\"remote\":1550}}",
            ClientMessageWriter.SerializeToString(hello));
    }

    [Fact]
    public void Hello_resume_omits_channels_without_frames_and_empty_last_ack()
    {
        var onlyRemote = new HelloMessage("c", SessionId: Sid, Resume: new ResumeInfo(null, null, 7, 140_000), LastAck: new ChannelAck(null, 5));
        var nothing = new HelloMessage("c", SessionId: Sid, Resume: new ResumeInfo(null, null, null, null), LastAck: new ChannelAck(null, null));

        Assert.Equal(
            $"{{\"type\":\"hello\",\"version\":1,\"client\":\"c\",\"session_id\":\"{Sid}\",\"resume\":{{\"remote_seq\":7,\"remote_time_us\":140000}},\"last_ack\":{{\"remote\":5}}}}",
            ClientMessageWriter.SerializeToString(onlyRemote));
        Assert.Equal(
            $"{{\"type\":\"hello\",\"version\":1,\"client\":\"c\",\"session_id\":\"{Sid}\",\"resume\":{{}}}}",
            ClientMessageWriter.SerializeToString(nothing));
    }

    [Fact]
    public void Hello_resume_fields_must_be_paired_and_valid()
    {
        var resume = new ResumeInfo(1, 2, null, null);

        Assert.Throws<ArgumentException>(() => ClientMessageWriter.Serialize(new HelloMessage("c", SessionId: Sid)));
        Assert.Throws<ArgumentException>(() => ClientMessageWriter.Serialize(new HelloMessage("c", Resume: resume)));
        Assert.Throws<ArgumentException>(() => ClientMessageWriter.Serialize(new HelloMessage("c", SessionId: "bad id", Resume: resume)));
        Assert.Throws<ArgumentException>(() =>
            ClientMessageWriter.Serialize(new HelloMessage("c", SessionId: Sid, Resume: new ResumeInfo(1, null, null, null))));
        Assert.Throws<ArgumentException>(() =>
            ClientMessageWriter.Serialize(new HelloMessage("c", SessionId: Sid, Resume: new ResumeInfo(null, null, null, 5))));
    }

    [Fact]
    public void Plain_hello_is_unchanged_by_resume_support()
    {
        Assert.Equal(
            "{\"type\":\"hello\",\"version\":1,\"client\":\"Session.Client/1.0\"}",
            ClientMessageWriter.SerializeToString(new HelloMessage("Session.Client/1.0")));
    }

    [Theory]
    [InlineData("buffer_expired", GapReason.BufferExpired)]
    [InlineData("seq_gap", GapReason.SeqGap)]
    [InlineData("session_expired", GapReason.SessionExpired)]
    public void Gap_reasons_are_parsed(string reason, GapReason expected)
    {
        var gap = Assert.IsType<GapMessage>(ServerMessageParser.Parse(
            $"{{\"type\":\"gap\",\"session_id\":\"s_A\",\"source\":\"mic\",\"t_start\":30000000,\"t_end\":36000000,\"reason\":\"{reason}\"}}"));

        Assert.Equal(expected, gap.Reason);
        Assert.Equal(AudioChannel.Mic, gap.Source);
        Assert.Equal(30_000_000UL, gap.TStartUs);
        Assert.Equal(36_000_000UL, gap.TEndUs);
    }

    [Theory]
    [InlineData("{\"type\":\"gap\",\"session_id\":\"s_A\",\"source\":\"remote\",\"t_start\":5,\"t_end\":5,\"reason\":\"seq_gap\"}")]                  // пустой интервал
    [InlineData("{\"type\":\"gap\",\"session_id\":\"s_A\",\"source\":\"remote\",\"t_start\":5,\"t_end\":4,\"reason\":\"seq_gap\"}")]                  // t_end < t_start
    [InlineData("{\"type\":\"gap\",\"session_id\":\"s_A\",\"source\":\"remote\",\"t_start\":1,\"t_end\":2,\"reason\":\"other\"}")]                    // причина
    [InlineData("{\"type\":\"gap\",\"session_id\":\"s_A\",\"source\":\"both\",\"t_start\":1,\"t_end\":2,\"reason\":\"seq_gap\"}")]                    // канал
    [InlineData("{\"type\":\"gap\",\"session_id\":\"s_A\",\"source\":\"remote\",\"t_start\":1,\"reason\":\"seq_gap\"}")]                              // нет t_end
    [InlineData("{\"type\":\"gap\",\"source\":\"remote\",\"t_start\":1,\"t_end\":2,\"reason\":\"seq_gap\"}")]                                        // нет session_id
    [InlineData("{\"type\":\"gap\",\"session_id\":\"s_A\",\"source\":\"remote\",\"t_start\":1,\"t_end\":2,\"reason\":\"seq_gap\",\"extra\":1}")]     // лишнее поле
    public void Malformed_gap_is_rejected(string json)
    {
        Assert.Throws<ProtocolException>(() => ServerMessageParser.Parse(json));
    }

    [Fact]
    public void Resumed_hello_ack_carries_resume_feature_and_server_ack()
    {
        string json = FakeSocket.HelloAckJson("s_A", 20, [.. FakeSocket.Stage2Features, "resume"], (900, null));

        var ack = Assert.IsType<HelloAck>(ServerMessageParser.Parse(json));

        Assert.Contains("resume", ack.Features);
        Assert.Equal(900u, ack.AckSeq!.Mic);
        Assert.Null(ack.AckSeq.Remote);                  // кадров remote сервер не принимал: канал без ACK
    }

    // ---------- очередь отправки ----------

    private static AudioFrame Frame(uint seq, AudioChannel channel = AudioChannel.Remote) =>
        new(channel, seq, seq * 20_000UL, false, new byte[640]);

    private static uint[] Drain(AudioSendQueue queue)
    {
        var seqs = new List<uint>();
        while (queue.TryDequeue(out var frame)) seqs.Add(frame!.Seq);
        return [.. seqs];
    }

    [Fact]
    public void Backlog_goes_first_is_not_limited_by_capacity_and_replaces_what_was_queued()
    {
        var queue = new AudioSendQueue(2);
        queue.Enqueue(Frame(100));
        queue.Enqueue(Frame(101));
        int hold = queue.Hold();

        queue.ReplaceWithBacklog(Enumerable.Range(0, 10).Select(i => Frame((uint)i)));   // тысячи кадров при обрыве 30 с
        queue.Enqueue(Frame(10));                                                          // живой кадр после снимка истории
        queue.Release(hold);

        Assert.Equal(Enumerable.Range(0, 11).Select(i => (uint)i), Drain(queue));
    }

    [Fact]
    public async Task Held_queue_hands_out_nothing_and_wakes_the_reader_on_release()
    {
        var queue = new AudioSendQueue(10);
        int hold = queue.Hold();
        queue.Enqueue(Frame(1));
        Assert.False(queue.TryDequeue(out _));

        var waiting = queue.WaitToReadAsync(CancellationToken.None).AsTask();
        await Task.Delay(50);
        Assert.False(waiting.IsCompleted);

        queue.Release(hold);

        Assert.True(await waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(queue.TryDequeue(out var frame));
        Assert.Equal(1u, frame!.Seq);
    }

    [Fact]
    public void Only_the_latest_hold_can_release_and_force_release_always_does()
    {
        var queue = new AudioSendQueue(10);
        queue.Enqueue(Frame(1));
        int stale = queue.Hold();
        int latest = queue.Hold();

        queue.Release(stale);
        Assert.False(queue.TryDequeue(out _));           // устаревшая метка очередь не отпускает

        queue.Release(latest);
        Assert.True(queue.TryDequeue(out _));

        queue.Hold();
        queue.Enqueue(Frame(2));
        queue.ForceRelease();
        Assert.True(queue.TryDequeue(out var frame));
        Assert.Equal(2u, frame!.Seq);
    }

    [Fact]
    public void Hold_is_current_only_for_the_latest_token_and_until_released()
    {
        var queue = new AudioSendQueue(10);
        Assert.False(queue.IsHeldBy(0));

        int first = queue.Hold();
        Assert.True(queue.IsHeldBy(first));
        int second = queue.Hold();
        Assert.False(queue.IsHeldBy(first));                     // возобновление устарело: был новый разрыв
        Assert.True(queue.IsHeldBy(second));

        queue.Release(second);
        Assert.False(queue.IsHeldBy(second));
    }

    [Fact]
    public void Clear_removes_backlog_and_live_frames()
    {
        var queue = new AudioSendQueue(10);
        queue.ReplaceWithBacklog([Frame(1), Frame(2)]);
        queue.Enqueue(Frame(3));
        Assert.Equal(3, queue.Count);

        queue.Clear();

        Assert.Equal(0, queue.Count);
        Assert.False(queue.TryDequeue(out _));
    }

    // ---------- состояние: потеря и восстановление связи ----------

    private static ControllerSnapshot Running(RunPhase phase = RunPhase.Running) =>
        new(phase, new SourceStatus(SourceHealth.Ok), new SourceStatus(SourceHealth.Ok), "Telegram", null);

    [Fact]
    public void Connection_loss_is_recorded_only_after_a_connection_existed_and_recovery_is_timestamped()
    {
        var time = new SteppingTime();
        var state = new SessionState(time: time);
        state.OnSessionEstablished(Ack());

        state.SetConnection(new ConnectionStatus(ConnectionPhase.Reconnecting, "нет сети", 1, TimeSpan.FromSeconds(1)));
        Assert.Null(state.Snapshot.ConnectionLostAt);               // связи ещё не было: это не обрыв

        state.SetConnection(new ConnectionStatus(ConnectionPhase.Connected));
        Assert.Null(state.Snapshot.ConnectionRecoveredAt);

        var lostAt = time.Now;
        state.SetConnection(new ConnectionStatus(ConnectionPhase.Reconnecting, "потеряно", 1, TimeSpan.FromSeconds(1)));
        time.Advance(TimeSpan.FromSeconds(2));
        state.SetConnection(new ConnectionStatus(ConnectionPhase.Connecting));
        state.SetConnection(new ConnectionStatus(ConnectionPhase.Reconnecting, "потеряно", 2, TimeSpan.FromSeconds(2)));
        Assert.Equal(lostAt, state.Snapshot.ConnectionLostAt);      // повторные попытки момент потери не сдвигают

        time.Advance(TimeSpan.FromSeconds(5));
        state.SetConnection(new ConnectionStatus(ConnectionPhase.Connected));

        Assert.Null(state.Snapshot.ConnectionLostAt);
        Assert.Equal(lostAt + TimeSpan.FromSeconds(7), state.Snapshot.ConnectionRecoveredAt);
    }

    [Fact]
    public void Panel_shows_that_audio_is_kept_with_seconds_during_outage_and_caps_at_buffer_size()
    {
        var time = new SteppingTime();
        var state = new SessionState(time: time);
        state.OnSessionEstablished(Ack(bufferS: 30));
        state.SetConnection(new ConnectionStatus(ConnectionPhase.Connected));
        var lostAt = time.Now;
        state.SetConnection(new ConnectionStatus(ConnectionPhase.Reconnecting, "потеряно", 1, TimeSpan.FromSeconds(1)));

        var five = PanelViewBuilder.Build(Running(), state.Snapshot, null, lostAt + TimeSpan.FromSeconds(5.4));
        Assert.Equal("Нет связи, звук сохраняется (5 с)", five.ConnectionText);
        Assert.Equal(Tone.Warning, five.ConnectionTone);

        state.SetConnection(new ConnectionStatus(ConnectionPhase.Connecting));               // попытка подключения идёт
        var attempt = PanelViewBuilder.Build(Running(), state.Snapshot, null, lostAt + TimeSpan.FromSeconds(8));
        Assert.Equal("Нет связи, звук сохраняется (8 с)", attempt.ConnectionText);

        var old = PanelViewBuilder.Build(Running(), state.Snapshot, null, lostAt + TimeSpan.FromSeconds(45));
        Assert.Equal("Нет связи, звук сохраняется (последние 30 с)", old.ConnectionText);     // дальше буфер вытесняет старый звук
    }

    [Fact]
    public void Offline_text_is_not_used_in_pause_or_before_first_connection()
    {
        var time = new SteppingTime();
        var state = new SessionState(time: time);
        state.SetConnection(new ConnectionStatus(ConnectionPhase.Reconnecting, "нет сети", 2, TimeSpan.FromSeconds(4)));
        Assert.StartsWith("Нет связи с сервером", PanelViewBuilder.Build(Running(), state.Snapshot, null, time.Now).ConnectionText);

        state.OnSessionEstablished(Ack());
        state.SetConnection(new ConnectionStatus(ConnectionPhase.Connected));
        state.SetConnection(new ConnectionStatus(ConnectionPhase.Reconnecting, "потеряно", 1, TimeSpan.FromSeconds(1)));
        string paused = PanelViewBuilder.Build(Running(RunPhase.Paused), state.Snapshot, null, time.Now).ConnectionText;
        Assert.StartsWith("Нет связи с сервером", paused);          // в паузе звук не копится
    }

    [Fact]
    public void Recovered_text_is_shown_for_three_seconds_and_panel_needs_clock_only_while_it_matters()
    {
        var time = new SteppingTime();
        var state = new SessionState(time: time);
        state.OnSessionEstablished(Ack());
        state.SetConnection(new ConnectionStatus(ConnectionPhase.Connected));
        Assert.False(PanelViewBuilder.IsTimeDependent(state.Snapshot, time.Now));

        state.SetConnection(new ConnectionStatus(ConnectionPhase.Reconnecting, "потеряно", 1, TimeSpan.FromSeconds(1)));
        Assert.True(PanelViewBuilder.IsTimeDependent(state.Snapshot, time.Now));            // идёт отсчёт обрыва

        time.Advance(TimeSpan.FromSeconds(6));
        state.SetConnection(new ConnectionStatus(ConnectionPhase.Connected));
        var recovered = time.Now;

        Assert.Equal("Связь восстановлена", PanelViewBuilder.Build(Running(), state.Snapshot, null, recovered + TimeSpan.FromSeconds(1)).RecoveredText);
        Assert.Equal("", PanelViewBuilder.Build(Running(), state.Snapshot, null, recovered + TimeSpan.FromSeconds(3)).RecoveredText);
        Assert.True(PanelViewBuilder.IsTimeDependent(state.Snapshot, recovered + TimeSpan.FromSeconds(2)));
        Assert.False(PanelViewBuilder.IsTimeDependent(state.Snapshot, recovered + TimeSpan.FromSeconds(5)));   // 3 с прошли, экран обновлён
        Assert.Equal("", PanelViewBuilder.Build(Running(RunPhase.Stopped), state.Snapshot, null, recovered).RecoveredText);
    }

    [Fact]
    public void Resumed_session_keeps_generation_answer_and_transcript()
    {
        var state = new SessionState();
        state.OnSessionEstablished(Ack("s_A", bufferS: 30));
        state.Apply(new TranscriptFinal("s_A", AudioChannel.Remote, "u_1", "Привет", 1, 2));
        state.BeginAnswerRequest("r_00000001");
        state.OnResumeFailed();                                      // флаг прежней попытки не должен пережить успешное возобновление
        int generation = state.Snapshot.Generation;
        var answer = state.Snapshot.Answer;

        state.OnSessionResumed(Ack("s_A", bufferS: 20, "resume"));

        var snapshot = state.Snapshot;
        Assert.Equal(generation, snapshot.Generation);
        Assert.Same(answer, snapshot.Answer);                        // активный ответ не отменяется (в отличие от новой сессии)
        Assert.Single(snapshot.Transcript);
        Assert.Equal(20, snapshot.AudioBufferSeconds);
        Assert.Empty(snapshot.Marks);

        state.OnSessionEstablished(Ack("s_B"));                      // позже — настоящая новая сессия: пометки уже нет
        Assert.Empty(state.Snapshot.Marks);
    }

    // ---------- отметки в расшифровке и в поле «Собеседник» ----------

    private sealed class Talk
    {
        public readonly SessionState State = new();

        public Talk()
        {
            State.OnSessionEstablished(Ack("s_A"));
        }

        public Talk Remote(string id, string text, double fromS, double toS, string source = "remote")
        {
            State.Apply(new TranscriptFinal(
                "s_A", source == "remote" ? AudioChannel.Remote : AudioChannel.Mic, id, text, (ulong)(fromS * 1e6), (ulong)(toS * 1e6)));
            return this;
        }

        public Talk Gap(double fromS, double toS, AudioChannel channel = AudioChannel.Remote)
        {
            State.Apply(new GapMessage("s_A", channel, (ulong)(fromS * 1e6), (ulong)(toS * 1e6), GapReason.BufferExpired));
            return this;
        }

        public PanelView Panel() => PanelViewBuilder.Build(Running(), State.Snapshot);
    }

    [Fact]
    public void Short_gap_inside_a_question_is_marked_in_the_remote_field()
    {
        var talk = new Talk()
            .Remote("u_1", "Мы вчера обсуждали миграцию", 1, 2.5)
            .Gap(3, 6)                                               // 3 с — вопрос не закрывает (граница 4 с)
            .Remote("u_2", "и пока не решили сроки", 7, 8);

        Assert.Equal("Мы вчера обсуждали миграцию — пропуск 3 с — и пока не решили сроки", talk.Panel().RemoteText);
    }

    [Fact]
    public void Gap_longer_than_four_seconds_closes_the_question_as_on_the_server()
    {
        var talk = new Talk()
            .Remote("u_1", "Мы вчера обсуждали миграцию", 1, 2.5)
            .Gap(3, 13)                                              // 10 с: часть речи не записана
            .Remote("u_2", "и пока не решили сроки", 14, 15);

        Assert.Equal("и пока не решили сроки", talk.Panel().RemoteText);
        Assert.Single(talk.State.Snapshot.Marks);                    // а в расшифровке отметка есть
    }

    [Fact]
    public void Gap_exactly_four_seconds_does_not_close_and_gap_after_the_last_phrase_does_not_either()
    {
        var exact = new Talk()
            .Remote("u_1", "Мы вчера обсуждали миграцию", 1, 2.5)
            .Gap(3, 7)
            .Remote("u_2", "и пока не решили сроки", 8, 9);
        Assert.Equal("Мы вчера обсуждали миграцию — пропуск 4 с — и пока не решили сроки", exact.Panel().RemoteText);

        var trailing = new Talk()
            .Remote("u_1", "Мы вчера обсуждали миграцию", 1, 2.5)
            .Gap(20, 40);                                            // дыра после последней реплики: до неё вопрос цел
        Assert.Equal("Мы вчера обсуждали миграцию", trailing.Panel().RemoteText);
    }

    [Fact]
    public void Gap_from_both_channels_is_one_mark_and_marks_keep_time_order()
    {
        var talk = new Talk()
            .Gap(20, 30)
            .Gap(20.5, 29, AudioChannel.Mic)                         // тот же обрыв на втором канале: пересекается — отметка одна
            .Gap(5, 8);                                              // раньше по времени: встаёт перед

        Assert.Equal(["— пропуск 3 с —", "— пропуск 10 с —"], talk.State.Snapshot.Marks.Select(m => m.Text));
    }

    [Fact]
    public void Transcript_lines_put_marks_between_phrases_without_changing_phrase_order()
    {
        var talk = new Talk()
            .Remote("u_1", "до", 1, 2)
            .Remote("u_2", "своя реплика", 4, 5, source: "mic")
            .Gap(6, 9)
            .Remote("u_3", "после", 10, 11);

        var lines = TranscriptLines.Build(talk.State.Snapshot);

        Assert.Equal(["до", "своя реплика", "— пропуск 3 с —", "после"], lines.Select(l => l.Text));
        Assert.Equal(["Собеседник", "Вы", "", "Собеседник"], lines.Select(l => l.Speaker));
        Assert.Equal([false, false, true, false], lines.Select(l => l.IsMark));
        Assert.Empty(TranscriptLines.Build(null));
    }

    [Fact]
    public void Gap_of_other_session_is_ignored()
    {
        var state = new SessionState();
        state.OnSessionEstablished(Ack("s_A"));

        state.Apply(new GapMessage("s_OTHER", AudioChannel.Remote, 1, 5_000_000, GapReason.BufferExpired));

        Assert.Empty(state.Snapshot.Marks);
    }

    // ---------- повторы терминалов после возобновления ----------

    [Fact]
    public void Identical_answer_done_is_a_noop_but_changed_one_still_replaces_details()
    {
        var state = new SessionState();
        state.OnSessionEstablished(Ack("s_A"));
        state.BeginAnswerRequest("r_00000001");
        state.Apply(new AnswerDone("s_A", "r_00000001", "Ответ.", "Подробности.", false, false));
        int changes = 0;
        state.Changed += () => changes++;

        state.Apply(new AnswerDone("s_A", "r_00000001", "Ответ.", "Подробности.", false, false));
        Assert.Equal(0, changes);

        state.Apply(new AnswerDone("s_A", "r_00000001", "Ответ.", "Новые подробности.", true, false));     // повтор поиска
        Assert.Equal(1, changes);
        Assert.Equal("Новые подробности.", state.Snapshot.Answer!.Details);
    }

    [Fact]
    public void Replayed_request_error_is_not_recorded_again_but_a_new_retry_error_is()
    {
        var state = new SessionState();
        state.OnSessionEstablished(Ack("s_A"));
        state.BeginAnswerRequest("r_00000001");
        state.Apply(new ErrorMessage("s_A", "llm_timeout", "Модель не ответила вовремя", true, "r_00000001"));
        Assert.Equal("llm_timeout", state.Snapshot.LastError!.Code);
        state.ClearError();                                      // пользователь уже видел и закрыл предупреждение
        int changes = 0;
        state.Changed += () => changes++;

        state.Apply(new ErrorMessage("s_A", "llm_timeout", "Модель не ответила вовремя", true, "r_00000001"));   // повтор сервера

        Assert.Null(state.Snapshot.LastError);
        Assert.Equal(0, changes);
        Assert.Equal(AnswerStatus.Failed, state.Snapshot.Answer!.Status);

        state.BeginAnswerRequest("r_00000002");                  // другой запрос и другой код — настоящие ошибки
        state.Apply(new ErrorMessage("s_A", "llm_timeout", "Модель не ответила вовремя", true, "r_00000002"));
        Assert.Equal("r_00000002", state.Snapshot.LastError!.RequestId);
        state.Apply(new ErrorMessage("s_A", "internal_error", "Внутренняя ошибка", true, null));
        Assert.Equal("internal_error", state.Snapshot.LastError!.Code);
        state.ClearError();
        state.Apply(new ErrorMessage("s_A", "internal_error", "Внутренняя ошибка", true, null));     // без request_id повтором не считается
        Assert.NotNull(state.Snapshot.LastError);
    }

    [Fact]
    public void Error_of_a_new_search_retry_is_new_even_if_same_code_was_seen_before()
    {
        var state = new SessionState();
        state.OnSessionEstablished(Ack("s_A"));
        state.BeginAnswerRequest("r_00000001");
        state.Apply(new SearchStatusMessage("s_A", "r_00000001", SearchStatusKind.Failed, null, "нет"));
        state.Apply(new AnswerDone("s_A", "r_00000001", "Ответ.", null, false, true));

        Assert.Equal("r_00000001", state.TryBeginSearchRetry());
        state.Apply(new ErrorMessage("s_A", "request_in_progress", "Повтор уже идёт", true, "r_00000001"));
        Assert.NotNull(state.Snapshot.LastError);
        state.ClearError();

        Assert.Equal("r_00000001", state.TryBeginSearchRetry());                       // повтор отклонён, пользователь пробует снова
        state.Apply(new ErrorMessage("s_A", "request_in_progress", "Повтор уже идёт", true, "r_00000001"));
        Assert.NotNull(state.Snapshot.LastError);                                       // новая попытка — новая ошибка, не повтор
    }

    [Fact]
    public void Missed_answer_is_not_adopted_when_request_is_known_another_answer_is_active_or_it_is_empty()
    {
        var state = new SessionState();
        state.OnSessionEstablished(Ack("s_A"));
        state.BeginAnswerRequest("r_00000001");
        state.Apply(new AnswerDone("s_A", "r_00000001", "Первый.", null, false, false));
        state.BeginAnswerRequest("r_00000002");                       // идёт новый ответ

        state.Apply(new AnswerDone("s_A", "r_auto_00000009", "Пропущенный.", null, false, false));
        Assert.Equal("r_00000002", state.Snapshot.Answer!.RequestId);  // идущий ответ важнее

        state.Apply(new AnswerDone("s_A", "r_00000002", "Второй.", null, false, false));
        state.Apply(new AnswerDone("s_A", "r_00000001", "Первый.", null, false, false));
        Assert.Equal("r_00000002", state.Snapshot.Answer!.RequestId);  // известный запрос: повтор старого терминала игнорируется

        state.Apply(new AnswerDone("s_A", "r_auto_00000010", "   ", null, false, false));
        Assert.Equal("r_00000002", state.Snapshot.Answer!.RequestId);  // пустой ответ показывать нечего
    }

    [Fact]
    public void Adopted_missed_answer_neither_moves_answered_boundary_nor_writes_history()
    {
        var state = new SessionState();
        var history = new AnswerHistory();
        state.AttachHistory(history);
        state.OnSessionEstablished(Ack("s_A"));
        state.Apply(new TranscriptFinal("s_A", AudioChannel.Remote, "u_1", "Какой срок готовности?", 1_000_000, 2_000_000));

        state.Apply(new AnswerDone("s_A", "r_auto_00000001", "Завтра.", null, false, false));

        var snapshot = state.Snapshot;
        Assert.Equal("Завтра.", snapshot.Answer!.Text);
        Assert.Null(snapshot.Answered.Last);                          // вопрос неизвестен: граница не двигается
        Assert.Equal(0, history.Count);
    }

    // ---------- озвучивание при смене сессии ----------

    [Fact]
    public void Answer_being_spoken_is_not_interrupted_when_the_server_session_changes()
    {
        var player = new FakeSpeechPlayer();
        var clock = new VoiceClock();
        var scheduler = new SpeechScheduler(player, clock);
        var coordinator = new VoiceCoordinator(scheduler);
        var scope = new object();
        var state = new SessionState();
        state.OnSessionEstablished(Ack("s_A"));
        void Changed() => coordinator.OnStateChanged(scope, state.Snapshot, RunPhase.Running, voiceEnabled: true);
        Changed();
        for (int i = 0; i < 40; i++)
        {
            coordinator.Tick(true, -80);
            clock.Advance(50);
        }

        state.BeginAnswerRequest("r_00000001");
        state.Apply(new AnswerDone("s_A", "r_00000001", "Завтра к вечеру.", null, false, false));
        Changed();
        Assert.True(coordinator.IsSpeaking);

        // Связь вернулась, но сессия на сервере истекла: начата новая (generation растёт, ответ остаётся на панели).
        state.OnResumeFailed();
        state.OnSessionEstablished(Ack("s_B"));
        Changed();

        Assert.True(coordinator.IsSpeaking);                          // уже начатая фраза доиграла бы до конца
        Assert.Equal(0, player.Cancels);
        Assert.Single(player.Started);
        Assert.Equal(2, state.Snapshot.Generation);
        Assert.Equal(1, state.Snapshot.Answer!.Generation);
    }
}
