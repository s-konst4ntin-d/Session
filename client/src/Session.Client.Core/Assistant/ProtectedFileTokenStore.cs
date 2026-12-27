using System.Security.Cryptography;
using System.Text;
using Session.Client.Core.Abstractions;

namespace Session.Client.Core.Assistant;

/// <summary>Шифрование блоба для текущего пользователя. В Windows — DPAPI (CurrentUser).</summary>
public interface IBlobProtector
{
    byte[] Protect(byte[] data);

    /// <exception cref="CryptographicException">Блоб повреждён или зашифрован для другого пользователя.</exception>
    byte[] Unprotect(byte[] data);
}

/// <summary>
/// Токен в файле, зашифрованном <see cref="IBlobProtector"/>. Открытый текст на диск не попадает;
/// непрочитанный (чужой, повреждённый) файл считается отсутствием токена.
/// </summary>
public sealed class ProtectedFileTokenStore : ITokenStore
{
    private readonly string _path;
    private readonly IBlobProtector _protector;

    public ProtectedFileTokenStore(string path, IBlobProtector protector)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(protector);
        _path = path;
        _protector = protector;
    }

    public string? Load()
    {
        byte[]? plain = null;
        try
        {
            if (!File.Exists(_path)) return null;
            plain = _protector.Unprotect(File.ReadAllBytes(_path));
            string token = Encoding.UTF8.GetString(plain).Trim();
            return token.Length == 0 ? null : token;
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            if (plain is not null) CryptographicOperations.ZeroMemory(plain);
        }
    }

    public void Save(string token)
    {
        string trimmed = token?.Trim() ?? "";
        if (trimmed.Length == 0)
        {
            Clear();
            return;
        }

        string? directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        byte[] plain = Encoding.UTF8.GetBytes(trimmed);
        try
        {
            string temp = _path + ".tmp";
            File.WriteAllBytes(temp, _protector.Protect(plain));
            File.Move(temp, _path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public void Clear()
    {
        if (File.Exists(_path)) File.Delete(_path);
    }
}
