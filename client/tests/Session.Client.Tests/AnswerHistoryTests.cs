using Session.Client.Core.Assistant;
using Session.Client.Core.Audio;
using Session.Client.Core.Protocol;
using Session.Client.Core.Session;
using Session.Client.Core.Transport;

namespace Session.Client.Tests;

/// <summary>Часы с заданным временем: запись истории получает предсказуемое время.</summary>
internal sealed class FixedTime(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
}

/// <summary>
/// Разговор в тестах истории: реплики с явным временем захвата (в секундах), события ответов сервера, настоящие
/// <see cref="SessionState"/>, <see cref="AnswerHistory"/> и <see cref="PanelViewBuilder"/>.
/// </summary>
internal sealed class Talk
{
    public const string Sid = "s_A";

    private static readonly OutputSettings Both = new(ShortText: true, Details: true, AutoAnswer: true);

    private readonly Dictionary<string, int> _shortSeq = [];
    private readonly Dictionary<string, int> _detailsSeq = [];
    private int _utterances;
    private int _requests;

    public Talk(AnswerHistory? history = null)
    {
        History = history ?? new AnswerHistory(time: new FixedTime(new DateTimeOffset(2026, 11, 28, 12, 30, 0, TimeSpan.Zero)));
        State = new SessionState();
        State.AttachHistory(History);
        Connect(Sid);
    }

    public AnswerHistory History { get; }

    public SessionState State { get; }

    public string SessionId { get; private set; } = Sid;

    public void Connect(string sessionId)
    {
        SessionId = sessionId;
        State.OnSessionEstablished(
            new HelloAck(1, sessionId, 0, "pcm16_mono_16000", 20, FakeSocket.Stage2Features, 700, 30, null));
    }

    /// <summary>Финальная реплика собеседника, начатая на секунде <paramref name="at"/>; возвращает её идентификатор.</summary>
    public string Remote(double at, string text, double duration = 1.0, string? id = null)
    {
        id ??= $"u_remote_{++_utterances}";
        State.Apply(new TranscriptFinal(SessionId, AudioChannel.Remote, id, text, Us(at), Us(at + duration)));
        return id;
    }

    public void RemoteDraft(double at, string text) =>
        State.Apply(new TranscriptPartial(SessionId, AudioChannel.Remote, $"u_remote_{++_utterances}", text, Us(at), Us(at + 0.5)));

    public void Me(double at, string text, double duration = 1.0) =>
        State.Apply(new TranscriptFinal(SessionId, AudioChannel.Mic, $"u_mic_{++_utterances}", text, Us(at), Us(at + duration)));

    /// <summary>Автоответ сервера начался на реплику <paramref name="utteranceId"/>.</summary>
    public string StartAuto(string utteranceId)
    {
        string requestId = $"r_auto_{++_requests:D8}";
        State.Apply(new AnswerStarted(SessionId, requestId, utteranceId, "auto"));
        return requestId;
    }

    /// <summary>Ответ по клавише: клиент регистрирует запрос, сервер подтверждает его стартом.</summary>
    public string StartHotkey(string utteranceId)
    {
        string requestId = BeginHotkey();
        State.Apply(new AnswerStarted(SessionId, requestId, utteranceId, "hotkey"));
        return requestId;
    }

    /// <summary>Клиент отправил запрос клавиши; <c>answer_started</c> ещё не пришёл.</summary>
    public string BeginHotkey()
    {
        string requestId = $"r_{++_requests:D8}";
        State.BeginAnswerRequest(requestId);
        return requestId;
    }

    public void ShortDelta(string requestId, string text)
    {
        int seq = _shortSeq.GetValueOrDefault(requestId);
        _shortSeq[requestId] = seq + 1;
        State.Apply(new AnswerDelta(SessionId, requestId, AnswerPart.Short, seq, text));
    }

    public void DetailsDelta(string requestId, string text)
    {
        int seq = _detailsSeq.GetValueOrDefault(requestId);
        _detailsSeq[requestId] = seq + 1;
        State.Apply(new AnswerDelta(SessionId, requestId, AnswerPart.Details, seq, text));
    }

