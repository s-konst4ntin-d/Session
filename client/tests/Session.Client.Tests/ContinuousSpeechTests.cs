using Session.Client.Core.Assistant;
using Session.Client.Core.Session;

namespace Session.Client.Tests;

/// <summary>
/// Задача 18: граница вопроса в поле «Собеседник» и истории — по смыслу, а не только по паузам. Мягкий предел группы 120 с
/// (начало вопроса не отбрасывается), закрытие на реплике-вопросе, окно продолжения 4 с только для незакрытого вопроса или продолжения.
/// Правила те же, что у сервера (часть A задачи 18).
/// </summary>
public class ContinuousSpeechTests
{
    private static double SpanSeconds(IReadOnlyList<TranscriptEntry> group) =>
        group.Count == 0 ? 0 : (group[^1].TEndUs - group[0].TStartUs) / 1_000_000.0;

    private static IReadOnlyList<TranscriptEntry> Group(Talk t) =>
        QuestionGroup.Find(t.State.Snapshot.Transcript, t.State.Snapshot.Answered);

    // ---------- длинные вопросы и мягкий предел ----------

    [Fact]
    public void Long_question_of_fifty_seconds_with_hesitations_is_one_group_without_cutting_the_start()
    {
        // Шесть фраз с запинками и паузами до 3 с, «?» только в конце: ничего не закрывает вопрос и не отбрасывается.
        var t = new Talk();
        t.Remote(0, "Значит, у нас есть большая система.", duration: 8);
        t.Remote(9, "Она работает в нескольких регионах.", duration: 8);
        t.Remote(20, "Эээ, там возникла проблема с данными.", duration: 8);
        t.Remote(29, "Мы пока не поняли причину.", duration: 8);
        t.Remote(40, "Ну, вот.", duration: 4);
        t.Remote(46, "Как бы вы подошли к решению?", duration: 4);

        var group = Group(t);

        Assert.Equal(6, group.Count);
        Assert.True(SpanSeconds(group) >= 50, $"{SpanSeconds(group)} с");
        Assert.StartsWith("Значит, у нас есть большая система.", t.View().RemoteText);
        Assert.EndsWith("Как бы вы подошли к решению?", t.View().RemoteText);
    }

    [Fact]
    public void Continuous_monologue_of_150_seconds_closes_the_group_at_the_soft_limit_without_cutting_the_start()
    {
        // Видео/лекция: фразы по 9 с без пауз, вопросов нет. До 120 с в группе все фразы с начала.
        var t = new Talk();
        for (int i = 0; i < 17; i++)
        {
            t.Remote(1 + i * 9, $"Дальше мы рассмотрим тему номер {i} подробнее.", duration: 9);
            var group = Group(t);

            Assert.True(SpanSeconds(group) <= 120, $"после фразы {i}: {SpanSeconds(group)} с");
            if (i < 13) Assert.Equal(i + 1, group.Count);                 // 9·13 = 117 с: ничего не отброшено
            if (i == 12) Assert.Contains("номер 0 ", group[0].Text);       // показ обрезается до 400 символов, группа — нет
            if (i == 13) Assert.Single(group);                            // 126 с > 120: группа закрыта, начинается новая
        }

        Assert.Equal(4, Group(t).Count);                                  // фразы 13–16 (новая группа)
        Assert.DoesNotContain("номер 12 ", string.Join(" ", Group(t).Select(e => e.Text)));
    }

    [Fact]
    public void Monologue_with_answers_after_every_phrase_keeps_the_start_and_closes_at_the_soft_limit()
    {
        var t = new Talk();
        for (int i = 0; i < 17; i++)
        {
            string u = t.Remote(1 + i * 9, $"Дальше мы рассмотрим тему номер {i} подробнее.", duration: 9);
            t.AutoAnswer(u, $"Ответ {i}.");
            var group = Group(t);

            Assert.True(SpanSeconds(group) <= 120, $"после фразы {i}: {SpanSeconds(group)} с");
            if (i < 13) Assert.Equal(i + 1, group.Count);                 // окно продолжения склеивает, начало не отбрасывается
        }
    }

