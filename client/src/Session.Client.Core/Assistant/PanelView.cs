using Session.Client.Core.Processes;
using Session.Client.Core.Protocol;
using Session.Client.Core.Session;
using Session.Client.Core.Transport;

namespace Session.Client.Core.Assistant;

public enum Tone
{
    Neutral,
    Good,
    Warning,
    Bad,
}

/// <summary>Состояние сеанса для строки «Состояние: …»: каждое различается подписью и цветом.</summary>
public enum StateKind
{
    Stopped,
    Connecting,
    Running,
    Paused,
    Stopping,
    Error,
}

/// <summary>Источник под ответом: короткая подпись и безопасный адрес (только http/https).</summary>
public sealed record SourceLinkView(string Label, Uri Uri);

/// <summary>Готовые к показу значения панели: тексты, цвета-тона, доступность кнопок. Без WPF.</summary>
/// <param name="AnswerText">Краткий ответ; пусто, если «Краткий текст» выключен и есть подробности.</param>
/// <param name="AnswerKey">Идентификатор запроса текущего ответа: меняется с новым ответом (сбросить состояние разворота).</param>
/// <param name="AnswerTags">Пометки «уточнено» / «без источников».</param>
/// <param name="DetailsText">Подробности как есть (для проверки и копирования).</param>
/// <param name="DetailsSegments">Подробности с распознанными ссылками.</param>
/// <param name="DetailsStartExpanded">Блок подробностей раскрыт сам: краткий текст выключен, подробности — единственный ответ.</param>
/// <param name="Sources">Строка источников под ответом.</param>
/// <param name="SearchStatusText">«Ищу источники…», «Повторяю поиск…», «По запросу ничего не найдено», «Поиск не удался».</param>
/// <param name="CanRetrySearch">Показать «Повторить поиск».</param>
public sealed record PanelView(
    string RemoteText,
    bool RemoteIsDraft,
    string AnswerText,
    string AnswerStatusText,
    bool AnswerIsError,
    string AnswerQuestionText,
    string ConnectionText,
    Tone ConnectionTone,
    string AsrText,
    Tone AsrTone,
    IReadOnlyList<string> Warnings,
    bool CanStart,
    bool CanPause,
    bool CanResume,
    bool CanStop,
    bool CanRequestAnswer,
    string AnswerKey,
    IReadOnlyList<string> AnswerTags,
    string DetailsText,
    IReadOnlyList<TextSegment> DetailsSegments,
    bool DetailsStartExpanded,
    IReadOnlyList<SourceLinkView> Sources,
    string SearchStatusText,
    Tone SearchTone,
    bool CanRetrySearch)
{
    public bool HasDetails => DetailsText.Length > 0;

    /// <summary>В поле ответа прежний ответ: новый ещё не начал приходить (подпись «Ответ обновляется…» — в <see cref="AnswerStatusText"/>).</summary>
    public bool AnswerIsRefreshing { get; init; }

    /// <summary>Состояние сеанса: «работает», «пауза», «остановлено», «подключение…», «ошибка».</summary>
    public StateKind State { get; init; }

    /// <summary>Подпись состояния без префикса «Состояние: » (строчными буквами).</summary>
    public string StateText { get; init; } = "";

    /// <summary>Момент запуска идущего сеанса; null — сеанс не идёт (длительность 00:00).</summary>
    public DateTimeOffset? SessionStartedAt { get; init; }

    /// <summary>Местное время последней реплики собеседника в текущем вопросе, <c>ЧЧ:ММ:СС</c>; пусто, если реплик нет.</summary>
    public string RemoteTimeText { get; init; } = "";

    /// <summary>«Связь восстановлена» — несколько секунд после обрыва; пусто в остальное время.</summary>
    public string RecoveredText { get; init; } = "";
}

public static class PanelViewBuilder
{
    private const string PreparingText = "Готовлю ответ…";
    private const string WaitingForQuestionEndText = "Жду конца вопроса…";
    internal const string CorrectedTag = "уточнено";
    internal const string WithoutSourcesTag = "без источников";
    private const int QuestionExcerptLength = 80;
    private const int SourceLabelLength = 60;