    public void Done(string requestId, string text, string? details = null, bool corrected = false) =>
        State.Apply(new AnswerDone(SessionId, requestId, text, details, corrected, false));

    public void Cancel(string requestId, string reason) =>
        State.Apply(new AnswerCancelled(SessionId, requestId, reason));

    /// <summary>Автоответ на реплику: старт, краткий текст, готово.</summary>
    public string AutoAnswer(string utteranceId, string text, string? details = null)
    {
        string requestId = StartAuto(utteranceId);
        ShortDelta(requestId, text);
        if (details is not null) DetailsDelta(requestId, details);
        Done(requestId, text, details);
        return requestId;
    }

    public PanelView View(OutputSettings? outputs = null) => PanelViewBuilder.Build(
        new ControllerSnapshot(RunPhase.Running, new SourceStatus(SourceHealth.Ok), new SourceStatus(SourceHealth.Ok), "Telegram", null),
        State.Snapshot,
        outputs ?? Both);

    public static ulong Us(double seconds) => (ulong)Math.Round(seconds * 1_000_000);
}

/// <summary>Задача 17: журнал вопросов и ответов за время работы приложения.</summary>
public class AnswerHistoryTests
{
    // ---------- что записывается ----------

    [Fact]
    public void Done_answer_is_recorded_with_question_answer_details_sources_and_trigger()
    {
        var t = new Talk();
        string u = t.Remote(1, "Какая версия PostgreSQL сейчас актуальна?");
        string r = t.StartAuto(u);
        t.ShortDelta(r, "Семнадцатая.");
        t.State.Apply(new SourcesMessage(Talk.Sid, r, [new SourceItem("PostgreSQL", "https://www.postgresql.org/", "")]));
        t.DetailsDelta(r, "Вышла в 2024, см. [релиз](https://www.postgresql.org/about/news/).");
        t.State.Apply(new AnswerDone(Talk.Sid, r, "Семнадцатая.", "Вышла в 2024, см. [релиз](https://www.postgresql.org/about/news/).", true, false));

        var entries = t.History.Entries;

        var entry = Assert.Single(entries);
        Assert.Equal("Какая версия PostgreSQL сейчас актуальна?", entry.Question);
        Assert.Equal("Семнадцатая.", entry.Current.Answer);
        Assert.StartsWith("Вышла в 2024", entry.Current.Details);
        Assert.Equal("https://www.postgresql.org/", Assert.Single(entry.Current.Sources).Url);
        Assert.True(entry.Current.Corrected);
        Assert.Equal("auto", entry.Current.Trigger);
        Assert.False(entry.Current.Interrupted);
        Assert.Empty(entry.Previous);
        Assert.Equal(new DateTimeOffset(2026, 11, 28, 12, 30, 0, TimeSpan.Zero), entry.Time);
    }

    [Fact]
    public void Hotkey_answer_is_recorded_with_its_trigger()
    {
        var t = new Talk();
        string u = t.Remote(1, "Сколько стоит подписка?");
        string r = t.StartHotkey(u);
        t.ShortDelta(r, "Не знаю.");
        t.Done(r, "Не знаю.");

        Assert.Equal("hotkey", Assert.Single(t.History.Entries).Current.Trigger);
    }

    [Fact]
    public void Three_questions_in_a_row_give_three_entries_shown_newest_first()
    {
        var t = new Talk();
        t.AutoAnswer(t.Remote(1, "Первый вопрос."), "Ответ 1.");
        t.AutoAnswer(t.Remote(12, "Второй вопрос."), "Ответ 2.");
        t.AutoAnswer(t.Remote(24, "Третий вопрос."), "Ответ 3.");

        Assert.Equal(3, t.History.Entries.Count);
        var view = HistoryViewBuilder.Build(t.History.Entries);
        Assert.Equal(["Третий вопрос.", "Второй вопрос.", "Первый вопрос."], view.Select(v => v.QuestionText).ToArray());
        Assert.Equal(["Ответ 3.", "Ответ 2.", "Ответ 1."], view.Select(v => v.AnswerText).ToArray());
        Assert.Equal("12:30:00", view[0].TimeText);
        Assert.Equal("автоответ", view[0].TriggerText);
    }

