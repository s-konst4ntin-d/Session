namespace Session.Client.Core.Abstractions;

/// <summary>
/// Хранилище личного токена. В Windows-проекте — DPAPI (область CurrentUser); в Core токен
/// ни при каких условиях не пишется на диск открытым текстом и не попадает в журналы.
/// </summary>
public interface ITokenStore
{
    /// <summary>Сохранённый токен или null, если не задан.</summary>
    string? Load();

    void Save(string token);

    void Clear();
}
