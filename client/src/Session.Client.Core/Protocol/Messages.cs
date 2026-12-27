namespace Session.Client.Core.Protocol;

// ---------- Сообщения клиента → сервер (shared/protocol.md §4) ----------

public abstract record ClientMessage;

/// <summary>
/// Точка возобновления в <c>hello</c> (§1.2): последний отправленный до разрыва seq канала и его время захвата.
/// Пара seq/время канала задаётся вместе или не задаётся (кадров канала ещё не было).
/// </summary>
public sealed record ResumeInfo(uint? MicSeq, ulong? MicTimeUs, uint? RemoteSeq, ulong? RemoteTimeUs);

/// <summary>
/// Первое сообщение после Upgrade. Токен в нём не передаётся (только HTTP Bearer).
/// <para>
/// Возобновление (этап 3): <paramref name="SessionId"/> и <paramref name="Resume"/> задаются только вместе;
/// <paramref name="LastAck"/> — последнее значение <c>pong.ack_seq</c>, полученное клиентом.
/// </para>
/// </summary>
public sealed record HelloMessage(
    string Client,
    int Version = ProtocolConstants.Version,
    string? SessionId = null,
    ResumeInfo? Resume = null,
    ChannelAck? LastAck = null) : ClientMessage;

public sealed record StartMessage(string SessionId) : ClientMessage;

public sealed record PauseMessage(string SessionId) : ClientMessage;

public sealed record ResumeMessage(string SessionId) : ClientMessage;

public sealed record StopMessage(string SessionId) : ClientMessage;

/// <param name="UtteranceId">Если не задан, сервер берёт последнюю финальную реплику собеседника.</param>
public sealed record RequestAnswerMessage(string SessionId, string RequestId, string? UtteranceId = null) : ClientMessage;

/// <param name="AutoAnswer">Этап 2: null — поле не передаётся (сервер оставляет прежнее/по умолчанию выключено).</param>
public sealed record SetOutputsMessage(string SessionId, bool Short, bool Details, bool Voice, bool? AutoAnswer = null) : ClientMessage;

/// <summary>Этап 2: повторить поиск и подробности для уже готового ответа (тот же <c>request_id</c>).</summary>
public sealed record RetrySearchMessage(string SessionId, string RequestId) : ClientMessage;

public sealed record PingMessage(string PingId) : ClientMessage;

// ---------- События сервер → клиент (shared/protocol.md §5) ----------

public abstract record ServerMessage;

/// <summary>Последний непрерывно принятый сервером seq по каналам; отсутствующий канал = кадров не было.</summary>
public sealed record ChannelAck(uint? Mic, uint? Remote)
{
    public uint? For(AudioChannel channel) => channel == AudioChannel.Mic ? Mic : Remote;
}

public sealed record HelloAck(
    int Version,
    string SessionId,
    ulong ServerTimeUs,
    string AudioFormat,
    int FrameMs,
    IReadOnlyList<string> Features,
    int VadPauseMs,
    int MaxAudioBufferS,
    ChannelAck? AckSeq) : ServerMessage;

public sealed record TranscriptPartial(
    string SessionId,
    AudioChannel Source,
    string UtteranceId,
    string Text,
    ulong TStartUs,
    ulong TEndUs) : ServerMessage;

public sealed record TranscriptFinal(
    string SessionId,
    AudioChannel Source,
    string UtteranceId,
    string Text,
    ulong TStartUs,
    ulong TEndUs) : ServerMessage;

public sealed record AnswerStarted(string SessionId, string RequestId, string UtteranceId, string Trigger) : ServerMessage;

public enum AnswerPart
{
    Short,
    Details,
}

public sealed record AnswerDelta(string SessionId, string RequestId, AnswerPart Part, long Seq, string Delta) : ServerMessage;

public sealed record AnswerDone(
    string SessionId,
    string RequestId,
    string Short,
    string? Details,
    bool Corrected,
    bool WithoutSources) : ServerMessage;

public sealed record AnswerCancelled(string SessionId, string RequestId, string Reason) : ServerMessage;

public enum AsrStatus
{
    Starting,
    Ready,
    Degraded,
    Unavailable,
}

public sealed record AsrStatusMessage(string SessionId, AsrStatus Status, string? Message) : ServerMessage;

/// <summary>Состояние поиска (этап 2, <c>search_status.status</c>).</summary>
public enum SearchStatusKind
{
    Started,
    Completed,
    Empty,
    Failed,
    Cancelled,
}

/// <param name="Query">Поисковый запрос (только при <c>started</c>); в интерфейсе не показывается.</param>
/// <param name="Message">Короткое безопасное описание сбоя (при <c>failed</c>).</param>
public sealed record SearchStatusMessage(
    string SessionId,
    string RequestId,
    SearchStatusKind Status,
    string? Query,
    string? Message) : ServerMessage;

/// <summary>Источник из поиска. Адрес — абсолютный http(s) без учётных данных (проверено разбором).</summary>
public sealed record SourceItem(string Title, string Url, string Snippet);

/// <summary>Новый список источников заменяет прежний (в том числе при повторе поиска).</summary>
public sealed record SourcesMessage(string SessionId, string RequestId, IReadOnlyList<SourceItem> Items) : ServerMessage;

public sealed record ErrorMessage(string? SessionId, string Code, string Message, bool Retryable, string? RequestId) : ServerMessage;

public sealed record Pong(string SessionId, string PingId, ChannelAck? AckSeq) : ServerMessage;

public enum GapReason
{
    SeqGap,
    BufferExpired,
    SessionExpired,
}

/// <summary>
/// Дыра в принятом звуке канала (этап 3): интервал <c>[t_start, t_end)</c> по шкале клиента не дошёл до сервера
/// (после возобновления буфер досылки истёк). Клиент показывает отметку в транскрипте.
/// </summary>
public sealed record GapMessage(string SessionId, AudioChannel Source, ulong TStartUs, ulong TEndUs, GapReason Reason) : ServerMessage;

public static class ProtocolConstants
{
    public const int Version = 1;
    public const string AudioFormat = "pcm16_mono_16000";
    public const int MaxTextMessageBytes = 256 * 1024;
    public const string DefaultClientName = "Session.Client/1.0";

    // Возможности из hello_ack.features, которые клиент использует только при их наличии.
    public const string FeatureAutoAnswer = "auto_answer";
    public const string FeatureSearch = "search";

    /// <summary>Есть только в <c>hello_ack</c> успешного возобновления прежней сессии (shared/protocol.md §1.2).</summary>
    public const string FeatureResume = "resume";

    /// <summary>Закрытие: <c>session_id</c> из <c>hello</c> неизвестен, истёк или сессия завершена (§6.3).</summary>
    public const int CloseSessionNotFound = 4404;

    // Коды ошибок, на которые клиент реагирует особо.
    public const string ErrorAudioGap = "audio_gap";

    /// <summary>Сбой поиска: тот же факт уже приходит как <c>search_status=failed</c>, ответ из-за него не падает.</summary>
    public const string ErrorSearchUnavailable = "search_unavailable";

    public const string ErrorInvalidState = "invalid_state";

    public const string ErrorRequestInProgress = "request_in_progress";

    public const string CancelNotNeeded = "not_needed";
}
