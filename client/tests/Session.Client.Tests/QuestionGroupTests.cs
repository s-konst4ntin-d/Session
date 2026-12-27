using Session.Client.Core.Assistant;
using Session.Client.Core.Protocol;
using Session.Client.Core.Session;
using Session.Client.Core.Transport;

namespace Session.Client.Tests;

/// <summary>Задача 10b: поле «Собеседник» показывает весь текущий вопрос (границы — как у сервера, задача 09b).</summary>
public class QuestionGroupTests
{
    private const string Sid = "s_A";

    /// <summary>Собеседник/«Вы» по очереди, ответы — через настоящие <see cref="SessionState"/> и <see cref="PanelViewBuilder"/>.</summary>
    private sealed class Dialog
    {
        private int _counter;
        private ulong _time = 1_000_000;
        private int _requests;
        private string _lastRemoteId = "";

        public SessionState State { get; } = new();

        public Dialog(string sessionId = Sid)
        {
            State.OnSessionEstablished(
                new HelloAck(1, sessionId, 0, "pcm16_mono_16000", 20, FakeSocket.Stage2Features, 700, 30, null));
            SessionId = sessionId;
        }

        public string SessionId { get; }

        public Dialog Remote(string text)
        {
            _lastRemoteId = $"u_{++_counter}";
            State.Apply(new TranscriptFinal(SessionId, AudioChannel.Remote, _lastRemoteId, text, _time, _time + 1_000_000));
            _time += 2_000_000;
            return this;
        }

        public Dialog Me(string text)
        {
            State.Apply(new TranscriptFinal(SessionId, AudioChannel.Mic, $"u_{++_counter}", text, _time, _time + 1_000_000));
            _time += 2_000_000;
            return this;
        }

        public Dialog RemoteDraft(string text)
        {
            State.Apply(new TranscriptPartial(SessionId, AudioChannel.Remote, $"u_{++_counter}", text, _time, _time + 500_000));
            return this;
        }

        /// <summary>Автоответ на последнюю реплику собеседника: старт, поток, готово.</summary>
        public Dialog AutoAnswer(string text = "Ответ.", bool finish = true)
        {
            string requestId = $"r_auto_{++_requests:D8}";
            State.Apply(new AnswerStarted(SessionId, requestId, _lastRemoteId, "auto"));
            State.Apply(new AnswerDelta(SessionId, requestId, AnswerPart.Short, 0, text));
            if (finish)
            {
                State.Apply(new AnswerDone(SessionId, requestId, text, null, false, false));
                Pause(10);
            }
            return this;
        }

        public string LastRemoteId => _lastRemoteId;

        /// <summary>
        /// Пауза в разговоре. После ответа в этих тестах проходит 10 с: следующий вопрос — новый, а не продолжение
        /// (окно продолжения — 4 с, задача 17; продолжение проверяется в <see cref="QuestionContinuationTests"/>).
        /// </summary>
        public Dialog Pause(int seconds)
        {
            _time += (ulong)seconds * 1_000_000;
            return this;
        }

        /// <summary>Автоответ на Q2 закончился ошибкой модели (или отменой).</summary>
        public Dialog AutoAnswerEnds(bool failed)
        {
            string requestId = $"r_auto_{++_requests:D8}";
            State.Apply(new AnswerStarted(SessionId, requestId, _lastRemoteId, "auto"));
            State.Apply(failed
                ? new ErrorMessage(SessionId, "llm_timeout", "Модель не ответила вовремя", true, requestId)
                : new AnswerCancelled(SessionId, requestId, "stop"));
            return this;
        }

        /// <summary>Горячая клавиша отвечает на указанную (возможно, старую) реплику собеседника.</summary>
        public Dialog HotkeyAnswerOn(string utteranceId, string text = "Повтор.")
        {
            string requestId = $"r_{++_requests:D8}";
            State.BeginAnswerRequest(requestId);
            State.Apply(new AnswerStarted(SessionId, requestId, utteranceId, "hotkey"));
            State.Apply(new AnswerDone(SessionId, requestId, text, null, false, false));
            Pause(10);
            return this;
        }

        public Dialog HotkeyAnswer(string text = "Ответ.")
        {
            string requestId = $"r_{++_requests:D8}";
            State.BeginAnswerRequest(requestId);
            State.Apply(new AnswerStarted(SessionId, requestId, _lastRemoteId, "hotkey"));
            State.Apply(new AnswerDone(SessionId, requestId, text, null, false, false));
            Pause(10);
            return this;
        }

        public PanelView View() => PanelViewBuilder.Build(
            new ControllerSnapshot(RunPhase.Running, new SourceStatus(SourceHealth.Ok), new SourceStatus(SourceHealth.Ok), "Telegram", null),
            State.Snapshot);

        public string Question => View().RemoteText;
    }

    [Fact]
    public void Question_of_several_phrases_is_shown_in_full()
    {
        var dialog = new Dialog()
            .Remote("Расскажите про ваш опыт с PostgreSQL.")
            .Remote("Например, как вы настраивали репликацию.")
            .Remote("И что делали при сбоях?");

        var view = dialog.View();

        Assert.Equal("Расскажите про ваш опыт с PostgreSQL. Например, как вы настраивали репликацию. И что делали при сбоях?", view.RemoteText);
        Assert.False(view.RemoteIsDraft);
    }

