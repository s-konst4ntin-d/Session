using Session.Client.Core.Protocol;

namespace Session.Client.Core.Assistant;

/// <summary>Одна версия ответа на вопрос (то, что видел пользователь).</summary>
/// <param name="RequestId">Запрос сервера; повторный <c>answer_done</c> того же запроса обновляет версию на месте.</param>
/// <param name="Question">Текст вопроса целиком: все реплики собеседника, на которые отвечали.</param>
/// <param name="Trigger"><c>auto</c> — автоответ, <c>hotkey</c> — клавиша или кнопка.</param>
/// <param name="Interrupted">Ответ вытеснен новым до <c>answer_done</c>: краткий текст и подробности могут быть не дописаны.</param>
public sealed record HistoryVersion(
    string RequestId,
    string Question,
    string Answer,
    string? Details,
    IReadOnlyList<SourceItem> Sources,
    bool Corrected,
    bool WithoutSources,
    string Trigger,
    bool Interrupted);

/// <summary>
/// Запись истории: один вопрос. <see cref="Current"/> — последняя версия ответа; <see cref="Previous"/> — прежние
/// версии (от старых к новым), вытесненные продолжением того же вопроса или повторным запросом.
/// </summary>
/// <param name="Revision">Растёт при каждом изменении записи: окно истории обновляет только изменившиеся строки.</param>
public sealed record AnswerHistoryEntry(
    long Id,
    DateTimeOffset Time,
    HistoryVersion Current,
    IReadOnlyList<HistoryVersion> Previous,
    int Revision)
{
    public string Question => Current.Question;

    // Служебное: к какой серверной сессии относятся реплики и какие реплики входят в вопрос.
    internal long Scope { get; init; }

    internal IReadOnlyCollection<string> UtteranceIds { get; init; } = [];
}

/// <summary>
/// Журнал вопросов и ответов за время работы приложения. Только в памяти процесса: на диск ничего не пишется,
/// не логируется. Переживает «Стоп» → «Запуск» (принадлежит <see cref="CallController"/>), очищается кнопкой
/// «Очистить» и закрытием приложения. Хранит не больше <see cref="DefaultCapacity"/> последних записей.
/// Потокобезопасен; сам событий не вызывает — об изменениях сообщает состояние сессии (<see cref="CallController.Changed"/>).
/// </summary>
public sealed class AnswerHistory
{
    public const int DefaultCapacity = 200;

    private readonly object _gate = new();
    private readonly int _capacity;
    private readonly TimeProvider _time;
    private readonly List<AnswerHistoryEntry> _entries = [];
    private IReadOnlyList<AnswerHistoryEntry>? _snapshot = [];
    private long _nextId;
    private long _nextScope;

    public AnswerHistory(int capacity = DefaultCapacity, TimeProvider? time = null)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        _capacity = capacity;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Записи от старых к новым. Неизменяемый срез: меняется (новый объект) при каждом изменении журнала.</summary>
    public IReadOnlyList<AnswerHistoryEntry> Entries
    {
        get
        {
            lock (_gate) return _snapshot ??= _entries.ToArray();
        }
    }

    public int Count
    {
        get
        {
            lock (_gate) return _entries.Count;
        }
    }

    /// <summary>
    /// Новая область идентификаторов реплик: они уникальны только внутри серверной сессии, а журнал живёт дольше
    /// (несколько запусков). Записи из разных областей не объединяются.
    /// </summary>
    public long NewScope()
    {
        lock (_gate) return ++_nextScope;
    }

    /// <summary>Очищает журнал (кнопка «Очистить»).</summary>
    public void Clear()
    {
        lock (_gate)
        {
            if (_entries.Count == 0) return;
            _entries.Clear();
            _snapshot = null;
        }
    }

    /// <summary>
    /// Добавляет версию ответа. Версия того же запроса обновляет запись на месте. Версия, вопрос которой включает
    /// реплики последней записи той же области (продолжение вопроса, вытесненный ответ, повтор по клавише), становится
    /// текущей версией этой записи, а прежняя — предыдущей. Иначе создаётся новая запись.
    /// </summary>
    /// <param name="utteranceIds">Идентификаторы реплик собеседника, из которых состоит вопрос версии (пусто — вопрос неизвестен).</param>
    internal void Record(long scope, HistoryVersion version, IReadOnlyCollection<string> utteranceIds)
    {
        lock (_gate)
        {
            _snapshot = null;

            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                var entry = _entries[i];
                if (entry.Scope != scope || entry.Current.RequestId != version.RequestId) continue;
                // Тот же запрос (повтор поиска, новые подробности): вопрос не пересчитывается — к этому времени
                // границы вопросов могли уйти вперёд, а вопрос у этого ответа прежний.
                _entries[i] = entry with
                {
                    Current = version with { Question = entry.Current.Question },
                    Revision = entry.Revision + 1,
                };
                return;
            }

            if (_entries.Count > 0
                && _entries[^1] is { } last
                && last.Scope == scope
                && utteranceIds.Count > 0
                && last.UtteranceIds.Any(utteranceIds.Contains))
            {
                _entries[^1] = last with
                {
                    Current = version,
                    Previous = [.. last.Previous, last.Current],
                    Revision = last.Revision + 1,
                    UtteranceIds = Union(last.UtteranceIds, utteranceIds),
                };
                return;
            }

            _entries.Add(new AnswerHistoryEntry(++_nextId, _time.GetLocalNow(), version, [], 0)
            {
                Scope = scope,
                UtteranceIds = utteranceIds.ToArray(),
            });
            if (_entries.Count > _capacity) _entries.RemoveRange(0, _entries.Count - _capacity);
        }
    }

    private static string[] Union(IReadOnlyCollection<string> a, IReadOnlyCollection<string> b) => a.Union(b).ToArray();
}
