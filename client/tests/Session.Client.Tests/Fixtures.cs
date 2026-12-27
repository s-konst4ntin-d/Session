namespace Session.Client.Tests;

/// <summary>Эталоны протокола из shared/fixtures/protocol (копируются в вывод тестов как ссылки).</summary>
internal static class Fixtures
{
    public static string Path(string name) =>
        System.IO.Path.Combine(AppContext.BaseDirectory, "fixtures", "protocol", name);

    public static byte[] Bytes(string name) => File.ReadAllBytes(Path(name));

    /// <summary>JSON без завершающего LF (на проводе одно сообщение — один объект).</summary>
    public static byte[] JsonBytes(string name)
    {
        var bytes = Bytes(name);
        int end = bytes.Length;
        while (end > 0 && bytes[end - 1] is (byte)'\n' or (byte)'\r') end--;
        return bytes[..end];
    }

    public static string Json(string name) => System.Text.Encoding.UTF8.GetString(JsonBytes(name));
}
