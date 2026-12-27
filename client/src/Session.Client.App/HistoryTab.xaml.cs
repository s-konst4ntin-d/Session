using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using Session.Client.Core.Assistant;

namespace Session.Client.App;

/// <summary>
/// Вкладка «История»: «вопрос → ответ» за время работы приложения (новые сверху). Только в памяти, на диск ничего
/// не пишется. Обновляется вживую: состояние сессии сообщает об изменениях через <see cref="CallController.Changed"/>.
/// Список синхронизируется по месту, чтобы раскрытые блоки не схлопывались при каждом новом ответе.
/// </summary>
public partial class HistoryTab : UserControl
{
    private const double ListMaxHeight = 440;

    private readonly AppServices _app;
    private readonly ObservableCollection<HistoryItemView> _rows = [];
    private readonly HistoryFooter _footer;
    private object? _lastEntries;

    internal HistoryTab(AppServices app)
    {
        InitializeComponent();
        _app = app;
        _footer = new HistoryFooter(NoteText.Text);
        Rows.ItemsSource = _rows;
        Refresh();
    }

    internal void SetAutoHeight(bool auto) => Rows.MaxHeight = auto ? ListMaxHeight : double.PositiveInfinity;

    internal void Refresh()
    {
        var entries = _app.Controller.History.Entries;
        if (ReferenceEquals(entries, _lastEntries)) return;       // срез журнала меняется только при изменении журнала
        _lastEntries = entries;

        var wanted = HistoryViewBuilder.Build(entries);

        // Записи, которых больше нет (очистка, вытеснение старых): убрать, остальные остаются на своих местах.
        var ids = wanted.Select(w => w.Id).ToHashSet();
        for (int i = _rows.Count - 1; i >= 0; i--)
            if (!ids.Contains(_rows[i].Id)) _rows.RemoveAt(i);

        for (int i = 0; i < wanted.Count; i++)
        {
            if (i < _rows.Count && _rows[i].Id == wanted[i].Id)
            {
                if (_rows[i].Revision != wanted[i].Revision) _rows[i] = wanted[i];
            }
            else
            {
                _rows.Insert(i, wanted[i]);
            }
        }

        EmptyText.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearButton.IsEnabled = _rows.Count > 0;
        if (_rows.Count == 0) CancelClear_Click(this, new RoutedEventArgs());
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: long id }) return;
        var entry = _app.Controller.History.Entries.FirstOrDefault(x => x.Id == id);
        if (entry is null) return;

        try
        {
            Clipboard.SetText(entry.Current.Answer);
            ShowNote("Ответ скопирован.");
        }
        catch (COMException)
        {
            // Буфер обмена занят другой программой.
            ShowNote("Не удалось скопировать: буфер обмена занят. Повторите.");
        }
    }

    /// <summary>
    /// Краткое сообщение вместо пояснения внизу; через несколько секунд пояснение возвращается. Во время подтверждения
    /// очистки сообщение не показывается, а таймер уже ушедшего сообщения подтверждение не гасит (<see cref="HistoryFooter"/>).
    /// </summary>
    private async void ShowNote(string text)
    {
        if (_footer.ShowNote(text) is not { } version) return;
        ShowFooter();
        await Task.Delay(TimeSpan.FromSeconds(3));
        _footer.Expire(version);
        ShowFooter();
    }

    private void ShowFooter() => NoteText.Text = _footer.Text;

    // Очистка с подтверждением в самой вкладке (системное окно сообщения — светлое и выбивалось бы из темы).
    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        _footer.BeginConfirm();
        ShowFooter();
        ClearButton.Visibility = Visibility.Collapsed;
        ConfirmPanel.Visibility = Visibility.Visible;
    }

    private void ConfirmClear_Click(object sender, RoutedEventArgs e)
    {
        _app.Controller.History.Clear();
        CancelClear_Click(sender, e);
        Refresh();
    }

    private void CancelClear_Click(object sender, RoutedEventArgs e)
    {
        _footer.EndConfirm();
        ShowFooter();
        ConfirmPanel.Visibility = Visibility.Collapsed;
        ClearButton.Visibility = Visibility.Visible;
    }
}
