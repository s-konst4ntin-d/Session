using System.Text.Json;

namespace Session.Client.Core.Protocol;

/// <summary>
/// Строгий разбор одного JSON-сообщения сервера. Отклоняет: не-объект, отсутствие/неверный тип полей,
/// явный <c>null</c>, неизвестные поля, неверные идентификаторы. Нарушение — <see cref="ProtocolException"/>.
/// </summary>
public static class ServerMessageParser
{
    private static readonly JsonDocumentOptions DocOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 8,
    };

    private const int MaxSources = 5;

    public static ServerMessage Parse(ReadOnlySpan<byte> utf8Json)
    {
        if (utf8Json.Length > ProtocolConstants.MaxTextMessageBytes)
            throw new ProtocolException("Сообщение больше 256 KiB");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(utf8Json.ToArray(), DocOptions);
        }
        catch (JsonException ex)
        {
            throw new ProtocolException("Некорректный JSON", ex);
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new ProtocolException("Сообщение должно быть JSON-объектом");
            return ParseObject(doc.RootElement);
        }
    }

    public static ServerMessage Parse(string json) => Parse(System.Text.Encoding.UTF8.GetBytes(json));

    private static ServerMessage ParseObject(JsonElement root)
    {
        var o = new StrictObject(root);
        string type = o.String("type");

        switch (type)
        {
            case "hello_ack":
            {
                int version = o.Int("version");
                if (version != ProtocolConstants.Version)
                    throw new ProtocolException($"Версия протокола {version} не поддерживается");
                string sessionId = o.SessionId();
                ulong serverTime = o.UInt64("server_time_us");
                string format = o.String("audio_format");
                if (format != ProtocolConstants.AudioFormat)
                    throw new ProtocolException($"Неподдерживаемый audio_format: {format}");
                int frameMs = o.Int("frame_ms");
                if (frameMs is not (20 or 40))
                    throw new ProtocolException($"frame_ms должен быть 20 или 40, получено {frameMs}");
                var features = o.StringArray("features");
                if (features.Count == 0 || features.Distinct().Count() != features.Count)
                    throw new ProtocolException("features: непустой список без повторов");
                int vad = o.Int("vad_pause_ms");
                if (vad is < 100 or > 5000)
                    throw new ProtocolException("vad_pause_ms вне 100–5000");
                int buffer = o.Int("max_audio_buffer_s");
                if (buffer is < 1 or > 300)
                    throw new ProtocolException("max_audio_buffer_s вне 1–300");
                var ack = o.OptionalAck("ack_seq");
                o.Finish();
                return new HelloAck(version, sessionId, serverTime, format, frameMs, features, vad, buffer, ack);
            }
            case "transcript_partial":
            case "transcript_final":
            {
                string sessionId = o.SessionId();
                var source = o.Source("source");
                string utterance = o.Id("utterance_id", ProtocolIds.IsValidUtteranceId);
                string text = o.String("text");
                ulong start = o.UInt64("t_start");
                ulong end = o.UInt64("t_end");
                if (end <= start) throw new ProtocolException("t_end должен быть больше t_start");
                o.Finish();
                if (type == "transcript_partial")
                {
                    if (source != AudioChannel.Remote)
                        throw new ProtocolException("transcript_partial допустим только для remote");
                    return new TranscriptPartial(sessionId, source, utterance, text, start, end);
                }
                return new TranscriptFinal(sessionId, source, utterance, text, start, end);
            }
            case "answer_started":
            {
                string sessionId = o.SessionId();
                string request = o.RequestId();
                string utterance = o.Id("utterance_id", ProtocolIds.IsValidUtteranceId);
                string trigger = o.String("trigger");
                if (trigger is not ("hotkey" or "auto"))
                    throw new ProtocolException($"Неизвестный trigger: {trigger}");
                o.Finish();
                return new AnswerStarted(sessionId, request, utterance, trigger);
            }
            case "answer_delta":
            {
                string sessionId = o.SessionId();
                string request = o.RequestId();
                string part = o.String("part");
                long seq = o.Int64("seq");
                if (seq < 0) throw new ProtocolException("seq не может быть отрицательным");
                string delta = o.String("delta");
                o.Finish();
                return new AnswerDelta(sessionId, request, ParsePart(part), seq, delta);
            }
            case "answer_done":
            {
                string sessionId = o.SessionId();
                string request = o.RequestId();
                string shortText = o.String("short");
                string? details = o.OptionalString("details");
                bool corrected = o.OptionalBool("corrected") ?? false;
                bool without = o.OptionalBool("without_sources") ?? false;
                o.Finish();
                return new AnswerDone(sessionId, request, shortText, details, corrected, without);
            }
            case "answer_cancelled":
            {
                string sessionId = o.SessionId();
                string request = o.RequestId();
                string reason = o.String("reason");
                if (reason is not ("superseded" or "stop" or "not_needed"))
                    throw new ProtocolException($"Неизвестный reason: {reason}");
                o.Finish();
                return new AnswerCancelled(sessionId, request, reason);
            }
            case "search_status":
            {
                string sessionId = o.SessionId();
                string request = o.RequestId();
                string status = o.String("status");
                string? query = o.OptionalString("query");
                string? message = o.OptionalString("message");
                o.Finish();
                SearchStatusKind parsed = status switch
                {
                    "started" => SearchStatusKind.Started,
                    "completed" => SearchStatusKind.Completed,
                    "empty" => SearchStatusKind.Empty,
                    "failed" => SearchStatusKind.Failed,
                    "cancelled" => SearchStatusKind.Cancelled,
                    _ => throw new ProtocolException($"Неизвестный search_status: {Truncate(status)}"),
                };
                return new SearchStatusMessage(sessionId, request, parsed, query, message);
            }
            case "sources":
            {
                string sessionId = o.SessionId();
                string request = o.RequestId();
                var items = o.ObjectArray("items");
                if (items.Count > MaxSources)
                    throw new ProtocolException($"sources.items: не больше {MaxSources} элементов");
                var parsedItems = new List<SourceItem>(items.Count);
                foreach (var element in items)
                {
                    var item = new StrictObject(element);
                    string title = item.String("title");
                    string url = item.String("url");
                    string snippet = item.OptionalString("snippet") ?? "";
                    item.Finish();
                    if (title.Length == 0) throw new ProtocolException("sources.items: пустой title");
                    if (!SourceLinkPolicy.TryParse(url, out _))
                        throw new ProtocolException("sources.items: url должен быть абсолютным http(s) без учётных данных");
                    parsedItems.Add(new SourceItem(title, url, snippet));
                }
                o.Finish();
                return new SourcesMessage(sessionId, request, parsedItems);
            }
            case "asr_status":
            {
                string sessionId = o.SessionId();
                string status = o.String("status");
                string? message = o.OptionalString("message");
                o.Finish();
                AsrStatus parsed = status switch
                {
                    "starting" => AsrStatus.Starting,
                    "ready" => AsrStatus.Ready,
                    "degraded" => AsrStatus.Degraded,
                    "unavailable" => AsrStatus.Unavailable,
                    _ => throw new ProtocolException($"Неизвестный asr_status: {status}"),
                };
                return new AsrStatusMessage(sessionId, parsed, message);
            }
            case "error":
            {
                string? sessionId = o.OptionalId("session_id", ProtocolIds.IsValidSessionId);
                string code = o.String("code");
                string message = o.String("message");
                bool retryable = o.Bool("retryable");
                string? request = o.OptionalId("request_id", ProtocolIds.IsValidRequestId);
                o.Finish();
                return new ErrorMessage(sessionId, code, message, retryable, request);
            }
            case "pong":
            {
                string sessionId = o.SessionId();
                string pingId = o.Id("ping_id", ProtocolIds.IsValidIdentifier);
                var ack = o.OptionalAck("ack_seq");
                o.Finish();
                return new Pong(sessionId, pingId, ack);
            }
            case "gap":
            {
                string sessionId = o.SessionId();
                var source = o.Source("source");
                ulong start = o.UInt64("t_start");
                ulong end = o.UInt64("t_end");
                if (end <= start) throw new ProtocolException("t_end должен быть больше t_start");
                string reason = o.String("reason");
                o.Finish();
                GapReason parsed = reason switch
                {
                    "seq_gap" => GapReason.SeqGap,
                    "buffer_expired" => GapReason.BufferExpired,
                    "session_expired" => GapReason.SessionExpired,
                    _ => throw new ProtocolException($"Неизвестный reason: {Truncate(reason)}"),
                };
                return new GapMessage(sessionId, source, start, end, parsed);
            }
            default:
                throw new ProtocolException($"Неизвестный тип сообщения: «{Truncate(type)}»");
        }
    }

    private static AnswerPart ParsePart(string part) => part switch
    {
        "short" => AnswerPart.Short,
        "details" => AnswerPart.Details,
        _ => throw new ProtocolException($"Неизвестный part: {Truncate(part)}"),
    };

    private static string Truncate(string s) => s.Length <= 40 ? s : s[..40] + "…";

    /// <summary>Читает поля объекта, запоминая прочитанные, чтобы <see cref="Finish"/> нашёл неизвестные.</summary>
    private sealed class StrictObject
    {
        private readonly JsonElement _element;
        private readonly HashSet<string> _seen = [];

        public StrictObject(JsonElement element)
        {
            _element = element;
            foreach (var p in element.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.Null)
                    throw new ProtocolException($"null запрещён в поле «{Truncate(p.Name)}»");
            }
        }

        public string String(string name)
        {
            var e = Required(name);
            return e.ValueKind == JsonValueKind.String
                ? e.GetString()!
                : throw Wrong(name, "строка");
        }

        public string? OptionalString(string name) =>
            Optional(name) is { } e
                ? (e.ValueKind == JsonValueKind.String ? e.GetString()! : throw Wrong(name, "строка"))
                : null;

        public bool Bool(string name)
        {
            var e = Required(name);
            return e.ValueKind is JsonValueKind.True or JsonValueKind.False ? e.GetBoolean() : throw Wrong(name, "boolean");
        }

        public bool? OptionalBool(string name) =>
            Optional(name) is { } e
                ? (e.ValueKind is JsonValueKind.True or JsonValueKind.False ? e.GetBoolean() : throw Wrong(name, "boolean"))
                : null;

        public int Int(string name)
        {
            var e = Required(name);
            return e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out int v) ? v : throw Wrong(name, "целое число");
        }

        public long Int64(string name)
        {
            var e = Required(name);
            return e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out long v) ? v : throw Wrong(name, "целое число");
        }

        public ulong UInt64(string name)
        {
            var e = Required(name);
            return e.ValueKind == JsonValueKind.Number && e.TryGetUInt64(out ulong v) ? v : throw Wrong(name, "неотрицательное целое");
        }

        public string Id(string name, Func<string?, bool> isValid)
        {
            string value = String(name);
            return isValid(value) ? value : throw new ProtocolException($"Некорректный идентификатор в поле «{name}»");
        }

        public string? OptionalId(string name, Func<string?, bool> isValid)
        {
            string? value = OptionalString(name);
            if (value is not null && !isValid(value))
                throw new ProtocolException($"Некорректный идентификатор в поле «{name}»");
            return value;
        }

        public string SessionId() => Id("session_id", ProtocolIds.IsValidSessionId);

        public string RequestId() => Id("request_id", ProtocolIds.IsValidRequestId);

        public AudioChannel Source(string name) => String(name) switch
        {
            "mic" => AudioChannel.Mic,
            "remote" => AudioChannel.Remote,
            var other => throw new ProtocolException($"Неизвестный {name}: {Truncate(other)}"),
        };

        public IReadOnlyList<string> StringArray(string name)
        {
            var e = Required(name);
            if (e.ValueKind != JsonValueKind.Array) throw Wrong(name, "массив строк");
            var list = new List<string>();
            foreach (var item in e.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) throw Wrong(name, "массив строк");
                list.Add(item.GetString()!);
            }
            return list;
        }

        /// <summary>Массив объектов (элементы возвращаются как есть; каждый разбирается своим <see cref="StrictObject"/>).</summary>
        public IReadOnlyList<JsonElement> ObjectArray(string name)
        {
            var e = Required(name);
            if (e.ValueKind != JsonValueKind.Array) throw Wrong(name, "массив объектов");
            var list = new List<JsonElement>();
            foreach (var item in e.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) throw Wrong(name, "массив объектов");
                list.Add(item);
            }
            return list;
        }

        public ChannelAck? OptionalAck(string name)
        {
            if (Optional(name) is not { } e) return null;
            if (e.ValueKind != JsonValueKind.Object) throw Wrong(name, "объект");

            uint? mic = null, remote = null;
            foreach (var p in e.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.Number || !p.Value.TryGetUInt32(out uint v))
                    throw Wrong($"{name}.{p.Name}", "uint32");
                switch (p.Name)
                {
                    case "mic": mic = v; break;
                    case "remote": remote = v; break;
                    default: throw new ProtocolException($"Неизвестное поле «{name}.{Truncate(p.Name)}»");
                }
            }
            if (mic is null && remote is null)
                throw new ProtocolException($"{name}: пустой объект запрещён");
            return new ChannelAck(mic, remote);
        }

        public void Finish()
        {
            foreach (var p in _element.EnumerateObject())
            {
                if (!_seen.Contains(p.Name))
                    throw new ProtocolException($"Неизвестное поле «{Truncate(p.Name)}»");
            }
        }

        private JsonElement Required(string name) =>
            Optional(name) ?? throw new ProtocolException($"Нет обязательного поля «{name}»");

        private JsonElement? Optional(string name)
        {
            if (!_element.TryGetProperty(name, out var e)) return null;
            _seen.Add(name);
            return e;
        }

        private static ProtocolException Wrong(string name, string expected) =>
            new($"Поле «{name}»: ожидается {expected}");
    }
}
