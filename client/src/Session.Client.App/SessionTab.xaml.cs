using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using Session.Client.Core.Assistant;
using Session.Client.Core.Audio;
using Session.Client.Core.Protocol;

namespace Session.Client.App;

/// <summary>
/// Вкладка «Сеанс»: состояние и длительность, весь текущий вопрос собеседника, предлагаемый ответ с источниками и
/// подробностями, индикаторы звука, кнопки. Показывает готовый <see cref="PanelView"/>; сам состояние не хранит.
/// Блокирующих вызовов нет: команды идут через <see cref="PanelCommands"/> (async).
/// </summary>
public partial class SessionTab : UserControl
{
    private const double LevelFloorDb = -60;

    private const double RemoteMaxHeight = 110;
    private const double AnswerMaxHeight = 220;
    private const double DetailsMaxHeight = 160;

    private readonly AppServices _app;
    private readonly PanelCommands _commands;
    private double _micLevel;
    private double _remoteLevel;
    private string _answerKey = "";
    private string _sourcesKey = "";
    private string _detailsKey = "";
    private DateTimeOffset? _startedAt;
    private string _durationText = "";

    internal SessionTab(AppServices app, PanelCommands commands)
    {
        InitializeComponent();
        _app = app;
        _commands = commands;

        HotkeyHint.Text = app.HotkeyError is null ? HotkeyText(app.HotkeyDescription) : "клавиша недоступна";
        if (app.HotkeyError is not null) HotkeyHint.ToolTip = app.HotkeyError;
    }

