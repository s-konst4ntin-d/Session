namespace Session.Client.Core.Transport;

public enum SocketMessageKind
{
    Text,
    Binary,
    Close,
}

/// <summary>Целое WebSocket-сообщение. Для <see cref="SocketMessageKind.Close"/> — код закрытия, если он был.</summary>
public readonly record struct SocketMessage(SocketMessageKind Kind, byte[] Data, int? CloseCode = null);

/// <summary>Подключение не удалось. <see cref="HttpStatus"/> — ответ сервера на Upgrade (401 = неверный токен).</summary>
public sealed class SocketConnectException : Exception
{
    public SocketConnectException(string message, int? httpStatus = null, Exception? inner = null)
        : base(message, inner)
    {
        HttpStatus = httpStatus;
    }

    public int? HttpStatus { get; }
}

/// <summary>
/// Минимальная обёртка над WebSocket: позволяет подменять сеть в тестах.
/// Один экземпляр — одно соединение. Отправка не потокобезопасна (сериализует вызывающий).
/// </summary>
public interface IMessageSocket : IAsyncDisposable
{
    /// <summary>Подключается; токен передаётся только заголовком <c>Authorization: Bearer</c>.</summary>
    Task ConnectAsync(Uri uri, string bearerToken, CancellationToken cancellationToken);

    Task SendAsync(ReadOnlyMemory<byte> data, bool text, CancellationToken cancellationToken);

    /// <summary>Принимает целое сообщение (или Close).</summary>
    Task<SocketMessage> ReceiveAsync(CancellationToken cancellationToken);

    /// <summary>Отправляет Close с указанным кодом, не дожидаясь ответа пира.</summary>
    Task CloseAsync(int code, CancellationToken cancellationToken);
}
