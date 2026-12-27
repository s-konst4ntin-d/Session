using Session.Client.Core.Assistant;
using Session.Client.Core.Protocol;

namespace Session.Client.Tests;

/// <summary>
/// Задача 19, часть 3: реплика «Вы» поверх речи собеседника и эхо его слов не разрывают вопрос в поле «Собеседник»
/// и истории. Сценарии и числа те же, что у сервера (<c>server/tests/test_mic_overlap.py</c>). Время — секунды захвата.
/// </summary>
public class MicOverlapTests
{
    private const string Q1 = "Как решения Конституционного Суда РФ и Верховного Суда РФ влияют на толкование и применение экологических норм?";
    private const string Q2 = "Приведите примеры из судебной практики.";
    private const string Q3 = "Дополнительно приведите пример из своего опыта.";

    // Реплики «Вы» длиннее допуска и не похожи на слова собеседника.
    private const string You1 = "Так, мне надо подумать над формулировкой, давайте я сначала вспомню практику";
    private const string You2 = "Погодите, сейчас найду нужную статью в кодексе и вернусь";
    private const string You3 = "Хорошо, записываю вопрос себе в заметки";
    private const string Pause = "Секунду, сейчас скажу";

    private static string[] Texts(Talk t) =>
        QuestionGroup.Find(t.State.Snapshot.Transcript, t.State.Snapshot.Answered).Select(e => e.Text).ToArray();

    /// <summary>Вопрос из трёх фраз собеседника с паузами 1,5 с между ними.</summary>
    private static Talk QuestionWithOverlappingMic()
    {
        var t = new Talk();
        t.Remote(0.0, Q1, duration: 6.0);
        t.Me(1.0, You1, duration: 10.3);
        t.Remote(7.5, Q2, duration: 3.0);
        t.Me(8.0, You2, duration: 3.6);
        t.Remote(11.5, Q3, duration: 3.0);
        t.Me(11.0, You3, duration: 12.0);
        return t;
    }

    // ---------- перекрытие ----------

    [Fact]
    public void Long_mic_speech_over_three_remote_phrases_keeps_one_group()
    {
        var t = QuestionWithOverlappingMic();

        Assert.Equal([Q1, Q2, Q3], Texts(t));
        Assert.Equal($"{Q1} {Q2} {Q3}", t.View().RemoteText);
    }

    [Fact]
    public void Auto_answer_on_the_last_phrase_records_the_whole_question_in_history()
    {
        var t = new Talk();
        t.Remote(0.0, Q1, duration: 6.0);
        t.Me(1.0, You1, duration: 10.3);
        t.Remote(7.5, Q2, duration: 3.0);
        t.Me(8.0, You2, duration: 3.6);
        string last = t.Remote(11.5, Q3, duration: 3.0);

        t.AutoAnswer(last, "Ответ.");

        Assert.Equal($"{Q1} {Q2} {Q3}", Assert.Single(t.History.Entries).Question);
    }

    [Fact]
    public void Mic_speech_stays_in_the_transcript()
    {
        var t = QuestionWithOverlappingMic();

        Assert.Equal(3, t.State.Snapshot.Transcript.Count(e => e.Source == AudioChannel.Mic));
    }

    [Fact]
    public void Known_divergence_mic_over_remote_speech_without_a_remote_final_closes_the_group()
    {
        // Известное расхождение с сервером. Собеседник говорил 3–9 с, но ASR вернул пустой текст: сервер клиенту такой
        // финал не шлёт, интервалов VAD в протоколе нет. Сервер учтёт этот интервал (remote_speech) и «Вы» (4–8 с) вопрос
        // не закроет (группа Q1+Q2); клиент перекрытия не видит, и «Вы» закрывает группу, как реплика в паузе.
        // Тест фиксирует текущее поведение; при передаче интервалов речи remote в протоколе ожидание изменится на [Q1, Q2].
        var t = new Talk();
        t.Remote(0.0, Q1, duration: 2.5);
        t.Me(4.0, You1, duration: 4.0);
        t.Remote(9.5, Q2, duration: 3.0);

        Assert.Equal([Q2], Texts(t));
    }

    [Fact]
    public void Mic_in_a_pause_without_overlap_closes_the_question_as_before()
    {
        var t = new Talk();
        t.Remote(0.0, Q1, duration: 6.0);
        t.Me(6.6, Pause, duration: 1.8);
        t.Remote(9.0, Q2, duration: 3.0);

        Assert.Equal([Q2], Texts(t));
    }

    [Theory]
    [InlineData(5.7, true)]    // заходит на речь собеседника на 0,3 с — в пределах допуска 0,5 с
    [InlineData(5.5, true)]    // ровно 0,5 с — ещё граница (допуск включительно)
    [InlineData(5.2, false)]   // 0,8 с поверх речи — перекрытие, вопрос продолжается
    public void Overlap_tolerance_is_half_a_second(double micStart, bool breaks)
    {
        var t = new Talk();
        t.Remote(0.0, Q1, duration: 6.0);
        t.Me(micStart, Pause, duration: 3.0);
        t.Remote(10.0, Q2, duration: 3.0);

        Assert.Equal(breaks ? [Q2] : [Q1, Q2], Texts(t));
    }

    [Fact]
    public void Overlapping_remote_intervals_are_not_counted_twice()
    {
        // Две реплики собеседника на одном интервале 0–6 с (повторный финал): пересечение с «Вы» 5,7–8,7 равно 0,3 с,
        // а не 0,6 с — границу это не снимает.
        var t = new Talk();
        t.Remote(0.0, Q1, duration: 6.0);
        t.Remote(0.0, "Приведите примеры из практики.", duration: 6.0);
        t.Me(5.7, Pause, duration: 3.0);
        t.Remote(10.0, Q3, duration: 3.0);

        Assert.Equal([Q3], Texts(t));
    }

