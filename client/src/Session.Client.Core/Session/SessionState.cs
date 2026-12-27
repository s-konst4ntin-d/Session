using System.Text;
using Session.Client.Core.Assistant;
using Session.Client.Core.Protocol;
using Session.Client.Core.Transport;

namespace Session.Client.Core.Session;

/// <summary>Реплика в транскрипте. Черновик (<see cref="IsFinal"/> = false) заменяется финалом с тем же <see cref="UtteranceId"/>.</summary>
/// <param name="Generation">Номер серверной сессии у клиента (растёт при переподключении с новой сессией): идентификаторы реплик уникальны только внутри сессии.</param>
public sealed record TranscriptEntry(
    int Generation,
    string UtteranceId,
    AudioChannel Source,
    string Text,
    bool IsFinal,
    ulong TStartUs,
    ulong TEndUs)
{
    /// <summary>Подпись говорящего: «Вы» / «Собеседник».</summary>
    public string Speaker => Source == AudioChannel.Mic ? "Вы" : "Собеседник";

    /// <summary>Местное время, когда пришло последнее обновление реплики (для подписи «Собеседник · чч:мм:сс»); null — неизвестно.</summary>
    public DateTimeOffset? ReceivedAt { get; init; }
}

public enum MarkKind
{
    /// <summary>Пропуск звука (<c>gap</c> сервера): «— пропуск N с —».</summary>
    Gap,

    /// <summary>Связь восстановлена, но прежняя сессия на сервере истекла: начата новая.</summary>
    NewSession,
}

/// <summary>
/// Служебная отметка между репликами транскрипта (не речь): стоит на своём месте по времени сессии. Не участвует в
/// определении вопроса и ответа, кроме длинного пропуска, закрывающего вопрос (<see cref="QuestionGroup.GapClosesQuestionUs"/>).
/// </summary>
/// <param name="Generation">Номер серверной сессии у клиента (как у <see cref="TranscriptEntry.Generation"/>).</param>
/// <param name="TStartUs">Начало по шкале клиента (для <see cref="MarkKind.NewSession"/> — 0, начало новой сессии).</param>
public sealed record TranscriptMark(int Generation, MarkKind Kind, ulong TStartUs, ulong TEndUs, string Text);

public enum AnswerStatus
{
    /// <summary>Запрос отправлен, ответа ещё нет.</summary>
    Requested,

    /// <summary>Ответ приходит потоком.</summary>
    Streaming,

    Done,

    /// <summary>Отменён (новым запросом, остановкой, пользователем, сменой сессии).</summary>
    Cancelled,

    Failed,
}

/// <summary>Этап поиска источников для ответа (из <c>search_status</c>; при повторе поиска — локально до первого события).</summary>
public enum SearchPhase
{
    /// <summary>Поиск не запускался (вопрос без фактов, подробности выключены) или статус неактуален.</summary>
    None,

    Searching,
    Completed,

    /// <summary>Выдача пуста: это не сбой, источников просто нет.</summary>
    Empty,

    Failed,
    Cancelled,
}

/// <param name="Text">Накопленный краткий ответ (после <c>answer_done</c> — окончательный текст сервера).</param>
/// <param name="Incomplete">Из потока выпала дельта (seq впереди ожидаемого); текст станет полным после <c>answer_done</c>.</param>
public sealed record AnswerSnapshot(
    string RequestId,
    string? UtteranceId,
    string Text,
    string? Details,
    AnswerStatus Status,
    string? CancelReason,
    string? ErrorCode,
    bool Incomplete)
{
    public bool IsActive => Status is AnswerStatus.Requested or AnswerStatus.Streaming;

    /// <summary><c>hotkey</c> — запрос клиента, <c>auto</c> — автоответ сервера.</summary>
    public string Trigger { get; init; } = "hotkey";

    /// <summary>Подробности уточнили краткий ответ («уточнено»).</summary>
    public bool Corrected { get; init; }

    /// <summary>Поиск не удался: ответ без источников. Пустая выдача сюда не относится.</summary>
    public bool WithoutSources { get; init; }

    public IReadOnlyList<SourceItem> Sources { get; init; } = [];

    public SearchPhase Search { get; init; }

    /// <summary>Безопасное описание сбоя поиска от сервера.</summary>
    public string? SearchMessage { get; init; }

    /// <summary>
    /// Номер серверной сессии у клиента, в которой начат ответ. Идентификаторы запросов уникальны только внутри
    /// сессии; ключ ответа (озвучивание, история) не должен меняться, если сессия сменилась, а ответ остался.
    /// </summary>
    public int Generation { get; init; }

    /// <summary>Идёт повтор поиска для уже готового ответа; прежние подробности остаются до первых новых.</summary>
    public bool RetryingSearch { get; init; }

    /// <summary>Повтор поиска возможен: ответ готов, поиск завершился сбоем или пустой выдачей, повтор не идёт.</summary>
    public bool CanRetrySearch =>
        Status == AnswerStatus.Done && !RetryingSearch && Search is SearchPhase.Failed or SearchPhase.Empty;
}