    /// <param name="session">Состояние клиента последнего запуска; null — запусков ещё не было.</param>
    /// <param name="outputs">Переключатели вывода; null — по умолчанию (краткий текст, автоответ, без подробностей).</param>
    /// <param name="now">Текущее местное время для подписей с отсчётом («звук сохраняется N с»); null — системное.</param>
    public static PanelView Build(
        ControllerSnapshot controller, SessionSnapshot? session, OutputSettings? outputs = null, DateTimeOffset? now = null)
    {
        outputs = (outputs ?? OutputSettings.Default).Normalize();
        var current = now ?? DateTimeOffset.Now;
        var (connectionText, connectionTone) = DescribeConnection(controller, session, current);
        var (asrText, asrTone) = DescribeAsr(controller, session);

        var warnings = new List<string>();
        if (controller.Notice is { } notice) warnings.Add(notice);
        if (controller.Mic.Health is SourceHealth.Lost && controller.Mic.Detail is { } micDetail) warnings.Add(micDetail);
        if (controller.Remote.Health is SourceHealth.WaitingForProcess && controller.Remote.Detail is { } remoteDetail) warnings.Add(remoteDetail);
        if (session?.LastError is { } error && controller.Phase != RunPhase.Stopped) warnings.Add(error.Message);
        if (controller.Phase is RunPhase.Running or RunPhase.Paused && controller.RemoteName is { } app && ProcessTree.IsBrowser(app))
            warnings.Add("Выбран браузер: захватывается звук всех его вкладок, включая музыку и видео.");

        // Пока у нового ответа нет содержимого, остаётся прежний (с пометкой): ответ не исчезает до замены.
        var (answer, refreshing) = ChooseAnswer(session, outputs);
        var (remoteText, remoteIsDraft, remoteTime) = CurrentQuestion(session);
        var (answerText, answerStatus, answerIsError) = refreshing
            ? DescribeRefresh(answer!, session!.Answer!, LastRemoteIsDraft(session), outputs)
            : DescribeAnswer(answer, LastRemoteIsDraft(session), outputs);
        string answerQuestion = DescribeQuestion(session, answer);

        var phase = controller.Phase;
        bool active = phase is RunPhase.Running or RunPhase.Paused;
        var (state, stateText) = DescribeState(controller, session);

        // Подробности, источники, пометки и состояние поиска показываются, только пока включены «Подробности».
        bool details = outputs.Details && answer is not null;
        string detailsText = details ? answer!.Details ?? "" : "";
        var (searchText, searchTone) = details ? DescribeSearch(answer!) : ("", Tone.Neutral);
        var tags = details ? DescribeTags(answer!) : [];
        var sources = details ? DescribeSources(answer!.Sources) : [];
        bool canRetry = details && active
            && !refreshing                          // повтор относится к ответу, который сервер уже заменил
            && answer!.CanRetrySearch
            && session!.Features.Contains(ProtocolConstants.FeatureSearch);

        return new PanelView(
            remoteText, remoteIsDraft,
            answerText, answerStatus, answerIsError, answerQuestion,
            connectionText, connectionTone,
            asrText, asrTone,
            warnings,
            CanStart: phase == RunPhase.Stopped,
            CanPause: phase == RunPhase.Running,
            CanResume: phase == RunPhase.Paused,
            CanStop: phase is RunPhase.Starting or RunPhase.Running or RunPhase.Paused,
            CanRequestAnswer: active,
            AnswerKey: answer?.RequestId ?? "",
            AnswerTags: tags,
            DetailsText: detailsText,
            DetailsSegments: DetailsFormatter.Parse(detailsText),
            DetailsStartExpanded: !outputs.ShowsShortText,
            Sources: sources,
            SearchStatusText: searchText,
            SearchTone: searchTone,
            CanRetrySearch: canRetry)
        {
            AnswerIsRefreshing = refreshing,
            State = state,
            StateText = stateText,
            SessionStartedAt = phase == RunPhase.Stopped ? null : controller.StartedAt,
            RemoteTimeText = remoteTime,
            RecoveredText = DescribeRecovered(controller, session, current),
        };
    }

    /// <summary>Сколько после восстановления связи показывается «Связь восстановлена».</summary>
    public static readonly TimeSpan RecoveredShownFor = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Подписи панели зависят от времени (отсчёт обрыва, исчезновение «Связь восстановлена»): UI должен обновлять панель
    /// по таймеру, пока это так.
    /// </summary>
    public static bool IsTimeDependent(SessionSnapshot? session, DateTimeOffset now) =>
        session is { } s && (s.ConnectionLostAt is not null
            || s.ConnectionRecoveredAt is { } recovered && now - recovered < RecoveredShownFor + TimeSpan.FromSeconds(1));

    private static string DescribeRecovered(ControllerSnapshot controller, SessionSnapshot? session, DateTimeOffset now) =>
        controller.Phase is RunPhase.Running or RunPhase.Paused
        && session is { ConnectionRecoveredAt: { } recovered }
        && session.Connection.Phase == ConnectionPhase.Connected
        && now >= recovered && now - recovered < RecoveredShownFor
            ? "Связь восстановлена"
            : "";