    [Theory]
    [InlineData(60.0, 2)]      // 0–60 и 60–120: ровно 120 с — предел включительно
    [InlineData(61.0, 1)]      // 0–60 и 61–121: 121 с — не уместилась, начинает новую группу
    public void Soft_limit_is_120_seconds_from_the_start_of_the_first_phrase(double secondStart, int count)
    {
        var t = new Talk();
        t.Remote(0, "Первая часть рассказа.", duration: 60);
        t.Remote(secondStart, "Вторая часть рассказа.", duration: 60);

        Assert.Equal(count, Group(t).Count);
    }

    [Fact]
    public void A_single_phrase_longer_than_the_limit_is_kept()
    {
        var t = new Talk();
        t.Remote(0, "Очень долгая фраза.", duration: 30);

        Assert.Equal("Очень долгая фраза.", t.View().RemoteText);
    }

    // ---------- закрытие на вопросе ----------

    [Fact]
    public void Unrelated_phrase_after_a_question_starts_a_new_group_even_without_an_answer()
    {
        var t = new Talk();
        t.Remote(1, "Как у вас дела?");
        t.Remote(3, "Мы запускаем новый проект.");

        Assert.Equal("Мы запускаем новый проект.", t.View().RemoteText);
    }

    [Fact]
    public void Answered_closed_question_followed_by_an_unrelated_phrase_in_two_seconds_is_a_new_question()
    {
        var t = new Talk();
        t.AutoAnswer(t.Remote(1, "Какой срок исковой давности?"), "Три года.");      // конец на 2 с

        t.Remote(4, "Спасибо за внимание.");                                          // через 2 с — внутри окна 4 с

        Assert.Equal("Спасибо за внимание.", t.View().RemoteText);
    }

    [Fact]
    public void Unrelated_phrase_after_an_answered_closed_question_gives_a_separate_history_entry()
    {
        var t = new Talk();
        t.AutoAnswer(t.Remote(1, "Какой срок исковой давности?"), "Три года.");
        t.AutoAnswer(t.Remote(4, "Расскажите про вашу компанию."), "Мы делаем ПО.");   // просьба — продолжение!

        Assert.Single(t.History.Entries);

        t.AutoAnswer(t.Remote(7, "Спасибо за внимание."), "Пожалуйста.");

        Assert.Equal(2, t.History.Entries.Count);
        Assert.Equal("Спасибо за внимание.", t.History.Entries[^1].Question);
    }

    [Fact]
    public void Continuation_window_still_joins_a_phrase_to_an_answered_statement()
    {
        // Отвеченная реплика — не вопрос: правило окна 4 с (задача 16) действует как раньше.
        var t = new Talk();
        t.AutoAnswer(t.Remote(1, "Сейчас обсудим базы данных."), "Ответ.");

        t.Remote(4, "Спасибо за внимание.");

        Assert.Equal("Сейчас обсудим базы данных. Спасибо за внимание.", t.View().RemoteText);
    }

    [Fact]
    public void Multi_phrase_question_from_task_16_is_still_one_group()
    {
        var t = new Talk();
        t.Remote(1, "Как решения КС и ВС влияют на практику применения закона?");     // конец 2 с
        t.Remote(3, "Приведите примеры из судебной практики.");
        t.Remote(5, "Дополнительно приведите пример из своего опыта.");

        Assert.Equal(
            "Как решения КС и ВС влияют на практику применения закона? Приведите примеры из судебной практики. Дополнительно приведите пример из своего опыта.",
            t.View().RemoteText);
    }

