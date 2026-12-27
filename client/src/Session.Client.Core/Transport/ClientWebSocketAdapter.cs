using System.Buffers;
using System.Net.WebSockets;
using Session.Client.Core.Protocol;

namespace Session.Client.Core.Transport;

/// <summary><see cref="IMessageSocket"/> поверх <see cref="ClientWebSocket"/>.</summary>
public sealed class ClientWebSocketAdapter : IMessageSocket
{
    private const int ReceiveChunk = 16 * 1024;

    private readonly ClientWebSocket _ws = new();

    public async Task ConnectAsync(Uri uri, string bearerToken, CancellationToken cancellationToken)
    {
        _ws.Options.SetRequestHeader("Authorization", "Bearer " + bearerToken);
        // Без этого HttpStatusCode после отказа Upgrade всегда 0 и 401 не отличить от сетевой ошибки.
        _ws.Options.CollectHttpResponseDetails = true;
        try
        {
            await _ws.ConnectAsync(uri, cancellationToken).ConfigureAwait(false);
        }
        catch (WebSocketException ex)
        {
            int status = (int)_ws.HttpStatusCode;
            // Сообщение исключения не содержит заголовков запроса; токен в него не попадает.
            throw new SocketConnectException(
                status != 0 ? $"Сервер отклонил подключение (HTTP {status})" : "Не удалось подключиться к серверу",
                status != 0 ? status : null,
                ex);
        }
        catch (HttpRequestException ex)
        {
            throw new SocketConnectException("Не удалось подключиться к серверу", null, ex);
        }
    }

    public Task SendAsync(ReadOnlyMemory<byte> data, bool text, CancellationToken cancellationToken) =>
        _ws.SendAsync(
            data,
            text ? WebSocketMessageType.Text : WebSocketMessageType.Binary,
            endOfMessage: true,
            cancellationToken).AsTask();

    public async Task<SocketMessage> ReceiveAsync(CancellationToken cancellationToken)
    {
        byte[] chunk = ArrayPool<byte>.Shared.Rent(ReceiveChunk);
        try
        {
            var assembled = new ArrayBufferWriter<byte>(1024);
            while (true)
            {
                var result = await _ws.ReceiveAsync(chunk.AsMemory(0, ReceiveChunk), cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                    return new SocketMessage(SocketMessageKind.Close, [], _ws.CloseStatus is { } s ? (int)s : null);

                if (assembled.WrittenCount + result.Count > ProtocolConstants.MaxTextMessageBytes)
                    throw new ProtocolException("Входящее сообщение больше 256 KiB");

                assembled.Write(chunk.AsSpan(0, result.Count));
                if (result.EndOfMessage)
                {
                    var kind = result.MessageType == WebSocketMessageType.Text ? SocketMessageKind.Text : SocketMessageKind.Binary;
                    return new SocketMessage(kind, assembled.WrittenSpan.ToArray());
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    public async Task CloseAsync(int code, CancellationToken cancellationToken)
    {
        if (_ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            await _ws.CloseOutputAsync((WebSocketCloseStatus)code, null, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        _ws.Dispose();
        return ValueTask.CompletedTask;
    }
}
