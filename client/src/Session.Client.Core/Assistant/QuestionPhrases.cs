using System.Text.RegularExpressions;

namespace Session.Client.Core.Assistant;

/// <summary>
/// Признаки вопроса и продолжения вопроса по тексту реплики собеседника (задача 18). Нужны, чтобы граница группы
/// проходила по смыслу, а не только по паузам.
/// Правила и списки слов повторяют серверные (<c>answer.py</c>: <c>is_question_like</c>, <c>is_continuation_phrase</c> и
/// их списки слов) — синхронно с сервером, задача 18; меняя список здесь, менять его и там. Совпадение проверяет
/// общая таблица фраз в <c>ContinuousSpeechTests</c> (ожидания сняты с реального запуска сервера).
/// Принцип: при сомнении реплика — не вопрос и продолжение (лучше склеить лишнее, чем потерять часть вопроса).
/// </summary>
public static partial class QuestionPhrases
{
    /// <summary>Просьбы и приказы: реплика с такой формой — вопрос/просьба, где бы слово ни стояло.</summary>
    private static readonly HashSet<string> RequestWords = new(StringComparer.Ordinal)
    {
        "приведи", "приведите", "расскажи", "расскажите", "объясни", "объясните", "опиши", "опишите",
        "назови", "назовите", "поясни", "поясните", "перечисли", "перечислите", "скажи", "скажите",
        "подскажи", "подскажите", "раскрой", "раскройте", "сформулируй", "сформулируйте",
        "охарактеризуй", "охарактеризуйте", "докажи", "докажите", "сравни", "сравните",
    };

    /// <summary>
    /// Вопросительные слова в начале предложения. «Как/когда/что/где/кто/чем/сколько» сюда не входят: без «?» они чаще
    /// открывают повествовательное предложение («Когда мы проектировали…», «Что касается…»). С «?» — вопрос по общему правилу.
    /// </summary>
    private static readonly HashSet<string> StrongQuestionStarters = new(StringComparer.Ordinal) { "почему", "зачем", "отчего" };

    /// <summary>Предложение с «почему/зачем/отчего»/«что такое» в начале — вопрос, если в нём не меньше стольких слов («Почему.» — запинка).</summary>
    private const int QuestionStartMinWords = 3;

    /// <summary>Союзы и частицы в начале предложения не мешают определить вопрос.</summary>
    private static readonly HashSet<string> LeadingConjunctions = new(StringComparer.Ordinal) { "а", "и", "но", "ну", "тогда" };

    /// <summary>Первое слово реплики, которое присоединяет её к предыдущему вопросу.</summary>
    private static readonly HashSet<string> ContinuationStarters = new(StringComparer.Ordinal)
    {
        "и", "также", "дополнительно", "еще", "плюс", "причем", "или", "либо", "например", "кроме",
    };

    /// <summary>Первые два слова реплики, которые присоединяют её к вопросу («в том» — «в том числе», «имейте в» — «имейте в виду»).</summary>
    private static readonly HashSet<string> ContinuationPairs = new(StringComparer.Ordinal)
    {
        "а также", "а еще", "то есть", "при этом", "в том", "ну и",
        "обратите внимание", "обрати внимание", "имейте в", "имей в",
    };

    /// <summary>Просьбы-уточнения: вопросом не считаются, но продолжают его.</summary>
    private static readonly HashSet<string> ContinuationVerbs = new(StringComparer.Ordinal)
    {
        "учти", "учтите", "учитывайте", "помните", "помни",
    };

    /// <summary>Запинки и вводные слова: реплика только из них не открывает новый вопрос.</summary>
    private static readonly HashSet<string> FillerWords = new(StringComparer.Ordinal)
    {
        "ну", "вот", "значит", "э", "ээ", "эээ", "эм", "м", "мм", "ммм", "гм", "смотрите",
        "итак", "короче", "в", "общем", "как", "бы", "это", "самое", "типа", "так", "да",
        "слушайте", "скажем", "собственно", "ладно", "хорошо",
    };

    /// <summary>Междометия и вводные слова, которые отбрасываются в начале реплики перед проверкой присоединяющих слов.</summary>
    private static readonly HashSet<string> LeadingFillers = new(StringComparer.Ordinal)
    {
        "ну", "вот", "значит", "э", "ээ", "эээ", "эм", "м", "мм", "ммм", "гм", "итак", "короче", "слушайте", "смотрите",
    };

    /// <summary>Сколько первых слов просматривается в поиске просьбы-продолжения («Пожалуйста, приведите…»).</summary>
    private const int ContinuationRequestWords = 3;

    /// <summary>
    /// Реплика — вопрос или просьба: «?» в тексте; слово-просьба в любом месте; предложение, которое начинается с
    /// «почему/зачем/отчего» либо «что такое» (не короче 3 слов, ведущие «а/и/но/ну/тогда» не считаются).
    /// </summary>
    public static bool IsQuestion(string text)
    {
        if (text.Contains('?')) return true;
        if (Words(text).Any(RequestWords.Contains)) return true;

        foreach (string sentence in SentenceSplitRegex().Split(text))
        {
            // Слова с дефисом («где-то», «почему-то») не разбиваются на части.
            var words = HyphenWordRegex().Matches(Normalize(sentence)).Select(m => m.Value).ToList();
            int skip = 0;
            while (skip < words.Count && LeadingConjunctions.Contains(words[skip])) skip++;
            words = words.GetRange(skip, words.Count - skip);

            if (words.Count >= QuestionStartMinWords
                && (StrongQuestionStarters.Contains(words[0]) || (words[0] == "что" && words[1] == "такое")))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Реплика продолжает вопрос, а не начинает новый: первая буква строчная (или букв нет); только запинки;
    /// после ведущих запинок — присоединяющее слово или пара («и», «а также», «при этом», «в том числе»…);
    /// либо в первых трёх словах просьба или «учтите/помните».
    /// </summary>
    public static bool IsContinuation(string text)
    {
        char first = text.FirstOrDefault(char.IsLetter);
        if (first == '\0' || char.IsLower(first)) return true;

        var words = Words(text);
        if (words.Count == 0 || words.All(FillerWords.Contains)) return true;

        // Ведущие запинки («Ну, и ещё…», «Значит, приведите…») не мешают признакам ниже.
        int skip = 0;
        while (words.Count - skip > 1 && LeadingFillers.Contains(words[skip])) skip++;
        words = words.GetRange(skip, words.Count - skip);

        if (ContinuationStarters.Contains(words[0])) return true;
        if (words.Count > 1 && ContinuationPairs.Contains($"{words[0]} {words[1]}")) return true;
        return words.Take(ContinuationRequestWords).Any(w => ContinuationVerbs.Contains(w) || RequestWords.Contains(w));
    }

    private static string Normalize(string text) => text.ToLowerInvariant().Replace('ё', 'е');

    private static List<string> Words(string text) => WordRegex().Matches(Normalize(text)).Select(m => m.Value).ToList();

    [GeneratedRegex(@"\w+")]
    private static partial Regex WordRegex();

    [GeneratedRegex(@"[\w-]+")]
    private static partial Regex HyphenWordRegex();

    [GeneratedRegex(@"[.!…]+")]
    private static partial Regex SentenceSplitRegex();
}