    [Fact]
    public void Question_of_several_phrases_is_recorded_in_full_without_truncation()
    {
        var t = new Talk();
        string last = "";
        for (int i = 0; i < 30; i++) last = t.Remote(1 + i * 2.5, $"Фраза номер {i:D2} про базу данных.");

        t.AutoAnswer(last, "Ответ.");

        string question = Assert.Single(t.History.Entries).Question;
        Assert.True(question.Length > QuestionGroup.DisplayMaxChars);
        Assert.StartsWith("Фраза номер 00", question);
        Assert.EndsWith("Фраза номер 29 про базу данных.", question);
        Assert.DoesNotContain("…", question);
    }

    [Fact]
    public void Not_needed_cancelled_failed_and_empty_answers_are_not_recorded()
    {
        var t = new Talk();
        string u = t.Remote(1, "Расскажите про индексы.");

        string notNeeded = t.StartAuto(u);
        t.Cancel(notNeeded, ProtocolConstants.CancelNotNeeded);

        string stopped = t.StartHotkey(u);
        t.ShortDelta(stopped, "Начало ответа");
        t.Cancel(stopped, "stop");

        string failed = t.StartHotkey(u);
        t.ShortDelta(failed, "Ещё начало");
        t.State.Apply(new ErrorMessage(Talk.Sid, "llm_timeout", "Модель не ответила вовремя", true, failed));

        string empty = t.StartHotkey(u);
        t.Done(empty, "   ");

        string noText = t.StartHotkey(u);
        t.Cancel(noText, "superseded");                         // вытеснен, но текста не было

        Assert.Empty(t.History.Entries);
    }

    [Fact]
    public void Retried_search_updates_the_entry_in_place()
    {
        var t = new Talk();
        string r = t.AutoAnswer(t.Remote(1, "Какая версия актуальна?"), "Семнадцатая.");
        Assert.Null(Assert.Single(t.History.Entries).Current.Details);

        t.State.Apply(new AnswerDone(Talk.Sid, r, "Семнадцатая.", "Подробности.", true, false));   // повтор поиска

        var entry = Assert.Single(t.History.Entries);
        Assert.Equal("Подробности.", entry.Current.Details);
        Assert.Empty(entry.Previous);
        Assert.Equal(1, entry.Revision);
        Assert.Equal("Какая версия актуальна?", entry.Question);
    }

    // ---------- вытеснение продолжением вопроса ----------

    [Fact]
    public void Continued_question_after_done_answer_is_one_entry_with_the_previous_version()
    {
        var t = new Talk();
        string q1 = t.Remote(1, "Расскажите про ваш опыт с PostgreSQL.");        // до 2 с
        t.AutoAnswer(q1, "Ответ про опыт.");
        string q2 = t.Remote(5, "Например, как вы настраивали репликацию.");     // с 5 с: 3 с после конца первой
        t.AutoAnswer(q2, "Ответ про опыт и репликацию.");

        var entry = Assert.Single(t.History.Entries);
        Assert.Equal("Расскажите про ваш опыт с PostgreSQL. Например, как вы настраивали репликацию.", entry.Question);
        Assert.Equal("Ответ про опыт и репликацию.", entry.Current.Answer);
        var previous = Assert.Single(entry.Previous);
        Assert.Equal("Ответ про опыт.", previous.Answer);
        Assert.Equal("Расскажите про ваш опыт с PostgreSQL.", previous.Question);
        Assert.False(previous.Interrupted);
    }

    [Fact]
    public void Chain_of_three_phrases_is_one_entry_with_two_previous_versions()
    {
        var t = new Talk();
        t.AutoAnswer(t.Remote(1, "Первая фраза."), "Ответ 1.");
        t.AutoAnswer(t.Remote(4, "Вторая фраза."), "Ответ 2.");
        t.AutoAnswer(t.Remote(7, "Третья фраза."), "Ответ 3.");

        var entry = Assert.Single(t.History.Entries);
        Assert.Equal("Первая фраза. Вторая фраза. Третья фраза.", entry.Question);
        Assert.Equal("Ответ 3.", entry.Current.Answer);
        Assert.Equal(["Ответ 1.", "Ответ 2."], entry.Previous.Select(v => v.Answer).ToArray());
    }

