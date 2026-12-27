using System.Text;
using System.Threading.Channels;
using Session.Client.Core.Protocol;
using Session.Client.Core.Transport;

namespace Session.Client.Tests;

/// <summary>Управляемый тестом сокет: записывает отправленное, отдаёт заранее поставленные сообщения.</summary>
internal sealed class FakeSocket : IMessageSocket
{
    public const string DefaultSessionId = "s_01JZK7F4N4E7Q3N2F7X5J4N5YV";

    private readonly Channel<SocketMessage> _incoming = Channel.CreateUnbounded<SocketMessage>();
    private readonly object _gate = new();
    private readonly List<(bool Text, byte[] Data)> _sent = [];

    /// <summary>Возможности сервера этапа 1.</summary>
    public static readonly string[] Stage1Features = ["request_answer", "set_outputs"];

    /// <summary>Возможности сервера этапа 2 (задача 09).</summary>
    public static readonly string[] Stage2Features = ["request_answer", "set_outputs", "auto_answer", "search"];

    public FakeSocket(string sessionId = DefaultSessionId, bool autoAck = true, int frameMs = 20, string[]? features = null)
    {
        SessionId = sessionId;
        AutoAck = autoAck;
        FrameMs = frameMs;
        Features = features ?? Stage1Features;
    }

    /// <summary>
    /// Сервер принимает возобновление: на <c>hello</c> с <c>resume</c> отвечает <c>hello_ack</c> с тем же
    /// <c>session_id</c> (<see cref="SessionId"/>), признаком <c>resume</c> в <c>features</c> и <see cref="ResumeAck"/>.
    /// </summary>
    public bool AcceptResume { get; init; }

    /// <summary>Серверный <c>ack_seq</c> в ответе на возобновление (null — кадров канала сервер не принимал).</summary>
    public (uint? Mic, uint? Remote) ResumeAck { get; init; }

    /// <summary>Вместо <c>hello_ack</c> сервер закрывает соединение этим кодом (например, 4404 «сессия не найдена»).</summary>
    public int? CloseOnHello { get; init; }

    public int MaxAudioBufferS { get; init; } = 30;

    public string SessionId { get; }

    public string[] Features { get; }

    public bool AutoAck { get; }

    public int FrameMs { get; }

    public Uri? ConnectedUri { get; private set; }

    public string? Token { get; private set; }

    /// <summary>Ошибка подключения (имитация 401, сетевой ошибки).</summary>
    public Exception? ConnectError { get; set; }

    public int? ClosedWith { get; private set; }

    public bool Disposed { get; private set; }

    public IReadOnlyList<(bool Text, byte[] Data)> Sent
    {
        get { lock (_gate) return _sent.ToArray(); }
    }

    public IReadOnlyList<string> SentTexts =>
        Sent.Where(s => s.Text).Select(s => Encoding.UTF8.GetString(s.Data)).ToArray();

    public IReadOnlyList<AudioFrame> SentFrames =>
        Sent.Where(s => !s.Text).Select(s => AudioFrameCodec.Unpack(s.Data)).ToArray();

    public static string HelloAckJson(
        string sessionId, int frameMs = 20, string[]? features = null, (uint? Mic, uint? Remote) ack = default, int maxAudioBufferS = 30)
    {
        var acks = new List<string>();
        if (ack.Mic is { } mic) acks.Add($"\"mic\":{mic}");
        if (ack.Remote is { } remote) acks.Add($"\"remote\":{remote}");
        string ackSeq = acks.Count == 0 ? "" : $",\"ack_seq\":{{{string.Join(',', acks)}}}";
        return $"{{\"type\":\"hello_ack\",\"version\":1,\"session_id\":\"{sessionId}\",\"server_time_us\":0," +
            $"\"audio_format\":\"pcm16_mono_16000\",\"frame_ms\":{frameMs}," +
            $"\"features\":[{string.Join(',', (features ?? Stage1Features).Select(f => $"\"{f}\""))}]," +
            $"\"vad_pause_ms\":700,\"max_audio_buffer_s\":{maxAudioBufferS}{ackSeq}}}";
    }

    public static string PongJson(string sessionId, uint? mic, uint? remote, string pingId = "p_00000001")
    {
        var acks = new List<string>();
        if (mic is { } m) acks.Add($"\"mic\":{m}");
        if (remote is { } r) acks.Add($"\"remote\":{r}");
        string ackSeq = acks.Count == 0 ? "" : $",\"ack_seq\":{{{string.Join(',', acks)}}}";
        return $"{{\"type\":\"pong\",\"session_id\":\"{sessionId}\",\"ping_id\":\"{pingId}\"{ackSeq}}}";
    }

    public void ServerSends(string json) =>
        _incoming.Writer.TryWrite(new SocketMessage(SocketMessageKind.Text, Encoding.UTF8.GetBytes(json)));

    public void ServerSendsBinary(byte[] data) =>
        _incoming.Writer.TryWrite(new SocketMessage(SocketMessageKind.Binary, data));

    public void ServerCloses(int code) =>
        _incoming.Writer.TryWrite(new SocketMessage(SocketMessageKind.Close, [], code));

    /// <summary>Следующий ReceiveAsync бросит исключение (разрыв сети).</summary>
    public void BreakConnection(Exception? error = null) =>
        _incoming.Writer.TryComplete(error ?? new IOException("разрыв"));

    public Task ConnectAsync(Uri uri, string bearerToken, CancellationToken cancellationToken)
    {
        ConnectedUri = uri;
        Token = bearerToken;
        if (ConnectError is not null) throw ConnectError;
        return Task.CompletedTask;
    }

    public Task SendAsync(ReadOnlyMemory<byte> data, bool text, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var copy = data.ToArray();
        lock (_gate) _sent.Add((text, copy));
        if (text && Encoding.UTF8.GetString(copy) is var json && json.Contains("\"type\":\"hello\""))
        {
            if (CloseOnHello is { } code) ServerCloses(code);
            else if (AcceptResume && json.Contains("\"resume\":"))
                ServerSends(HelloAckJson(SessionId, FrameMs, [.. Features, "resume"], ResumeAck, MaxAudioBufferS));
            else if (AutoAck) ServerSends(HelloAckJson(SessionId, FrameMs, Features, maxAudioBufferS: MaxAudioBufferS));
        }
        return Task.CompletedTask;
    }

    public async Task<SocketMessage> ReceiveAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _incoming.Reader.ReadAsync(cancellationToken);
        }
        catch (ChannelClosedException ex) when (ex.InnerException is { } inner)
        {
            throw inner;   // как настоящий сокет: сетевая ошибка, а не «канал закрыт»
        }
    }

    public Task CloseAsync(int code, CancellationToken cancellationToken)
    {
        ClosedWith = code;
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}

internal static class Wait
{
    public static async Task Until(Func<bool> condition, string what, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Не дождались: " + what);
            await Task.Delay(5);
        }
    }
}
