using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using Session.Client.Core.Assistant;
using Session.Client.Core.Processes;
using Session.Client.Core.Voice;
using Session.Client.Windows;

namespace Session.Client.App;

/// <summary>
/// Вкладка «Параметры»: адрес сервера, токен (DPAPI), микрофон, приложение звонка — с кнопкой «Сохранить» и явным
/// «Сохранено»; «Ответы» применяются сразу; горячая клавиша. Списки устройств и процессов получаются вне UI-потока
/// (COM), вкладка остаётся отзывчивой.
/// </summary>
public partial class SettingsTab : UserControl
{
    private sealed record MicItem(string? Id, string Display);

    private sealed record VoiceItem(string? Name, string Display);

    private sealed record RateItem(int Value, string Display);

    private const string OutputsHintText =
        "Применяется сразу. Автоответ отвечает на каждую законченную реплику собеседника, где нужен ответ. " +
        "Горячая клавиша запрашивает ответ всегда, независимо от автоответа; при включённых «Подробностях» — с источниками. " +
        "«Голос» озвучивает краткий ответ.";

    private const double AutoMaxHeight = 620;

    private readonly AppServices _app;
    private IReadOnlyList<CallProcess> _processes = [];
    private bool _loading;
    private bool _applyingVoiceLists;          // программная подстановка в списки голоса: выбор не сохраняется
    private int _savedMark;

    internal SettingsTab(AppServices app)
    {
        InitializeComponent();
        _app = app;

        var settings = app.Settings;
        ShowOutputs(settings.Outputs);
        FillVoiceLists([], []);
        ServerBox.Text = settings.ServerAddress;
        ProcessBox.Text = settings.CallProcessName ?? "";
        HotkeyState.Text = app.HotkeyError ?? $"{SessionTab.HotkeyText(app.HotkeyDescription)} — запросить ответ на последнюю реплику собеседника.";
        HotkeyState.Foreground = UiBrushes.For(app.HotkeyError is null ? Tone.Neutral : Tone.Bad);
        UpdateTokenState();
        UpdateProcessInfo(ProcessBox.Text);
        HideSaved();

        // Список приложений со звуком меняется со временем: при каждом открытии вкладки он обновляется.
        IsVisibleChanged += async (_, e) =>
        {
            if (e.NewValue is true) await LoadListsAsync();
        };
    }

    /// <summary>Приложение звонка изменено и сохранено: окно применяет его к идущей сессии. Аргумент — прежнее имя процесса.</summary>
    internal event Action<string?>? Saved;

    /// <summary>Переключатель «Ответов» применён: панель должна перерисоваться (подробности, источники, пометки).</summary>
    internal event Action? OutputsApplied;

    internal void SetAutoHeight(bool auto) => Scroll.MaxHeight = auto ? AutoMaxHeight : double.PositiveInfinity;

    // ---------- списки ----------

    private async Task LoadListsAsync()
    {
        if (_loading) return;
        _loading = true;
        RefreshButton.IsEnabled = false;
        string typedProcess = ProcessBox.Text;
        string? micId = MicBox.SelectedItem is MicItem current ? current.Id : _app.Settings.MicrophoneId;
        try
        {
            var (mics, processes, voices, outputs) = await Task.Run(() =>
                (_app.Audio.ListMicrophones(), _app.Audio.ListProcesses(), ListVoicesSafe(), ListOutputsSafe()));
            _processes = processes;
            FillVoiceLists(voices, outputs);

            var items = new List<MicItem> { new(null, "Устройство связи по умолчанию") };
            items.AddRange(mics.Select(m => new MicItem(m.Id, m.IsDefault ? $"{m.Name} (по умолчанию)" : m.Name)));
            if (micId is not null && items.All(i => i.Id != micId))
                items.Add(new MicItem(micId, "Сохранённое устройство (сейчас недоступно)"));
            MicBox.ItemsSource = items;
            MicBox.SelectedItem = items.FirstOrDefault(i => i.Id == micId) ?? items[0];

            ProcessBox.ItemsSource = processes
                .Select(p => p.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            ProcessBox.Text = typedProcess;
            UpdateProcessInfo(typedProcess);
            HideError();
        }
        catch (Exception ex)
        {
            ShowError($"Не удалось получить список устройств и приложений: {ex.Message}");
        }
        finally
        {
            RefreshButton.IsEnabled = true;
            _loading = false;
        }
    }

    /// <summary>Сбой перечисления голосов или устройств вывода не должен ломать остальные списки.</summary>
    private static IReadOnlyList<string> ListVoicesSafe()
    {
        try { return SpeechVoices.ListRussian(); }
        catch (Exception) { return []; }
    }

    private static IReadOnlyList<OutputDeviceInfo> ListOutputsSafe()
    {
        try { return AudioDevices.ListOutputs(); }
        catch (Exception) { return []; }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadListsAsync();

    private void ProcessBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Text редактируемого ComboBox обновляется после SelectionChanged: берём выбранное значение напрямую.
        if (e.AddedItems.Count > 0 && e.AddedItems[0] is string name) UpdateProcessInfo(name);
    }

    private void ProcessBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateProcessInfo(ProcessBox.Text);
        HideSaved();
    }

