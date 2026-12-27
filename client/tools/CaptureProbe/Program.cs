using System.Diagnostics;
using System.Text;
using Session.Client.Core.Audio;
using Session.Client.Windows;

namespace CaptureProbe;

internal static class Program
{
    private const string Usage = """
        CaptureProbe — проверка захвата звука процесса и запись двух дорожек (mic_*.wav, remote_*.wav).

        Использование:
          CaptureProbe                      интерактивно: выбрать микрофон и процесс, писать до Enter / Ctrl+C
          CaptureProbe --list               показать микрофоны и процессы со звуком и выйти
          CaptureProbe --record <секунды>   записать указанное время (выбор — интерактивно или параметрами ниже)
          --mic <номер|default>             микрофон по номеру из --list (без вопроса)
          --pid <PID>                       процесс для захвата (без вопроса); для браузера берите корневой PID из --list
          --help                            эта справка

        Файлы пишутся в папку рядом с CaptureProbe.exe: 16 кГц mono PCM16.
        """;

    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; }
        catch (IOException) { /* вывод перенаправлен */ }

        if (!Options.TryParse(args, out var options, out string? parseError))
        {
            Console.Error.WriteLine(parseError);
            Console.Error.WriteLine();
            Console.Error.WriteLine(Usage);
            return 1;
        }
        if (options.Help)
        {
            Console.WriteLine(Usage);
            return 0;
        }

        try
        {
            if (options.List)
            {
                PrintMicrophones(AudioDevices.ListMicrophones());
                Console.WriteLine();
                PrintProcesses(AudioProcesses.List());
                return 0;
            }
            return Record(options);
        }
        catch (AudioCaptureException ex)
        {
            Console.Error.WriteLine($"ОШИБКА: {ex.Message}");
            if (ex.InnerException != null) Console.Error.WriteLine($"  Подробности: {ex.InnerException.Message}");
            return 2;
        }
    }

    private static int Record(Options options)
    {
        var mics = AudioDevices.ListMicrophones();
        if (mics.Count == 0)
        {
            Console.Error.WriteLine("ОШИБКА: не найдено ни одного активного микрофона.");
            return 2;
        }
        string? micId = ChooseMicrophone(mics, options.Mic);
        if (micId == null && options.Mic != "default" && options.Mic != null) return 1;

        int? pid = options.Pid ?? ChooseProcess();
        if (pid == null) return 1;

        string folder = AppContext.BaseDirectory;
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string micPath = Path.Combine(folder, $"mic_{stamp}.wav");
        string remotePath = Path.Combine(folder, $"remote_{stamp}.wav");

        using var mic = new MicrophoneCapture(micId);
        using var remote = new ProcessLoopbackCapture(pid.Value);
        Console.WriteLine($"Микрофон: {mic.DeviceName} ({mic.Format})");
        Console.WriteLine($"Процесс:  PID {pid.Value} ({remote.Format})");

        using var micRec = new ChannelRecorder(new FileStream(micPath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read), mic.Format);
        using var remoteRec = new ChannelRecorder(new FileStream(remotePath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read), remote.Format);

        mic.DataAvailable += data => micRec.Append(data.Span);
        remote.DataAvailable += data => remoteRec.Append(data.Span);
        string? captureError = null;
        mic.Stopped += ex => { if (ex != null) captureError = $"микрофон остановился: {ex.Message}"; };
        remote.Stopped += ex => { if (ex != null) captureError = $"захват процесса остановился: {ex.Message}"; };

        var clock = Stopwatch.StartNew();
        mic.StartAsync().GetAwaiter().GetResult();
        try
        {
            remote.StartAsync().GetAwaiter().GetResult();
        }
        catch
        {
            mic.Stop();
            micRec.Complete();
            remoteRec.Complete();
            File.Delete(micPath);
            File.Delete(remotePath);
            throw;
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        Console.WriteLine(options.Seconds is int s
            ? $"Идёт запись {s} с. Ctrl+C — остановить раньше."
            : "Идёт запись. Enter или Ctrl+C — остановить.");
        Console.WriteLine();

        var lastFlush = TimeSpan.Zero;
        while (!cts.IsCancellationRequested)
        {
            Thread.Sleep(100);
            var elapsed = clock.Elapsed;
            micRec.FillSilence(elapsed);
            remoteRec.FillSilence(elapsed);
            PrintStatus(elapsed, micRec.TakeLevel(), remoteRec.TakeLevel());

            if (elapsed - lastFlush > TimeSpan.FromSeconds(5))
            {
                micRec.FlushHeader();
                remoteRec.FlushHeader();
                lastFlush = elapsed;
            }
            if (captureError != null) break;
            if (options.Seconds is int limit && elapsed.TotalSeconds >= limit) break;
            if (EnterPressed()) break;
        }

        mic.Stop();
        remote.Stop();
        var total = clock.Elapsed;
        var micStats = micRec.Complete(total);
        var remoteStats = remoteRec.Complete(total);

        Console.WriteLine();
        Console.WriteLine();
        if (captureError != null) Console.WriteLine($"ВНИМАНИЕ: {captureError}");
        Console.WriteLine($"Запись завершена, длительность {Format(total)}.");
        PrintSummary("mic   ", micPath, micStats);
        PrintSummary("remote", remotePath, remoteStats);
        if (remoteStats.ActiveFraction < 0.01)
            Console.WriteLine("  remote: звука почти нет — процесс ничего не воспроизводил или захват не получил его звук.");
        return captureError == null ? 0 : 3;
    }

    private static string? ChooseMicrophone(IReadOnlyList<MicrophoneInfo> mics, string? option)
    {
        if (option == "default") return null;
        if (option != null)
        {
            if (int.TryParse(option, out int n) && n >= 1 && n <= mics.Count) return mics[n - 1].Id;
            Console.Error.WriteLine($"Нет микрофона с номером {option}. Список: CaptureProbe --list");
            return null;
        }

        PrintMicrophones(mics);
        while (true)
        {
            Console.Write("Номер микрофона (Enter — по умолчанию): ");
            string? line = Console.ReadLine();
            if (line == null) return null;
            if (line.Trim().Length == 0) return null;
            if (int.TryParse(line, out int n) && n >= 1 && n <= mics.Count) return mics[n - 1].Id;
            Console.WriteLine("Введите номер из списка.");
        }
    }

    private static int? ChooseProcess()
    {
        while (true)
        {
            Console.WriteLine();
            var processes = AudioProcesses.List();
            PrintProcesses(processes);
            Console.Write("Номер процесса, r — обновить список, q — выход: ");
            string? line = Console.ReadLine()?.Trim();
            if (line == null || line.Equals("q", StringComparison.OrdinalIgnoreCase)) return null;
            if (line.Equals("r", StringComparison.OrdinalIgnoreCase) || line.Length == 0) continue;
            if (int.TryParse(line, out int n) && n >= 1 && n <= processes.Count)
            {
                var chosen = processes[n - 1];
                if (chosen.IsBrowser)
                {
                    Console.WriteLine("ВНИМАНИЕ: будут захвачены ВСЕ вкладки и окна этого браузера, а не только звонок.");
                    Console.Write("Продолжить? (y/N): ");
                    if (!(Console.ReadLine()?.Trim().Equals("y", StringComparison.OrdinalIgnoreCase) ?? false)) continue;
                }
                return chosen.Pid;
            }
            Console.WriteLine("Введите номер из списка.");
        }
    }

    private static void PrintMicrophones(IReadOnlyList<MicrophoneInfo> mics)
    {
        Console.WriteLine("Микрофоны:");
        if (mics.Count == 0) Console.WriteLine("  (нет активных микрофонов)");
        for (int i = 0; i < mics.Count; i++)
            Console.WriteLine($"  {i + 1}. {mics[i].Name}{(mics[i].IsDefault ? "  [по умолчанию]" : "")}");
    }

    private static void PrintProcesses(IReadOnlyList<AudioProcessInfo> processes)
    {
        Console.WriteLine("Процессы со звуком (захватывается процесс и все его дочерние):");
        if (processes.Count == 0)
        {
            Console.WriteLine("  (пусто — включите звук или начните звонок в нужном приложении и обновите список)");
            return;
        }
        for (int i = 0; i < processes.Count; i++)
        {
            var p = processes[i];
            string state = p.IsActive ? "играет" : "тихо  ";
            string title = string.IsNullOrWhiteSpace(p.WindowTitle) ? "" : $"  «{Shorten(p.WindowTitle, 40)}»";
            string browser = p.IsBrowser ? "  [браузер: все вкладки]" : "";
            Console.WriteLine($"  {i + 1}. {p.Name}  PID {p.Pid}  {state} пик {LevelMeter.ToDbfs(p.PeakNow):0} dBFS{title}{browser}");
        }
    }

    private static void PrintStatus(TimeSpan elapsed, LevelReading mic, LevelReading remote)
    {
        string line =
            $"{Format(elapsed)}  mic [{LevelBar.Render(mic.RmsDbfs)}] {mic.RmsDbfs,6:0} dB   " +
            $"remote [{LevelBar.Render(remote.RmsDbfs)}] {remote.RmsDbfs,6:0} dB";
        if (Console.IsOutputRedirected)
        {
            Console.WriteLine(line);
            return;
        }
        Console.Write("\r" + line.PadRight(Math.Max(line.Length, Console.WindowWidth - 1)));
    }

    private static void PrintSummary(string label, string path, RecorderStats stats)
    {
        Console.WriteLine($"  {label}: {path}");
        Console.WriteLine($"          длительность {Format(stats.Duration)}, пик {stats.PeakDbfs:0.0} dBFS, " +
                          $"средний уровень {stats.RmsDbfs:0.0} dBFS, звук был {stats.ActiveFraction:P0} времени");
    }

    private static bool EnterPressed()
    {
        if (Console.IsInputRedirected) return false;
        while (Console.KeyAvailable)
            if (Console.ReadKey(intercept: true).Key == ConsoleKey.Enter) return true;
        return false;
    }

    private static string Format(TimeSpan t) => $"{(int)t.TotalMinutes:00}:{t.Seconds:00}";

    private static string Shorten(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}

internal sealed record Options(bool Help, bool List, int? Seconds, string? Mic, int? Pid)
{
    public static bool TryParse(string[] args, out Options options, out string? error)
    {
        bool help = false, list = false;
        int? seconds = null, pid = null;
        string? mic = null;
        options = new Options(false, false, null, null, null);
        error = null;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string? Next() => i + 1 < args.Length ? args[++i] : null;
            switch (a)
            {
                case "--help" or "-h" or "/?": help = true; break;
                case "--list": list = true; break;
                case "--record":
                    if (!int.TryParse(Next(), out int s) || s <= 0) { error = "--record требует число секунд > 0"; return false; }
                    seconds = s;
                    break;
                case "--pid":
                    if (!int.TryParse(Next(), out int p) || p <= 0) { error = "--pid требует числовой PID"; return false; }
                    pid = p;
                    break;
                case "--mic":
                    mic = Next();
                    if (mic == null) { error = "--mic требует номер или default"; return false; }
                    break;
                default:
                    error = $"Неизвестный параметр: {a}";
                    return false;
            }
        }
        options = new Options(help, list, seconds, mic, pid);
        return true;
    }
}
