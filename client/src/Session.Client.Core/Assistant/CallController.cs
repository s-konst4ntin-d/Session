using Session.Client.Core.Abstractions;
using Session.Client.Core.Protocol;
using Session.Client.Core.Session;
using Session.Client.Core.Transport;

namespace Session.Client.Core.Assistant;

public enum RunPhase
{
    Stopped,
    Starting,
    Running,
    Paused,
    Stopping,
}

public enum SourceHealth
{
    /// <summary>Сессия не запущена.</summary>
    Idle,

    Ok,

    /// <summary>Микрофон отключён или не открылся; захват возобновится, когда устройство вернётся.</summary>
    Lost,

    /// <summary>Приложения звонка нет (не запущено, закрыто); захват начнётся, когда оно снова появится.</summary>
    WaitingForProcess,
}

public sealed record SourceStatus(SourceHealth Health, string? Detail = null)
{
    public static SourceStatus Idle { get; } = new(SourceHealth.Idle);
}

/// <param name="Notice">Сообщение пользователю об ошибке запуска (без секретов); сбрасывается при новом запуске.</param>
public sealed record ControllerSnapshot(
    RunPhase Phase, SourceStatus Mic, SourceStatus Remote, string? RemoteName, string? Notice)
{
    public static ControllerSnapshot Initial { get; } = new(RunPhase.Stopped, SourceStatus.Idle, SourceStatus.Idle, null, null);

    /// <summary>Момент запуска текущего сеанса (для показа длительности); null — сеанс не запускался.</summary>
    public DateTimeOffset? StartedAt { get; init; }
}

/// <param name="MicrophoneId">null — устройство связи по умолчанию.</param>
/// <param name="RemoteName">Имя процесса звонка; PID ищется среди процессов с аудиосессиями.</param>
/// <param name="Outputs">Выводы этапа 2 для новой сессии; null — последние заданные через <see cref="CallController.SetOutputsAsync"/>, а до этого <see cref="OutputSettings.Default"/>.</param>
public sealed record SessionStartOptions(
    Uri ServerUri, string? MicrophoneId, string RemoteName, OutputSettings? Outputs = null);

/// <summary>
/// Жизненный цикл звонка без WPF: запуск/пауза/остановка, источники звука, реакция на пропажу микрофона и
/// закрытие приложения звонка, переподключение (внутри <see cref="SessionClient"/>), запрос ответа.
/// <para>
/// Каждый запуск создаёт новый <see cref="SessionClient"/>: остановка завершает серверную сессию, разговор
/// существует только в памяти. После остановки последний клиент остаётся доступен, чтобы показать итоговый
/// статус (например, «токен отклонён»). <see cref="Changed"/> вызывается из любых потоков.
/// </para>
/// </summary>
public sealed class CallController : IDisposable, IOutputsTarget
{
    private static readonly TimeSpan StopWait = TimeSpan.FromSeconds(4);

    private readonly IAudioCatalog _catalog;
    private readonly IAudioSourceFactory _factory;
    private readonly ITokenStore _tokens;
    private readonly Func<SessionConnectionOptions, SessionClient> _clientFactory;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _commands = new(1, 1);
    private readonly object _sync = new();
    private readonly Dictionary<AudioChannel, IAudioSource> _sources = [];

    private ControllerSnapshot _snapshot = ControllerSnapshot.Initial;
    private SessionClient? _client;
    private CancellationTokenSource? _cts;
    private Task _run = Task.CompletedTask;
    private string? _micId;
    private OutputSettings _outputs = OutputSettings.Default;

    public CallController(
        IAudioCatalog catalog,
        IAudioSourceFactory factory,
        ITokenStore tokens,
        Func<SessionConnectionOptions, SessionClient>? clientFactory = null,
        TimeProvider? time = null)
    {
        _catalog = catalog;
        _factory = factory;
        _tokens = tokens;
        _clientFactory = clientFactory ?? (o => new SessionClient(o));
        _time = time ?? TimeProvider.System;
    }

    public ControllerSnapshot Snapshot
    {
        get { lock (_sync) return _snapshot; }
    }

