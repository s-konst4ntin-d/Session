using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;

namespace Session.Client.App;

/// <summary>
/// Окно «Непредвиденная ошибка» в тёмной теме приложения (вместо светлого системного MessageBox). Показывает только
/// сообщение исключения — без стека и без содержимого разговора; можно скопировать текст или закрыть.
/// </summary>
public partial class ErrorWindow : Window
{
    private readonly string _message;

    public ErrorWindow(string message)
    {
        InitializeComponent();
        _message = message;
        MessageText.Text = message;
    }

    private void Title_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Close();
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(_message);
            CopyInfo.Text = "Скопировано.";
        }
        catch (COMException)
        {
            CopyInfo.Text = "Буфер обмена занят. Повторите.";
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