/// <summary>
/// Границы вопросов, на которые уже выдан ответ (как <c>_answered_id</c> сервера): реплики собеседника в текущей
/// серверной сессии. Двигаются только вперёд и не зависят от текущего ответа: новый, неудавшийся или
/// отменённый ответ границу не сбрасывает.
/// </summary>
/// <param name="Last">Последняя отвеченная реплика: следующий вопрос начинается после неё.</param>
/// <param name="Previous">
/// Граница, после которой начинался вопрос, на который ответили последним: прежняя отвеченная реплика, а если вопрос
/// продолжал отвеченный (окно <see cref="QuestionGroup.ContinueWindowUs"/>) — граница продолженного вопроса.
/// </param>
/// <param name="ContinuedFrom">Если последний ответ — на продолжение отвеченного вопроса: отвеченная реплика, после которой «ага» в вопрос не входят.</param>
public sealed record AnsweredMarks(string? Last, string? Previous, string? ContinuedFrom = null)
{
    public static AnsweredMarks None { get; } = new(null, null);
}

public sealed record ErrorInfo(string Code, string Message, bool Retryable, string? RequestId);

/// <summary>Неизменяемый срез состояния для UI.</summary>
public sealed record SessionSnapshot(
    IReadOnlyList<TranscriptEntry> Transcript,
    AnswerSnapshot? Answer,
    ConnectionStatus Connection,
    AsrStatus? Asr,
    string? AsrMessage,
    ErrorInfo? LastError,
    long AudioGapNotices)
{
    /// <summary>Возможности сервера из <c>hello_ack.features</c> текущей сессии (пусто до первого <c>hello_ack</c>).</summary>
    public IReadOnlyList<string> Features { get; init; } = [];

    /// <summary>Границы отвеченных вопросов в текущей серверной сессии.</summary>
    public AnsweredMarks Answered { get; init; } = AnsweredMarks.None;

    /// <summary>Номер серверной сессии у клиента (растёт при каждой новой): идентификаторы запросов уникальны только внутри неё.</summary>
    public int Generation { get; init; }

    /// <summary>Отметки между репликами (пропуски звука, начало новой сессии) в порядке сессий и времени.</summary>
    public IReadOnlyList<TranscriptMark> Marks { get; init; } = [];

    /// <summary>
    /// Когда пропала связь с сервером, которая до того была (идёт переподключение); null — связь есть или её ещё не было.
    /// </summary>
    public DateTimeOffset? ConnectionLostAt { get; init; }

    /// <summary>Когда связь восстановилась после обрыва (для короткого «Связь восстановлена»); null — обрыва не было.</summary>
    public DateTimeOffset? ConnectionRecoveredAt { get; init; }

    /// <summary>Сколько секунд звука сервер гарантирует принять после обрыва (<c>hello_ack.max_audio_buffer_s</c>); 0 — неизвестно.</summary>
    public int AudioBufferSeconds { get; init; }

    /// <summary>
    /// Последний ответ с текстом, который вытеснил текущий ответ. Пока у текущего ответа нет содержимого (ждём первую
    /// дельту, ошибка, отмена), панель показывает этот: ответ не исчезает, пока не пришла замена.
    /// </summary>
    public AnswerSnapshot? PreviousAnswer { get; init; }
}

/// <summary>
/// Состояние сессии без привязки к WPF: транскрипт «Вы»/«Собеседник», текущий ответ, статусы соединения и
/// распознавания, последняя ошибка. Потокобезопасно; <see cref="Changed"/> вызывается из потока, изменившего
/// состояние, вне блокировки — UI должен сам перейти в свой поток.
/// </summary>
public sealed class SessionState
{
    public const int DefaultMaxTranscriptEntries = 2000;

    private readonly object _gate = new();
    private readonly int _maxEntries;
    private readonly TimeProvider _time;
    private readonly List<TranscriptEntry> _entries = [];
    private string? _sessionId;
    private int _generation;
    private AnswerSnapshot? _answer;
    private long _shortSeqNext;
    private long _detailsSeqNext;
    private readonly StringBuilder _details = new();

    // Готовый ответ на момент начала повтора поиска: к нему возвращаемся, если повтор отменён или не принят.
    private AnswerSnapshot? _retryBaseline;

    // Готовый ответ, который вытеснил автоответ: возвращается, если автоответ окажется ненужным (not_needed).
    private AnswerSnapshot? _replacedByAuto;
    private IReadOnlyList<string> _features = [];
    private AnsweredMarks _answered = AnsweredMarks.None;

    // Ответ, вытесненный текущим (показывается, пока у текущего нет содержимого).
    private AnswerSnapshot? _previousAnswer;

    // Журнал вопросов и ответов приложения (живёт дольше этого состояния) и область идентификаторов реплик в нём.
    private AnswerHistory? _history;
    private long _historyScope;
    private ConnectionStatus _connection = new(ConnectionPhase.Connecting);
    private AsrStatus? _asr;
    private string? _asrMessage;
    private ErrorInfo? _lastError;
    private long _gapNotices;
    private SessionSnapshot _snapshot;