    [Fact]
    public void Insignificant_mic_never_breaks_the_question()
    {
        var t = new Talk();
        t.Remote(0.0, Q1, duration: 6.0);
        t.Me(6.5, "угу", duration: 0.5);
        t.Remote(9.0, Q2, duration: 3.0);

        Assert.Equal([Q1, Q2], Texts(t));
    }

    [Fact]
    public void Mic_overlapping_a_continuation_after_an_answer_keeps_the_answered_question_open()
    {
        // BoundaryFor: «Вы» (2,0–4,0 с) идёт поверх продолжения собеседника (3–6 с) — вопрос продолжается с начала.
        var t = new Talk();
        string first = t.Remote(0.0, "Как работает индекс в базе данных?", duration: 2.0);
        t.AutoAnswer(first, "Ответ.");
        t.Me(2.0, "мне нужно подумать над этим", duration: 2.0);
        t.Remote(3.0, "Приведите примеры.", duration: 3.0);

        Assert.Equal(["Как работает индекс в базе данных?", "Приведите примеры."], Texts(t));
    }

    [Fact]
    public void Mic_in_a_pause_after_an_answer_starts_a_new_question()
    {
        var t = new Talk();
        string first = t.Remote(0.0, "Как работает индекс в базе данных?", duration: 2.0);
        t.AutoAnswer(first, "Ответ.");
        t.Me(2.2, Pause, duration: 0.7);
        t.Remote(3.0, "Приведите примеры.", duration: 3.0);

        Assert.Equal(["Приведите примеры."], Texts(t));
    }

    // ---------- эхо ----------

    [Fact]
    public void Echo_of_remote_text_in_a_pause_keeps_one_group_and_stays_in_the_transcript()
    {
        var t = new Talk();
        t.Remote(0.0, Q1, duration: 6.0);
        t.Me(6.6, "решения Конституционного Суда влияют на толкование норм", duration: 1.8);
        t.Remote(9.0, Q2, duration: 3.0);

        Assert.Equal([Q1, Q2], Texts(t));
        Assert.Contains(t.State.Snapshot.Transcript, e => e.Text.StartsWith("решения Конституционного Суда", StringComparison.Ordinal));
    }

    /// <summary>Расскажите про индексы… 20–23 с; «Вы» в паузе; затем «и ещё про сроки» (продолжение).</summary>
    private static string[] EchoCase(string micText, double micStart = 23.5, double remoteStart = 26.0)
    {
        var t = new Talk();
        t.Remote(20.0, "Расскажите про индексы в базе данных", duration: 3.0);
        t.Me(micStart, micText, duration: 2.0);
        t.Remote(remoteStart, "и ещё про сроки.", duration: 2.0);
        return Texts(t);
    }

    private static readonly string[] Joined = ["Расскажите про индексы в базе данных", "и ещё про сроки."];
    private static readonly string[] Split = ["и ещё про сроки."];

    [Fact]
    public void Echo_rules_follow_the_server()
    {
        // Все слова повторены → эхо.
        Assert.Equal(Joined, EchoCase("индексы в базе данных"));
        // Ровно половина слов ≥ 3 букв (2 из 4) → эхо; одно из трёх → нет.
        Assert.Equal(Joined, EchoCase("индексы базе секунду подожди"));
        Assert.Equal(Split, EchoCase("индексы сейчас скажу"));
        // Одно содержательное слово — не эхо, даже если оно совпало.
        Assert.Equal(Split, EchoCase("да индексы"));
        // Регистр, пунктуация нормализуются.
        Assert.Equal(Joined, EchoCase("ИНДЕКСЫ, в базе... данных!"));
        // Слова только «Вы» — не эхо.
        Assert.Equal(Split, EchoCase(Pause));
    }

    [Fact]
    public void Echo_is_normalised_with_yo_equal_to_ye()
    {
        var t = new Talk();
        t.Remote(0.0, "Расскажите про ёмкость и объём хранилища", duration: 3.0);
        t.Me(3.5, "емкость и объем хранилища", duration: 2.0);
        t.Remote(6.0, "и ещё про сроки.", duration: 2.0);

        Assert.Equal(["Расскажите про ёмкость и объём хранилища", "и ещё про сроки."], Texts(t));
    }

    [Fact]
    public void Remote_phrases_further_than_fifteen_seconds_do_not_make_an_echo()
    {
        // Та же фраза, но «Вы» через 25 с после неё (окно ±15 с её не достаёт) — это ответ пользователя, а не эхо.
        Assert.Equal(Split, EchoCase("индексы в базе данных", micStart: 45.0, remoteStart: 48.0));
    }

    [Fact]
    public void Echo_window_edge_is_inclusive()
    {
        // Реплика собеседника кончилась ровно за 15 с до начала «Вы» (23 + 15 = 38): ещё в окне.
        Assert.Equal(Joined, EchoCase("индексы в базе данных", micStart: 38.0, remoteStart: 41.0));
        Assert.Equal(Split, EchoCase("индексы в базе данных", micStart: 38.1, remoteStart: 41.0));
    }

    // ---------- синхронизация с сервером ----------

    [Fact]
    public void Constants_are_in_sync_with_the_server()
    {
        Assert.Equal(500_000, QuestionGroup.MicOverlapToleranceUs);
        Assert.Equal(15_000_000, QuestionGroup.EchoWindowUs);
        Assert.Equal(0.5, QuestionGroup.EchoMinShare);
        Assert.Equal(3, QuestionGroup.EchoMinWordChars);
        Assert.Equal(2, QuestionGroup.EchoMinWords);
    }
}
