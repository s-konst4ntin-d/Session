using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using Session.Client.Core.Assistant;

namespace Session.Client.App;

/// <summary>
/// Окно «Разговор»: заголовок, вкладки «Сеанс», «Расшифровка», «История», «Параметры». Состояние приходит из
/// <see cref="CallController"/> из любых потоков: события только ставят запрос на обновление
/// (<see cref="UiCoalescer"/>), сам UI читает снимки в своём потоке. Уровни обновляются по таймеру. Блокирующих
/// вызовов в UI-потоке нет: команды — async, перечисление устройств выполняется вне UI.
/// </summary>
public partial class PanelWindow : Window
{
    private readonly AppServices _app;
    private readonly UiCoalescer _refresh;
    private readonly PanelCommands _commands;
    private readonly SessionTab _sessionTab;
    private readonly TranscriptTab _transcriptTab;
    private readonly HistoryTab _historyTab;
    private readonly SettingsTab _settingsTab;
    private readonly DispatcherTimer _levelTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly DispatcherTimer _recoverTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly DispatcherTimer _saveBoundsTimer = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private bool _closeRequested;
    private bool _closeApproved;
    private bool _ready;
    private bool _autoHeight = true;
    private int _clockTicks;

    internal PanelWindow(AppServices app)
    {
        InitializeComponent();
        _app = app;
        _refresh = new UiCoalescer(Dispatcher, Refresh);
        _commands = new PanelCommands(app, Refresh);

        _sessionTab = new SessionTab(app, _commands);
        _transcriptTab = new TranscriptTab(app);
        _historyTab = new HistoryTab(app);
        _settingsTab = new SettingsTab(app);
        SessionItem.Content = _sessionTab;
        TranscriptItem.Content = _transcriptTab;
        HistoryItem.Content = _historyTab;
        SettingsItem.Content = _settingsTab;

        // Применённые в «Параметрах» выводы и новое приложение звонка сразу видны на панели и в идущей сессии.
        _settingsTab.OutputsApplied += Refresh;
        _settingsTab.Saved += _commands.ApplyProcessChange;

        MaxHeight = SystemParameters.WorkArea.Height;
        RestoreSavedBounds();
        if (!app.IsConfigured) Tabs.SelectedItem = SettingsItem;          // первый запуск: сначала сервер, токен, приложение звонка

        _app.Controller.Changed += _refresh.Request;
        _levelTimer.Tick += (_, _) =>
        {
            _sessionTab.UpdateLevels();
            _sessionTab.UpdateDuration();
            _sessionTab.UpdateVoice();
            // Отсчёт «звук сохраняется (N с)» и исчезновение «Связь восстановлена»: раз в секунду, только пока нужно.
            if (++_clockTicks >= 10)
            {
                _clockTicks = 0;
                if (PanelViewBuilder.IsTimeDependent(_app.Controller.Client?.State.Snapshot, DateTimeOffset.Now)) Refresh();
            }
        };
        _recoverTimer.Tick += (_, _) => _ = _app.Controller.TryRecoverAsync();
        _saveBoundsTimer.Tick += (_, _) =>
        {
            _saveBoundsTimer.Stop();
            SaveBounds();
        };
        _levelTimer.Start();
        _recoverTimer.Start();

        LocationChanged += (_, _) => ScheduleSaveBounds();
        SizeChanged += OnSizeChanged;
        StateChanged += OnStateChanged;
        ContentRendered += (_, _) => _ready = true;
        Refresh();
    }

    // ---------- окно ----------

    private void RestoreSavedBounds()
    {
        var s = _app.Settings;
        var work = SystemParameters.WorkArea;

        if (s.PanelWidth is { } width) Width = Math.Clamp(width, MinWidth, work.Width);
        if (s.PanelHeight is { } height)
        {
            // Пользователь растягивал окно по вертикали: высота его, а не по содержимому.
            SizeToContent = SizeToContent.Manual;
            Height = Math.Clamp(height, MinHeight, work.Height);
            _autoHeight = false;
        }
        SetAutoHeight(_autoHeight);

        double left = work.Right - Width - 20;
        double top = work.Top + 20;
        if (s.PanelLeft is { } l && s.PanelTop is { } t && IsReachable(l, t))
        {
            left = l;
            top = t;
        }
        Left = left;
        Top = top;
    }