    [Fact]
    public void Draft_of_the_last_phrase_is_appended_and_flagged_as_draft()
    {
        var dialog = new Dialog()
            .Remote("Расскажите про репликацию.")
            .RemoteDraft("А ещё про");

        var view = dialog.View();

        Assert.Equal("Расскажите про репликацию. А ещё про", view.RemoteText);
        Assert.True(view.RemoteIsDraft);
    }

    [Fact]
    public void Significant_own_reply_starts_a_new_question_but_filler_does_not()
    {
        var withReply = new Dialog()
            .Remote("Старый вопрос про базу.")
            .Me("Сейчас отвечу на это подробно")
            .Remote("Новый вопрос.")
            .Remote("Про индексы.");
        var withFiller = new Dialog()
            .Remote("Расскажите про базу.")
            .Me("Угу")
            .Remote("И про индексы.");

        Assert.Equal("Новый вопрос. Про индексы.", withReply.Question);
        Assert.Equal("Расскажите про базу. И про индексы.", withFiller.Question);
    }

    [Fact]
    public void Question_starts_after_the_last_answered_one()
    {
        var dialog = new Dialog()
            .Remote("Первый вопрос про сеть.")
            .AutoAnswer()
            .Remote("Второй вопрос.")
            .Remote("Из двух фраз.");

        Assert.Equal("Второй вопрос. Из двух фраз.", dialog.Question);
    }

    [Fact]
    public void Answered_question_stays_shown_when_only_a_short_reply_follows()
    {
        var dialog = new Dialog()
            .Remote("Какой срок исковой давности?")
            .Remote("Например, по гражданскому кодексу.")
            .AutoAnswer();
        string before = dialog.Question;

        dialog.Remote("Ага.");

        Assert.Equal("Какой срок исковой давности? Например, по гражданскому кодексу.", before);
        Assert.Equal(before, dialog.Question);

        dialog.RemoteDraft("Понятно");        // и черновик короткой реплики вопрос не заменяет
        Assert.Equal(before, dialog.Question);
        Assert.False(dialog.View().RemoteIsDraft);
    }