    /// <summary>
    /// «Нет связи, звук сохраняется (N с)»: пока идёт запись и связь потеряна, захват продолжается, а звук копится в
    /// буфере досылки. Сверх объёма буфера (30 с) старый звук вытесняется: «последние 30 с».
    /// </summary>
    private static string DescribeOffline(SessionSnapshot session, DateTimeOffset lostAt, DateTimeOffset now)
    {
        int seconds = Math.Max(0, (int)(now - lostAt).TotalSeconds);
        int limit = session.AudioBufferSeconds;
        return limit > 0 && seconds > limit
            ? $"Нет связи, звук сохраняется (последние {limit} с)"
            : $"Нет связи, звук сохраняется ({seconds} с)";
    }

    /// <summary>
    /// Длительность сеанса для показа: <c>мм:сс</c>, а с часа — <c>ч:мм:сс</c>. Без запуска или при часах, ушедших
    /// назад, — <c>00:00</c>.
    /// </summary>
    public static string FormatDuration(DateTimeOffset? startedAt, DateTimeOffset now)
    {
        if (startedAt is not { } start || now < start) return "00:00";
        var elapsed = now - start;
        int hours = (int)elapsed.TotalHours;
        return hours > 0
            ? $"{hours}:{elapsed.Minutes:00}:{elapsed.Seconds:00}"
            : $"{elapsed.Minutes:00}:{elapsed.Seconds:00}";
    }

    /// <summary>Состояние сеанса одним словом. Сбой соединения (токен отклонён, ошибка) — «ошибка» в любой фазе.</summary>
    private static (StateKind Kind, string Text) DescribeState(ControllerSnapshot controller, SessionSnapshot? session)
    {
        var connection = session?.Connection.Phase;
        if (connection is ConnectionPhase.AuthFailed or ConnectionPhase.Failed && controller.Phase != RunPhase.Stopping)
            return (StateKind.Error, "ошибка");

        return controller.Phase switch
        {
            RunPhase.Stopped => (StateKind.Stopped, "остановлено"),
            RunPhase.Stopping => (StateKind.Stopping, "остановка…"),
            RunPhase.Starting => (StateKind.Connecting, "подключение…"),
            _ when connection is ConnectionPhase.Connecting or ConnectionPhase.Reconnecting or null =>
                (StateKind.Connecting, "подключение…"),
            RunPhase.Paused => (StateKind.Paused, "пауза"),
            _ => (StateKind.Running, "работает"),
        };
    }

    /// <summary>
    /// Что показывать в поле ответа: текущий ответ или, пока у него нет видимого содержимого (ждём первую дельту,
    /// ошибка, отмена), прежний. Готовый ответ (<see cref="AnswerStatus.Done"/>) показывается всегда.
    /// </summary>
    private static (AnswerSnapshot? Answer, bool Refreshing) ChooseAnswer(SessionSnapshot? session, OutputSettings outputs)
    {
        var current = session?.Answer;
        if (current is null || session!.PreviousAnswer is not { } previous) return (current, false);
        if (current.Status == AnswerStatus.Done || HasVisibleContent(current, outputs)) return (current, false);
        return (previous, true);
    }

    /// <summary>В поле ответа уже есть что показать: краткий текст (если он выведен) или подробности (если они включены).</summary>
    private static bool HasVisibleContent(AnswerSnapshot answer, OutputSettings outputs) =>
        outputs.ShowsShortText && answer.Text.Length > 0 || outputs.Details && !string.IsNullOrEmpty(answer.Details);

    private const string RefreshingText = "Ответ обновляется…";

    /// <summary>Прежний ответ на месте нового: текст прежнего, состояние — нового ответа.</summary>
    private static (string Text, string Status, bool IsError) DescribeRefresh(
        AnswerSnapshot previous, AnswerSnapshot current, bool remoteIsDraft, OutputSettings outputs)
    {
        string text = DescribeAnswer(previous, remoteIsDraft, outputs).Text;
        return current.Status switch
        {
            AnswerStatus.Requested or AnswerStatus.Streaming => (text, RefreshingText, false),
            AnswerStatus.Failed => (text, "Не удалось обновить ответ", true),
            _ => (text, DescribeAnswer(current, remoteIsDraft, outputs).Status, false),
        };
    }

