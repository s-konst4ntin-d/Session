using System.Text.RegularExpressions;
using Session.Client.Core.Protocol;
using Session.Client.Core.Session;

namespace Session.Client.Core.Assistant;

/// <summary>
/// Текущий вопрос собеседника по транскрипту: все подряд идущие реплики «Собеседника» после последней значимой
/// реплики «Вы» (не поверх речи собеседника и не эхо, задача 19) и после последнего вопроса, на который уже получен
/// ответ. Границы те же, что у сервера
/// (<c>answer.py::_question_group</c>), чтобы панель показывала то, на что отвечает модель.
/// </summary>
public static partial class QuestionGroup
{
    /// <summary>Короткие реплики собеседника, на которые отвечать не нужно («ага», «понятно»…).</summary>
    private static readonly HashSet<string> ShortReplies = new(StringComparer.Ordinal)
    {
        "ага", "угу", "понятно", "так", "да", "хорошо", "ясно", "ладно", "окей", "ок",
    };

    private const int ShortReplyMaxWords = 2;

    /// <summary>Реплики «Вы», которые не считаются содержательными и границу не создают.</summary>
    private static readonly HashSet<string> MicFiller = new(StringComparer.Ordinal) { "угу", "ага", "да", "так" };

    /// <summary>
    /// Допуск перекрытия реплики «Вы» с речью собеседника: пересечение строго длиннее этого — речь поверх собеседника,
    /// вопрос не закрывает; ровно столько — ещё граница. Синхронно с сервером (<c>MIC_OVERLAP_TOLERANCE_US</c>, задача 19).
    /// </summary>
    public const long MicOverlapToleranceUs = 500_000;

    /// <summary>Окно эха вокруг реплики «Вы» (<c>ECHO_WINDOW_US</c>, задача 19).</summary>
    public const long EchoWindowUs = 15_000_000;

    /// <summary>Доля слов «Вы», совпавших со словами собеседника, с которой реплика считается эхом (<c>ECHO_MIN_SHARE</c>).</summary>
    public const double EchoMinShare = 0.5;

    /// <summary>Слова короче этого при проверке эха не учитываются (<c>ECHO_MIN_WORD_CHARS</c>).</summary>
    public const int EchoMinWordChars = 3;

    /// <summary>Меньше стольких учитываемых слов — не эхо (<c>ECHO_MIN_WORDS</c>).</summary>
    public const int EchoMinWords = 2;

    /// <summary>Ограничение показа: длиннее — многоточие в начале и самый свежий хвост.</summary>
    public const int DisplayMaxChars = 400;

    /// <summary>
    /// Реплики текущего вопроса (финалы и черновик последней): после последней отвеченной реплики
    /// (<see cref="AnsweredMarks.Last"/>). Если после неё пока только короткие реплики («ага»), остаётся последний
    /// отвеченный вопрос — от предыдущей границы до отвеченной реплики; он не заменяется. Пусто — реплик собеседника нет.
    /// </summary>
    /// <remarks>
    /// Задача 18: группа закрывается на реплике-вопросе и на мягком пределе <see cref="MaxSpanUs"/> (см.
    /// <see cref="LastQuestion"/>) — как на сервере. Начало вопроса по длине не отбрасывается.
    /// </remarks>
    public static IReadOnlyList<TranscriptEntry> Find(IReadOnlyList<TranscriptEntry> transcript, AnsweredMarks answered)
    {
        if (transcript.Count == 0) return [];

        // Идентификаторы реплик уникальны только внутри серверной сессии, как и контекст сервера.
        int generation = transcript[^1].Generation;
        var items = transcript.Where(e => e.Generation == generation).ToList();

        string? boundary = BoundaryFor(items, answered, out string? shortAfter);
        var group = Collect(items, boundary, shortAfter);
        if (group.Count > 0 || answered.Last is null) return group;

        // Новых реплик собеседника нет (или одни короткие): остаётся последний отвеченный вопрос.
        int answeredIndex = items.FindLastIndex(e => e.Source == AudioChannel.Remote && e.IsFinal && e.UtteranceId == answered.Last);
        if (answeredIndex >= 0)
        {
            group = Collect(items.GetRange(0, answeredIndex + 1), answered.Previous, answered.ContinuedFrom, items);
            if (group.Count > 0) return group;
        }
        return Collect(items, null);                                           // реплика вытеснена из истории
    }

