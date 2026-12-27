using System.Security.Cryptography;
using System.Text;
using Session.Client.Core.Assistant;

namespace Session.Client.Tests;

public class ServerAddressParserTests
{
    [Theory]
    [InlineData("assistant.example.com", "wss://assistant.example.com/ws")]
    [InlineData("  assistant.example.com:8443  ", "wss://assistant.example.com:8443/ws")]
    [InlineData("wss://assistant.example.com", "wss://assistant.example.com/ws")]
    [InlineData("wss://assistant.example.com/", "wss://assistant.example.com/ws")]
    [InlineData("wss://assistant.example.com/custom", "wss://assistant.example.com/custom")]
    [InlineData("localhost:8765", "wss://localhost:8765/ws")]
    public void Valid_addresses_are_normalized_to_wss_with_ws_path(string input, string expected)
    {
        Assert.True(ServerAddressParser.TryParse(input, out var uri, out var error), error);
        Assert.Equal(expected, uri!.ToString());
        Assert.Null(error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Empty_address_is_rejected(string? input)
    {
        Assert.False(ServerAddressParser.TryParse(input, out var uri, out var error));
        Assert.Null(uri);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void Insecure_ws_scheme_is_rejected_with_explanation()
    {
        Assert.False(ServerAddressParser.TryParse("ws://assistant.example.com/ws", out var uri, out var error));
        Assert.Null(uri);
        Assert.Contains("wss://", error);
    }

    [Theory]
    [InlineData("http://assistant.example.com")]
    [InlineData("https://assistant.example.com")]
    [InlineData("ftp://assistant.example.com")]
    public void Non_websocket_schemes_are_rejected(string input)
    {
        Assert.False(ServerAddressParser.TryParse(input, out _, out var error));
        Assert.Contains("wss://", error);
    }

    [Theory]
    [InlineData("wss://user:secret@assistant.example.com/ws")]
    [InlineData("wss://assistant.example.com/ws?token=abc")]
    [InlineData("wss://assistant.example.com/ws#frag")]
    public void Credentials_and_parameters_in_address_are_rejected(string input)
    {
        Assert.False(ServerAddressParser.TryParse(input, out var uri, out var error));
        Assert.Null(uri);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void Error_text_does_not_echo_embedded_credentials()
    {
        ServerAddressParser.TryParse("wss://user:topsecret@assistant.example.com/ws", out _, out var error);
        Assert.DoesNotContain("topsecret", error);
    }
}

public sealed class TempDir : IDisposable
{
    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "session-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
    }
}

public class JsonSettingsStoreTests
{
    [Fact]
    public void Missing_file_gives_defaults()
    {
        using var dir = new TempDir();
        var settings = new JsonSettingsStore(dir.File("settings.json")).Load();
        Assert.Equal(new AppSettings(), settings);
    }

    [Fact]
    public void Saved_settings_round_trip_and_create_directory()
    {
        using var dir = new TempDir();
        var store = new JsonSettingsStore(Path.Combine(dir.Path, "nested", "settings.json"));
        var saved = new AppSettings
        {
            ServerAddress = "assistant.example.com",
            MicrophoneId = "{0.0.1.00000000}.{abc}",
            CallProcessName = "Telegram",
            PanelLeft = 120.5,
            PanelTop = -30,
        };

        store.Save(saved);

        Assert.Equal(saved, store.Load());
        Assert.Empty(Directory.GetFiles(Path.Combine(dir.Path, "nested"), "*.tmp"));
    }

    [Fact]
    public void Corrupt_file_gives_defaults_instead_of_throwing()
    {
        using var dir = new TempDir();
        string path = dir.File("settings.json");
        File.WriteAllText(path, "{ это не json");

        Assert.Equal(new AppSettings(), new JsonSettingsStore(path).Load());
    }

    [Fact]
    public void Settings_file_has_no_token_field()
    {
        using var dir = new TempDir();
        string path = dir.File("settings.json");
        new JsonSettingsStore(path).Save(new AppSettings { ServerAddress = "x" });

        string json = File.ReadAllText(path);
        Assert.DoesNotContain("token", json, StringComparison.OrdinalIgnoreCase);
    }
}

public class ProtectedFileTokenStoreTests
{
    /// <summary>Тестовый «шифр»: XOR с ключом пользователя. Чужой ключ даёт CryptographicException.</summary>
    private sealed class XorProtector(byte key) : IBlobProtector
    {
        private byte[] Header => [0x53, 0x45, 0x43, key];   // сигнатура + «ключ пользователя»

        public byte[] Protect(byte[] data) => [.. Header, .. data.Select(b => (byte)(b ^ key))];

        public byte[] Unprotect(byte[] data)
        {
            var header = Header;
            if (data.Length < header.Length || !data.AsSpan(0, header.Length).SequenceEqual(header))
                throw new CryptographicException("повреждён или чужой");
            return data.Skip(header.Length).Select(b => (byte)(b ^ key)).ToArray();
        }
    }

    [Fact]
    public void Missing_file_means_no_token()
    {
        using var dir = new TempDir();
        Assert.Null(new ProtectedFileTokenStore(dir.File("token.bin"), new XorProtector(0x5a)).Load());
    }

    [Fact]
    public void Token_round_trips_and_file_does_not_contain_plain_text()
    {
        using var dir = new TempDir();
        string path = dir.File("token.bin");
        var store = new ProtectedFileTokenStore(path, new XorProtector(0x5a));

        store.Save("  s3cret-token-value  ");

        Assert.Equal("s3cret-token-value", store.Load());
        byte[] raw = File.ReadAllBytes(path);
        Assert.DoesNotContain("s3cret", Encoding.UTF8.GetString(raw));
        Assert.Empty(Directory.GetFiles(dir.Path, "*.tmp"));
    }

    [Fact]
    public void Saving_again_replaces_the_token()
    {
        using var dir = new TempDir();
        var store = new ProtectedFileTokenStore(dir.File("token.bin"), new XorProtector(0x5a));
        store.Save("first");
        store.Save("second");
        Assert.Equal("second", store.Load());
    }

    [Fact]
    public void File_written_for_another_user_or_corrupt_is_treated_as_no_token()
    {
        using var dir = new TempDir();
        string path = dir.File("token.bin");
        new ProtectedFileTokenStore(path, new XorProtector(0x5a)).Save("abcdef");

        Assert.Null(new ProtectedFileTokenStore(path, new XorProtector(0x01)).Load());

        File.WriteAllBytes(path, [1, 2, 3]);
        Assert.Null(new ProtectedFileTokenStore(path, new XorProtector(0x5a)).Load());
    }

    [Fact]
    public void Clear_and_saving_empty_token_remove_the_file()
    {
        using var dir = new TempDir();
        string path = dir.File("token.bin");
        var store = new ProtectedFileTokenStore(path, new XorProtector(0x5a));

        store.Save("abc");
        store.Clear();
        Assert.False(File.Exists(path));
        Assert.Null(store.Load());

        store.Save("abc");
        store.Save("   ");
        Assert.False(File.Exists(path));
        store.Clear();   // повторная очистка безопасна
    }
}
