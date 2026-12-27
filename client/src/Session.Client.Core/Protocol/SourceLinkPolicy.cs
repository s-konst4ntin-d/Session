namespace Session.Client.Core.Protocol;

/// <summary>
/// Какие адреса источников можно показывать и открывать: абсолютные <c>http</c>/<c>https</c> без учётных
/// данных (shared/protocol.md §5.3). Всё остальное (<c>javascript:</c>, <c>file:</c>, относительные пути)
/// не открывается ни при каких условиях: адрес приходит с сервера и текста модели.
/// </summary>
public static class SourceLinkPolicy
{
    public static bool TryParse(string? url, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(url) || url.Length > 2048) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed)) return false;
        if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) return false;
        if (string.IsNullOrEmpty(parsed.Host)) return false;
        if (!string.IsNullOrEmpty(parsed.UserInfo)) return false;
        uri = parsed;
        return true;
    }
}
