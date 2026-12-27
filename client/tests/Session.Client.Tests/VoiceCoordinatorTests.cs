using Session.Client.Core.Assistant;
using Session.Client.Core.Protocol;
using Session.Client.Core.Session;
using Session.Client.Core.Transport;
using Session.Client.Core.Voice;

namespace Session.Client.Tests;

/// <summary>Задача 12: что озвучивается из состояния сессии — только краткий ответ, последний, один раз.</summary>
public class VoiceCoordinatorTests
{
    private const string Sid = "s_A";
    private const double Quiet = -80;
    private const double Loud = -30;

    private sealed class Rig
    {
        public readonly FakeSpeechPlayer Player = new();
        public readonly VoiceClock Clock = new();
        public readonly SpeechScheduler Scheduler;
        public readonly VoiceCoordinator Coordinator;
        public SessionState State = NewState();
        public object Scope = new();
        public bool VoiceEnabled = true;
        public RunPhase Phase = RunPhase.Running;

        public Rig()
        {
            Scheduler = new SpeechScheduler(Player, Clock);
            Coordinator = new VoiceCoordinator(Scheduler);
            Changed();
        }

        /// <summary>Как <c>CallController.Changed</c>: состояние изменилось.</summary>
        public void Changed() => Coordinator.OnStateChanged(Scope, State.Snapshot, Phase, VoiceEnabled);

        public void Apply(ServerMessage message)
        {
            State.Apply(message);
            Changed();
        }

        /// <summary>Тишина собеседника в течение <paramref name="ms"/> (замеры каждые 50 мс).</summary>
        public void Pause(int ms) => Level(Quiet, ms);

        public void Speech(int ms) => Level(Loud, ms);

        private void Level(double dbfs, int ms)
        {
            for (int elapsed = 0; elapsed < ms; elapsed += 50)
            {
                Coordinator.Tick(VoiceEnabled, dbfs);
                Clock.Advance(50);
            }
        }

        public string[] Spoken => Player.Started.Select(s => s.Text).ToArray();
    }

    private static SessionState NewState()
    {
        var state = new SessionState();
        state.OnSessionEstablished(
            new HelloAck(1, Sid, 0, "pcm16_mono_16000", 20, FakeSocket.Stage2Features, 700, 30, null));
        return state;
    }

    private static void HotkeyAnswer(Rig rig, string requestId, string text)
    {
        rig.State.BeginAnswerRequest(requestId);
        rig.Changed();
        rig.Apply(new AnswerStarted(Sid, requestId, "u_remote_1", "hotkey"));
        rig.Apply(new AnswerDelta(Sid, requestId, AnswerPart.Short, 0, text));
        rig.Apply(new AnswerDone(Sid, requestId, text, null, false, false));
    }

    // ---------- что и когда озвучивается ----------

    [Fact]
    public void Short_answer_is_spoken_after_it_is_done_and_the_interlocutor_paused()
    {
        var rig = new Rig();
        rig.Pause(2000);

        rig.State.BeginAnswerRequest("r_00000001");
        rig.Changed();
        rig.Apply(new AnswerStarted(Sid, "r_00000001", "u_remote_1", "hotkey"));
        rig.Apply(new AnswerDelta(Sid, "r_00000001", AnswerPart.Short, 0, "Завтра "));
        Assert.Empty(rig.Spoken);                                     // краткий ответ ещё идёт потоком

        rig.Apply(new AnswerDelta(Sid, "r_00000001", AnswerPart.Short, 1, "к вечеру."));
        Assert.Empty(rig.Spoken);

        rig.Apply(new AnswerDone(Sid, "r_00000001", "Завтра к вечеру.", null, false, false));
        Assert.Equal(["Завтра к вечеру."], rig.Spoken);
    }

    [Fact]
    public void Answer_waits_for_the_pause_when_the_interlocutor_is_still_talking()
    {
        var rig = new Rig();
        rig.Speech(1000);

        HotkeyAnswer(rig, "r_00000001", "Ответ.");
        rig.Speech(2000);
        Assert.Empty(rig.Spoken);

        rig.Pause(800);
        Assert.Equal(["Ответ."], rig.Spoken);
    }

    [Fact]
    public void Details_and_sources_are_never_spoken_and_the_short_answer_starts_with_the_details()
    {
        var rig = new Rig();
        rig.Pause(2000);
        rig.State.BeginAnswerRequest("r_00000001");
        rig.Changed();
        rig.Apply(new AnswerStarted(Sid, "r_00000001", "u_remote_1", "hotkey"));
        rig.Apply(new AnswerDelta(Sid, "r_00000001", AnswerPart.Short, 0, "Версия 17."));
        rig.Apply(new SearchStatusMessage(Sid, "r_00000001", SearchStatusKind.Started, "версия", null));
        Assert.Empty(rig.Spoken);                                     // поиск идёт параллельно: краткий текст мог не закончиться

        // Подробности стартуют после краткого ответа: не ждём их конца (это 7–16 с).
        rig.Apply(new AnswerDelta(Sid, "r_00000001", AnswerPart.Details, 0, "Вышла в 2024, см. источники."));
        Assert.Equal(["Версия 17."], rig.Spoken);

        rig.Apply(new AnswerDone(Sid, "r_00000001", "Версия 17.", "Вышла в 2024, см. источники.", true, false));
        Assert.Equal(["Версия 17."], rig.Spoken);                     // готовый ответ тот же: второй раз не звучит
    }