    // Возобновление после обрыва (этап 3).
    private readonly List<TranscriptMark> _marks = [];
    private DateTimeOffset? _lostAt;
    private DateTimeOffset? _recoveredAt;
    private int _bufferSeconds;
    private bool _newSessionNote;

    // Запросы ответов текущей серверной сессии, о которых клиент знает (для повторов после возобновления).
    private readonly HashSet<string> _knownRequests = [];

    // Ошибки запросов (код, request_id), уже применённые в текущей серверной сессии: повтор сервера их не дублирует.
    private readonly HashSet<(string Code, string RequestId)> _appliedErrors = [];

    private const int MaxMarks = 200;

    public SessionState(int maxTranscriptEntries = DefaultMaxTranscriptEntries, TimeProvider? time = null)
    {
        if (maxTranscriptEntries <= 0) throw new ArgumentOutOfRangeException(nameof(maxTranscriptEntries));
        _maxEntries = maxTranscriptEntries;
        _time = time ?? TimeProvider.System;
        _snapshot = BuildSnapshot();
    }

    public SessionSnapshot Snapshot
    {
        get { lock (_gate) return _snapshot; }
    }

    public event Action? Changed;

    /// <summary>
    /// Подключает журнал вопросов и ответов: готовые ответы (и вытесненные продолжением) записываются в него.
    /// Журнал принадлежит приложению и переживает это состояние (новый запуск после «Стоп» создаёт новое состояние).
    /// </summary>
    public void AttachHistory(AnswerHistory history)
    {
        ArgumentNullException.ThrowIfNull(history);
        lock (_gate)
        {
            _history = history;
            _historyScope = history.NewScope();
        }
    }

    // ---------- локальные действия ----------

    public void SetConnection(ConnectionStatus status) => Mutate(() =>
    {
        if (_connection == status) return false;

        // Обрыв — это потеря связи, которая была: первое подключение, ещё не удавшееся, обрывом не считается.
        if (status.Phase == ConnectionPhase.Connected)
        {
            if (_lostAt is not null)
            {
                _recoveredAt = _time.GetLocalNow();
                _lostAt = null;
            }
        }
        else if (_connection.Phase == ConnectionPhase.Connected
                 && status.Phase is ConnectionPhase.Reconnecting or ConnectionPhase.Connecting)
        {
            _lostAt = _time.GetLocalNow();
            _recoveredAt = null;
        }
        else if (status.Phase is ConnectionPhase.Stopped or ConnectionPhase.AuthFailed or ConnectionPhase.Failed)
        {
            _lostAt = null;
        }

        _connection = status;
        return true;
    });

    /// <summary>
    /// Прежняя серверная сессия возобновлена: идентификаторы, транскрипт и ответ остаются, меняется только объём буфера
    /// досылки. Повторённые сервером финалы и терминальные события ответов приходят дальше как обычные события.
    /// </summary>
    public void OnSessionResumed(HelloAck ack) => Mutate(() =>
    {
        _newSessionNote = false;
        if (_sessionId != ack.SessionId) return false;     // не наша сессия: возобновлять было нечего
        _features = ack.Features;
        _bufferSeconds = ack.MaxAudioBufferS;
        return true;
    });

    /// <summary>
    /// Сессию на сервере вернуть не удалось (истекла или сервер создал другую): следующая сессия начнётся с пометки
    /// «Связь восстановлена, начата новая сессия» в расшифровке.
    /// </summary>
    public void OnResumeFailed() => Mutate(() =>
    {
        _newSessionNote = true;
        return false;
    });

    /// <summary>
    /// Новая серверная сессия (после каждого <c>hello_ack</c>). Если идентификатор другой — это новая шкала
    /// и новые идентификаторы реплик: черновики удаляются, активный ответ отменяется, история финалов остаётся.
    /// </summary>
    public void OnSessionEstablished(HelloAck ack) => Mutate(() =>
    {
        if (_sessionId == ack.SessionId) return false;

        _sessionId = ack.SessionId;
        _features = ack.Features;
        _bufferSeconds = ack.MaxAudioBufferS;
        _generation++;
        _knownRequests.Clear();                          // идентификаторы запросов уникальны только внутри серверной сессии
        _appliedErrors.Clear();
        if (_newSessionNote)
        {
            // Связь вернулась, но прежняя сессия на сервере истекла: звук обрыва потерян, контекст разговора начат заново.
            _newSessionNote = false;
            AddMark(new TranscriptMark(_generation, MarkKind.NewSession, 0, 0, NewSessionText));
        }
        _entries.RemoveAll(e => !e.IsFinal);
        _answered = AnsweredMarks.None;                  // контекст новой серверной сессии пуст: границ нет
        _previousAnswer = null;                          // ответ прежней сессии на панели не мелькает
        _historyScope = _history?.NewScope() ?? 0;       // идентификаторы реплик новой сессии не пересекаются со старыми

        // Новая серверная сессия не знает прежних запросов: повтор поиска невозможен, автоответ не вернуть.
        RestoreRetryBaseline();
        _replacedByAuto = null;
        if (_answer is { IsActive: true } active)
            _answer = active with { Status = AnswerStatus.Cancelled, CancelReason = "session_changed" };
        else if (_answer is { Search: SearchPhase.Failed or SearchPhase.Empty or SearchPhase.Searching } finished)
            _answer = finished with { Search = SearchPhase.None };
        _asr = null;
        _asrMessage = null;
        return true;
    });