    /// <summary>Сохранённая позиция годится, только если окно останется доступным мышью (монитор могли отключить).</summary>
    private bool IsReachable(double left, double top) =>
        left > SystemParameters.VirtualScreenLeft - Width + 60
        && left < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 60
        && top >= SystemParameters.VirtualScreenTop
        && top < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 40;

    /// <summary>Позиция и размер сохраняются через паузу после последнего перемещения или изменения размера.</summary>
    private void ScheduleSaveBounds()
    {
        if (!_ready) return;
        _saveBoundsTimer.Stop();
        _saveBoundsTimer.Start();
    }

    private void SaveBounds()
    {
        if (WindowState != WindowState.Normal) return;
        double left = Left, top = Top, width = ActualWidth;
        double? height = _autoHeight ? null : ActualHeight;

        var s = _app.Settings;
        if (s.PanelLeft == left && s.PanelTop == top && s.PanelWidth == width && s.PanelHeight == height) return;
        _app.UpdateSettings(x => x with { PanelLeft = left, PanelTop = top, PanelWidth = width, PanelHeight = height });
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Высота по содержимому, пока пользователь не растянул окно по вертикали (тогда Windows снимает SizeToContent).
        bool auto = SizeToContent != SizeToContent.Manual;
        if (auto != _autoHeight)
        {
            _autoHeight = auto;
            SetAutoHeight(auto);
        }
        ScheduleSaveBounds();
    }

    /// <summary>
    /// Кнопка «По содержимому»: снова высота по содержимому после ручного растягивания. Состояние хранится в
    /// <c>settings.json</c> тем же полем <c>PanelHeight</c> (нет значения — высота по содержимому).
    /// </summary>
    private void FitContent_Click(object sender, RoutedEventArgs e)
    {
        SizeToContent = SizeToContent.Height;
        if (!_autoHeight)
        {
            _autoHeight = true;
            SetAutoHeight(true);
        }
        _saveBoundsTimer.Stop();
        SaveBounds();
    }

    private void SetAutoHeight(bool auto)
    {
        FitButton.IsEnabled = !auto;
        _sessionTab.SetAutoHeight(auto);
        _transcriptTab.SetAutoHeight(auto);
        _historyTab.SetAutoHeight(auto);
        _settingsTab.SetAutoHeight(auto);
    }

    /// <summary>Развернуть окно нельзя: оно рабочая панель поверх звонка.</summary>
    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_closeApproved && _app.Controller.Snapshot.Phase != RunPhase.Stopped)
        {
            e.Cancel = true;
            if (!_closeRequested)
            {
                _closeRequested = true;
                _ = StopThenCloseAsync();
            }
            return;
        }

        _saveBoundsTimer.Stop();
        SaveBounds();
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _levelTimer.Stop();
        _recoverTimer.Stop();
        _saveBoundsTimer.Stop();
        _app.Controller.Changed -= _refresh.Request;
        base.OnClosed(e);
    }

    private async Task StopThenCloseAsync()
    {
        try
        {
            await _app.Controller.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception)
        {
            // не дождались сервера: закрываем в любом случае, источники освободит процесс при выходе
        }
        _closeApproved = true;
        Close();
    }

    // ---------- обновление ----------

    private void Refresh()
    {
        var controller = _app.Controller;
        var view = PanelViewBuilder.Build(controller.Snapshot, controller.Client?.State.Snapshot, _app.Settings.Outputs);

        _sessionTab.Refresh(view);
        _transcriptTab.Refresh();
        _historyTab.Refresh();
    }
}
