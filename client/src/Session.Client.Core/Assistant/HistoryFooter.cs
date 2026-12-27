namespace Session.Client.Core.Assistant;

/// <summary>
/// Строка внизу вкладки «История»: пояснение, краткое сообщение («Ответ скопирован») или подтверждение очистки.
/// Подтверждение важнее сообщения: оно вытесняет сообщение, сбрасывает его таймер и не даётся перекрыть, пока не
/// закрыто. Без WPF: таймер — у вызывающего, он возвращает номер сообщения в <see cref="Expire"/>.
/// </summary>
public sealed class HistoryFooter
{
    public const string ConfirmText = "Очистить всю историю вопросов и ответов?";

    private readonly string _defaultText;
    private string? _note;
    private int _noteVersion;

    public HistoryFooter(string defaultText)
    {
        ArgumentException.ThrowIfNullOrEmpty(defaultText);
        _defaultText = defaultText;
    }

    /// <summary>Идёт подтверждение очистки.</summary>
    public bool Confirming { get; private set; }

    /// <summary>Что показать в строке: подтверждение, иначе сообщение, иначе пояснение.</summary>
    public string Text => Confirming ? ConfirmText : _note ?? _defaultText;

    /// <summary>
    /// Показать сообщение. Возвращает его номер: по истечении времени вызывающий передаёт его в <see cref="Expire"/>.
    /// Во время подтверждения сообщение не показывается (возвращает null).
    /// </summary>
    public int? ShowNote(string text)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        if (Confirming) return null;
        _note = text;
        return ++_noteVersion;
    }

    /// <summary>Время сообщения вышло. Более новое сообщение (или подтверждение) старым таймером не гасится.</summary>
    public void Expire(int version)
    {
        if (version == _noteVersion) _note = null;
    }

    /// <summary>Начать подтверждение очистки: сообщение снимается, его таймер больше ничего не меняет.</summary>
    public void BeginConfirm()
    {
        Confirming = true;
        _note = null;
        _noteVersion++;
    }

    /// <summary>Подтверждение закрыто (очистка выполнена или отменена): снова пояснение.</summary>
    public void EndConfirm() => Confirming = false;
}