    private void Server_TextChanged(object sender, TextChangedEventArgs e) => HideSaved();

    private void Token_PasswordChanged(object sender, RoutedEventArgs e) => HideSaved();

    private void Mic_SelectionChanged(object sender, SelectionChangedEventArgs e) => HideSaved();

    private void UpdateProcessInfo(string rawName)
    {
        string name = rawName.Trim();
        var matches = _processes.Where(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();

        if (name.Length == 0)
            ProcessInfo.Text = "";
        else if (matches.Count == 0)
            ProcessInfo.Text = "Сейчас это приложение не воспроизводит звук: захват начнётся, когда оно начнёт.";
        else
        {
            var best = matches.FirstOrDefault(p => p.IsActive) ?? matches[0];
            string title = string.IsNullOrWhiteSpace(best.WindowTitle) ? "без заголовка" : $"«{best.WindowTitle}»";
            ProcessInfo.Text = $"Окно: {title}, PID {best.Pid}{(best.IsActive ? ", звук идёт сейчас." : ".")}";
        }

        BrowserWarning.Visibility = name.Length > 0 && ProcessTree.IsBrowser(name) ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------- выводы ----------

    private void ShowOutputs(OutputSettings outputs, OutputsChange? change = null)
    {
        ShortBox.IsChecked = outputs.ShortText;
        DetailsBox.IsChecked = outputs.Details;
        VoiceBox.IsChecked = outputs.Voice;
        AutoBox.IsChecked = outputs.AutoAnswer;
        OutputsHint.Text = change switch
        {
            { Error: { } error } => error,
            { Refused: true } => "Нужен хотя бы один вывод: «Краткий текст», «Подробности» или «Голос».",
            _ => OutputsHintText,
        };
    }

    // ---------- голос ----------

    /// <summary>
    /// Заполняет списки голоса, сохраняя выбор из настроек. Списки приходят со вкладки не сразу (COM вне UI-потока):
    /// пока их нет, в каждом один пункт — «по умолчанию».
    /// </summary>
    private void FillVoiceLists(IReadOnlyList<string> voices, IReadOnlyList<OutputDeviceInfo> outputs)
    {
        var settings = _app.Settings;
        _applyingVoiceLists = true;
        try
        {
            var voiceItems = new List<VoiceItem> { new(null, "Первый русский голос (по умолчанию)") };
            voiceItems.AddRange(voices.Select(v => new VoiceItem(v, v)));
            if (settings.VoiceName is { } savedVoice && voiceItems.All(i => i.Name != savedVoice))
                voiceItems.Add(new VoiceItem(savedVoice, $"{savedVoice} (сейчас не установлен)"));
            VoiceNameBox.ItemsSource = voiceItems;
            VoiceNameBox.SelectedItem = voiceItems.FirstOrDefault(i => i.Name == settings.VoiceName) ?? voiceItems[0];

            var rateItems = Enumerable.Range(VoicePreferences.MinRate, VoicePreferences.MaxRate - VoicePreferences.MinRate + 1)
                .Select(r => new RateItem(r, r > 0 ? $"+{r}" : r.ToString(System.Globalization.CultureInfo.InvariantCulture)))
                .ToList();
            VoiceRateBox.ItemsSource = rateItems;
            VoiceRateBox.SelectedItem = rateItems.First(i => i.Value == settings.VoicePrefs.Rate);

            var deviceItems = new List<MicItem> { new(null, "Устройство связи по умолчанию (обычно наушники)") };
            deviceItems.AddRange(outputs.Select(d => new MicItem(d.Id, d.IsDefault ? $"{d.Name} (по умолчанию)" : d.Name)));
            if (settings.VoiceDeviceId is { } savedDevice && deviceItems.All(i => i.Id != savedDevice))
                deviceItems.Add(new MicItem(savedDevice, "Сохранённое устройство (сейчас недоступно)"));
            VoiceDeviceBox.ItemsSource = deviceItems;
            VoiceDeviceBox.SelectedItem = deviceItems.FirstOrDefault(i => i.Id == settings.VoiceDeviceId) ?? deviceItems[0];
        }
        finally
        {
            _applyingVoiceLists = false;
        }
    }

    // Голос, скорость и устройство применяются в момент выбора: плеер читает их при каждой фразе.
    private void VoiceName_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_applyingVoiceLists || VoiceNameBox.SelectedItem is not VoiceItem item) return;
        SaveVoiceSetting(s => s with { VoiceName = item.Name });
    }