    /// <summary><c>Ctrl+Alt+Space</c> → <c>Ctrl + Alt + Space</c>.</summary>
    internal static string HotkeyText(string description) =>
        string.Join(" + ", description.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

    /// <summary>
    /// Окно высотой по содержимому ограничивает области вопроса, ответа и подробностей (дальше они прокручиваются).
    /// Если пользователь растянул окно по вертикали, ограничений нет: области занимают всё доступное место.
    /// </summary>
    internal void SetAutoHeight(bool auto)
    {
        RemoteScroll.MaxHeight = auto ? RemoteMaxHeight : double.PositiveInfinity;
        AnswerScroll.MaxHeight = auto ? AnswerMaxHeight : double.PositiveInfinity;
        DetailsScroll.MaxHeight = auto ? DetailsMaxHeight : double.PositiveInfinity;
    }

    // ---------- обновление ----------

    internal void Refresh(PanelView view)
    {
        // Состояние сеанса: различается и подписью, и цветом.
        StateValue.Text = view.StateText;
        StateValue.Foreground = UiBrushes.For(view.State);
        StateLine.ToolTip = $"{view.ConnectionText}{Environment.NewLine}{view.AsrText}";
        _startedAt = view.SessionStartedAt;
        UpdateDuration();

        RemoteCaption.Text = view.RemoteTimeText.Length == 0 ? "Собеседник" : $"Собеседник · {view.RemoteTimeText}";
        RemoteText.Text = view.RemoteText;
        RemoteText.FontStyle = view.RemoteIsDraft ? FontStyles.Italic : FontStyles.Normal;
        RemoteText.Foreground = UiBrushes.Resource(view.RemoteIsDraft ? "Brush.Muted" : "Brush.Text");

        AnswerText.Text = view.AnswerText;
        AnswerText.Visibility = view.AnswerText.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        // Прежний ответ, пока новый не пришёл: приглушён.
        AnswerText.Foreground = UiBrushes.Resource(view.AnswerIsRefreshing ? "Brush.Muted" : "Brush.Text");
        AnswerStatusText.Text = view.AnswerStatusText;
        AnswerStatusText.Foreground = UiBrushes.For(view.AnswerIsError ? Tone.Bad : Tone.Neutral);
        AnswerStatusText.Visibility = view.AnswerStatusText.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        AnswerStatusText.Margin = view.AnswerText.Length == 0 ? new Thickness(0) : new Thickness(0, 4, 0, 0);

        AnswerTagsText.Text = string.Join(" · ", view.AnswerTags);
        AnswerTagsText.Visibility = view.AnswerTags.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

        AnswerQuestionText.Text = view.AnswerQuestionText;
        AnswerQuestionText.ToolTip = view.AnswerQuestionText.Length == 0 ? null : view.AnswerQuestionText;
        AnswerQuestionText.Visibility = view.AnswerQuestionText.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

        SearchStatusText.Text = view.SearchStatusText;
        SearchStatusText.Foreground = UiBrushes.For(view.SearchTone);
        SearchStatusText.Visibility = view.SearchStatusText.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        RetrySearchButton.Visibility = view.CanRetrySearch ? Visibility.Visible : Visibility.Collapsed;
        RetrySearchButton.IsEnabled = !_commands.Busy;
        SearchRow.Visibility = view.SearchStatusText.Length > 0 || view.CanRetrySearch ? Visibility.Visible : Visibility.Collapsed;

        UpdateSources(view);
        UpdateDetails(view);
        UpdateWarnings(view);

        // Одна кнопка: «Запуск», когда остановлено, иначе «Остановить».
        PauseButton.Content = view.CanResume ? "Продолжить" : "Пауза";
        PauseButton.IsEnabled = (view.CanPause || view.CanResume) && !_commands.Busy;
        StopStartButton.Content = view.CanStart ? "Запуск" : "Остановить";
        StopStartButton.IsEnabled = view.CanStart ? !_commands.Busy : view.CanStop;
        AnswerButton.IsEnabled = view.CanRequestAnswer;
        LayoutButtons();
    }

    /// <summary>Длительность сеанса «мм:сс» (с часа — «ч:мм:сс»); вызывается и по таймеру, текст меняется раз в секунду.</summary>
    internal void UpdateDuration()
    {
        string text = PanelViewBuilder.FormatDuration(_startedAt, DateTimeOffset.UtcNow);
        if (text == _durationText) return;
        _durationText = text;
        DurationText.Text = text;
    }

    /// <summary>
    /// Одна область под ответом: предупреждения сеанса (браузер, потерян микрофон, сбой запуска, горячая клавиша)
    /// и проблемы соединения и распознавания. Обычные «Соединение установлено»/«Распознавание: работает» не показываются:
    /// о норме говорит строка «Состояние».
    /// </summary>
    private void UpdateWarnings(PanelView view)
    {
        var lines = new List<(string Text, Tone Tone)>();
        if (_commands.Notice is { } notice && !view.Warnings.Contains(notice)) lines.Add((notice, Tone.Warning));
        lines.AddRange(view.Warnings.Select(w => (w, Tone.Warning)));
        if (_app.HotkeyError is { } hotkeyError) lines.Add((hotkeyError, Tone.Warning));
        if (view.ConnectionTone is Tone.Warning or Tone.Bad) lines.Add((view.ConnectionText, view.ConnectionTone));
        if (view.RecoveredText.Length > 0) lines.Add((view.RecoveredText, Tone.Good));          // несколько секунд после обрыва
        if (view.AsrTone is Tone.Warning or Tone.Bad) lines.Add((view.AsrText, view.AsrTone));

        WarningText.Inlines.Clear();
        for (int i = 0; i < lines.Count; i++)
        {
            if (i > 0) WarningText.Inlines.Add(new LineBreak());
            WarningText.Inlines.Add(new Run(lines[i].Text) { Foreground = UiBrushes.For(lines[i].Tone) });
        }
        WarningText.Visibility = lines.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Источники — отдельной строкой под ответом; перестраивается, только если список изменился.</summary>
    private void UpdateSources(PanelView view)
    {
        string key = string.Join("\n", view.Sources.Select(s => s.Label + "|" + s.Uri.AbsoluteUri));
        if (key != _sourcesKey)
        {
            _sourcesKey = key;
            RichText.FillSources(SourcesText, view.Sources, OnLinkError);
        }
        SourcesText.Visibility = view.Sources.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Подробности: сворачиваемый блок; у каждого нового ответа состояние разворота задаёт режим вывода.</summary>
    private void UpdateDetails(PanelView view)
    {
        if (view.AnswerKey != _answerKey)
        {
            _answerKey = view.AnswerKey;
            DetailsExpander.IsExpanded = view.DetailsStartExpanded;
        }

        if (view.DetailsText != _detailsKey)
        {
            _detailsKey = view.DetailsText;
            RichText.FillSegments(DetailsBlock, view.DetailsSegments, OnLinkError);
        }
        DetailsExpander.Visibility = view.HasDetails ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Ссылка не открылась: ошибка показывается предупреждением над кнопками.</summary>
    private void OnLinkError(string error) => _commands.Report(error);

    // ---------- уровни ----------

    internal void UpdateLevels()
    {
        var controller = _app.Controller;
        var client = controller.Client;
        bool live = client is not null && controller.Snapshot.Phase is RunPhase.Running or RunPhase.Paused;

        _micLevel = Smooth(_micLevel, live ? ToBar(client!.TakeLevel(AudioChannel.Mic)) : 0);
        _remoteLevel = Smooth(_remoteLevel, live ? ToBar(client!.TakeLevel(AudioChannel.Remote)) : 0);
        MicBar.Value = _micLevel;
        RemoteBar.Value = _remoteLevel;
    }

    private static double ToBar(LevelReading level) => Math.Clamp((level.RmsDbfs - LevelFloorDb) / -LevelFloorDb, 0, 1);

    /// <summary>Быстрый подъём, плавный спад.</summary>
    private static double Smooth(double previous, double target) => Math.Max(target, previous * 0.8);

    // ---------- озвучивание ----------

    private bool _voiceSpeaking;
    private string? _voiceError;

    /// <summary>
    /// «Озвучивание…» и «Стоп голоса», пока ответ звучит; после сбоя синтеза — его причина (до следующего запуска).
    /// Вызывается по таймеру; элементы меняются, только если состояние изменилось.
    /// </summary>
    internal void UpdateVoice()
    {
        bool speaking = _app.Voice.IsSpeaking;
        string? error = speaking ? null : _app.Voice.LastError;
        if (speaking == _voiceSpeaking && error == _voiceError) return;
        _voiceSpeaking = speaking;
        _voiceError = error;

        VoiceStatusText.Text = speaking ? "Озвучивание…" : error ?? "";
        VoiceStatusText.Foreground = UiBrushes.For(speaking ? Tone.Neutral : Tone.Warning);
        StopVoiceButton.Visibility = speaking ? Visibility.Visible : Visibility.Collapsed;
        VoiceRow.Visibility = speaking || error is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void StopVoice_Click(object sender, RoutedEventArgs e)
    {
        _app.Voice.StopSpeaking();
        UpdateVoice();
    }

    // ---------- раскладка кнопок ----------

    private void ButtonsGrid_SizeChanged(object sender, SizeChangedEventArgs e) => LayoutButtons();

    /// <summary>Подсказка клавиши — справа от кнопок; если вместе не помещаются (узкое окно), — строкой ниже слева.</summary>
    private void LayoutButtons()
    {
        double available = ButtonsGrid.ActualWidth;
        if (available <= 0) return;

        bool fits = ButtonsPanel.DesiredSize.Width + HotkeyHint.DesiredSize.Width + 16 <= available;
        if (fits)
        {
            Grid.SetRow(HotkeyHint, 0);
            Grid.SetColumn(HotkeyHint, 1);
            Grid.SetColumnSpan(HotkeyHint, 1);
            HotkeyHint.HorizontalAlignment = HorizontalAlignment.Right;
            HotkeyHint.Margin = new Thickness(0);
        }
        else
        {
            Grid.SetRow(HotkeyHint, 1);
            Grid.SetColumn(HotkeyHint, 0);
            Grid.SetColumnSpan(HotkeyHint, 2);
            HotkeyHint.HorizontalAlignment = HorizontalAlignment.Left;
            HotkeyHint.Margin = new Thickness(0, 8, 0, 0);
        }
    }

    // ---------- кнопки ----------

    private async void Pause_Click(object sender, RoutedEventArgs e) => await _commands.TogglePauseAsync();

    private async void StopStart_Click(object sender, RoutedEventArgs e)
    {
        if (_app.Controller.Snapshot.Phase == RunPhase.Stopped) await _commands.StartAsync();
        else await _commands.StopAsync();
    }

    private async void Answer_Click(object sender, RoutedEventArgs e) => await _commands.AnswerAsync();

    private async void RetrySearch_Click(object sender, RoutedEventArgs e) => await _commands.RetrySearchAsync();
}