    private static (string, Tone) DescribeConnection(ControllerSnapshot controller, SessionSnapshot? session, DateTimeOffset now)
    {
        var status = session?.Connection;
        if (controller.Phase == RunPhase.Stopped)
        {
            return status?.Phase switch
            {
                ConnectionPhase.AuthFailed => ("Токен отклонён сервером. Проверьте токен в настройках.", Tone.Bad),
                ConnectionPhase.Failed => ($"Ошибка соединения{Suffix(status.Detail)}", Tone.Bad),
                null => ("Не запущено", Tone.Neutral),
                _ => ("Остановлено", Tone.Neutral),
            };
        }
        if (controller.Phase == RunPhase.Stopping) return ("Останавливается…", Tone.Neutral);

        // Запись идёт, связь была и пропала: звук копится (в паузе — нет, поэтому там обычная подпись).
        if (controller.Phase == RunPhase.Running
            && status?.Phase is ConnectionPhase.Reconnecting or ConnectionPhase.Connecting
            && session!.ConnectionLostAt is { } lostAt)
            return (DescribeOffline(session, lostAt, now), Tone.Warning);

        return status?.Phase switch
        {
            ConnectionPhase.Connected => ("Соединение установлено", Tone.Good),
            ConnectionPhase.Reconnecting =>
                ($"Нет связи с сервером. Попытка {status.Attempt}, следующая через {Math.Max(1, (int)Math.Round(status.RetryIn.TotalSeconds))} с", Tone.Warning),
            ConnectionPhase.AuthFailed => ("Токен отклонён сервером. Проверьте токен в настройках.", Tone.Bad),
            ConnectionPhase.Failed => ($"Ошибка соединения{Suffix(status.Detail)}", Tone.Bad),
            _ => ("Подключение…", Tone.Neutral),
        };
    }

    private static (string, Tone) DescribeAsr(ControllerSnapshot controller, SessionSnapshot? session)
    {
        if (controller.Phase == RunPhase.Stopped || session?.Asr is not { } asr) return ("Распознавание: —", Tone.Neutral);
        return asr switch
        {
            AsrStatus.Ready => ("Распознавание: работает", Tone.Good),
            AsrStatus.Starting => ("Распознавание: запускается", Tone.Neutral),
            AsrStatus.Degraded => ("Распознавание: с задержками", Tone.Warning),
            AsrStatus.Unavailable => ("Распознавание: недоступно", Tone.Bad),
            _ => ("Распознавание: —", Tone.Neutral),
        };
    }

    private static (string Text, string Status, bool IsError) DescribeAnswer(AnswerSnapshot? answer, bool remoteIsDraft, OutputSettings outputs)
    {
        if (answer is null) return ("", "", false);

        // «Краткий текст» выключен: в поле ответа остаются подробности. Но если подробностей нет (вопрос без
        // фактов, поиск не удался), пользователь не остаётся без ответа: показывается краткий текст.
        bool showShort = outputs.ShowsShortText
            || answer.Status == AnswerStatus.Done && string.IsNullOrEmpty(answer.Details);
        string shown = showShort ? answer.Text : "";

        string status = answer.Status switch
        {
            // Сервер ещё не прислал answer_started.
            AnswerStatus.Requested => PreparingText,
            // Ждём именно то, что будет показано: при режиме «только подробности» краткий текст (в том числе
            // накопленный до переключения) не считается, ожидание держится до первых подробностей.
            AnswerStatus.Streaming when shown.Length == 0 && answer.Details is null && !answer.Incomplete =>
                // Ответ принят в работу, дельт ещё нет. Если собеседник продолжает говорить, сервер (до ~2 с)
                // ждёт конца его реплики, чтобы ответить на полный вопрос.
                remoteIsDraft ? WaitingForQuestionEndText : PreparingText,
            AnswerStatus.Streaming => answer.Incomplete ? "Часть текста потеряна, ответ будет дополнен" : "",
            AnswerStatus.Done => "",
            // «Не нужен» — автоответ решил не отвечать: для пользователя это не отмена.
            AnswerStatus.Cancelled => answer.CancelReason switch
            {
                "superseded" or "local" or ProtocolConstants.CancelNotNeeded => "",
                // Автоответ выключили на ходу: недописанный текст не должен выглядеть готовым ответом.
                SessionState.AutoDisabledReason => shown.Length > 0 ? "Автоответ выключен, ответ прерван" : "",
                _ => "Ответ отменён",
            },
            AnswerStatus.Failed => answer.Text.Length > 0 ? "Ответ получен не полностью" : "Не удалось получить ответ",
            _ => "",
        };

        return (shown, status, answer.Status == AnswerStatus.Failed);
    }

