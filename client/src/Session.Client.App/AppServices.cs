using System.IO;
using System.Windows.Media;
using System.Windows.Threading;
using Session.Client.Core.Abstractions;
using Session.Client.Core.Assistant;
using Session.Client.Core.Audio;
using Session.Client.Core.Protocol;
using Session.Client.Core.Voice;
using Session.Client.Windows;

namespace Session.Client.App;

/// <summary>Композиция приложения: хранилища, захват, контроллер звонка, горячая клавиша.</summary>
internal sealed class AppServices : IDisposable
{
    private readonly JsonSettingsStore _settingsStore;
    private readonly object _settingsLock = new();
    private readonly PressDebouncer _hotkeyDebounce = new();
    private readonly WindowsSpeechPlayer _speechPlayer;
    private readonly SpeechScheduler _speechScheduler;
    private readonly CancellationTokenSource _voiceCts = new();
    private readonly Task _voiceLoop;
    private AppSettings _settings;

    public AppServices()
    {
        // %APPDATA%\Session: настройки (без секретов) и токен, зашифрованный DPAPI. Аудио и текст разговора не пишутся.
        string dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Session");
        _settingsStore = new JsonSettingsStore(Path.Combine(dataDir, "settings.json"));
        _settings = _settingsStore.Load();

        Tokens = new ProtectedFileTokenStore(Path.Combine(dataDir, "token.bin"), new DpapiBlobProtector());
        Audio = new WindowsAudio();
        Controller = new CallController(Audio, Audio, Tokens);
        // Переключатели ответов применяются в момент клика: файл настроек и сессия обновляются сразу.
        Outputs = new OutputsApplier(
            () => Settings.Outputs,
            outputs => UpdateSettings(s => s with
            {
                ShortText = outputs.ShortText,
                Details = outputs.Details,
                AutoAnswer = outputs.AutoAnswer,
                Voice = outputs.Voice,
            }),
            Controller);

        // Озвучивание краткого ответа: только в паузе собеседника (уровень канала «Звук звонка»), звук — в памяти.
        // Настройки голоса читаются при каждой фразе, поэтому выбор в «Параметрах» действует сразу.
        _speechPlayer = new WindowsSpeechPlayer(() => Settings.VoicePrefs);
        _speechScheduler = new SpeechScheduler(_speechPlayer);
        Voice = new VoiceCoordinator(_speechScheduler);
        Controller.Changed += OnControllerChanged;
        _voiceLoop = Task.Run(() => VoiceLoopAsync(_voiceCts.Token));

        Hotkey = new HotkeyService();
        Hotkey.Pressed += OnHotkeyPressed;
        Hotkey.TryRegister(HotkeyGesture.CtrlAltSpace, out string? error);
        HotkeyError = error;
    }

    public ITokenStore Tokens { get; }

    public WindowsAudio Audio { get; }

    public CallController Controller { get; }

    public OutputsApplier Outputs { get; }

    /// <summary>Озвучивание ответа: индикатор «Озвучивание…», «Стоп голоса», ошибка синтеза.</summary>
    public VoiceCoordinator Voice { get; }

    public HotkeyService Hotkey { get; }

    /// <summary>Понятная причина, если Ctrl+Alt+Space не удалось занять; null — клавиша работает.</summary>
    public string? HotkeyError { get; }

    public string HotkeyDescription => HotkeyService.Describe(HotkeyGesture.CtrlAltSpace);

    public AppSettings Settings
    {
        get { lock (_settingsLock) return _settings; }
    }