    [Fact]
    public void Answer_with_a_lost_delta_is_spoken_only_after_the_full_text_arrives_in_answer_done()
    {
        var rig = new Rig();
        rig.Pause(2000);
        rig.State.BeginAnswerRequest("r_00000001");
        rig.Changed();
        rig.Apply(new AnswerStarted(Sid, "r_00000001", "u_remote_1", "hotkey"));
        rig.Apply(new AnswerDelta(Sid, "r_00000001", AnswerPart.Short, 1, "конец."));      // дельта 0 потеряна
        rig.Apply(new AnswerDelta(Sid, "r_00000001", AnswerPart.Details, 0, "Подробности."));
        Assert.Empty(rig.Spoken);

        rig.Apply(new AnswerDone(Sid, "r_00000001", "Начало и конец.", "Подробности.", false, false));

        Assert.Equal(["Начало и конец."], rig.Spoken);
    }

    [Fact]
    public void Repeated_answer_done_of_the_same_request_is_not_spoken_again()
    {
        var rig = new Rig();
        rig.Pause(2000);
        HotkeyAnswer(rig, "r_00000001", "Ответ.");
        rig.Player.Finish(rig.Player.Started[0].Ticket);

        // Повтор поиска: сервер присылает ещё один answer_done того же запроса.
        rig.Apply(new AnswerDone(Sid, "r_00000001", "Ответ.", "Новые подробности.", true, false));
        rig.Pause(2000);

        Assert.Single(rig.Player.Started);
    }

    [Fact]
    public void Cancelled_answer_is_not_spoken()
    {
        var rig = new Rig();
        rig.Pause(2000);
        rig.State.BeginAnswerRequest("r_00000001");
        rig.Changed();
        rig.Apply(new AnswerStarted(Sid, "r_00000001", "u_remote_1", "hotkey"));
        rig.Apply(new AnswerDelta(Sid, "r_00000001", AnswerPart.Short, 0, "Недописанный"));

        rig.Apply(new AnswerCancelled(Sid, "r_00000001", "stop"));
        rig.Pause(1000);

        Assert.Empty(rig.Spoken);
    }

    // ---------- замена ответа ----------

    [Fact]
    public void New_request_interrupts_the_voice_at_once_and_only_the_latest_answer_is_spoken()
    {
        var rig = new Rig();
        rig.Pause(2000);
        HotkeyAnswer(rig, "r_00000001", "Первый ответ.");
        Assert.True(rig.Coordinator.IsSpeaking);

        rig.State.BeginAnswerRequest("r_00000002");                    // нажали клавишу
        rig.Changed();
        Assert.False(rig.Coordinator.IsSpeaking);                      // замолчали сразу, не дожидаясь нового текста
        Assert.Equal(1, rig.Player.Cancels);

        rig.Apply(new AnswerStarted(Sid, "r_00000002", "u_remote_1", "hotkey"));
        rig.Apply(new AnswerDelta(Sid, "r_00000002", AnswerPart.Short, 0, "Второй ответ."));
        rig.Apply(new AnswerDone(Sid, "r_00000002", "Второй ответ.", null, false, false));

        Assert.Equal(["Первый ответ.", "Второй ответ."], rig.Spoken);
    }

    [Fact]
    public void Continuation_of_the_question_replaces_the_answer_that_is_waiting_for_the_pause()
    {
        var rig = new Rig();
        rig.Speech(1000);
        rig.Apply(new AnswerStarted(Sid, "r_auto_00000001", "u_remote_1", "auto"));
        rig.Apply(new AnswerDelta(Sid, "r_auto_00000001", AnswerPart.Short, 0, "Ответ на начало."));
        rig.Apply(new AnswerDone(Sid, "r_auto_00000001", "Ответ на начало.", null, false, false));
        Assert.Empty(rig.Spoken);                                     // собеседник говорит

        // Он продолжил вопрос: сервер вытеснил первый ответ вторым.
        rig.Apply(new AnswerStarted(Sid, "r_auto_00000002", "u_remote_2", "auto"));
        rig.Apply(new AnswerDelta(Sid, "r_auto_00000002", AnswerPart.Short, 0, "Ответ на весь вопрос."));
        rig.Apply(new AnswerDone(Sid, "r_auto_00000002", "Ответ на весь вопрос.", null, false, false));
        rig.Pause(800);

        Assert.Equal(["Ответ на весь вопрос."], rig.Spoken);
    }

