namespace Session.Client.Core.Assistant;

/// <summary>Кому уходят выводы: идущей сессии (<see cref="CallController"/>) или, до запуска, запоминание для следующей.</summary>
public interface IOutputsTarget
{
    Task SetOutputsAsync(OutputSettings outputs);
}

/// <param name="Settings">Выводы после изменения (при отказе — прежние).</param>
/// <param name="Refused">Выключить последний включённый вывод нельзя: переключатель нужно вернуть.</param>
/// <param name="Error">Что не удалось (сохранить файл или отправить серверу); null — всё применено.</param>
public sealed record OutputsChange(OutputSettings Settings, bool Refused, string? Error);

/// <summary>
/// Применение переключателей «Краткий текст» / «Подробности» / «Голос» / «Автоответ» в момент клика: запись в настройки и
/// отправка серверу (<c>set_outputs</c>) без кнопки «Сохранить». Правило «нельзя выключить все три вывода»
/// — в <see cref="OutputSettings"/>. Изменения выполняются по очереди, в порядке кликов.
/// </summary>
public sealed class OutputsApplier
{
    private readonly Func<OutputSettings> _load;
    private readonly Func<OutputSettings, string?> _save;
    private readonly IOutputsTarget _target;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <param name="load">Текущие сохранённые выводы.</param>
    /// <param name="save">Записывает выводы в настройки; возвращает текст ошибки или null.</param>
    public OutputsApplier(Func<OutputSettings> load, Func<OutputSettings, string?> save, IOutputsTarget target)
    {
        _load = load ?? throw new ArgumentNullException(nameof(load));
        _save = save ?? throw new ArgumentNullException(nameof(save));
        _target = target ?? throw new ArgumentNullException(nameof(target));
    }

    public Task<OutputsChange> SetShortTextAsync(bool value) =>
        ChangeAsync(s => s.WithShortText(value), s => s.ShortText == value);

    public Task<OutputsChange> SetDetailsAsync(bool value) =>
        ChangeAsync(s => s.WithDetails(value), s => s.Details == value);

    public Task<OutputsChange> SetVoiceAsync(bool value) =>
        ChangeAsync(s => s.WithVoice(value), s => s.Voice == value);

    public Task<OutputsChange> SetAutoAnswerAsync(bool value) =>
        ChangeAsync(s => s with { AutoAnswer = value }, s => s.AutoAnswer == value);

    private async Task<OutputsChange> ChangeAsync(Func<OutputSettings, OutputSettings> change, Func<OutputSettings, bool> accepted)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var current = _load().Normalize();
            var next = change(current).Normalize();
            bool refused = !accepted(next);
            if (next == current) return new OutputsChange(next, refused, null);

            // Файл и сервер независимы: сбой записи не мешает применить выбор к идущей сессии, и наоборот.
            string? error = _save(next);
            try
            {
                await _target.SetOutputsAsync(next).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                error ??= $"Не удалось применить выбор к сессии: {ex.Message}";
            }
            return new OutputsChange(next, refused, error);
        }
        finally
        {
            _gate.Release();
        }
    }
}