    [Fact]
    public void Second_question_is_shown_alone_while_its_answer_streams_and_after_it_is_done()
    {
        // Q1 → Done → Q2: граница после Q1 не зависит от текущего ответа (на сервере отвечают только на Q2).
        var dialog = new Dialog()
            .Remote("Первый вопрос про сеть.")
            .AutoAnswer("Ответ 1.")
            .Remote("Второй вопрос про диск.");
        Assert.Equal("Второй вопрос про диск.", dialog.Question);

        dialog.AutoAnswer("Ответ 2", finish: false);                          // автоответ на Q2 идёт
        Assert.Equal("Второй вопрос про диск.", dialog.Question);

        dialog.State.Apply(new AnswerDone(Sid, "r_auto_00000002", "Ответ 2.", null, false, false));
        Assert.Equal("Второй вопрос про диск.", dialog.Question);             // ответ на Q2 готов: показан Q2, а не «Q1 Q2»

        dialog.Remote("Ага.");
        Assert.Equal("Второй вопрос про диск.", dialog.Question);
        dialog.RemoteDraft("Понятно");
        Assert.Equal("Второй вопрос про диск.", dialog.Question);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Second_question_stays_alone_when_its_answer_fails_or_is_cancelled(bool failed)
    {
        var dialog = new Dialog()
            .Remote("Первый вопрос про сеть.")
            .AutoAnswer("Ответ 1.")
            .Remote("Второй вопрос про диск.")
            .AutoAnswerEnds(failed);

        Assert.Equal("Второй вопрос про диск.", dialog.Question);

        dialog.Remote("Ага.");                                                // Q2 не отвечен: «ага» остаётся в группе Q2 как хвост
        Assert.Equal("Второй вопрос про диск.", dialog.Question);
    }

    [Fact]
    public void Multi_phrase_answered_questions_in_a_chain_each_keep_their_own_group()
    {
        var dialog = new Dialog()
            .Remote("Первый вопрос.").Remote("Ещё часть первого.").AutoAnswer()
            .Remote("Второй вопрос.").Remote("Ещё часть второго.").AutoAnswer()
            .Remote("Третий вопрос.").AutoAnswer();

        dialog.Remote("Ага.");

        Assert.Equal("Третий вопрос.", dialog.Question);
    }

    [Fact]
    public void Hotkey_repeat_on_an_older_question_does_not_move_the_boundary_back()
    {
        var dialog = new Dialog().Remote("Первый вопрос.");
        string first = dialog.LastRemoteId;
        dialog.AutoAnswer().Remote("Второй вопрос.").AutoAnswer();

        dialog.HotkeyAnswerOn(first);
        dialog.Remote("Ага.");

        Assert.Equal("Второй вопрос.", dialog.Question);
    }

    [Fact]
    public void Question_after_the_reconnect_does_not_inherit_the_old_boundary()
    {
        var dialog = new Dialog("s_A").Remote("Старый вопрос.").AutoAnswer();
        dialog.State.OnSessionEstablished(
            new HelloAck(1, "s_B", 0, "pcm16_mono_16000", 20, FakeSocket.Stage2Features, 700, 30, null));

        Assert.Equal(AnsweredMarks.None, dialog.State.Snapshot.Answered);
    }

    [Fact]
    public void Answer_by_hotkey_is_a_boundary_too()
    {
        var dialog = new Dialog()
            .Remote("Вопрос номер один.")
            .HotkeyAnswer()
            .Remote("Вопрос номер два.");

        Assert.Equal("Вопрос номер два.", dialog.Question);
    }

    [Fact]
    public void Short_reply_before_a_new_question_is_not_part_of_it()
    {
        var dialog = new Dialog()
            .Remote("Первый вопрос.")
            .AutoAnswer()
            .Remote("Так, понятно.")
            .Remote("Расскажите про индексы.");

        Assert.Equal("Расскажите про индексы.", dialog.Question);
    }

    [Fact]
    public void Short_reply_during_generation_does_not_replace_the_question_being_answered()
    {
        var dialog = new Dialog()
            .Remote("Какая версия актуальна?")
            .AutoAnswer("Версия 17", finish: false)
            .Remote("Угу");

        Assert.Equal("Какая версия актуальна?", dialog.Question);
    }

    [Fact]
    public void Only_a_short_reply_without_earlier_question_is_shown_as_it_is()
    {
        Assert.Equal("Да.", new Dialog().Remote("Да.").Question);
    }

    [Fact]
    public void Unfinished_answer_is_not_a_boundary()
    {
        var dialog = new Dialog()
            .Remote("Первая часть вопроса.")
            .AutoAnswer("Начал отвечать", finish: false)
            .Remote("Вторая часть вопроса.");

        Assert.Equal("Первая часть вопроса. Вторая часть вопроса.", dialog.Question);
    }

    [Fact]
    public void Failed_or_cancelled_answer_is_not_a_boundary()
    {
        var dialog = new Dialog().Remote("Вопрос, который не отвечен.");
        dialog.State.BeginAnswerRequest("r_00000001");
        dialog.State.Apply(new AnswerStarted(Sid, "r_00000001", "u_1", "hotkey"));
        dialog.State.Apply(new AnswerCancelled(Sid, "r_00000001", "stop"));
        dialog.Remote("И продолжение.");

        Assert.Equal("Вопрос, который не отвечен. И продолжение.", dialog.Question);
    }

    [Fact]
    public void Long_question_keeps_the_fresh_tail_with_an_ellipsis_at_the_start()
    {
        var dialog = new Dialog();
        for (int i = 0; i < 30; i++) dialog.Remote($"Фраза номер {i:D2} про базу данных.");

        string text = dialog.Question;

        Assert.StartsWith("…", text);
        Assert.EndsWith("Фраза номер 29 про базу данных.", text);
        Assert.True(text.Length <= QuestionGroup.DisplayMaxChars + 1, $"длина {text.Length}");
        Assert.DoesNotContain("Фраза номер 00", text);
    }

    [Fact]
    public void Short_question_is_not_cut()
    {
        // Ровно 400 символов — граница не превышена.
        var text = new Dialog().Remote(new string('я', 398) + " я").Question;

        Assert.DoesNotContain("…", text);
    }

    [Fact]
    public void Answered_utterance_of_a_previous_server_session_is_not_a_boundary_after_reconnect()
    {
        // После переподключения идентификаторы реплик начинаются заново: старый u_1 не должен совпасть с новым.
        var dialog = new Dialog("s_A").Remote("Старый вопрос.").AutoAnswer();
        dialog.State.OnSessionEstablished(
            new HelloAck(1, "s_B", 0, "pcm16_mono_16000", 20, FakeSocket.Stage2Features, 700, 30, null));
        dialog.State.Apply(new TranscriptFinal("s_B", AudioChannel.Remote, "u_1", "Новый вопрос.", 1_000_000, 2_000_000));

        Assert.Equal("Новый вопрос.", dialog.Question);
    }

    [Theory]
    [InlineData("Ага", true)]
    [InlineData("ага.", true)]
    [InlineData("Так, понятно!", true)]
    [InlineData("Ясно", true)]
    [InlineData("Угу, да, хорошо", false)]       // три слова
    [InlineData("Да, а почему так", false)]
    [InlineData("", false)]
    [InlineData("...", false)]
    public void Short_replies_are_recognised_ignoring_case_and_punctuation(string text, bool expected)
    {
        Assert.Equal(expected, QuestionGroup.IsShortReply(text));
    }

    [Fact]
    public void No_remote_utterances_gives_an_empty_field()
    {
        var dialog = new Dialog().Me("Только мои слова тут");

        Assert.Equal("", dialog.Question);
        Assert.False(dialog.View().RemoteIsDraft);
    }
}