    [Fact]
    public void Answer_superseded_in_flight_is_kept_as_an_interrupted_previous_version()
    {
        var t = new Talk();
        string q1 = t.Remote(1, "Расскажите про индексы.");
        string r1 = t.StartAuto(q1);
        t.ShortDelta(r1, "Индексы ускоряют поиск.");
        t.DetailsDelta(r1, "Подробно: B-tree, hash");                           // подробности ещё идут
        string q2 = t.Remote(4, "И про партиционирование.");
        t.Cancel(r1, "superseded");                                              // сервер: сначала отмена старого…
        string r2 = t.StartAuto(q2);                                             // …затем старт нового
        t.ShortDelta(r2, "Индексы и партиции.");
        t.Done(r2, "Индексы и партиции.");

        var entry = Assert.Single(t.History.Entries);
        Assert.Equal("Расскажите про индексы. И про партиционирование.", entry.Question);
        Assert.Equal("Индексы и партиции.", entry.Current.Answer);
        var previous = Assert.Single(entry.Previous);
        Assert.Equal("Индексы ускоряют поиск.", previous.Answer);
        Assert.Equal("Расскажите про индексы.", previous.Question);
        Assert.True(previous.Interrupted);
        Assert.Equal("Подробно: B-tree, hash", previous.Details);
    }

    [Fact]
    public void Superseded_answer_stays_in_history_when_the_new_one_never_arrives()
    {
        var t = new Talk();
        string r1 = t.StartAuto(t.Remote(1, "Расскажите про индексы."));
        t.ShortDelta(r1, "Индексы ускоряют поиск.");
        t.Cancel(r1, "superseded");
        string r2 = t.StartAuto(t.Remote(4, "И про партиции."));
        t.State.Apply(new ErrorMessage(Talk.Sid, "llm_timeout", "Модель не ответила вовремя", true, r2));

        var entry = Assert.Single(t.History.Entries);
        Assert.Equal("Индексы ускоряют поиск.", entry.Current.Answer);
        Assert.True(entry.Current.Interrupted);
    }

    [Fact]
    public void Hotkey_over_a_streaming_answer_keeps_it_and_the_new_answer_to_the_same_question_joins_it()
    {
        // Сервер при запросе клавиши отменяет старый ответ уже после нового старта: старый request_id потом игнорируется.
        var t = new Talk();
        string u = t.Remote(1, "Расскажите про индексы.");
        string r1 = t.StartAuto(u);
        t.ShortDelta(r1, "Индексы ускоряют");

        string r2 = t.BeginHotkey();
        t.Cancel(r1, "superseded");
        t.State.Apply(new AnswerStarted(Talk.Sid, r2, u, "hotkey"));
        t.ShortDelta(r2, "Индексы ускоряют поиск по таблице.");
        t.Done(r2, "Индексы ускоряют поиск по таблице.");

        var entry = Assert.Single(t.History.Entries);
        Assert.Equal("Индексы ускоряют поиск по таблице.", entry.Current.Answer);
        Assert.Equal("hotkey", entry.Current.Trigger);
        var previous = Assert.Single(entry.Previous);
        Assert.Equal("Индексы ускоряют", previous.Answer);
        Assert.True(previous.Interrupted);
    }

    [Fact]
    public void Hotkey_request_displacing_a_streaming_answer_records_it_once()
    {
        var t = new Talk();
        string u = t.Remote(1, "Расскажите про индексы.");
        string r1 = t.StartAuto(u);
        t.ShortDelta(r1, "Индексы ускоряют");

        string r2 = t.BeginHotkey();                                             // вытеснение без answer_cancelled впереди
        t.Cancel(r1, "superseded");                                              // позже — игнорируется (запрос уже чужой)
        t.State.Apply(new AnswerStarted(Talk.Sid, r2, u, "hotkey"));
        t.Done(r2, "Готовый ответ.");

        var entry = Assert.Single(t.History.Entries);
        Assert.Single(entry.Previous);
        Assert.Equal("Готовый ответ.", entry.Current.Answer);
    }