    [Fact]
    public void Previous_answer_restored_after_a_needless_auto_answer_is_not_spoken_again()
    {
        var rig = new Rig();
        rig.Pause(2000);
        HotkeyAnswer(rig, "r_00000001", "Ответ.");
        rig.Player.Finish(rig.Player.Started[0].Ticket);

        rig.Apply(new AnswerStarted(Sid, "r_auto_00000001", "u_remote_2", "auto"));      // «ага»: ответ не нужен
        rig.Apply(new AnswerCancelled(Sid, "r_auto_00000001", ProtocolConstants.CancelNotNeeded));
        rig.Pause(2000);

        Assert.Single(rig.Player.Started);
    }

    // ---------- повтор в новой сессии, остановка, «Голос» выключен ----------

    [Fact]
    public void Same_request_id_in_a_new_session_is_spoken_again()
    {
        var rig = new Rig();
        rig.Pause(2000);
        HotkeyAnswer(rig, "r_00000001", "Первый сеанс.");
        rig.Player.Finish(rig.Player.Started[0].Ticket);

        rig.State = NewState();                                       // «Запуск» после «Стоп»: новый клиент, номера с начала
        rig.Scope = new object();
        rig.Changed();
        HotkeyAnswer(rig, "r_00000001", "Второй сеанс.");

        Assert.Equal(["Первый сеанс.", "Второй сеанс."], rig.Spoken);
    }

    [Fact]
    public void Stopping_the_session_stops_the_voice()
    {
        var rig = new Rig();
        rig.Pause(2000);
        HotkeyAnswer(rig, "r_00000001", "Ответ.");
        Assert.True(rig.Coordinator.IsSpeaking);

        rig.Phase = RunPhase.Stopped;
        rig.Changed();

        Assert.False(rig.Coordinator.IsSpeaking);
        Assert.Equal(1, rig.Player.Cancels);
    }

    [Fact]
    public void Voice_off_speaks_nothing_and_the_old_answer_is_not_spoken_after_switching_it_on()
    {
        var rig = new Rig { VoiceEnabled = false };
        rig.Pause(2000);

        HotkeyAnswer(rig, "r_00000001", "Старый ответ.");
        rig.Pause(2000);
        Assert.Empty(rig.Spoken);

        rig.VoiceEnabled = true;
        rig.Pause(2000);                                              // тик переключает «Голос»; ответ уже был на экране
        Assert.Empty(rig.Spoken);

        HotkeyAnswer(rig, "r_00000002", "Новый ответ.");
        Assert.Equal(["Новый ответ."], rig.Spoken);
    }

    [Fact]
    public void Switching_the_voice_off_during_speech_stops_it()
    {
        var rig = new Rig();
        rig.Pause(2000);
        HotkeyAnswer(rig, "r_00000001", "Ответ.");
        Assert.True(rig.Coordinator.IsSpeaking);

        rig.VoiceEnabled = false;
        rig.Pause(100);

        Assert.False(rig.Coordinator.IsSpeaking);
    }

    [Fact]
    public void Stop_speaking_button_interrupts_and_the_answer_stays_unrepeated()
    {
        var rig = new Rig();
        rig.Pause(2000);
        HotkeyAnswer(rig, "r_00000001", "Ответ.");

        rig.Coordinator.StopSpeaking();
        rig.Changed();                                                // панель обновилась: тот же ответ снова на виду
        rig.Pause(2000);

        Assert.False(rig.Coordinator.IsSpeaking);
        Assert.Single(rig.Player.Started);
    }

    [Fact]
    public void Interlocutor_speech_stops_the_voice_and_the_answer_is_not_repeated_in_the_next_pause()
    {
        var rig = new Rig();
        rig.Pause(2000);
        HotkeyAnswer(rig, "r_00000001", "Ответ.");

        rig.Speech(300);
        rig.Changed();
        rig.Pause(3000);

        Assert.False(rig.Coordinator.IsSpeaking);
        Assert.Single(rig.Player.Started);
    }

    // ---------- чистая функция выбора ответа ----------

    [Fact]
    public void No_answer_or_no_session_gives_nothing_to_speak()
    {
        Assert.Null(SpeakableAnswer.From(null));
        Assert.Null(SpeakableAnswer.From(NewState().Snapshot));
        Assert.Null(SpeakableAnswer.KeyOf(null));
        Assert.Null(SpeakableAnswer.KeyOf(NewState().Snapshot));
    }

    [Fact]
    public void Empty_short_text_is_not_spoken()
    {
        var state = NewState();
        state.BeginAnswerRequest("r_00000001");
        state.Apply(new AnswerStarted(Sid, "r_00000001", "u_remote_1", "hotkey"));
        state.Apply(new AnswerDone(Sid, "r_00000001", "  ", null, false, false));

        Assert.Null(SpeakableAnswer.From(state.Snapshot));
        Assert.NotNull(SpeakableAnswer.KeyOf(state.Snapshot));
    }
}