    [Fact]
    public void Multi_phrase_question_from_task_16_is_one_group_when_a_fast_model_answers_each_phrase()
    {
        var t = new Talk();
        t.AutoAnswer(t.Remote(1, "Как решения КС и ВС влияют на практику применения закона?"), "Ответ 1.");
        t.AutoAnswer(t.Remote(3, "Приведите примеры из судебной практики."), "Ответ 2.");
        t.AutoAnswer(t.Remote(5, "Дополнительно приведите пример из своего опыта."), "Ответ 3.");

        var entry = Assert.Single(t.History.Entries);
        Assert.Equal(
            "Как решения КС и ВС влияют на практику применения закона? Приведите примеры из судебной практики. Дополнительно приведите пример из своего опыта.",
            entry.Question);
        Assert.Equal("Ответ 3.", entry.Current.Answer);
        Assert.Equal(2, entry.Previous.Count);
    }

    [Theory]
    [InlineData("и ещё уточнение про сроки.")]
    [InlineData("И ещё про сроки.")]
    [InlineData("А также про сроки.")]
    [InlineData("Дополнительно про сроки.")]
    [InlineData("Например, по гражданскому кодексу.")]
    public void Question_followed_by_a_clarification_is_one_group(string clarification)
    {
        var t = new Talk();
        t.Remote(1, "Какой срок исковой давности?");
        t.Remote(3, clarification);

        Assert.Equal($"Какой срок исковой давности? {clarification}", t.View().RemoteText);
    }

    [Fact]
    public void Question_and_clarification_after_an_answer_are_one_entry()
    {
        var t = new Talk();
        t.AutoAnswer(t.Remote(1, "Какой срок исковой давности?"), "Три года.");
        t.AutoAnswer(t.Remote(3, "И ещё уточнение про сроки."), "Три года, с оговорками.");

        var entry = Assert.Single(t.History.Entries);
        Assert.Equal("Какой срок исковой давности? И ещё уточнение про сроки.", entry.Question);
    }

    [Fact]
    public void Short_reply_after_a_question_does_not_start_a_new_group()
    {
        var t = new Talk();
        t.Remote(1, "Какой срок исковой давности?");
        t.Remote(3, "Ага.");
        t.Remote(5, "И ещё про сроки.");

        // «Ага» внутри группы остаётся (как раньше), но группу не разрывает.
        Assert.Equal("Какой срок исковой давности? Ага. И ещё про сроки.", t.View().RemoteText);
    }

    [Fact]
    public void Significant_own_reply_still_closes_the_group()
    {
        var t = new Talk();
        t.Remote(1, "Какой срок исковой давности?");
        t.Me(3, "Сейчас отвечу на это подробно");
        t.Remote(6, "и ещё про сроки.");

        Assert.Equal("и ещё про сроки.", t.View().RemoteText);
    }

    [Fact]
    public void A_group_without_questions_is_not_split_by_phrases()
    {
        var t = new Talk();
        t.Remote(1, "Сегодня поговорим о базах данных.");
        t.Remote(3, "Начнём с индексов.");

        Assert.Equal("Сегодня поговорим о базах данных. Начнём с индексов.", t.View().RemoteText);
    }

    // ---------- признаки вопроса и продолжения ----------

