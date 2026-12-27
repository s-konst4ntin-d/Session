using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Session.Client.Core.Assistant;

namespace Session.Client.App;

/// <summary>Строка транскрипта для привязки. Запись: сравнение по значению позволяет менять только изменившиеся строки.</summary>
public sealed record TranscriptRow(string Speaker, string Text, bool IsFinal, bool IsOwn, bool IsMark = false);

/// <summary>
/// Вкладка «Расшифровка»: реплики «Вы» / «Собеседник», черновик — серым курсивом. Список синхронизируется по месту,
/// чтобы прокрутка не сбрасывалась; к концу прокручивается, только если пользователь и так был внизу.
/// Прокручивается только список внутри вкладки.
/// </summary>
public partial class TranscriptTab : UserControl
{
    private const double ListMaxHeight = 440;

    private readonly AppServices _app;
    private readonly ObservableCollection<TranscriptRow> _rows = [];
    private object? _lastTranscript;
    private object? _lastMarks;
    private bool _follow = true;

    internal TranscriptTab(AppServices app)
    {
        InitializeComponent();
        _app = app;
        Rows.ItemsSource = _rows;

        Rows.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnScrollChanged));
        // Вкладка снова показана: список мог вырасти, пока она была скрыта.
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true) ScrollToEndIfFollowing();
        };
        Refresh();
    }

    internal void SetAutoHeight(bool auto) => Rows.MaxHeight = auto ? ListMaxHeight : double.PositiveInfinity;

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // Только прокрутка пользователем: рост списка (ExtentHeightChange) положение «внизу» не меняет.
        if (e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0)
            _follow = e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - 2;
    }

    internal void Refresh()
    {
        var session = _app.Controller.Client?.State.Snapshot;
        // Снимок меняется при любом событии; список строк — только если изменились реплики или отметки.
        var transcript = session?.Transcript;
        var marks = session?.Marks;
        if (ReferenceEquals(transcript, _lastTranscript) && ReferenceEquals(marks, _lastMarks)) return;
        _lastTranscript = transcript;
        _lastMarks = marks;

        var wanted = TranscriptLines.Build(session)
            .Select(l => new TranscriptRow(l.Speaker, l.Text, l.IsFinal, l.IsOwn, l.IsMark))
            .ToList();

        for (int i = 0; i < wanted.Count; i++)
        {
            if (i < _rows.Count)
            {
                if (_rows[i] != wanted[i]) _rows[i] = wanted[i];
            }
            else
            {
                _rows.Add(wanted[i]);
            }
        }
        while (_rows.Count > wanted.Count) _rows.RemoveAt(_rows.Count - 1);

        EmptyText.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ScrollToEndIfFollowing();
    }

    private void ScrollToEndIfFollowing()
    {
        if (!_follow || _rows.Count == 0) return;
        // После показа вкладки раскладка ещё не готова: прокрутка — когда список измерен.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_follow && _rows.Count > 0) Rows.ScrollIntoView(_rows[^1]);
        }));
    }
}
