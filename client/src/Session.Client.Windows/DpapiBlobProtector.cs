using System.Security.Cryptography;
using System.Text;
using Session.Client.Core.Assistant;

namespace Session.Client.Windows;

/// <summary>DPAPI, область CurrentUser: расшифровать блоб может только тот же пользователь Windows на этом компьютере.</summary>
public sealed class DpapiBlobProtector : IBlobProtector
{
    // Необязательная «соль» привязывает блоб к приложению; секретом не является.
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Session.Client.Token.v1");

    public byte[] Protect(byte[] data) =>
        ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser);

    public byte[] Unprotect(byte[] data) =>
        ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser);
}
