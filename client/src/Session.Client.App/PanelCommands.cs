using Session.Client.Core.Assistant;

namespace Session.Client.App;

/// <summary>
/// Команды окна «Разговор», общие для вкладок: запуск/пауза/остановка/ответ, признак «команда выполняется» и
/// локальное сообщение (ошибка запуска, не открывшаяся ссылка). После каждого изменения окно перерисовывается.
/// </summary>
internal sealed class PanelCommands(AppServices app, Action refresh)
{
    /// <summary>Идёт команда: кнопки запуска/паузы временно недоступны.</summary>
    public bool Busy { get; private set; }

    /// <summary>Локальное предупреждение, которого нет в состоянии сессии; сбрасывается при новом запуске.</summary>
    public string? Notice { get; set; }

    /// <summary>Показывает локальное предупреждение над кнопками.</summary>
    public void Report(string message)
    {
        Notice = message;
        refresh();
    }

    public async Task RunAsync(Func<Task> command)
    {
        Busy = true;
        refresh();
        try
        {
            await command();
        }
        catch (Exception ex)
        {
            Notice = $"Ошибка: {ex.Message}";
        }
        finally
        {
            Busy = false;
            refresh();
        }
    }

    public Task StartAsync() =>
        RunAsync(async () =>
        {
            Notice = null;
            Notice = await app.StartSessionAsync();
        });

    public Task TogglePauseAsync() =>
        RunAsync(() => app.Controller.Snapshot.Phase == RunPhase.Paused
            ? app.Controller.ResumeAsync()
            : app.Controller.PauseAsync());

    public Task StopAsync() => RunAsync(() => app.Controller.StopAsync());

    public Task AnswerAsync() => RunAsync(() => app.Controller.RequestAnswerAsync());

    public Task RetrySearchAsync() => RunAsync(() => app.Controller.RetrySearchAsync());

    /// <summary>Повторный выбор приложения звонка применяется к идущей сессии без перезапуска.</summary>
    public void ApplyProcessChange(string? previousProcess)
    {
        Notice = null;
        string? process = app.Settings.CallProcessName;
        bool running = app.Controller.Snapshot.Phase is RunPhase.Running or RunPhase.Paused;
        bool changed = running && !string.IsNullOrWhiteSpace(process)
            && !string.Equals(process, previousProcess, StringComparison.OrdinalIgnoreCase);
        if (changed) _ = RunAsync(() => app.Controller.SelectRemoteAsync(process!));
        refresh();
    }
}