    /// <summary>Пользователь запросил ответ (отправка <c>request_answer</c>): предыдущий ответ вытесняется.</summary>
    public void BeginAnswerRequest(string requestId, string? utteranceId = null) => Mutate(() =>
    {
        StartAnswer(requestId, utteranceId, AnswerStatus.Requested, "hotkey");
        return true;
    });

    /// <summary>
    /// Пользователь повторяет поиск для готового ответа: возвращает его <c>request_id</c> и переводит ответ в
    /// «повтор поиска» (прежние подробности и источники остаются на экране до новых). Null — повтор сейчас
    /// невозможен (нет готового ответа, поиск не завершился сбоем/пустой выдачей, повтор уже идёт).
    /// После этого нужно отправить <c>retry_search</c>; если отправка не удалась — <see cref="FailSearchRetry"/>.
    /// </summary>
    public string? TryBeginSearchRetry()
    {
        string? requestId = null;
        Mutate(() =>
        {
            if (_answer is not { CanRetrySearch: true } a) return false;
            _retryBaseline = a;
            _appliedErrors.RemoveWhere(e => e.RequestId == a.RequestId);   // новая попытка: её ошибки — новые, а не повторы
            _answer = a with { RetryingSearch = true, Search = SearchPhase.Searching, SearchMessage = null };
            _detailsSeqNext = 0;                     // сервер начинает дельты подробностей повтора с seq 0
            _details.Clear();
            requestId = a.RequestId;
            return true;
        });
        return requestId;
    }

    /// <summary>Повтор поиска не отправлен: ответ возвращается в состояние до повтора.</summary>
    public void FailSearchRetry(string requestId) => Mutate(() =>
    {
        if (_answer is not { RetryingSearch: true } a || a.RequestId != requestId) return false;
        RestoreRetryBaseline();
        return true;
    });

    /// <summary>Запрос не удалось отправить (нет соединения): ответ помечается как неудавшийся.</summary>
    public void FailAnswerRequest(string requestId, string message) => Mutate(() =>
    {
        if (_answer is not { IsActive: true } a || a.RequestId != requestId) return false;
        _answer = a with { Status = AnswerStatus.Failed, ErrorCode = "send_failed" };
        _lastError = new ErrorInfo("send_failed", message, true, requestId);
        return true;
    });

    /// <summary>Пользователь отменил ответ (стоп, новая реплика); поздние дельты будут игнорироваться.</summary>
    public void CancelAnswerLocally() => Mutate(() =>
    {
        if (_answer is not { IsActive: true } a) return false;
        _answer = a with { Status = AnswerStatus.Cancelled, CancelReason = "local" };
        return true;
    });

    /// <summary>
    /// Пользователь выключил «Автоответ»: идущий автоответ прерывается (сервер сделает то же), а его недописанный
    /// текст получает пометку, а не выглядит готовым ответом. Поздние события этого запроса игнорируются.
    /// </summary>
    public void CancelActiveAutoAnswer() => Mutate(() =>
    {
        if (_answer is not { IsActive: true, Trigger: "auto" } a) return false;
        _answer = a with { Status = AnswerStatus.Cancelled, CancelReason = AutoDisabledReason };
        return true;
    });

    public const string AutoDisabledReason = "auto_disabled";

    public void ClearError() => Mutate(() =>
    {
        if (_lastError is null) return false;
        _lastError = null;
        return true;
    });

    // ---------- события сервера ----------

    public void Apply(ServerMessage message) => Mutate(() => message switch
    {
        TranscriptPartial m when IsCurrent(m.SessionId) => ApplyTranscript(m.UtteranceId, m.Source, m.Text, false, m.TStartUs, m.TEndUs),
        TranscriptFinal m when IsCurrent(m.SessionId) => ApplyTranscript(m.UtteranceId, m.Source, m.Text, true, m.TStartUs, m.TEndUs),
        AnswerStarted m when IsCurrent(m.SessionId) => ApplyAnswerStarted(m),
        AnswerDelta m when IsCurrent(m.SessionId) => ApplyAnswerDelta(m),
        AnswerDone m when IsCurrent(m.SessionId) => ApplyAnswerDone(m),
        AnswerCancelled m when IsCurrent(m.SessionId) => ApplyAnswerCancelled(m),
        SearchStatusMessage m when IsCurrent(m.SessionId) => ApplySearchStatus(m),
        SourcesMessage m when IsCurrent(m.SessionId) => ApplySources(m),
        AsrStatusMessage m when IsCurrent(m.SessionId) => ApplyAsr(m),
        GapMessage m when IsCurrent(m.SessionId) => ApplyGap(m),
        ErrorMessage m when m.SessionId is null || IsCurrent(m.SessionId) => ApplyError(m),
        _ => false,
    });

