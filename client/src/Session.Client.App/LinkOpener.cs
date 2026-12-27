using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Navigation;
using Session.Client.Core.Assistant;
using Session.Client.Core.Protocol;

namespace Session.Client.App;

/// <summary>Открытие ссылок в браузере. Только http(s) без учётных данных, даже если ссылка пришла из текста модели.</summary>
internal static class LinkOpener
{
    /// <summary>Возвращает текст ошибки, если браузер не открылся; null — открыт (или адрес небезопасен и проигнорирован).</summary>
    public static string? Open(Uri uri)
    {
        if (!SourceLinkPolicy.TryParse(uri.AbsoluteUri, out var safe)) return null;
        try
        {
            Process.Start(new ProcessStartInfo(safe.AbsoluteUri) { UseShellExecute = true });
            return null;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return $"Не удалось открыть ссылку: {ex.Message}";
        }
    }
}

/// <summary>
/// Присоединяемые свойства для привязки подробностей и источников к <see cref="TextBlock"/>: части текста со
/// ссылками нельзя привязать напрямую. Клик по ссылке открывает браузер через <see cref="LinkOpener"/>.
/// </summary>
internal static class RichText
{
    public static readonly DependencyProperty SegmentsProperty = DependencyProperty.RegisterAttached(
        "Segments", typeof(IReadOnlyList<TextSegment>), typeof(RichText), new PropertyMetadata(null, OnSegmentsChanged));

    public static readonly DependencyProperty SourcesProperty = DependencyProperty.RegisterAttached(
        "Sources", typeof(IReadOnlyList<SourceLinkView>), typeof(RichText), new PropertyMetadata(null, OnSourcesChanged));

    public static IReadOnlyList<TextSegment>? GetSegments(DependencyObject d) => (IReadOnlyList<TextSegment>?)d.GetValue(SegmentsProperty);

    public static void SetSegments(DependencyObject d, IReadOnlyList<TextSegment>? value) => d.SetValue(SegmentsProperty, value);

    public static IReadOnlyList<SourceLinkView>? GetSources(DependencyObject d) => (IReadOnlyList<SourceLinkView>?)d.GetValue(SourcesProperty);

    public static void SetSources(DependencyObject d, IReadOnlyList<SourceLinkView>? value) => d.SetValue(SourcesProperty, value);

    private static void OnSegmentsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TextBlock block) FillSegments(block, e.NewValue as IReadOnlyList<TextSegment>);
    }

    private static void OnSourcesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TextBlock block) FillSources(block, e.NewValue as IReadOnlyList<SourceLinkView>);
    }

    /// <summary>Подробности: текст со ссылками. <paramref name="onError"/> получает текст ошибки, если браузер не открылся.</summary>
    public static void FillSegments(TextBlock block, IReadOnlyList<TextSegment>? segments, Action<string>? onError = null)
    {
        block.Inlines.Clear();
        if (segments is null) return;
        foreach (var segment in segments)
            block.Inlines.Add(segment.Link is { } uri ? CreateLink(segment.Text, uri, onError) : new Run(segment.Text));
    }

    /// <summary>Строка «Источники: 1. … 2. …» с кликабельными ссылками.</summary>
    public static void FillSources(TextBlock block, IReadOnlyList<SourceLinkView>? sources, Action<string>? onError = null)
    {
        block.Inlines.Clear();
        if (sources is null || sources.Count == 0) return;

        block.Inlines.Add(new Run("Источники: ") { Foreground = UiBrushes.Resource("Brush.Muted") });
        for (int i = 0; i < sources.Count; i++)
        {
            if (i > 0) block.Inlines.Add(new Run("   "));
            block.Inlines.Add(CreateLink(sources[i].Label, sources[i].Uri, onError));
        }
    }

    // Цвет и подчёркивание ссылки — в стиле Hyperlink из Theme.xaml.
    private static Hyperlink CreateLink(string text, Uri uri, Action<string>? onError)
    {
        var link = new Hyperlink(new Run(text)) { NavigateUri = uri, ToolTip = uri.Host };
        link.RequestNavigate += (_, e) =>
        {
            e.Handled = true;
            // В истории сбой открытия не показывается (ссылка остаётся на месте), на панели — предупреждением.
            if (LinkOpener.Open(e.Uri) is { } error) onError?.Invoke(error);
        };
        return link;
    }
}