    /// <summary>
    /// Вопросы и ответы за время работы приложения (только в памяти). Не очищается при «Стоп» и новом запуске;
    /// очищается кнопкой «Очистить» и при закрытии приложения.
    /// </summary>
    public AnswerHistory History { get; } = new();

    /// <summary>Клиент последнего запуска (после остановки остаётся для показа итогового состояния).</summary>
    public SessionClient? Client
    {
        get { lock (_sync) return _client; }
    }

    /// <summary>Изменилось состояние контроллера или состояние сессии клиента. Любой поток, вне блокировок.</summary>
    public event Action? Changed;

    // ---------- команды ----------

    /// <summary>Запускает сессию. Возвращает текст ошибки, если запуск невозможен; null — запущено.</summary>
    public async Task<string?> StartAsync(SessionStartOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        await _commands.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Snapshot.Phase != RunPhase.Stopped) return "Сессия уже запущена.";

            string? error = Validate(options);
            if (error is not null)
            {
                Update(s => s with { Notice = error });
                return error;
            }

            var client = _clientFactory(new SessionConnectionOptions(options.ServerUri, _tokens.Load));
            client.State.AttachHistory(History);        // история общая для всех запусков: «Стоп» её не очищает
            var cts = new CancellationTokenSource();
            SessionClient? previous;
            lock (_sync)
            {
                previous = _client;
                _client = client;
                _cts = cts;
                _micId = options.MicrophoneId;
                if (options.Outputs is { } requested) _outputs = requested.Normalize();   // иначе — последние заданные
                _snapshot = new ControllerSnapshot(RunPhase.Starting, SourceStatus.Idle, SourceStatus.Idle, options.RemoteName, null)
                {
                    StartedAt = _time.GetUtcNow(),
                };
            }
            if (previous is not null) previous.State.Changed -= OnClientStateChanged;
            client.State.Changed += OnClientStateChanged;
            Changed?.Invoke();

            _run = Task.Run(() => RunLoopAsync(client, cts));
            await ApplyOutputsAsync(client).ConfigureAwait(false);   // выводы запоминаются и уходят перед start
            await client.StartAsync().ConfigureAwait(false);

            await AttachRemoteAsync(client, options.RemoteName).ConfigureAwait(false);
            await AttachMicrophoneAsync(client, options.MicrophoneId).ConfigureAwait(false);

