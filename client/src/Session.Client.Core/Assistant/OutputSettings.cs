namespace Session.Client.Core.Assistant;

/// <summary>
/// Переключатели вывода: «Краткий текст», «Подробности», «Голос» (этап 3) и «Автоответ» (этап 2). Хотя бы один из трёх
/// выводов (текст, подробности, голос) всегда включён. Горячая клавиша от «Автоответа» не зависит: она запрашивает
/// ответ при любом значении.
/// </summary>
/// <param name="ShortText">Показывать краткий ответ.</param>
/// <param name="Details">Искать источники и показывать подробности.</param>
/// <param name="AutoAnswer">Отвечать автоматически на каждую законченную реплику собеседника, где нужен ответ.</param>
/// <param name="Voice">Озвучивать краткий ответ (в паузе собеседника, в выбранное устройство вывода).</param>
public sealed record OutputSettings(bool ShortText, bool Details, bool AutoAnswer, bool Voice = false)
{
    /// <summary>По умолчанию: краткий текст и автоответ, подробности и голос выключены.</summary>
    public static OutputSettings Default { get; } = new(ShortText: true, Details: false, AutoAnswer: true);

    /// <summary>
    /// Краткий текст выводится на панель. Если выбран только «Голос», текст остаётся на экране: ответ, который
    /// прервали, не пропадает (он есть перед глазами).
    /// </summary>
    public bool ShowsShortText => ShortText || !Details;

    /// <summary>Исправляет недопустимое сочетание (все три вывода выключены, например при ручной правке файла): включается краткий текст.</summary>
    public OutputSettings Normalize() => ShortText || Details || Voice ? this : this with { ShortText = true };

    /// <summary>Переключение «Краткого текста»; выключить последний включённый вывод нельзя — результат не меняется.</summary>
    public OutputSettings WithShortText(bool value) => value || Details || Voice ? this with { ShortText = value } : this;

    /// <summary>Переключение «Подробностей»; выключить последний включённый вывод нельзя — результат не меняется.</summary>
    public OutputSettings WithDetails(bool value) => value || ShortText || Voice ? this with { Details = value } : this;

    /// <summary>Переключение «Голоса»; выключить последний включённый вывод нельзя — результат не меняется.</summary>
    public OutputSettings WithVoice(bool value) => value || ShortText || Details ? this with { Voice = value } : this;
}