    /// <summary>
    /// Пропуск звука (<c>gap</c>) длиннее этого закрывает вопрос: часть речи не записана, реплики до пропуска к вопросу
    /// после него не относятся (сервер, задача 11, <c>GAP_CLOSES_QUESTION_US</c>, 4 с; протокол §2.2).
    /// </summary>
    public const long GapClosesQuestionUs = 4_000_000;

    /// <summary>
    /// То же, что <see cref="Find(IReadOnlyList{TranscriptEntry}, AnsweredMarks)"/>, но с учётом длинных пропусков звука:
    /// реплики до последнего пропуска длиннее <see cref="GapClosesQuestionUs"/>, лежащего перед последней репликой
    /// собеседника, в вопрос не входят (как на сервере: пропуск после последней реплики вопрос не закрывает).
    /// </summary>
    public static IReadOnlyList<TranscriptEntry> Find(
        IReadOnlyList<TranscriptEntry> transcript, AnsweredMarks answered, IReadOnlyList<TranscriptMark> marks)
    {
        if (transcript.Count == 0) return [];

        int generation = transcript[^1].Generation;
        int lastRemote = -1;
        for (int i = transcript.Count - 1; i >= 0; i--)
        {
            if (transcript[i].Generation == generation && transcript[i].Source == AudioChannel.Remote) { lastRemote = i; break; }
        }
        if (lastRemote < 0) return Find(transcript, answered);

        ulong remoteStart = transcript[lastRemote].TStartUs;
        TranscriptMark? gap = marks
            .Where(m => m.Kind == MarkKind.Gap && m.Generation == generation
                && m.TEndUs - m.TStartUs > (ulong)GapClosesQuestionUs && m.TStartUs <= remoteStart)
            .OrderBy(m => m.TStartUs)
            .LastOrDefault();
        if (gap is null) return Find(transcript, answered);

        var after = transcript.Where(e => e.Generation != generation || e.TStartUs >= gap.TStartUs).ToList();
        return Find(after, answered);
    }

    /// <summary>
    /// Окно продолжения вопроса: реплика собеседника, начатая не позже этого срока (по времени захвата, включительно)
    /// после конца уже отвеченной реплики, продолжает тот же вопрос (сервер, задача 16, <c>ANSWER_QUESTION_CONTINUE_S</c>).
    /// Значение сервер клиенту не передаёт (<c>hello_ack</c> такого поля не имеет, протокол не менялся), поэтому здесь
    /// константа, равная умолчанию сервера. Если на сервере значение изменено, поле «Собеседник» и история разойдутся
    /// с ответом (вопрос в них будет короче) — ответы при этом не страдают.
    /// </summary>
    public const long ContinueWindowUs = 4_000_000;

    /// <summary>
    /// Мягкий предел длины группы: 120 с речи от начала первой реплики до конца последней. Только защита от бесконечного
    /// монолога: начало вопроса не отбрасывается, а группа закрывается — реплика, не уместившаяся в предел, начинает
    /// новую. Длинные вопросы и вопросы с запинками (меньше предела) не обрезаются.
    /// Синхронно с сервером, задача 18 (<c>ANSWER_QUESTION_MAX_SPAN_S</c>, по умолчанию 120 с).
    /// </summary>
    public const long MaxSpanUs = 120_000_000;

    /// <summary>
    /// Группа реплик, на которую отвечает <paramref name="utteranceId"/> (последняя её реплика): с учётом уже отвеченных
    /// вопросов и окна продолжения. Для вопроса, продолженного после ответа, это вся группа вместе с продолжением.
    /// Пусто — реплика не найдена среди финальных реплик собеседника текущей серверной сессии.
    /// </summary>
    public static IReadOnlyList<TranscriptEntry> FindAnswered(
        IReadOnlyList<TranscriptEntry> transcript, int generation, string utteranceId, AnsweredMarks answered)
    {
        var items = transcript.Where(e => e.Generation == generation).ToList();
        int index = items.FindLastIndex(e => e.Source == AudioChannel.Remote && e.IsFinal && e.UtteranceId == utteranceId);
        if (index < 0) return [];

        string? boundary;
        string? shortAfter = null;
        if (answered.Last == utteranceId)
        {
            boundary = answered.Previous;                                      // граница, с которой начинался этот вопрос
            shortAfter = answered.ContinuedFrom;
        }
        else
        {
            int lastIndex = answered.Last is null ? -1
                : items.FindLastIndex(e => e.Source == AudioChannel.Remote && e.IsFinal && e.UtteranceId == answered.Last);
            // Ответ на более раннюю реплику (повтор по клавише): граница неизвестна, действуют только реплики «Вы».
            boundary = lastIndex > index ? null : BoundaryFor(items, answered, out shortAfter);
        }
        return Collect(items.GetRange(0, index + 1), boundary, shortAfter, items);
    }