    [Fact]
    public void Hotkey_repeat_on_the_same_question_is_a_new_version_of_the_same_entry()
    {
        var t = new Talk();
        string u = t.Remote(1, "Сколько стоит подписка?");
        t.AutoAnswer(u, "Девятьсот рублей.");
        string r = t.StartHotkey(u);
        t.ShortDelta(r, "Девятьсот рублей в месяц.");
        t.Done(r, "Девятьсот рублей в месяц.");

        var entry = Assert.Single(t.History.Entries);
        Assert.Equal("Девятьсот рублей в месяц.", entry.Current.Answer);
        Assert.Equal("Девятьсот рублей.", Assert.Single(entry.Previous).Answer);
        Assert.Equal("Сколько стоит подписка?", entry.Question);
    }

    // ---------- границы окна продолжения ----------

    [Theory]
    [InlineData(2.0 + 4.0, 1)]       // ровно 4 с после конца отвеченной реплики — ещё продолжение
    [InlineData(2.0 + 4.1, 2)]       // 4,1 с — новый вопрос
    [InlineData(2.0 + 0.5, 1)]
    public void Continuation_window_is_four_seconds_from_the_end_of_the_answered_phrase(double secondStart, int entries)
    {
        var t = new Talk();
        t.AutoAnswer(t.Remote(1, "Первый вопрос."), "Ответ 1.");                 // конец на 2 с
        t.AutoAnswer(t.Remote(secondStart, "Второй вопрос."), "Ответ 2.");

        Assert.Equal(entries, t.History.Entries.Count);
    }

    [Fact]
    public void Significant_own_reply_between_phrases_ends_the_question_but_filler_does_not()
    {
        var withReply = new Talk();
        withReply.AutoAnswer(withReply.Remote(1, "Первый вопрос."), "Ответ 1.");
        withReply.Me(2.5, "Сейчас отвечу на это подробно");
        withReply.AutoAnswer(withReply.Remote(4, "Второй вопрос."), "Ответ 2.");

        var withFiller = new Talk();
        withFiller.AutoAnswer(withFiller.Remote(1, "Первый вопрос."), "Ответ 1.");
        withFiller.Me(2.5, "Угу");
        withFiller.AutoAnswer(withFiller.Remote(4, "Второй вопрос."), "Ответ 2.");

        Assert.Equal(2, withReply.History.Entries.Count);
        Assert.Single(withFiller.History.Entries);
    }

    [Fact]
    public void Short_reply_does_not_open_or_prolong_the_window()
    {
        var t = new Talk();
        t.AutoAnswer(t.Remote(1, "Первый вопрос."), "Ответ 1.");
        t.Remote(3, "Ага.");                                                     // в окне, но короткая
        t.AutoAnswer(t.Remote(9, "Второй вопрос."), "Ответ 2.");                 // от конца первой — 7 с

        Assert.Equal(2, t.History.Entries.Count);
    }

    [Fact]
    public void Real_phrase_after_a_short_reply_still_continues_when_it_is_inside_the_window()
    {
        var t = new Talk();
        t.AutoAnswer(t.Remote(1, "Первый вопрос."), "Ответ 1.");
        t.Remote(2.5, "Ага.");
        t.AutoAnswer(t.Remote(4, "Второй вопрос."), "Ответ 2.");                 // 2 с после конца первой

        var entry = Assert.Single(t.History.Entries);
        Assert.Equal("Первый вопрос. Второй вопрос.", entry.Question);
    }

    // ---------- сеанс приложения ----------

    [Fact]
    public void Same_utterance_ids_in_a_new_server_session_do_not_merge_with_old_entries()
    {
        var t = new Talk();
        t.AutoAnswer(t.Remote(1, "Старый вопрос.", id: "u_remote_1"), "Старый ответ.");

        t.Connect("s_B");                                                        // новая серверная сессия: идентификаторы заново
        t.AutoAnswer(t.Remote(1, "Новый вопрос.", id: "u_remote_1"), "Новый ответ.");

        Assert.Equal(2, t.History.Entries.Count);
        Assert.Equal(["Старый вопрос.", "Новый вопрос."], t.History.Entries.Select(e => e.Question).ToArray());
    }

