using System.Diagnostics;
using Session.Client.Core.Protocol;
using Session.Client.Core.Session;
using Session.Client.Core.Transport;
using WsSmoke;

// WsSmoke: проверка клиентского ядра против сервера. Подключается, отправляет WAV как канал remote,
// печатает финальные транскрипты, затем запрашивает ответ и печатает его.
//
//   WsSmoke --url wss://host/ws --wav file.wav [--insecure] [--speed 1.0] [--tail-ms 2000] [--timeout 90] [--no-answer] [--hide-text]
//
// Токен берётся только из переменной окружения SESSION_TOKEN (в аргументы и вывод не попадает).
// Содержимое транскриптов печатается в консоль: используйте синтетические фикстуры, а не записи звонков.

var options = Cli.Parse(args);
if (options is null) return Cli.Usage();

string? token = Environment.GetEnvironmentVariable("SESSION_TOKEN");
if (string.IsNullOrWhiteSpace(token))
{
    Console.Error.WriteLine("Не задана переменная окружения SESSION_TOKEN.");
    return 2;
}

(var format, byte[] pcm) = WavFile.Read(options.Wav);
Console.WriteLine($"WAV: {format}, {pcm.Length / format.BlockAlign / (double)format.SampleRate:F1} с");

SessionClient client;
try
{
    var connectionOptions = new SessionConnectionOptions(new Uri(options.Url), () => token)
    {
        AllowInsecureWebSocket = options.Insecure,
    };
    client = new SessionClient(connectionOptions);
}
catch (Exception ex) when (ex is ArgumentException or UriFormatException)
{
    // Например, ws:// без --insecure: токен нельзя отправлять по незащищённому каналу.
    Console.Error.WriteLine("Некорректные параметры подключения: " + ex.Message);
    return 65;
}

var printedFinals = new HashSet<(int, string)>();
int printedAnswerChars = 0;
string? answerRequestId = null;
var stopwatch = Stopwatch.StartNew();
object consoleGate = new();

client.Connection.StatusChanged += s =>
    Print($"[{Elapsed()}] соединение: {s.Phase}{(s.Detail is null ? "" : " — " + s.Detail)}");
client.Connection.Diagnostic += d => Print($"[{Elapsed()}] диагностика: {d}");
client.State.Changed += () => ReportState(client.State.Snapshot);

using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(options.TimeoutSeconds));
var source = new WavSource(AudioChannel.Remote, format, pcm, options.Speed, options.TailMs);
client.AttachSource(source);
var sourceDone = new TaskCompletionSource();
client.SourceStopped += (_, e) => sourceDone.TrySetResult();