    /// <summary>
    /// Граница, после которой начинается текущий вопрос: после последней отвеченной реплики, а если первая значимая
    /// реплика собеседника после неё продолжает отвеченный вопрос (окно <see cref="ContinueWindowUs"/>, без значимой
    /// реплики «Вы» между ними) — граница, с которой начинался отвеченный вопрос.
    /// </summary>
    /// <param name="shortAfter">
    /// При продолжении — отвеченная реплика, после которой короткие реплики («ага») в вопрос не входят (как на сервере).
    /// </param>
    internal static string? BoundaryFor(List<TranscriptEntry> items, AnsweredMarks answered, out string? shortAfter)
    {
        shortAfter = null;
        if (answered.Last is null) return null;

        int lastIndex = items.FindLastIndex(e => e.Source == AudioChannel.Remote && e.IsFinal && e.UtteranceId == answered.Last);
        if (lastIndex < 0) return answered.Last;

        var last = items[lastIndex];
        for (int i = lastIndex + 1; i < items.Count; i++)
        {
            var item = items[i];
            if (item.Source == AudioChannel.Mic)
            {
                if (MicBreaks(item, items)) return answered.Last;
                continue;
            }
            if (IsShortReply(item.Text)) continue;                              // «ага» окно не продлевает и не начинает

            // Время захвата: задержки распознавания окно не сдвигают. Начало раньше конца отвеченной — тоже внутри окна.
            bool continues = item.TStartUs <= last.TEndUs || item.TStartUs - last.TEndUs <= (ulong)ContinueWindowUs;
            if (!continues) return answered.Last;

            // Задача 18: если отвеченный вопрос уже закрыт (в нём есть вопрос/просьба), окно продлевает его только для
            // продолжения («И ещё…», «Приведите примеры…»); несвязанная фраза — новый вопрос, даже в пределах окна.
            if (IsClosed(items, lastIndex, answered) && !QuestionPhrases.IsContinuation(item.Text)) return answered.Last;
            shortAfter = answered.Last;
            return answered.Previous;
        }
        return answered.Last;
    }

    /// <summary>Отвеченная группа уже содержит вопрос/просьбу (<see cref="QuestionPhrases.IsQuestion"/>): вопрос закрыт.</summary>
    private static bool IsClosed(List<TranscriptEntry> items, int answeredIndex, AnsweredMarks answered) =>
        Collect(items.GetRange(0, answeredIndex + 1), answered.Previous, answered.ContinuedFrom, items)
            .Any(e => QuestionPhrases.IsQuestion(e.Text));

    /// <summary>Текст вопроса для показа: одной строкой, не длиннее <see cref="DisplayMaxChars"/> (обрезка — в начале).</summary>
    public static string Format(IReadOnlyList<TranscriptEntry> group) => Format(group, DisplayMaxChars);

    /// <summary>
    /// Текст вопроса для показа с отметками пропусков звука («— пропуск N с —») на местах, где они лежат между репликами
    /// вопроса. Отметка до первой и после последней реплики не показывается (там нет разрыва внутри вопроса).
    /// Не длиннее <see cref="DisplayMaxChars"/> (обрезка — в начале).
    /// </summary>
    public static string Format(IReadOnlyList<TranscriptEntry> group, IReadOnlyList<TranscriptMark> marks)
    {
        if (group.Count == 0) return "";
        var parts = new List<string> { group[0].Text };
        for (int i = 1; i < group.Count; i++)
        {
            var previous = group[i - 1];
            var current = group[i];
            foreach (var mark in marks.Where(m => m.Kind == MarkKind.Gap && m.Generation == current.Generation
                         && m.TStartUs >= previous.TStartUs && m.TStartUs < current.TStartUs))
                parts.Add(mark.Text);
            parts.Add(current.Text);
        }
        return Join(parts, DisplayMaxChars);
    }

    /// <summary>Текст вопроса одной строкой, не длиннее <paramref name="maxChars"/> (обрезка — в начале, с многоточием).</summary>
    public static string Format(IReadOnlyList<TranscriptEntry> group, int maxChars) => Join(group.Select(e => e.Text), maxChars);

