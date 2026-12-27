namespace Session.Client.Core.Assistant;

/// <summary>
/// Разбор адреса сервера, введённого пользователем: «host», «host:port» или полный «wss://host[:port]/ws».
/// Допускается только wss:// (токен идёт в заголовке, открытое соединение запрещено протоколом).
/// </summary>
public static class ServerAddressParser
{
    public const string DefaultPath = "/ws";

    public static bool TryParse(string? input, out Uri? uri, out string? error)
    {
        uri = null;
        error = null;

        string text = input?.Trim() ?? "";
        if (text.Length == 0)
        {
            error = "Укажите адрес сервера, например assistant.example.com";
            return false;
        }

        if (!text.Contains("://", StringComparison.Ordinal)) text = "wss://" + text;

        if (!Uri.TryCreate(text, UriKind.Absolute, out var parsed) || string.IsNullOrEmpty(parsed.Host))
        {
            error = "Адрес сервера задан неверно. Пример: assistant.example.com или wss://assistant.example.com/ws";
            return false;
        }

        if (parsed.Scheme == "ws")
        {
            error = "Соединение ws:// не допускается: токен пошёл бы без шифрования. Используйте wss://";
            return false;
        }
        if (parsed.Scheme != "wss")
        {
            error = $"Схема «{parsed.Scheme}://» не поддерживается. Используйте wss://";
            return false;
        }
        if (!string.IsNullOrEmpty(parsed.UserInfo))
        {
            error = "Не указывайте логин, пароль или токен в адресе: токен вводится отдельным полем.";
            return false;
        }
        if (!string.IsNullOrEmpty(parsed.Query) || !string.IsNullOrEmpty(parsed.Fragment))
        {
            error = "В адресе сервера не должно быть параметров (?…) и фрагментов (#…).";
            return false;
        }

        var builder = new UriBuilder(parsed);
        if (builder.Path is "" or "/") builder.Path = DefaultPath;
        uri = builder.Uri;
        return true;
    }
}