            Update(s => s.Phase == RunPhase.Starting ? s with { Phase = RunPhase.Running } : s);
            return null;
        }
        finally
        {
            _commands.Release();
        }
    }

    public async Task PauseAsync()
    {
        await _commands.WaitAsync().ConfigureAwait(false);
        try
        {
            var client = Client;
            if (client is null || Snapshot.Phase != RunPhase.Running) return;
            await client.PauseAsync().ConfigureAwait(false);
            Update(s => s.Phase == RunPhase.Running ? s with { Phase = RunPhase.Paused } : s);
        }
        finally
        {
            _commands.Release();
        }
    }

    public async Task ResumeAsync()
    {
        await _commands.WaitAsync().ConfigureAwait(false);
        try
        {
            var client = Client;
            if (client is null || Snapshot.Phase != RunPhase.Paused) return;
            await client.ResumeAsync().ConfigureAwait(false);
            Update(s => s.Phase == RunPhase.Paused ? s with { Phase = RunPhase.Running } : s);
        }
        finally
        {
            _commands.Release();
        }
    }

    /// <summary>Останавливает сессию: <c>stop</c> серверу, ожидание закрытия, освобождение источников.</summary>
    public async Task StopAsync()
    {
        await _commands.WaitAsync().ConfigureAwait(false);
        try
        {
            SessionClient? client;
            CancellationTokenSource? cts;
            Task run;
            lock (_sync)
            {
                if (_snapshot.Phase == RunPhase.Stopped) return;
                client = _client;
                cts = _cts;
                run = _run;
                _snapshot = _snapshot with { Phase = RunPhase.Stopping };
            }
            Changed?.Invoke();
            if (client is null) return;

            bool connected = client.Connection.SessionId is not null;
            try
            {
                await client.StopAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Нет связи: ниже цикл соединения будет отменён.
                connected = false;
            }

            if (connected)
            {
                // Сервер закрывает соединение после stop, RunAsync завершается сам.
                await Task.WhenAny(run, Task.Delay(StopWait)).ConfigureAwait(false);
            }
            Cancel(cts);
            try { await run.ConfigureAwait(false); } catch (Exception) { /* итог — в Cleanup */ }
        }
        finally
        {
            _commands.Release();
        }
    }

    /// <summary>
    /// Запрашивает краткий ответ на последнюю реплику собеседника (кнопка и горячая клавиша).
    /// Null — не удалось отправить; причина видна в состоянии сессии.
    /// </summary>
    public Task<string?> RequestAnswerAsync()
    {
        var client = Client;
        return client is null ? Task.FromResult<string?>(null) : client.RequestAnswerAsync();
    }

    /// <summary>
    /// Применяет «Краткий текст» / «Подробности» / «Автоответ». Во время сессии уходит серверу сразу, иначе
    /// запоминается для следующего запуска. На горячую клавишу не влияет.
    /// </summary>
    public async Task SetOutputsAsync(OutputSettings outputs)
    {
        ArgumentNullException.ThrowIfNull(outputs);
        SessionClient? client;
        lock (_sync)
        {
            _outputs = outputs.Normalize();
            client = _client is not null && IsActive(_snapshot.Phase) ? _client : null;
        }
        if (client is not null) await ApplyOutputsAsync(client).ConfigureAwait(false);
    }

    /// <summary>
    /// Повторяет поиск для готового ответа без источников («Повторить поиск»). False — повтор сейчас невозможен
    /// или не отправлен; причина видна в состоянии ответа.
    /// </summary>
    public Task<bool> RetrySearchAsync()
    {
        var client = Client;
        return client is null ? Task.FromResult(false) : client.RetrySearchAsync();
    }

    private Task ApplyOutputsAsync(SessionClient client)
    {
        OutputSettings outputs;
        lock (_sync) outputs = _outputs;
        return client.SetOutputsAsync(outputs.ShortText, outputs.Details, outputs.Voice, outputs.AutoAnswer);
    }

    /// <summary>Повторный выбор приложения звонка во время сессии (после его закрытия или смены).</summary>
    public async Task SelectRemoteAsync(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        await _commands.WaitAsync().ConfigureAwait(false);
        try
        {
            SessionClient? client;
            IAudioSource? old;
            lock (_sync)
            {
                client = _client;
                if (client is null || !IsActive(_snapshot.Phase)) return;
                _sources.Remove(AudioChannel.Remote, out old);
                _snapshot = _snapshot with
                {
                    RemoteName = name,
                    Remote = new SourceStatus(SourceHealth.WaitingForProcess, WaitingText(name)),
                };
            }
            Changed?.Invoke();

            if (old is not null)
            {
                client.DetachSource(AudioChannel.Remote);
                await DisposeSourceAsync(old).ConfigureAwait(false);
            }
            await AttachRemoteAsync(client, name).ConfigureAwait(false);
        }
        finally
        {
            _commands.Release();
        }
    }

    /// <summary>
    /// Пробует вернуть потерянные источники: приложение звонка, снова появившееся в списке процессов со звуком,
    /// и микрофон, вернувшийся в систему. Вызывается UI по таймеру. Работает под <see cref="_commands"/>: если
    /// выполняется другая команда (запуск, повторный выбор, остановка), этот тик пропускается — таймер повторит.
    /// </summary>
    public async Task TryRecoverAsync()
    {
        if (!await _commands.WaitAsync(0).ConfigureAwait(false)) return;
        try
        {
            SessionClient? client;
            ControllerSnapshot snapshot;
            string? micId;
            lock (_sync)
            {
                client = _client;
                snapshot = _snapshot;
                micId = _micId;
            }
            if (client is null || snapshot.Phase is not (RunPhase.Running or RunPhase.Paused)) return;

            if (snapshot.Remote.Health == SourceHealth.WaitingForProcess && snapshot.RemoteName is { } name)
                await AttachRemoteAsync(client, name).ConfigureAwait(false);
            if (snapshot.Mic.Health == SourceHealth.Lost)
                await AttachMicrophoneAsync(client, micId).ConfigureAwait(false);
        }
        finally
        {
            _commands.Release();
        }
    }

    public void Dispose()
    {
        Cancel(_cts);
    }

    // ---------- источники ----------

    private async Task AttachRemoteAsync(SessionClient client, string name)
    {
        CallProcess? process;
        try
        {
            process = await Task.Run(() => FindProcess(name)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            SetSource(client, AudioChannel.Remote, new SourceStatus(SourceHealth.WaitingForProcess, $"Не удалось получить список приложений со звуком: {ex.Message}"));
            return;
        }

        if (process is null)
        {
            SetSource(client, AudioChannel.Remote, new SourceStatus(SourceHealth.WaitingForProcess, WaitingText(name)));
            return;
        }

        await AttachAsync(client, AudioChannel.Remote, () => _factory.CreateRemote(process.Pid), SourceHealth.WaitingForProcess).ConfigureAwait(false);
    }

    private Task AttachMicrophoneAsync(SessionClient client, string? deviceId) =>
        AttachAsync(client, AudioChannel.Mic, () => _factory.CreateMicrophone(deviceId), SourceHealth.Lost);

    private CallProcess? FindProcess(string name)
    {
        var matches = _catalog.ListProcesses()
            .Where(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return matches.FirstOrDefault(p => p.IsActive) ?? matches.FirstOrDefault();
    }

    /// <summary>
    /// Создаёт, регистрирует и запускает источник канала. Вызывать только под <see cref="_commands"/>: тогда
    /// два подключения одного канала не пересекаются. Защита на случай ошибки вызывающего — <see cref="TryRegister"/>
    /// не принимает второй источник в занятый канал. Свой источник всегда освобождается; от клиента отключается
    /// только свой (если канал уже занят чужим, <see cref="SessionClient.DetachSource"/> не вызывается).
    /// </summary>
    private async Task AttachAsync(SessionClient client, AudioChannel channel, Func<IAudioSource> create, SourceHealth failedHealth)
    {
        IAudioSource? source = null;
        bool attached = false;
        try
        {
            source = await Task.Run(create).ConfigureAwait(false);
            if (!TryRegister(client, channel, source))
            {
                await DisposeSourceAsync(source).ConfigureAwait(false);
                return;
            }

            IAudioSource own = source;
            own.Stopped += error => { _ = HandleSourceStoppedAsync(client, channel, own); };
            client.AttachSource(own);
            attached = true;
            await own.StartAsync().ConfigureAwait(false);
            if (IsRegistered(channel, own))
                SetSource(client, channel, new SourceStatus(SourceHealth.Ok));
        }
        catch (Exception ex)
        {
            if (source is not null)
            {
                // Отключаем от клиента, только если источник ещё наш: иначе его уже убрал Cleanup/другая команда.
                if (Unregister(channel, source) && attached) client.DetachSource(channel);
                await DisposeSourceAsync(source).ConfigureAwait(false);
            }
            SetSource(client, channel, new SourceStatus(failedHealth, ex.Message));
        }
    }

    /// <summary>
    /// Источник перестал работать сам (микрофон отключён, процесс звонка закрыт). Идёт под <see cref="_commands"/>,
    /// поэтому не пересекается с повторным выбором и восстановлением; событие устаревшего источника игнорируется.
    /// </summary>
    private async Task HandleSourceStoppedAsync(SessionClient client, AudioChannel channel, IAudioSource source)
    {
        await _commands.WaitAsync().ConfigureAwait(false);

        bool lost = false;
        try
        {
            string? name;
            lock (_sync)
            {
                if (_client != client || !IsActive(_snapshot.Phase)) return;
                if (!_sources.TryGetValue(channel, out var current) || !ReferenceEquals(current, source)) return;
                _sources.Remove(channel);
                name = _snapshot.RemoteName;
                lost = true;
            }

            client.DetachSource(channel);
            SetSource(client, channel, channel == AudioChannel.Mic
                ? new SourceStatus(SourceHealth.Lost, "Микрофон отключён или недоступен. Подключите его: захват возобновится сам.")
                : new SourceStatus(SourceHealth.WaitingForProcess,
                    $"Приложение звонка{(name is null ? "" : $" «{name}»")} закрыто или перестало отдавать звук. " +
                    "Запустите его снова — захват возобновится сам, или выберите другое приложение в настройках."));
        }
        finally
        {
            _commands.Release();
        }

        if (lost) await DisposeSourceAsync(source).ConfigureAwait(false);
    }

    private bool TryRegister(SessionClient client, AudioChannel channel, IAudioSource source)
    {
        lock (_sync)
        {
            if (_client != client || !IsActive(_snapshot.Phase)) return false;
            if (_sources.ContainsKey(channel)) return false;          // канал занят: второй источник не принимаем
            _sources[channel] = source;
            return true;
        }
    }

    private bool IsRegistered(AudioChannel channel, IAudioSource source)
    {
        lock (_sync) return _sources.TryGetValue(channel, out var current) && ReferenceEquals(current, source);
    }

    /// <summary>Снимает регистрацию, только если источник ещё наш. Возвращает, была ли она снята.</summary>
    private bool Unregister(AudioChannel channel, IAudioSource source)
    {
        lock (_sync)
        {
            if (!_sources.TryGetValue(channel, out var current) || !ReferenceEquals(current, source)) return false;
            _sources.Remove(channel);
            return true;
        }
    }

    /// <summary>Освобождение источника может ждать поток захвата (до секунд): всегда вне вызывающего потока.</summary>
    private static async Task DisposeSourceAsync(IAudioSource source)
    {
        try
        {
            await Task.Run(source.Dispose).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // источник уже остановлен/потерян
        }
    }

    // ---------- цикл соединения ----------

    private async Task RunLoopAsync(SessionClient client, CancellationTokenSource cts)
    {
        try
        {
            await client.RunAsync(cts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Неожиданный сбой цикла: итоговый статус соединения уже в client.State.
        }
        finally
        {
            await CleanupAsync(client, cts).ConfigureAwait(false);
        }
    }

    private async Task CleanupAsync(SessionClient client, CancellationTokenSource cts)
    {
        List<KeyValuePair<AudioChannel, IAudioSource>> sources;
        bool current;
        lock (_sync)
        {
            sources = _sources.ToList();
            _sources.Clear();
            current = _client == client;
            if (current)
                _snapshot = _snapshot with { Phase = RunPhase.Stopped, Mic = SourceStatus.Idle, Remote = SourceStatus.Idle };
        }

        foreach (var (channel, _) in sources) client.DetachSource(channel);
        await Task.WhenAll(sources.Select(s => DisposeSourceAsync(s.Value))).ConfigureAwait(false);

        if (current) Changed?.Invoke();
    }

    // ---------- служебное ----------

    private string? Validate(SessionStartOptions options)
    {
        if (string.IsNullOrWhiteSpace(_tokens.Load())) return "Токен не задан. Введите его в настройках.";
        if (string.IsNullOrWhiteSpace(options.RemoteName)) return "Выберите приложение звонка в настройках.";
        return null;
    }

    private static bool IsActive(RunPhase phase) => phase is RunPhase.Starting or RunPhase.Running or RunPhase.Paused;

    private static string WaitingText(string name) =>
        $"Приложение «{name}» не найдено среди программ со звуком. Запустите звонок — захват начнётся сам.";

    private static void Cancel(CancellationTokenSource? cts)
    {
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void OnClientStateChanged() => Changed?.Invoke();

    private void SetSource(SessionClient client, AudioChannel channel, SourceStatus status)
    {
        bool changed;
        lock (_sync)
        {
            if (_client != client || !IsActive(_snapshot.Phase)) return;
            var next = channel == AudioChannel.Mic ? _snapshot with { Mic = status } : _snapshot with { Remote = status };
            changed = next != _snapshot;
            _snapshot = next;
        }
        if (changed) Changed?.Invoke();
    }

    private void Update(Func<ControllerSnapshot, ControllerSnapshot> change)
    {
        bool changed;
        lock (_sync)
        {
            var next = change(_snapshot);
            changed = next != _snapshot;
            _snapshot = next;
        }
        if (changed) Changed?.Invoke();
    }
}