    private bool IsCurrent(string sessionId) => sessionId == _sessionId;

    public const string NewSessionText = "Связь восстановлена, начата новая сессия";

    /// <summary>
    /// Пропуск звука: отметка «— пропуск N с —» на своём месте по времени. Сервер шлёт <c>gap</c> отдельно по каналам;
    /// один обрыв двух каналов — одна отметка (как в контексте сервера): пересекающийся интервал не добавляется.
    /// </summary>
    private bool ApplyGap(GapMessage m)
    {
        if (_marks.Any(x => x.Generation == _generation && x.Kind == MarkKind.Gap && x.TStartUs < m.TEndUs && m.TStartUs < x.TEndUs))
            return false;

        // Округление как на сервере (Python round: к чётному), чтобы число в отметке совпадало с «[пропуск N с]» в контексте.
        long seconds = Math.Max(1, (long)Math.Round((m.TEndUs - m.TStartUs) / 1_000_000.0));
        AddMark(new TranscriptMark(_generation, MarkKind.Gap, m.TStartUs, m.TEndUs, $"— пропуск {seconds} с —"));
        return true;
    }

    private void AddMark(TranscriptMark mark)
    {
        // Порядок как у реплик: по сессии, затем по времени начала; при равенстве — после уже имеющихся.
        int position = _marks.Count;
        while (position > 0 && CompareMarks(_marks[position - 1], mark) > 0) position--;
        _marks.Insert(position, mark);
        if (_marks.Count > MaxMarks) _marks.RemoveRange(0, _marks.Count - MaxMarks);
    }

    private static int CompareMarks(TranscriptMark a, TranscriptMark b) =>
        a.Generation != b.Generation ? a.Generation.CompareTo(b.Generation) : a.TStartUs.CompareTo(b.TStartUs);

    private bool ApplyTranscript(string utteranceId, AudioChannel source, string text, bool isFinal, ulong tStart, ulong tEnd)
    {
        var entry = new TranscriptEntry(_generation, utteranceId, source, text, isFinal, tStart, tEnd)
        {
            ReceivedAt = _time.GetLocalNow(),
        };
        int index = _entries.FindIndex(e => e.Generation == _generation && e.UtteranceId == utteranceId);

        if (index >= 0)
        {
            var existing = _entries[index];
            if (existing.IsFinal) return false;                  // дубликат финала или поздний черновик
            if (existing.TStartUs == tStart)
            {
                _entries[index] = entry;                          // тот же слот: позиция не меняется
                return true;
            }
            _entries.RemoveAt(index);
        }

        Insert(entry);
        return true;
    }

    private void Insert(TranscriptEntry entry)
    {
        // Порядок: по сессии, затем по времени начала; при равенстве — после уже имеющихся.
        int position = _entries.Count;
        while (position > 0 && Compare(_entries[position - 1], entry) > 0) position--;
        _entries.Insert(position, entry);

        if (_entries.Count > _maxEntries)
            _entries.RemoveRange(0, _entries.Count - _maxEntries);
    }

    private static int Compare(TranscriptEntry a, TranscriptEntry b) =>
        a.Generation != b.Generation ? a.Generation.CompareTo(b.Generation) : a.TStartUs.CompareTo(b.TStartUs);

    private bool ApplyAnswerStarted(AnswerStarted m)
    {
        if (_answer is { } current && current.RequestId == m.RequestId)
        {
            if (current.Status != AnswerStatus.Requested) return false;   // дубликат
            _answer = current with { UtteranceId = m.UtteranceId, Status = AnswerStatus.Streaming };
            return true;
        }

        // Запросы горячей клавиши создаёт сам клиент и регистрирует их до отправки (BeginAnswerRequest). Старт
        // с trigger=hotkey по неизвестному request_id — это устаревшее событие вытесненного запроса: в любом
        // состоянии текущего ответа (ожидание, поток, готово) оно не должно подменять текущий ответ.
        if (m.Trigger == "hotkey") return false;

        // Горячая клавиша важнее автоответа. Пока запрос клавиши не завершён, автоответ, который сервер успел
        // начать до получения запроса, не подменяет его: сервер всё равно отменит автоответ (superseded) и начнёт
        // ответ на запрос. Иначе нажатие терялось бы.
        if (_answer is { IsActive: true, Trigger: "hotkey" }) return false;

        // Автоответ заменяет готовый ответ; если он окажется ненужным (not_needed), прежний ответ возвращается.
        // Во время повтора поиска «готовым» считается ответ до повтора: сервер вернёт его при отмене повтора.
        //
        // Цепочка автоответов (A готов → r1 вытеснен → r2 вытеснен → r3 не нужен): каждый следующий автоответ
        // вытесняет предыдущий, а не готовый ответ A, поэтому A, сохранённый первым автоответом, остаётся и
        // возвращается. Недоделанный фрагмент r1/r2 не возвращается никогда.
        bool continuesAutoChain = _answer is { Trigger: "auto" } previousAuto
            && (previousAuto.IsActive
                || previousAuto is { Status: AnswerStatus.Cancelled, CancelReason: "superseded" });
        if (!continuesAutoChain)
        {
            var replaced = _answer is { RetryingSearch: true } ? _retryBaseline : _answer;
            _replacedByAuto = replaced is { Status: AnswerStatus.Done } ? replaced : null;
        }
        StartAnswer(m.RequestId, m.UtteranceId, AnswerStatus.Streaming, "auto");
        return true;
    }

