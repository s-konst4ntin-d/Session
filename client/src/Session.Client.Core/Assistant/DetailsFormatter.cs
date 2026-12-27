using System.Text.RegularExpressions;
using Session.Client.Core.Protocol;

namespace Session.Client.Core.Assistant;

/// <summary>Часть текста подробностей: обычный текст или ссылка (<see cref="Link"/> задан только для безопасных http(s)).</summary>
public sealed record TextSegment(string Text, Uri? Link = null);

/// <summary>
/// Подробности приходят от модели со ссылками в виде <c>[название](URL)</c>. Здесь они превращаются в части
/// «текст/ссылка» для показа. Небезопасный или неполный адрес остаётся обычным текстом: незавершённая
/// ссылка в потоке не ломает показ и становится ссылкой, когда дочитана.
/// </summary>
public static partial class DetailsFormatter
{
    [GeneratedRegex(@"\[(?<title>[^\[\]\r\n]{1,200})\]\((?<url>[^\s()]{1,2048})\)")]
    private static partial Regex MarkdownLink();

    public static IReadOnlyList<TextSegment> Parse(string? text)
    {
        if (string.IsNullOrEmpty(text)) return [];

        var segments = new List<TextSegment>();
        int position = 0;
        foreach (Match match in MarkdownLink().Matches(text))
        {
            if (!SourceLinkPolicy.TryParse(match.Groups["url"].Value, out var uri)) continue;   // останется текстом

            if (match.Index > position) segments.Add(new TextSegment(text[position..match.Index]));
            segments.Add(new TextSegment(match.Groups["title"].Value, uri));
            position = match.Index + match.Length;
        }
        if (position < text.Length) segments.Add(new TextSegment(text[position..]));
        return segments;
    }
}
