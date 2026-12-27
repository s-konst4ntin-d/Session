using System.Windows;
using System.Windows.Threading;

namespace Session.Client.App;

public partial class App : Application
{
    private AppServices? _services;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandledException;

        _services = new AppServices();
        var panel = new PanelWindow(_services);
        MainWindow = panel;
        panel.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _services?.Dispose();
        base.OnExit(e);
    }

    // Ошибка внутри самого окна ошибки или вторая за время показа не должна порождать лавину окон.
    private static bool _showingError;

    private static void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Только сообщение исключения: без стека и содержимого разговора. Работа продолжается.
        e.Handled = true;
        if (_showingError) return;

        _showingError = true;
        string message = e.Exception.Message;
        try
        {
            // Своё тёмное окно в стиле Theme.xaml: системный MessageBox светлый и выбивается из оформления.
            var window = new ErrorWindow(message);
            if (Current.MainWindow is { IsVisible: true } owner)
            {
                window.Owner = owner;
                window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            window.ShowDialog();
        }
        catch (Exception)
        {
            // Крайний случай (например, не создалось окно): показать хотя бы системное сообщение.
            MessageBox.Show($"Непредвиденная ошибка: {message}", "Session", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _showingError = false;
        }
    }
}