    private bool ApplyAnswerDelta(AnswerDelta m)
    {
        if (_answer is not { } a || a.RequestId != m.RequestId) return false;   // чужой ответ
        // Принимается ответ в процессе; для готового ответа — только подробности повтора поиска.
        bool retryDetails = a.RetryingSearch && m.Part == AnswerPart.Details;
        if (!a.IsActive && !retryDetails) return false;                         // отменённый или завершённый ответ

        if (m.Part == AnswerPart.Details)
        {
            if (m.Seq < _detailsSeqNext) return false;
            if (m.Seq > _detailsSeqNext)
            {
                _answer = a with { Incomplete = true };
                return true;
            }
            _detailsSeqNext++;
            _details.Append(m.Delta);
            _answer = a with { Details = _details.ToString(), Status = a.IsActive ? AnswerStatus.Streaming : a.Status };
            return true;
        }

        if (m.Seq < _shortSeqNext) return false;                       // повтор уже принятой дельты
        if (m.Seq > _shortSeqNext)
        {
            // Дельта выпала: дописывать было бы искажением. Полный текст придёт в answer_done.
            _answer = a with { Incomplete = true, Status = AnswerStatus.Streaming };
            return true;
        }
        _shortSeqNext++;
        _answer = a with { Text = a.Text + m.Delta, Status = AnswerStatus.Streaming };
        return true;
    }

    private bool ApplyAnswerDone(AnswerDone m)
    {
        if (_answer is not { } a || a.RequestId != m.RequestId) return AdoptMissedAnswer(m);

        // Повтор уже принятого терминала (сервер повторяет их после возобновления связи): ничего не меняется.
        if (a.Status == AnswerStatus.Done && !a.RetryingSearch && !a.Incomplete
            && a.Text == m.Short && a.Corrected == m.Corrected && a.WithoutSources == m.WithoutSources
            && (m.Details is null || m.Details == a.Details))
            return false;

        // Повторный answer_done того же запроса заменяет подробности и флаги целиком, а не вторая генерация:
        //  - после повтора поиска (новые подробности; без них — подробностей больше нет);
        //  - после отмены повтора (сервер повторяет прежний полный ответ — частичный повтор не остаётся);
        //  - как повтор уже принятого терминала.
        // Ответ с ошибкой подробностей/поиска (не сбой отправки) тоже закрывается готовым ответом: краткий текст
        // у сервера уже был, answer_done приходит после ошибки подробностей.
        bool replay = a.Status == AnswerStatus.Done || a.RetryingSearch;
        bool revive = a.Status == AnswerStatus.Failed && a.ErrorCode != "send_failed";
        if (!a.IsActive && !replay && !revive) return false;                   // отменённый ответ

        _answer = a with
        {
            Text = m.Short,
            Details = m.Details ?? (replay ? null : a.Details),
            Corrected = m.Corrected,
            WithoutSources = m.WithoutSources,
            Status = AnswerStatus.Done,
            ErrorCode = null,
            Incomplete = false,
            RetryingSearch = false,
        };
        if (m.Short.Trim().Length > 0)
        {
            if (a.UtteranceId is { } utteranceId) MarkAnswered(utteranceId);
            RecordHistory(_answer!, interrupted: false);                      // пустые ответы в историю не попадают
        }
        return true;
    }

    /// <summary>
    /// <c>answer_done</c> запроса, которого клиент не видел: пока не было связи, сервер довёл автоответ до конца, и после
    /// возобновления повторяет терминальное событие (<c>answer_started</c> и дельты не повторяются, shared/protocol.md §1.2).
    /// Готовый ответ показывается, чтобы он не пропал. Не показывается, если запрос уже известен (вытесненный, отменённый,
    /// повтор), пока идёт другой ответ, и пустой ответ. Вопрос неизвестен (в событии нет <c>utterance_id</c>): граница
    /// отвеченных вопросов не двигается, в историю ответ не записывается.
    /// </summary>
    private bool AdoptMissedAnswer(AnswerDone m)
    {
        if (_knownRequests.Contains(m.RequestId)) return false;
        if (_answer is { IsActive: true }) return false;
        if (m.Short.Trim().Length == 0) return false;

        // Свои запросы клиент регистрирует до отправки, поэтому неизвестный идентификатор — запрос сервера (автоответ).
        StartAnswer(m.RequestId, null, AnswerStatus.Done, "auto");
        _answer = _answer! with
        {
            Text = m.Short,
            Details = m.Details,
            Corrected = m.Corrected,
            WithoutSources = m.WithoutSources,
        };
        return true;
    }