var run = Task.Run(() => client.RunAsync(cts.Token));
int exitCode = 1;
try
{
    await WaitFor(() => client.State.Snapshot.Connection.Phase is ConnectionPhase.Connected or ConnectionPhase.AuthFailed or ConnectionPhase.Failed, "подключения");
    if (client.State.Snapshot.Connection.Phase != ConnectionPhase.Connected)
    {
        Console.Error.WriteLine("Подключиться не удалось.");
        return 3;
    }

    await client.StartAsync(cts.Token);
    await source.StartAsync(cts.Token);
    await sourceDone.Task.WaitAsync(cts.Token);
    Print($"[{Elapsed()}] звук отправлен, ждём финальный транскрипт");

    await WaitFor(() => client.State.Snapshot.Transcript.Any(e => e.IsFinal && e.Source == AudioChannel.Remote), "финального транскрипта");

    if (options.RequestAnswer)
    {
        answerRequestId = await client.RequestAnswerAsync(cancellationToken: cts.Token);
        if (answerRequestId is null)
        {
            Console.Error.WriteLine("Запрос ответа не отправлен.");
            return 4;
        }
        await WaitFor(() => client.State.Snapshot.Answer is { IsActive: false }, "ответа");
        var answer = client.State.Snapshot.Answer!;
        Console.WriteLine();
        Print($"[{Elapsed()}] ответ: {answer.Status}, символов {answer.Text.Length}");
        // Успех — завершённый и непустой ответ (пустой видимый ответ сервер сам считает ошибкой llm_empty).
        exitCode = answer.Status == AnswerStatus.Done && !string.IsNullOrWhiteSpace(answer.Text) ? 0 : 5;
    }
    else
    {
        exitCode = 0;
    }

    await client.StopAsync(cts.Token);
    await run.WaitAsync(TimeSpan.FromSeconds(10));
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("Тайм-аут.");
    exitCode = 6;
}
catch (TimeoutException ex)
{
    Console.Error.WriteLine(ex.Message);
    exitCode = 6;
}
finally
{
    cts.Cancel();
    source.Dispose();
    try { await run.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
}

var last = client.State.Snapshot;
Console.WriteLine($"Итог: финальных реплик {last.Transcript.Count(e => e.IsFinal)}, потеряно кадров {client.Connection.AudioQueue.TotalDropped}, ошибка: {last.LastError?.Code ?? "нет"}");
return exitCode;

string Elapsed() => $"{stopwatch.Elapsed.TotalSeconds:F1} с";

void Print(string line)
{
    lock (consoleGate) Console.WriteLine(line);
}

async Task WaitFor(Func<bool> condition, string what)
{
    while (!condition())
    {
        cts.Token.ThrowIfCancellationRequested();
        await Task.Delay(20, cts.Token);
    }
    _ = what;
}

void ReportState(SessionSnapshot s)
{
    lock (consoleGate)
    {
        foreach (var e in s.Transcript)
        {
            if (e.IsFinal && printedFinals.Add((e.Generation, e.UtteranceId)))
                Console.WriteLine($"[{Elapsed()}] {e.Speaker}: {(options.HideText ? $"<{e.Text.Length} символов>" : e.Text)}");
        }

        if (s.Answer is { } a && a.RequestId == answerRequestId && a.Text.Length > printedAnswerChars)
        {
            if (printedAnswerChars == 0) Console.Write($"[{Elapsed()}] ответ: ");
            Console.Write(options.HideText ? "." : a.Text[printedAnswerChars..]);
            printedAnswerChars = a.Text.Length;
        }

        if (s.LastError is { } err && !printedFinals.Contains((-1, err.Code)))
        {
            printedFinals.Add((-1, err.Code));
            Console.WriteLine($"[{Elapsed()}] ошибка сервера: {err.Code} ({err.Message})");
        }
    }
}

internal sealed record Cli(string Url, string Wav, bool Insecure, double Speed, int TailMs, int TimeoutSeconds, bool RequestAnswer, bool HideText)
{
    public static Cli? Parse(string[] args)
    {
        string? url = null, wav = null;
        bool insecure = false, answer = true, hide = false;
        double speed = 1.0;
        int tail = 2000, timeout = 90;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--url" when i + 1 < args.Length: url = args[++i]; break;
                case "--wav" when i + 1 < args.Length: wav = args[++i]; break;
                case "--speed" when i + 1 < args.Length && double.TryParse(args[++i], System.Globalization.CultureInfo.InvariantCulture, out double s) && s > 0: speed = s; break;
                case "--tail-ms" when i + 1 < args.Length && int.TryParse(args[++i], out int t) && t >= 0: tail = t; break;
                case "--timeout" when i + 1 < args.Length && int.TryParse(args[++i], out int to) && to > 0: timeout = to; break;
                case "--insecure": insecure = true; break;
                case "--no-answer": answer = false; break;
                case "--hide-text": hide = true; break;
                default: return null;
            }
        }
        return url is null || wav is null ? null : new Cli(url, wav, insecure, speed, tail, timeout, answer, hide);
    }

    public static int Usage()
    {
        Console.Error.WriteLine("Использование: WsSmoke --url wss://host/ws --wav file.wav [--insecure] [--speed 1.0] [--tail-ms 2000] [--timeout 90] [--no-answer] [--hide-text]");
        Console.Error.WriteLine("Токен — в переменной окружения SESSION_TOKEN. --insecure разрешает ws:// (только для разработки).");
        return 64;
    }
}
