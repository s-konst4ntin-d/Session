using System.Text.Json;

namespace Session.Client.Core.Protocol;

/// <summary>
/// Сериализация JSON-сообщений клиента: один компактный объект UTF-8 без BOM, необязательные поля
/// опускаются (null в протоколе запрещён).
/// </summary>
public static class ClientMessageWriter
{
    private static readonly JsonWriterOptions Options = new()
    {
        // Кириллица пишется как есть, без \uXXXX.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Indented = false,
    };

    public static byte[] Serialize(ClientMessage message)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, Options))
        {
            w.WriteStartObject();
            Write(w, message);
            w.WriteEndObject();
        }
        return stream.ToArray();
    }

    public static string SerializeToString(ClientMessage message) =>
        System.Text.Encoding.UTF8.GetString(Serialize(message));

    private static void Write(Utf8JsonWriter w, ClientMessage message)
    {
        switch (message)
        {
            case HelloMessage m:
                if (m.Client.Length is < 1 or > 64)
                    throw new ArgumentException("client: 1–64 символа", nameof(message));
                w.WriteString("type", "hello");
                w.WriteNumber("version", m.Version);
                w.WriteString("client", m.Client);
                WriteResume(w, m);
                break;
            case StartMessage m:
                Session(w, "start", m.SessionId);
                break;
            case PauseMessage m:
                Session(w, "pause", m.SessionId);
                break;
            case ResumeMessage m:
                Session(w, "resume", m.SessionId);
                break;
            case StopMessage m:
                Session(w, "stop", m.SessionId);
                break;
            case RequestAnswerMessage m:
                Session(w, "request_answer", m.SessionId);
                RequireId(ProtocolIds.IsValidRequestId(m.RequestId), "request_id", m.RequestId);
                w.WriteString("request_id", m.RequestId);
                if (m.UtteranceId is not null)
                {
                    RequireId(ProtocolIds.IsValidUtteranceId(m.UtteranceId), "utterance_id", m.UtteranceId);
                    w.WriteString("utterance_id", m.UtteranceId);
                }
                break;
            case SetOutputsMessage m:
                if (!(m.Short || m.Details || m.Voice))
                    throw new ArgumentException("set_outputs: хотя бы один вывод должен быть включён", nameof(message));
                Session(w, "set_outputs", m.SessionId);
                w.WriteBoolean("short", m.Short);
                w.WriteBoolean("details", m.Details);
                w.WriteBoolean("voice", m.Voice);
                if (m.AutoAnswer is { } auto) w.WriteBoolean("auto_answer", auto);
                break;
            case RetrySearchMessage m:
                Session(w, "retry_search", m.SessionId);
                RequireId(ProtocolIds.IsValidRequestId(m.RequestId), "request_id", m.RequestId);
                w.WriteString("request_id", m.RequestId);
                break;
            case PingMessage m:
                RequireId(ProtocolIds.IsValidIdentifier(m.PingId), "ping_id", m.PingId);
                w.WriteString("type", "ping");
                w.WriteString("ping_id", m.PingId);
                break;
            default:
                throw new ArgumentException($"Неизвестный тип сообщения: {message.GetType().Name}", nameof(message));
        }
    }

    /// <summary>Возобновление: <c>session_id</c> и <c>resume</c> только вместе; необязательные поля опускаются.</summary>
    private static void WriteResume(Utf8JsonWriter w, HelloMessage m)
    {
        if ((m.SessionId is null) != (m.Resume is null))
            throw new ArgumentException("hello: session_id и resume задаются только вместе");
        if (m.SessionId is not null && m.Resume is { } resume)
        {
            RequireId(ProtocolIds.IsValidSessionId(m.SessionId), "session_id", m.SessionId);
            if ((resume.MicSeq is null) != (resume.MicTimeUs is null) || (resume.RemoteSeq is null) != (resume.RemoteTimeUs is null))
                throw new ArgumentException("hello.resume: seq и время канала задаются вместе");

            w.WriteString("session_id", m.SessionId);
            w.WriteStartObject("resume");
            if (resume.MicSeq is { } micSeq && resume.MicTimeUs is { } micTime)
            {
                w.WriteNumber("mic_seq", micSeq);
                w.WriteNumber("mic_time_us", micTime);
            }
            if (resume.RemoteSeq is { } remoteSeq && resume.RemoteTimeUs is { } remoteTime)
            {
                w.WriteNumber("remote_seq", remoteSeq);
                w.WriteNumber("remote_time_us", remoteTime);
            }
            w.WriteEndObject();
        }

        // Пустой last_ack запрещён (хотя бы один канал), поэтому без значений поле опускается.
        if (m.LastAck is { } ack && (ack.Mic is not null || ack.Remote is not null))
        {
            w.WriteStartObject("last_ack");
            if (ack.Mic is { } mic) w.WriteNumber("mic", mic);
            if (ack.Remote is { } remote) w.WriteNumber("remote", remote);
            w.WriteEndObject();
        }
    }

    private static void Session(Utf8JsonWriter w, string type, string sessionId)
    {
        RequireId(ProtocolIds.IsValidSessionId(sessionId), "session_id", sessionId);
        w.WriteString("type", type);
        w.WriteString("session_id", sessionId);
    }

    private static void RequireId(bool valid, string field, string value)
    {
        if (!valid) throw new ArgumentException($"Некорректный {field}: «{value}»");
    }
}