    /// <summary>
    /// Граница вопроса, как на сервере: двигается вперёд при ответе с непустым кратким текстом и не возвращается
    /// назад (ответ на более раннюю реплику, например повтор по горячей клавише, её не сдвигает). Если ответ — на
    /// продолжение отвеченного вопроса (окно <see cref="QuestionGroup.ContinueWindowUs"/>), началом вопроса остаётся
    /// прежняя граница: цепочка фраз склеивается в один вопрос.
    /// </summary>
    private void MarkAnswered(string utteranceId)
    {
        int index = IndexOfRemote(utteranceId);
        if (index < 0) return;                                           // реплика вытеснена из истории
        int current = _answered.Last is null ? -1 : IndexOfRemote(_answered.Last);
        if (index > current)
        {
            string? boundary = QuestionGroup.BoundaryFor(CurrentGenerationEntries(), _answered, out string? continuedFrom);
            _answered = new AnsweredMarks(utteranceId, boundary, continuedFrom);
        }
    }

    private List<TranscriptEntry> CurrentGenerationEntries() => _entries.Where(e => e.Generation == _generation).ToList();

    private int IndexOfRemote(string utteranceId) => _entries.FindLastIndex(e =>
        e.Generation == _generation && e.Source == AudioChannel.Remote && e.IsFinal && e.UtteranceId == utteranceId);

    /// <summary>
    /// Записывает версию ответа в журнал. Вопрос — вся группа реплик собеседника, на которую отвечали (в том числе
    /// продолжение отвеченного вопроса); до записи границы <see cref="_answered"/> уже сдвинуты.
    /// </summary>
    private void RecordHistory(AnswerSnapshot answer, bool interrupted)
    {
        if (_history is null) return;

        IReadOnlyList<TranscriptEntry> group = answer.UtteranceId is { } id
            ? QuestionGroup.FindAnswered(_entries, _generation, id, _answered)
            : [];
        var version = new HistoryVersion(
            answer.RequestId,
            QuestionGroup.Format(group, int.MaxValue),
            answer.Text,
            string.IsNullOrEmpty(answer.Details) ? null : answer.Details,
            answer.Sources,
            answer.Corrected,
            answer.WithoutSources,
            answer.Trigger,
            interrupted);
        _history.Record(_historyScope, version, group.Select(e => e.UtteranceId).ToArray());
    }

    private bool ApplyAnswerCancelled(AnswerCancelled m)
    {
        if (_answer is not { } a || a.RequestId != m.RequestId) return false;

        if (a.RetryingSearch)
        {
            // Отменён сам запрос во время повтора: показываем ответ, каким он был до повтора.
            RestoreRetryBaseline();
            return true;
        }
        if (!a.IsActive) return false;

        // Автоответ оказался ненужным (реплика собеседника не требует ответа): это не отмена для пользователя.
        // Прежний готовый ответ, который автоответ успел вытеснить, возвращается на место.
        if (m.Reason == ProtocolConstants.CancelNotNeeded && a.Trigger == "auto" && _replacedByAuto is { } previous)
        {
            _answer = previous;
            _replacedByAuto = null;
            return true;
        }
        _answer = a with { Status = AnswerStatus.Cancelled, CancelReason = m.Reason };

        // Ответ вытеснен новым (чаще всего продолжением вопроса) до answer_done: уже показанный текст не теряется.
        if (m.Reason == "superseded") RecordInterrupted(a);
        return true;
    }

    /// <summary>
    /// Не дошедший до <c>answer_done</c> ответ, который вытеснил новый, сохраняется в журнале, если пользователь успел
    /// увидеть текст. Он может быть не дописан (<see cref="HistoryVersion.Interrupted"/>): в протоколе нет отметки о
    /// конце краткого текста. Новый ответ на тот же вопрос станет текущей версией записи, а этот — предыдущей.
    /// </summary>
    private void RecordInterrupted(AnswerSnapshot answer)
    {
        if (answer.Text.Trim().Length == 0) return;
        RecordHistory(answer, interrupted: true);
    }

    private bool ApplySearchStatus(SearchStatusMessage m)
    {
        if (_answer is not { } a || a.RequestId != m.RequestId) return false;
        if (!a.IsActive && !a.RetryingSearch) return false;                    // событие поиска чужого/готового ответа

        switch (m.Status)
        {
            case SearchStatusKind.Started:
                _answer = a with { Search = SearchPhase.Searching, SearchMessage = null };
                return true;
            case SearchStatusKind.Completed:
                _answer = a with { Search = SearchPhase.Completed, SearchMessage = null, WithoutSources = false };
                return true;
            case SearchStatusKind.Empty:
                // Пустая выдача — не сбой: «без источников» не ставится.
                _answer = a with { Search = SearchPhase.Empty, SearchMessage = null, WithoutSources = false };
                return true;
            case SearchStatusKind.Failed:
                _answer = a with { Search = SearchPhase.Failed, SearchMessage = m.Message, WithoutSources = true };
                return true;
            default:
                if (a.RetryingSearch)
                {
                    // Повтор отменён (новый вопрос, горячая клавиша, остановка): незавершённые подробности и
                    // источники повтора не оставляем, возвращается прежний ответ.
                    RestoreRetryBaseline();
                    return true;
                }
                _answer = a with { Search = SearchPhase.Cancelled };
                return true;
        }
    }