    private static (string, Tone) DescribeSearch(AnswerSnapshot answer)
    {
        if (answer.Status is AnswerStatus.Cancelled or AnswerStatus.Failed) return ("", Tone.Neutral);
        return answer.Search switch
        {
            SearchPhase.Searching => (answer.RetryingSearch ? "Повторяю поиск…" : "Ищу источники…", Tone.Neutral),
            SearchPhase.Completed when answer.IsActive && string.IsNullOrEmpty(answer.Details) => ("Готовлю подробности…", Tone.Neutral),
            // Пустая выдача — явно, но это не сбой.
            SearchPhase.Empty => ("По запросу ничего не найдено", Tone.Neutral),
            SearchPhase.Failed => ("Поиск не удался", Tone.Warning),
            _ => ("", Tone.Neutral),
        };
    }

    private static IReadOnlyList<string> DescribeTags(AnswerSnapshot answer)
    {
        if (answer.Status is AnswerStatus.Cancelled or AnswerStatus.Failed) return [];
        var tags = new List<string>();
        if (answer.Corrected) tags.Add(CorrectedTag);
        if (answer.WithoutSources) tags.Add(WithoutSourcesTag);
        return tags;
    }

    internal static IReadOnlyList<SourceLinkView> DescribeSources(IReadOnlyList<SourceItem> items)
    {
        var views = new List<SourceLinkView>(items.Count);
        foreach (var item in items)
        {
            // Небезопасные адреса (не http/https) не показываются как ссылки, даже если дошли до состояния.
            if (!SourceLinkPolicy.TryParse(item.Url, out var uri)) continue;
            string title = Excerpt(item.Title, SourceLabelLength);
            views.Add(new SourceLinkView($"{views.Count + 1}. {(title.Length == 0 ? uri.Host : title)}", uri));
        }
        return views;
    }

    /// <summary>
    /// «На вопрос: …» — начало финальной реплики собеседника, указанной сервером в <c>answer_started.utterance_id</c>.
    /// Пусто, пока сервер не прислал старт, и если реплика не найдена или ещё не финальна.
    /// </summary>
    private static string DescribeQuestion(SessionSnapshot? session, AnswerSnapshot? answer)
    {
        if (session is null || answer is not { UtteranceId: { } utteranceId }) return "";
        // Автоответ, который решил не отвечать, ничего не показывает — и подпись «На вопрос» тоже.
        if (answer.Status == AnswerStatus.Cancelled
            && (answer.CancelReason == ProtocolConstants.CancelNotNeeded
                || answer.CancelReason == SessionState.AutoDisabledReason && answer.Text.Length == 0))
            return "";
        // С конца: идентификаторы уникальны только внутри серверной сессии, нужна самая свежая.
        for (int i = session.Transcript.Count - 1; i >= 0; i--)
        {
            var entry = session.Transcript[i];
            if (entry.UtteranceId != utteranceId || entry.Source != AudioChannel.Remote) continue;
            if (!entry.IsFinal) return "";
            string excerpt = Excerpt(entry.Text, QuestionExcerptLength);
            return excerpt.Length == 0 ? "" : $"На вопрос: {excerpt}";
        }
        return "";
    }

    /// <summary>Текст в одну строку, не длиннее <paramref name="max"/> символов; обрезка отмечается «…».</summary>
    private static string Excerpt(string text, int max)
    {
        string line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (line.Length <= max) return line;

        int end = max;
        if (char.IsHighSurrogate(line[end - 1])) end--;          // не разрывать суррогатную пару
        return line[..end].TrimEnd() + "…";
    }

    /// <summary>Поле «Собеседник»: весь текущий вопрос (см. <see cref="QuestionGroup"/>); курсив, если последняя реплика — черновик.</summary>
    private static (string Text, bool IsDraft, string Time) CurrentQuestion(SessionSnapshot? session)
    {
        if (session is null) return ("", false, "");
        var group = QuestionGroup.Find(session.Transcript, session.Answered, session.Marks);
        if (group.Count == 0) return ("", false, "");
        string time = group[^1].ReceivedAt?.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) ?? "";
        return (QuestionGroup.Format(group, session.Marks), !group[^1].IsFinal, time);
    }

    /// <summary>Собеседник сейчас продолжает говорить: последняя его реплика ещё черновик.</summary>
    private static bool LastRemoteIsDraft(SessionSnapshot? session)
    {
        if (session is null) return false;
        for (int i = session.Transcript.Count - 1; i >= 0; i--)
        {
            var entry = session.Transcript[i];
            if (entry.Source == AudioChannel.Remote) return !entry.IsFinal;
        }
        return false;
    }

    private static string Suffix(string? detail) => string.IsNullOrWhiteSpace(detail) ? "" : $": {detail}";
}