    private void VoiceRate_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_applyingVoiceLists || VoiceRateBox.SelectedItem is not RateItem item) return;
        SaveVoiceSetting(s => s with { VoiceRate = VoicePreferences.ClampRate(item.Value) });
    }

    private void VoiceDevice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_applyingVoiceLists || VoiceDeviceBox.SelectedItem is not MicItem item) return;
        SaveVoiceSetting(s => s with { VoiceDeviceId = item.Id });
    }

    private void SaveVoiceSetting(Func<AppSettings, AppSettings> change)
    {
        string? error = _app.UpdateSettings(change);
        OutputsHint.Text = error ?? OutputsHintText;
    }

    // Переключатели применяются в момент клика (файл настроек и сессия), кнопка «Сохранить» для них не нужна.
    // Оба текстовых вывода выключить нельзя: правило — в Core (OutputSettings), здесь только показ результата.
    private async void ShortBox_Click(object sender, RoutedEventArgs e) =>
        await ApplyOutputAsync(ShortBox.IsChecked == true, _app.Outputs.SetShortTextAsync);

    private async void DetailsBox_Click(object sender, RoutedEventArgs e) =>
        await ApplyOutputAsync(DetailsBox.IsChecked == true, _app.Outputs.SetDetailsAsync);

    private async void VoiceBox_Click(object sender, RoutedEventArgs e) =>
        await ApplyOutputAsync(VoiceBox.IsChecked == true, _app.Outputs.SetVoiceAsync);

    private async void AutoBox_Click(object sender, RoutedEventArgs e) =>
        await ApplyOutputAsync(AutoBox.IsChecked == true, _app.Outputs.SetAutoAnswerAsync);

    private async Task ApplyOutputAsync(bool value, Func<bool, Task<OutputsChange>> apply)
    {
        OutputsChange change;
        try
        {
            change = await apply(value);
        }
        catch (Exception ex)
        {
            ShowOutputs(_app.Settings.Outputs, new OutputsChange(_app.Settings.Outputs, false, $"Не удалось применить выбор: {ex.Message}"));
            return;
        }
        ShowOutputs(change.Settings, change);
        OutputsApplied?.Invoke();
    }

    // ---------- токен ----------

    private void UpdateTokenState()
    {
        bool saved = _app.Tokens.Load() is not null;
        TokenState.Text = saved
            ? "Токен сохранён (зашифрован DPAPI для вашей учётной записи Windows). Оставьте поле пустым, чтобы не менять."
            : "Токен не задан.";
        ClearTokenButton.IsEnabled = saved;
    }

    private void ClearToken_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _app.Tokens.Clear();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowError($"Не удалось удалить токен: {ex.Message}");
            return;
        }
        TokenBox.Clear();
        UpdateTokenState();
        HideSaved();
    }

    // ---------- сохранение ----------

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        HideError();
        HideSaved();

        if (!ServerAddressParser.TryParse(ServerBox.Text, out _, out string? addressError))
        {
            ShowError(addressError ?? "Адрес сервера задан неверно.");
            ServerBox.Focus();
            return;
        }

        string process = ProcessBox.Text.Trim();
        if (process.Length == 0)
        {
            ShowError("Укажите приложение звонка.");
            ProcessBox.Focus();
            return;
        }

        string typedToken = TokenBox.Password;
        if (typedToken.Trim().Length > 0)
        {
            try
            {
                _app.Tokens.Save(typedToken);
            }
            catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
            {
                ShowError($"Не удалось сохранить токен: {ex.Message}");
                return;
            }
            TokenBox.Clear();
        }
        else if (_app.Tokens.Load() is null)
        {
            ShowError("Введите токен.");
            TokenBox.Focus();
            return;
        }

        string? previousProcess = _app.Settings.CallProcessName;
        // Список микрофонов ещё не загружен: сохранённый выбор не трогаем.
        string? micId = MicBox.SelectedItem is MicItem selectedMic ? selectedMic.Id : _app.Settings.MicrophoneId;
        string? saveError = _app.UpdateSettings(s => s with
        {
            ServerAddress = ServerBox.Text.Trim(),
            MicrophoneId = micId,
            CallProcessName = process,
        });
        if (saveError is not null)
        {
            ShowError(saveError);
            return;
        }

        UpdateTokenState();
        ShowSaved();
        Saved?.Invoke(previousProcess);
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private void HideError() => ErrorText.Visibility = Visibility.Collapsed;

    /// <summary>«Сохранено» остаётся до следующей правки полей или 6 секунд.</summary>
    private async void ShowSaved()
    {
        int mark = ++_savedMark;
        SavedText.Visibility = Visibility.Visible;
        await Task.Delay(TimeSpan.FromSeconds(6));
        if (mark == _savedMark) SavedText.Visibility = Visibility.Collapsed;
    }

    private void HideSaved()
    {
        _savedMark++;
        SavedText.Visibility = Visibility.Collapsed;
    }
}
