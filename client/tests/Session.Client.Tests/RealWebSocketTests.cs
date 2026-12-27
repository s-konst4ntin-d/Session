using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Session.Client.Core.Protocol;
using Session.Client.Core.Session;
using Session.Client.Core.Transport;

namespace Session.Client.Tests;

/// <summary>
/// Настоящий <see cref="ClientWebSocket"/> против минимального WebSocket-сервера на HttpListener (loopback):
/// проверяет заголовок Authorization, обмен hello/hello_ack, бинарные кадры и события. Это не сервер проекта.
/// </summary>
public class RealWebSocketTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Token = "test-token-123";
    private const string SessionId = "s_REALSOCKET";

    private sealed class MiniServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly object _gate = new();
        private readonly List<WebSocket> _active = [];
        private Task _loop = Task.CompletedTask;

        public List<string> Texts { get; } = [];
        public List<AudioFrame> Frames { get; } = [];
        public List<string?> AuthHeaders { get; } = [];
        public int Connections;

        public Uri Uri { get; private set; } = null!;

        public static MiniServer Start()
        {
            var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            tcp.Stop();

            var server = new MiniServer { Uri = new Uri($"ws://127.0.0.1:{port}/ws") };
            server._listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            server._listener.Start();
            server._loop = Task.Run(server.AcceptLoopAsync);
            return server;
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener.GetContextAsync();
                }
                catch
                {
                    return;
                }
                _ = Task.Run(() => HandleAsync(ctx));
            }
        }

        private async Task HandleAsync(HttpListenerContext ctx)
        {
            Interlocked.Increment(ref Connections);
            string? auth = ctx.Request.Headers["Authorization"];
            lock (_gate) AuthHeaders.Add(auth);
            if (auth != "Bearer " + Token || !ctx.Request.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = 401;
                ctx.Response.Close();
                return;
            }

            var wsContext = await ctx.AcceptWebSocketAsync(null);
            var ws = wsContext.WebSocket;
            lock (_gate) _active.Add(ws);
            var buffer = new byte[64 * 1024];
            int remoteFrames = 0;
            try
            {
                while (ws.State == WebSocketState.Open && !_cts.IsCancellationRequested)
                {
                    var result = await ws.ReceiveAsync(buffer, _cts.Token);
                    if (result.MessageType == WebSocketMessageType.Close) break;

                    if (result.MessageType == WebSocketMessageType.Binary)
                    {
                        var frame = AudioFrameCodec.Unpack(buffer.AsSpan(0, result.Count));
                        lock (_gate) Frames.Add(frame);
                        if (frame.Channel == AudioChannel.Remote && ++remoteFrames == 5)
                        {
                            await SendAsync(ws, $"{{\"type\":\"transcript_final\",\"session_id\":\"{SessionId}\",\"source\":\"remote\",\"utterance_id\":\"u_remote_00000001\",\"text\":\"Когда будет готов ответ?\",\"t_start\":1000000,\"t_end\":1100000}}");
                        }
                        continue;
                    }

                    string text = Encoding.UTF8.GetString(buffer, 0, result.Count);
                    lock (_gate) Texts.Add(text);
                    string type = System.Text.Json.JsonDocument.Parse(text).RootElement.GetProperty("type").GetString()!;
                    switch (type)
                    {
                        case "hello":
                            await SendAsync(ws, FakeSocket.HelloAckJson(SessionId));
                            break;
                        case "start":
                            await SendAsync(ws, $"{{\"type\":\"asr_status\",\"session_id\":\"{SessionId}\",\"status\":\"ready\"}}");
                            break;
                        case "ping":
                            var pingId = System.Text.Json.JsonDocument.Parse(text).RootElement.GetProperty("ping_id").GetString();
                            await SendAsync(ws, $"{{\"type\":\"pong\",\"session_id\":\"{SessionId}\",\"ping_id\":\"{pingId}\"}}");
                            break;
                        case "request_answer":
                            string rid = System.Text.Json.JsonDocument.Parse(text).RootElement.GetProperty("request_id").GetString()!;
                            await SendAsync(ws, $"{{\"type\":\"answer_started\",\"session_id\":\"{SessionId}\",\"request_id\":\"{rid}\",\"utterance_id\":\"u_remote_00000001\",\"trigger\":\"hotkey\"}}");
                            await SendAsync(ws, $"{{\"type\":\"answer_delta\",\"session_id\":\"{SessionId}\",\"request_id\":\"{rid}\",\"part\":\"short\",\"seq\":0,\"delta\":\"Ответ \"}}");
                            await SendAsync(ws, $"{{\"type\":\"answer_delta\",\"session_id\":\"{SessionId}\",\"request_id\":\"{rid}\",\"part\":\"short\",\"seq\":1,\"delta\":\"готов.\"}}");
                            await SendAsync(ws, $"{{\"type\":\"answer_done\",\"session_id\":\"{SessionId}\",\"request_id\":\"{rid}\",\"short\":\"Ответ готов.\"}}");
                            break;
                        case "stop":
                            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, _cts.Token);
                            return;
                    }
                }
            }
            catch (Exception)
            {
                // Клиент мог закрыться первым — для тестового сервера это штатно.
            }
            finally
            {
                ws.Dispose();
            }
        }

        private static Task SendAsync(WebSocket ws, string json) =>
            ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);

        /// <summary>Закрывает все соединения кодом 1011 (внутренняя ошибка сервера) — клиент должен переподключиться.</summary>
        public void DropConnections()
        {
            WebSocket[] sockets;
            lock (_gate) sockets = _active.ToArray();
            foreach (var ws in sockets)
                _ = ws.CloseOutputAsync(WebSocketCloseStatus.InternalServerError, null, CancellationToken.None);
        }

        public string[] TextsSnapshot() { lock (_gate) return Texts.ToArray(); }
        public AudioFrame[] FramesSnapshot() { lock (_gate) return Frames.ToArray(); }
        public string[] AuthSnapshot() { lock (_gate) return AuthHeaders.Select(h => h ?? "").ToArray(); }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Abort();
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
            _cts.Dispose();
        }
    }

    private static SessionConnectionOptions Options(MiniServer server, string token) =>
        new(server.Uri, () => token)
        {
            AllowInsecureWebSocket = true,
            Reconnect = new ReconnectPolicy(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(200)),
            ConnectTimeout = TimeSpan.FromSeconds(5),
        };

    [Fact]
    public async Task Wrong_token_gets_http_401_and_client_stops_without_retrying()
    {
        await using var server = MiniServer.Start();
        var client = new SessionClient(Options(server, "wrong"));
        client.Connection.StatusChanged += st => output.WriteLine($"status {st}");
        client.Connection.Diagnostic += d => output.WriteLine($"diag {d}");

        await client.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(ConnectionPhase.AuthFailed, client.State.Snapshot.Connection.Phase);
        Assert.Equal(1, server.Connections);
        Assert.Equal(["Bearer wrong"], server.AuthSnapshot());
    }

    [Fact]
    public async Task Full_exchange_over_a_real_websocket()
    {
        await using var server = MiniServer.Start();
        var client = new SessionClient(Options(server, Token));
        var remote = new FakeAudioSource(AudioChannel.Remote);
        client.AttachSource(remote);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var run = Task.Run(() => client.RunAsync(cts.Token));

        await Wait.Until(() => client.State.Snapshot.Connection.Phase == ConnectionPhase.Connected, "Connected");
        Assert.Equal(["Bearer " + Token], server.AuthSnapshot());
        Assert.Equal("{\"type\":\"hello\",\"version\":1,\"client\":\"Session.Client/1.0\"}", server.TextsSnapshot()[0]);

        await client.StartAsync();
        await Wait.Until(() => client.State.Snapshot.Asr == AsrStatus.Ready, "asr ready");

        for (int i = 0; i < 6; i++)
        {
            remote.Push(320);
            await Task.Delay(25);
        }
        await Wait.Until(() => client.State.Snapshot.Transcript.Any(e => e.IsFinal), "transcript_final");
        Assert.Equal("Когда будет готов ответ?", client.State.Snapshot.Transcript[0].Text);
        Assert.All(server.FramesSnapshot(), f => Assert.Equal(AudioChannel.Remote, f.Channel));
        Assert.Equal(Enumerable.Range(0, server.FramesSnapshot().Length).Select(i => (uint)i), server.FramesSnapshot().Select(f => f.Seq));

        string? requestId = await client.RequestAnswerAsync();
        await Wait.Until(() => client.State.Snapshot.Answer?.Status == AnswerStatus.Done, "answer done");
        Assert.Equal("Ответ готов.", client.State.Snapshot.Answer!.Text);
        Assert.Equal(requestId, client.State.Snapshot.Answer.RequestId);

        await client.StopAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));     // сервер закрыл 1000 → цикл завершён без переподключения
        Assert.Equal(ConnectionPhase.Stopped, client.State.Snapshot.Connection.Phase);
        Assert.Equal(1, server.Connections);
    }

    [Fact]
    public async Task Dropped_connection_is_re_established_with_a_fresh_hello_and_start()
    {
        await using var server = MiniServer.Start();
        var client = new SessionClient(Options(server, Token));
        client.Connection.StatusChanged += st => output.WriteLine($"status {st}");
        client.Connection.Diagnostic += d => output.WriteLine($"diag {d}");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var run = Task.Run(() => client.RunAsync(cts.Token));
        await Wait.Until(() => client.State.Snapshot.Connection.Phase == ConnectionPhase.Connected, "Connected");
        await client.StartAsync();
        await Wait.Until(() => server.TextsSnapshot().Any(t => t.Contains("\"type\":\"start\"")), "start");

        server.DropConnections();                               // Close 1011 от сервера
        await Wait.Until(() => server.Connections == 2, "second connection");
        await Wait.Until(() => server.TextsSnapshot().Count(t => t.Contains("\"type\":\"start\"")) == 2, "start repeated");

        Assert.Equal(2, server.TextsSnapshot().Count(t => t.Contains("\"type\":\"hello\"")));
        Assert.Equal(["Bearer " + Token, "Bearer " + Token], server.AuthSnapshot());

        cts.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(ConnectionPhase.Stopped, client.State.Snapshot.Connection.Phase);
    }
}
