using Session.Client.Core.Protocol;
using Session.Client.Core.Session;

namespace Session.Client.Core.Assistant;

/// <summary>
/// Строка вкладки «Расшифровка»: реплика («Вы»/«Собеседник») или отметка между репликами
/// («— пропуск N с —», «Связь восстановлена, начата новая сессия»; <paramref name="Speaker"/> пуст).
/// </summary>
public sealed record TranscriptLine(string Speaker, string Text, bool IsFinal, bool IsOwn, bool IsMark);

public static class TranscriptLines
{
    /// <summary>
    /// Реплики и отметки одним списком: по серверной сессии клиента, затем по времени начала; отметка раньше реплики с
    /// тем же временем (начало новой сессии стоит перед её репликами). Порядок реплик не меняется.
    /// </summary>
    public static IReadOnlyList<TranscriptLine> Build(SessionSnapshot? session)
    {
        if (session is null) return [];

        var lines = new List<TranscriptLine>(session.Transcript.Count + session.Marks.Count);
        int mark = 0;
        foreach (var entry in session.Transcript)
        {
            while (mark < session.Marks.Count && MarkBefore(session.Marks[mark], entry))
                lines.Add(MarkLine(session.Marks[mark++]));
            lines.Add(new TranscriptLine(entry.Speaker, entry.Text, entry.IsFinal, entry.Source == AudioChannel.Mic, false));
        }
        while (mark < session.Marks.Count) lines.Add(MarkLine(session.Marks[mark++]));
        return lines;
    }

    private static bool MarkBefore(TranscriptMark mark, TranscriptEntry entry) =>
        mark.Generation != entry.Generation ? mark.Generation < entry.Generation : mark.TStartUs <= entry.TStartUs;

    private static TranscriptLine MarkLine(TranscriptMark mark) => new("", mark.Text, true, false, true);
}