    private static string Join(IEnumerable<string> parts, int maxChars)
    {
        string text = string.Join(' ', parts.SelectMany(t => t.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
        if (text.Length <= maxChars) return text;

        int start = text.Length - maxChars;
        if (char.IsLowSurrogate(text[start])) start++;                      // не разрывать суррогатную пару
        // Начало по границе слова, если оно рядом: обрывок слова в начале читается хуже многоточия.
        int space = text.IndexOf(' ', start);
        if (!char.IsWhiteSpace(text[start - 1]) && space >= 0 && space - start < 20) start = space + 1;
        return "…" + text[start..].TrimStart();
    }

    /// <summary>«Ага», «понятно», «так, да»: не более двух слов, все из списка коротких реплик.</summary>
    public static bool IsShortReply(string text)
    {
        var words = Words(text);
        return words.Count is > 0 and <= ShortReplyMaxWords && words.All(ShortReplies.Contains);
    }

    /// <param name="context">
    /// Все реплики текущей серверной сессии для проверки перекрытия и эха (<see cref="MicBreaks"/>); <paramref name="items"/> —
    /// их префикс, когда группа собирается «на момент» отвеченной реплики. По умолчанию — сам <paramref name="items"/>.
    /// </param>
    private static List<TranscriptEntry> Collect(
        List<TranscriptEntry> items, string? answeredId, string? shortAfterId = null, List<TranscriptEntry>? context = null)
    {
        context ??= items;
        int end = items.FindLastIndex(e => e.Source == AudioChannel.Remote);
        if (end < 0) return [];

        int start = end;
        while (start > 0)
        {
            var previous = items[start - 1];
            // Содержательная реплика «Вы» — граница, если это не речь поверх собеседника и не эхо (задача 19).
            // Черновики «Вы» сервер не видит: границу не создают.
            if (previous.Source == AudioChannel.Mic && MicBreaks(previous, context)) break;
            start--;
        }

        bool afterAnswered = answeredId is not null;
        if (afterAnswered)
        {
            int answered = items.FindLastIndex(e => e.Source == AudioChannel.Remote && e.IsFinal && e.UtteranceId == answeredId);
            start = Math.Max(start, answered + 1);
        }

        // Продолжение отвеченного вопроса: «ага» после отвеченной реплики в текст вопроса не входит.
        int shortAfter = shortAfterId is null ? -1
            : items.FindLastIndex(e => e.Source == AudioChannel.Remote && e.IsFinal && e.UtteranceId == shortAfterId);

        var group = new List<TranscriptEntry>();
        for (int i = start; i <= end; i++)
            if (items[i].Source == AudioChannel.Remote && !(i > shortAfter && shortAfter >= 0 && IsShortReply(items[i].Text)))
                group.Add(items[i]);

        // «Ага» между отвеченным вопросом и новым в вопрос не входит. Хвостовое «ага» вопрос не меняет.
        if (afterAnswered)
            while (group.Count > 0 && IsShortReply(group[0].Text)) group.RemoveAt(0);

        group = LastQuestion(group);
        while (group.Count > 1 && IsShortReply(group[^1].Text)) group.RemoveAt(group.Count - 1);
        return group;
    }

    /// <summary>
    /// Вопрос закрывается на реплике-вопросе: если в группе уже есть вопрос/просьба, а следующая реплика не его
    /// продолжение (<see cref="QuestionPhrases.IsContinuation"/>), она начинает новую группу. Тем же образом группа
    /// закрывается на мягком пределе <see cref="MaxSpanUs"/>. Короткие реплики («ага») новую группу не начинают.
    /// Начало группы по длине не отбрасывается: пока вопрос не закрыт, в нём все реплики (запинки и паузы не в счёт).
    /// </summary>
    private static List<TranscriptEntry> LastQuestion(List<TranscriptEntry> group)
    {
        int start = 0;
        bool closed = false;
        for (int i = 0; i < group.Count; i++)
        {
            string text = group[i].Text;
            if (IsShortReply(text)) continue;
            bool overLimit = group[i].TEndUs > group[start].TStartUs + (ulong)MaxSpanUs;
            if ((closed && !QuestionPhrases.IsContinuation(text)) || overLimit)
            {
                start = i;
                closed = false;
            }
            if (QuestionPhrases.IsQuestion(text)) closed = true;
        }
        return start == 0 ? group : group.GetRange(start, group.Count - start);
    }

    private static bool IsSignificantMic(string text)
    {
        var words = MicWordRegex().Matches(Normalize(text)).Select(m => m.Value).ToList();
        return words.Count >= 2 && !words.All(MicFiller.Contains);
    }

    /// <summary>
    /// Финальная реплика «Вы» закрывает вопрос (задача 19, как <c>answer.py::_mic_breaks_question</c>), только если она
    /// значимая, не идёт поверх речи собеседника (<see cref="OverlapUs"/> не длиннее <see cref="MicOverlapToleranceUs"/>)
    /// и не эхо его слов (<see cref="IsEcho"/>). Порядок проверок: значимость, перекрытие, эхо. Реплика, не закрывающая
    /// вопрос, остаётся в транскрипте и в контексте как есть.
    /// </summary>
    /// <param name="all">Весь контекст серверной сессии: перекрытие и эхо считаются по репликам собеседника вокруг, а не только внутри группы.</param>
    internal static bool MicBreaks(TranscriptEntry mic, IReadOnlyList<TranscriptEntry> all) =>
        mic.IsFinal && IsSignificantMic(mic.Text)
        && OverlapUs(mic, all) <= MicOverlapToleranceUs
        && !IsEcho(mic, all);

    /// <summary>
    /// Суммарная длина (мкс) пересечения интервала <paramref name="mic"/> с объединением интервалов финальных реплик
    /// собеседника: пересекающиеся интервалы сливаются, двойного счёта нет.
    /// Известное расхождение с сервером: сервер добавляет к финалам все сегменты VAD remote (в том числе распознанные
    /// пустыми) и идущую сейчас речь, а клиенту они недоступны: пустой результат ASR сервер клиенту не отправляет,
    /// интервалов VAD в протоколе нет. Поэтому перекрытие считается только по непустым финальным репликам собеседника;
    /// черновики не учитываются. Реплика «Вы» поверх речи, не попавшей в финал собеседника, на клиенте закроет группу,
    /// хотя сервер её проигнорирует. Полная синхронизация требует передавать клиенту интервалы речи remote (протокол).
    /// </summary>
    internal static long OverlapUs(TranscriptEntry mic, IReadOnlyList<TranscriptEntry> all)
    {
        long end = (long)mic.TEndUs;
        long total = 0;
        long cursor = (long)mic.TStartUs;
        foreach (var item in all
                     .Where(e => e.Source == AudioChannel.Remote && e.IsFinal)
                     .OrderBy(e => e.TStartUs).ThenBy(e => e.TEndUs))
        {
            long begin = Math.Max((long)item.TStartUs, cursor);
            long finish = Math.Min((long)item.TEndUs, end);
            if (finish > begin)
            {
                total += finish - begin;
                cursor = finish;
            }
        }
        return total;
    }

    /// <summary>
    /// Текст «Вы» в значительной части повторяет соседние реплики собеседника (звук собеседника попал в микрофон).
    /// Слова — по <c>\w+</c> в нижнем регистре, «ё» = «е»; берутся слова mic не короче <see cref="EchoMinWordChars"/> букв,
    /// их должно быть не меньше <see cref="EchoMinWords"/>. Эхо — когда не меньше <see cref="EchoMinShare"/> этих слов точно
    /// встречается в финальных репликах собеседника, интервал которых пересекает [начало mic − 15 с; конец mic + 15 с].
    /// </summary>
    internal static bool IsEcho(TranscriptEntry mic, IReadOnlyList<TranscriptEntry> all)
    {
        var words = Words(mic.Text).Where(w => w.Length >= EchoMinWordChars).ToList();
        if (words.Count < EchoMinWords) return false;

        long from = (long)mic.TStartUs - EchoWindowUs;
        long to = (long)mic.TEndUs + EchoWindowUs;
        var remoteWords = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in all)
        {
            if (item.Source == AudioChannel.Remote && item.IsFinal && (long)item.TEndUs >= from && (long)item.TStartUs <= to)
                remoteWords.UnionWith(Words(item.Text));
        }

        return (double)words.Count(remoteWords.Contains) / words.Count >= EchoMinShare;
    }

    private static List<string> Words(string text) => WordRegex().Matches(Normalize(text)).Select(m => m.Value).ToList();

    private static string Normalize(string text) => text.ToLowerInvariant().Replace('ё', 'е');

    [GeneratedRegex(@"\w+")]
    private static partial Regex WordRegex();

    [GeneratedRegex(@"[\w-]+")]
    private static partial Regex MicWordRegex();
}