    /// <summary>Хватает ли данных для запуска: адрес, токен, приложение звонка.</summary>
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Settings.ServerAddress)
        && !string.IsNullOrWhiteSpace(Settings.CallProcessName)
        && !string.IsNullOrWhiteSpace(Tokens.Load());

    /// <summary>Сохраняет настройки; сбой записи не роняет приложение, а возвращается текстом.</summary>
    public string? UpdateSettings(Func<AppSettings, AppSettings> change)
    {
        lock (_settingsLock)
        {
            _settings = change(_settings);
            try
            {
                _settingsStore.Save(_settings);
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return $"Не удалось сохранить настройки: {ex.Message}";
            }
        }
    }

    /// <summary>Запуск по сохранённым настройкам. Возвращает текст ошибки или null.</summary>
    public Task<string?> StartSessionAsync()
    {
        var settings = Settings;
        if (!ServerAddressParser.TryParse(settings.ServerAddress, out var uri, out string? error))
            return Task.FromResult<string?>(error);
        if (string.IsNullOrWhiteSpace(settings.CallProcessName))
            return Task.FromResult<string?>("Выберите приложение звонка в настройках.");

        // Выводы — из настроек (по умолчанию краткий текст и автоответ); горячая клавиша от автоответа не зависит.
        return Controller.StartAsync(new SessionStartOptions(uri!, settings.MicrophoneId, settings.CallProcessName, settings.Outputs));
    }

    public void Dispose()
    {
        Controller.Changed -= OnControllerChanged;
        _voiceCts.Cancel();
        try { _voiceLoop.Wait(TimeSpan.FromSeconds(1)); }
        catch (Exception) { /* цикл отменён */ }
        _speechScheduler.Stop();
        _speechScheduler.Dispose();
        _voiceCts.Dispose();
        Hotkey.Dispose();
        Controller.Dispose();
    }

    // ---------- озвучивание ----------

    private static readonly TimeSpan VoiceTick = TimeSpan.FromMilliseconds(50);

    /// <summary>Изменилось состояние сеанса или ответа (любой поток): планировщик решает, что озвучивать.</summary>
    private void OnControllerChanged()
    {
        var client = Controller.Client;
        Voice.OnStateChanged(client, client?.State.Snapshot, Controller.Snapshot.Phase, Settings.Outputs.Voice);
    }

    /// <summary>Каждые 50 мс: уровень канала «Звук звонка» и переключатель «Голос» — планировщику (пауза ≥ 700 мс → старт, речь ≥ 150 мс → стоп).</summary>
    private async Task VoiceLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(VoiceTick);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                var client = Controller.Client;
                bool live = client is not null && Controller.Snapshot.Phase is RunPhase.Running or RunPhase.Paused;
                // Без сеанса уровень — тишина, но говорить в этот момент и нечего: ответов нет.
                double dbfs = live ? client!.TakeActivityLevel(AudioChannel.Remote).RmsDbfs : LevelMeter.FloorDbfs;
                Voice.Tick(Settings.Outputs.Voice, dbfs);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void OnHotkeyPressed()
    {
        // Повтор в течение 300 мс (дребезг, двойное срабатывание) игнорируется. Дальше — тот же путь, что у кнопки «Ответ».
        if (!_hotkeyDebounce.TryAccept()) return;

        // Вызывается из потока горячей клавиши: запрос не блокирует и не трогает UI.
        _ = Task.Run(async () =>
        {
            try { await Controller.RequestAnswerAsync().ConfigureAwait(false); }
            catch (Exception) { /* сбой отправки виден в состоянии сессии */ }
        });
    }
}

/// <summary>Сводит поток событий из любых потоков в одно обновление UI за раз.</summary>
internal sealed class UiCoalescer(Dispatcher dispatcher, Action refresh)
{
    private int _pending;

    public void Request()
    {
        if (Interlocked.Exchange(ref _pending, 1) != 0) return;
        dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
        {
            Interlocked.Exchange(ref _pending, 0);
            refresh();
        }));
    }
}

/// <summary>Кисти для кода: только из <c>Theme.xaml</c>, цветов в коде нет.</summary>
internal static class UiBrushes
{
    public static Brush Resource(string key) => (Brush)System.Windows.Application.Current.FindResource(key);

    public static Brush For(Tone tone) => Resource(tone switch
    {
        Tone.Good => "Brush.Tone.Good",
        Tone.Warning => "Brush.Tone.Warning",
        Tone.Bad => "Brush.Tone.Bad",
        _ => "Brush.Tone.Neutral",
    });

    public static Brush For(StateKind state) => Resource(state switch
    {
        StateKind.Running => "Brush.State.Running",
        StateKind.Paused => "Brush.State.Paused",
        StateKind.Connecting => "Brush.State.Connecting",
        StateKind.Stopping => "Brush.State.Stopping",
        StateKind.Error => "Brush.State.Error",
        _ => "Brush.State.Stopped",
    });
}