    private bool ApplySources(SourcesMessage m)
    {
        if (_answer is not { } a || a.RequestId != m.RequestId) return false;
        if (!a.IsActive && !a.RetryingSearch) return false;
        _answer = a with { Sources = m.Items };                                 // новый список заменяет прежний
        return true;
    }

    /// <summary>Возвращает ответ в состояние до повтора поиска (прежние подробности, источники, флаги).</summary>
    private void RestoreRetryBaseline()
    {
        if (_answer is not { RetryingSearch: true } a) return;
        _answer = _retryBaseline is { } baseline && baseline.RequestId == a.RequestId
            ? baseline
            : a with { RetryingSearch = false, Search = SearchPhase.None };
        _retryBaseline = null;
        _detailsSeqNext = 0;
        _details.Clear();
    }

    private bool ApplyAsr(AsrStatusMessage m)
    {
        if (_asr == m.Status && _asrMessage == m.Message) return false;
        _asr = m.Status;
        _asrMessage = m.Message;
        return true;
    }

    private bool ApplyError(ErrorMessage m)
    {
        // audio_gap — уведомление о потере кадров, сессия продолжается: считаем отдельно, не как ошибку для пользователя.
        if (m.Code == ProtocolConstants.ErrorAudioGap)
        {
            _gapNotices++;
            return true;
        }

        // Сбой поиска уже передан search_status=failed (и повтор по кнопке). Краткий ответ из-за него не падает
        // и в общие предупреждения не попадает.
        if (m.Code == ProtocolConstants.ErrorSearchUnavailable) return false;

        // Сервер повторяет ошибки запросов после возобновления связи: та же ошибка того же запроса повторно не
        // записывается (иначе уже показанное и закрытое предупреждение появлялось бы снова).
        bool duplicate = m.RequestId is not null && !_appliedErrors.Add((m.Code, m.RequestId));
        bool changed = !duplicate;
        if (!duplicate) _lastError = new ErrorInfo(m.Code, m.Message, m.Retryable, m.RequestId);
        if (m.RequestId is not null && _answer is { } a && a.RequestId == m.RequestId)
        {
            if (a.IsActive)
            {
                _answer = a with { Status = AnswerStatus.Failed, ErrorCode = m.Code };
                changed = true;
            }
            else if (a.RetryingSearch && m.Code is ProtocolConstants.ErrorInvalidState or ProtocolConstants.ErrorRequestInProgress)
            {
                RestoreRetryBaseline();                  // сервер не принял наш повтор: наш повтор не запущен
                changed = true;
            }
        }
        return changed;
    }

    private void StartAnswer(string requestId, string? utteranceId, AnswerStatus status, string trigger)
    {
        if (_answer is { } displaced)
        {
            // Идущий ответ вытеснен новым запросом без answer_cancelled впереди (горячая клавиша): текст не теряется.
            if (displaced.IsActive) RecordInterrupted(displaced);
            // Панель держит прежний ответ, пока у нового нет содержимого.
            if (HasContent(displaced)) _previousAnswer = displaced;
        }

        _answer = new AnswerSnapshot(requestId, utteranceId, "", null, status, null, null, false)
        {
            Trigger = trigger,
            Generation = _generation,
        };
        _knownRequests.Add(requestId);
        _shortSeqNext = 0;
        _detailsSeqNext = 0;
        _details.Clear();
        _retryBaseline = null;
        if (trigger == "hotkey") _replacedByAuto = null;   // осознанный запрос пользователя: к автоответу не возвращаемся
    }

    // ---------- служебное ----------

    private static bool HasContent(AnswerSnapshot answer) =>
        answer.Text.Trim().Length > 0 || !string.IsNullOrWhiteSpace(answer.Details);

    private void Mutate(Func<bool> change)
    {
        bool changed;
        lock (_gate)
        {
            changed = change();
            if (changed) _snapshot = BuildSnapshot();
        }
        if (changed) Changed?.Invoke();
    }

    private SessionSnapshot BuildSnapshot() =>
        new(_entries.ToArray(), _answer, _connection, _asr, _asrMessage, _lastError, _gapNotices)
        {
            Features = _features,
            Answered = _answered,
            PreviousAnswer = _previousAnswer,
            Generation = _generation,
            Marks = _marks.ToArray(),
            ConnectionLostAt = _lostAt,
            ConnectionRecoveredAt = _recoveredAt,
            AudioBufferSeconds = _bufferSeconds,
        };
}