    [Fact]
    public void History_is_limited_to_the_last_200_entries()
    {
        var t = new Talk();
        for (int i = 0; i < 205; i++) t.AutoAnswer(t.Remote(i * 10 + 1, $"Вопрос {i}."), $"Ответ {i}.");

        var entries = t.History.Entries;

        Assert.Equal(200, entries.Count);
        Assert.Equal("Вопрос 5.", entries[0].Question);                          // пять старейших вытеснены
        Assert.Equal("Вопрос 204.", entries[^1].Question);
        Assert.Equal(AnswerHistory.DefaultCapacity, entries.Count);
    }

    [Fact]
    public void Clear_empties_the_history_and_it_keeps_working_afterwards()
    {
        var t = new Talk();
        t.AutoAnswer(t.Remote(1, "Первый вопрос."), "Ответ 1.");

        t.History.Clear();

        Assert.Empty(t.History.Entries);
        t.AutoAnswer(t.Remote(20, "Второй вопрос."), "Ответ 2.");
        Assert.Equal("Второй вопрос.", Assert.Single(t.History.Entries).Question);
    }

    [Fact]
    public void Entries_snapshot_does_not_change_under_the_reader()
    {
        var t = new Talk();
        t.AutoAnswer(t.Remote(1, "Первый вопрос."), "Ответ 1.");
        var before = t.History.Entries;

        t.AutoAnswer(t.Remote(20, "Второй вопрос."), "Ответ 2.");

        Assert.Single(before);
        Assert.Equal(2, t.History.Entries.Count);
    }

    // ---------- представление ----------

    [Fact]
    public void View_marks_previous_versions_and_unfinished_ones()
    {
        var t = new Talk();
        string r1 = t.StartAuto(t.Remote(1, "Первая фраза."));
        t.ShortDelta(r1, "Начало ответа");
        t.Cancel(r1, "superseded");                                              // не дописан
        string r2 = t.StartAuto(t.Remote(4, "Вторая фраза."));
        t.ShortDelta(r2, "Второй ответ.");
        t.Done(r2, "Второй ответ.");
        t.AutoAnswer(t.Remote(7, "Третья фраза."), "Третий ответ.");

        var item = Assert.Single(HistoryViewBuilder.Build(t.History.Entries));

        Assert.True(item.HasPrevious);
        Assert.Equal("Третий ответ.", item.AnswerText);
        Assert.Equal("Прежний ответ (заменён уточнённым)", item.Previous[0].Title);          // ближайшая прежняя — первой
        Assert.Equal("Второй ответ.", item.Previous[0].AnswerText);
        Assert.Equal("Прежний ответ (заменён уточнённым), не дописан", item.Previous[1].Title);
        Assert.Equal("Начало ответа", item.Previous[1].AnswerText);
    }

    [Fact]
    public void View_gives_details_links_sources_and_tags()
    {
        var t = new Talk();
        string r = t.StartAuto(t.Remote(1, "Какая версия актуальна?"));
        t.ShortDelta(r, "Семнадцатая.");
        t.State.Apply(new SourcesMessage(Talk.Sid, r,
        [
            new SourceItem("Сайт PostgreSQL", "https://www.postgresql.org/", ""),
            new SourceItem("Опасная", "javascript:alert(1)", ""),
        ]));
        const string details = "Вышла в 2024, см. [релиз](https://www.postgresql.org/about/news/).";
        t.DetailsDelta(r, details);
        t.State.Apply(new AnswerDone(Talk.Sid, r, "Семнадцатая.", details, true, false));

        var item = Assert.Single(HistoryViewBuilder.Build(t.History.Entries));

        Assert.True(item.HasDetails);
        Assert.Equal(details, item.DetailsText);
        Assert.Contains(item.DetailsSegments, s => s.Link is not null);
        Assert.Equal(["1. Сайт PostgreSQL"], item.Sources.Select(s => s.Label).ToArray());
        Assert.Equal(["уточнено"], item.Tags);
    }
}