    /// <summary>
    /// Общая таблица «фраза → вопрос?, продолжение?»: ожидания сняты с реального запуска серверных
    /// <c>is_question_like</c> и <c>is_continuation_phrase</c> (задача 18, после круга 2 части A). Клиент обязан совпадать.
    /// </summary>
    [Theory]
    [InlineData("Что такое индекс?", true, false)]
    [InlineData("Приведите примеры из судебной практики.", true, true)]
    [InlineData("Объясни, как это работает.", true, true)]
    [InlineData("Почему так происходит и что с этим делать.", true, false)]
    [InlineData("А зачем нам это нужно", true, false)]
    [InlineData("Как работает сборщик мусора?", true, false)]
    [InlineData("Когда вы приедете?", true, false)]
    [InlineData("Как работает сборщик мусора", false, false)]
    [InlineData("Как видите, это работает.", false, false)]
    [InlineData("Как правило, нагрузка растёт к вечеру.", false, false)]
    [InlineData("Как бы.", false, true)]
    [InlineData("Почему.", false, false)]
    [InlineData("Мы посмотрим, как это работает на практике.", false, false)]
    [InlineData("Ну... значит, э-э.", false, true)]
    [InlineData("Эм... Ну вот.", false, true)]
    [InlineData("Когда мы проектировали систему, столкнулись с проблемой нагрузки.", false, false)]
    [InlineData("Что касается архитектуры, у нас микросервисы на Go.", false, false)]
    [InlineData("Где-то год назад мы перешли на новую базу.", false, false)]
    [InlineData("Кто-то из коллег предложил другой подход.", false, false)]
    [InlineData("Как только мы запустили сервис, нагрузка выросла.", false, false)]
    [InlineData("Чем больше нагрузка, тем дольше ответ.", false, false)]
    [InlineData("Сколько бы мы ни старались, очередь росла.", false, false)]
    [InlineData("Почему-то это всегда ломается по пятницам.", false, false)]
    [InlineData("Как-то раз мы потеряли данные.", false, false)]
    [InlineData("И ещё уточнение.", false, true)]
    [InlineData("и ещё сроки", false, true)]
    [InlineData("А также про исключения.", false, true)]
    [InlineData("А ещё про сроки.", false, true)]
    [InlineData("Дополнительно приведите пример из своего опыта.", true, true)]
    [InlineData("Кроме того, нужны сроки.", false, true)]
    [InlineData("То есть как именно?", true, true)]
    [InlineData("Например, в трудовом праве.", false, true)]
    [InlineData("При этом учтите нагрузку на запись.", false, true)]
    [InlineData("В том числе для составных ключей.", false, true)]
    [InlineData("Ну, значит, смотрите.", false, true)]
    [InlineData("Значит, приведите примеры.", true, true)]
    [InlineData("Учтите нагрузку на запись.", false, true)]
    [InlineData("Обратите внимание на сроки.", false, true)]
    [InlineData("Имейте в виду исключения.", false, true)]
    [InlineData("Пожалуйста, учтите это.", false, true)]
    [InlineData("Сегодня на улице хорошая погода.", false, false)]
    [InlineData("Почему небо голубое?", true, false)]
    [InlineData("Давайте перейдём к другой теме.", false, false)]
    [InlineData("Как бы вы её решили?", true, false)]
    [InlineData("Дальше посмотрим на систему охлаждения.", false, false)]
    public void Question_and_continuation_detection_matches_the_server(string text, bool isQuestion, bool isContinuation)
    {
        Assert.Equal(isQuestion, QuestionPhrases.IsQuestion(text));
        Assert.Equal(isContinuation, QuestionPhrases.IsContinuation(text));
    }

    [Theory]
    [InlineData("Это правда?»", true)]                         // «?» в тексте, закрывающая кавычка не мешает
    [InlineData("А почему так получилось у нас", true)]       // ведущее «А» не считается
    [InlineData("Что такое репликация", true)]
    [InlineData("Расскажите про репликацию.", true)]
    [InlineData("Мы запускаем новый проект.", false)]
    [InlineData("", false)]
    public void Question_detection_extra(string text, bool expected) =>
        Assert.Equal(expected, QuestionPhrases.IsQuestion(text));

    [Theory]
    [InlineData("по гражданскому кодексу", true)]            // строчная первая буква
    [InlineData("«и ещё»", true)]
    [InlineData("123 вопроса", true)]                         // первая буква строчная
    [InlineData("", true)]                                    // букв нет вовсе
    [InlineData("А вы где работали?", false)]
    [InlineData("Спасибо за внимание.", false)]
    public void Continuation_detection_extra(string text, bool expected) =>
        Assert.Equal(expected, QuestionPhrases.IsContinuation(text));

    [Fact]
    public void Limits_are_in_sync_with_the_server()
    {
        Assert.Equal(120_000_000, QuestionGroup.MaxSpanUs);
        Assert.Equal(4_000_000, QuestionGroup.ContinueWindowUs);
    }
}
