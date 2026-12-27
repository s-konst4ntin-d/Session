using Session.Client.Core.Assistant;
using Session.Client.Core.Session;

namespace Session.Client.Core.Voice;

/// <summary>Краткий ответ, готовый к озвучиванию.</summary>
/// <param name="Key">Один ключ на весь ответ (серверная сессия клиента + идентификатор запроса).</param>
/// <param name="Text">Только краткий ответ: без подробностей и источников.</param>
public sealed record SpeakableAnswer(string Key, string Text)
{
    /// <summary>Ключ текущего ответа на панели (даже если он ещё не готов); null — ответа нет.</summary>
    public static string? KeyOf(SessionSnapshot? session) =>
        session?.Answer is { } answer ? KeyOf(answer) : null;

    /// <summary>
    /// Ключ по сессии, в которой начат ответ, а не по текущей: если после обрыва связи началась новая серверная сессия,
    /// уже звучащий ответ остаётся тем же и не прерывается.
    /// </summary>
    private static string KeyOf(AnswerSnapshot answer) => $"{answer.Generation}/{answer.RequestId}";

    /// <summary>
    /// Текущий ответ, если его краткая часть завершена: пришёл <c>answer_done</c> либо уже идут подробности (они
    /// стартуют после краткого ответа; без этого при включённых «Подробностях» голос ждал бы поиска и подробностей,
    /// то есть 7–16 с). Недописанный (потерянные дельты), отменённый и пустой ответ не озвучиваются.
    /// </summary>
    public static SpeakableAnswer? From(SessionSnapshot? session)
    {
        if (session?.Answer is not { } answer) return null;

        bool shortFinished = answer.Status == AnswerStatus.Done
            || answer.Status == AnswerStatus.Streaming && !answer.Incomplete && !string.IsNullOrWhiteSpace(answer.Details);
        if (!shortFinished) return null;

        string text = answer.Text.Trim();
        return text.Length == 0 ? null : new SpeakableAnswer(KeyOf(answer), text);
    }
}

/// <summary>
/// Связывает состояние сессии с <see cref="SpeechScheduler"/>: что именно озвучивать и когда сбросить память об
/// озвученных ответах. Без WPF и Windows; вызывается из любых потоков.
/// </summary>
public sealed class VoiceCoordinator
{
    private readonly object _gate = new();
    private readonly SpeechScheduler _scheduler;
    private object? _scope;

    public VoiceCoordinator(SpeechScheduler scheduler)
    {
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
    }

    public bool IsSpeaking => _scheduler.IsSpeaking;

    public string? LastError => _scheduler.LastError;

    /// <summary>
    /// Изменилось состояние контроллера или сессии (<c>CallController.Changed</c>).
    /// </summary>
    /// <param name="scope">Объект сессии (клиент последнего запуска): у каждого запуска идентификаторы запросов начинаются заново.</param>
    /// <param name="session">Снимок состояния сессии; null — запусков ещё не было.</param>
    /// <param name="phase">Фаза контроллера: после остановки сеанса озвучивание прекращается.</param>
    /// <param name="voiceEnabled">Включён ли «Голос».</param>
    public void OnStateChanged(object? scope, SessionSnapshot? session, RunPhase phase, bool voiceEnabled)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(scope, _scope))
            {
                _scope = scope;
                _scheduler.Reset();
            }

            _scheduler.SetEnabled(voiceEnabled);
            if (phase == RunPhase.Stopped)
            {
                _scheduler.Stop();
                return;
            }

            _scheduler.SetCurrentAnswer(SpeakableAnswer.KeyOf(session));
            if (SpeakableAnswer.From(session) is { } answer) _scheduler.Offer(answer.Key, answer.Text);
        }
    }

    /// <summary>Раз в ~50 мс: переключатель «Голос» и уровень канала «Звук звонка» (RMS, dBFS).</summary>
    public void Tick(bool voiceEnabled, double remoteRmsDbfs)
    {
        _scheduler.SetEnabled(voiceEnabled);
        _scheduler.ObserveLevel(remoteRmsDbfs);
    }

    /// <summary>«Стоп голоса»: прерывает озвучивание, ответ не повторяется.</summary>
    public void StopSpeaking() => _scheduler.Stop();
}
