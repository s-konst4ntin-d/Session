using Session.Client.Core.Protocol;

namespace Session.Client.Core.Assistant;

/// <summary>Прежняя версия ответа в записи истории (раскрывается по клику).</summary>
/// <param name="Title">«Прежний ответ (заменён уточнённым)»; у не дописанного ответа добавляется «, не дописан».</param>
public sealed record HistoryVersionView(string Title, string QuestionText, string AnswerText);

/// <summary>Запись истории, готовая к показу (без WPF).</summary>
/// <param name="Id">Идентификатор записи (не меняется).</param>
/// <param name="Revision">Меняется, когда запись изменилась (например, ответ уточнён продолжением вопроса).</param>
/// <param name="TimeText">Местное время ответа, <c>ЧЧ:ММ:СС</c>.</param>
/// <param name="TriggerText">«автоответ» или «по клавише».</param>
/// <param name="Tags">«уточнено» / «без источников».</param>
public sealed record HistoryItemView(
    long Id,
    int Revision,
    string TimeText,
    string TriggerText,
    string QuestionText,
    string AnswerText,
    IReadOnlyList<string> Tags,
    string DetailsText,
    IReadOnlyList<TextSegment> DetailsSegments,
    IReadOnlyList<SourceLinkView> Sources,
    IReadOnlyList<HistoryVersionView> Previous)
{
    public bool HasDetails => DetailsText.Length > 0 || Sources.Count > 0;

    public bool HasPrevious => Previous.Count > 0;

    public string TagsText => string.Join(" · ", Tags);

    /// <summary>Заголовок раскрывающегося блока прежних версий.</summary>
    public string PreviousHeader => Previous.Count == 1 ? "Прежняя версия ответа" : $"Прежние версии ответа ({Previous.Count})";
}

public static class HistoryViewBuilder
{
    private const string Replaced = "Прежний ответ (заменён уточнённым)";
    private const string Unfinished = ", не дописан";

    /// <summary>Записи от новых к старым. Текст ответа не меняется и не обрезается: его можно скопировать как есть.</summary>
    public static IReadOnlyList<HistoryItemView> Build(IReadOnlyList<AnswerHistoryEntry> entries)
    {
        var views = new List<HistoryItemView>(entries.Count);
        for (int i = entries.Count - 1; i >= 0; i--) views.Add(Describe(entries[i]));
        return views;
    }

    /// <summary>
    /// Текст кончается завершённым предложением (точка, «!», «?», «…» — возможно, перед закрывающей кавычкой или
    /// скобкой). Вытесненный ответ с таким концом оборванным не считается: пометка «не дописан» ему не нужна.
    /// </summary>
    public static bool EndsWithCompleteSentence(string text)
    {
        string trimmed = text.TrimEnd();
        int end = trimmed.Length;
        while (end > 0 && trimmed[end - 1] is '"' or '\'' or '»' or ')' or ']' or '”') end--;
        return end > 0 && trimmed[end - 1] is '.' or '!' or '?' or '…';
    }

    private static HistoryItemView Describe(AnswerHistoryEntry entry)
    {
        var current = entry.Current;
        var tags = new List<string>();
        if (current.Corrected) tags.Add(PanelViewBuilder.CorrectedTag);
        if (current.WithoutSources) tags.Add(PanelViewBuilder.WithoutSourcesTag);

        string details = current.Details ?? "";
        return new HistoryItemView(
            entry.Id,
            entry.Revision,
            entry.Time.ToString("HH:mm:ss"),
            current.Trigger == "auto" ? "автоответ" : "по клавише",
            current.Question,
            current.Answer,
            tags,
            details,
            DetailsFormatter.Parse(details),
            PanelViewBuilder.DescribeSources(current.Sources),
            entry.Previous
                .Select(v => new HistoryVersionView(
                    v.Interrupted && !EndsWithCompleteSentence(v.Answer) ? Replaced + Unfinished : Replaced, v.Question, v.Answer))
                .Reverse()                                   // ближайшая прежняя версия — первой
                .ToArray());
    }
}
