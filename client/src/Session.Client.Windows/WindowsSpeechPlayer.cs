using System.Runtime.InteropServices;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Session.Client.Core.Voice;

namespace Session.Client.Windows;

/// <summary>Установленные голоса SAPI.</summary>
public static class SpeechVoices
{
    /// <summary>Имена включённых русских голосов (например, «Microsoft Irina Desktop»). Вызов блокирующий — не из UI-потока.</summary>
    public static IReadOnlyList<string> ListRussian()
    {
        using var synth = new SpeechSynthesizer();
        return synth.GetInstalledVoices()
            .Where(v => v.Enabled && IsRussian(v.VoiceInfo))
            .Select(v => v.VoiceInfo.Name)
            .ToList();
    }

    internal static bool IsRussian(VoiceInfo info) =>
        string.Equals(info.Culture.TwoLetterISOLanguageName, "ru", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Озвучивание средствами Windows: синтез SAPI (<c>System.Speech</c>) в память, воспроизведение через WASAPI
/// (NAudio) на выбранное устройство вывода. Звук существует только в памяти. Это процесс Session, поэтому звук
/// не попадает в захват процесса звонка. Настройки голоса читаются при каждом запуске, смена применяется сразу.
/// </summary>
public sealed class WindowsSpeechPlayer : ISpeechPlayer
{
    /// <summary>Частота синтеза: родная для настольных голосов SAPI; к частоте устройства приводит WDL-ресемплер.</summary>
    private const int SampleRate = 22050;

    private static readonly TimeSpan PlaybackSlack = TimeSpan.FromSeconds(5);

    private readonly Func<VoicePreferences> _preferences;
    private readonly object _gate = new();
    private CancellationTokenSource? _current;

    public WindowsSpeechPlayer(Func<VoicePreferences> preferences)
    {
        _preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
    }

    public event Action<long, string?>? Finished;

    public void Start(long ticket, string text)
    {
        var preferences = _preferences().Normalize();
        var cts = new CancellationTokenSource();
        CancellationTokenSource? previous;
        lock (_gate)
        {
            previous = _current;
            _current = cts;
        }
        Cancel(previous);
        _ = Task.Run(() => RunAsync(ticket, text, preferences, cts));
    }

    public void Cancel()
    {
        CancellationTokenSource? current;
        lock (_gate) current = _current;
        Cancel(current);
    }

    private static void Cancel(CancellationTokenSource? cts)
    {
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private async Task RunAsync(long ticket, string text, VoicePreferences preferences, CancellationTokenSource cts)
    {
        string? error = null;
        try
        {
            byte[] pcm = await SynthesizeAsync(text, preferences, cts.Token).ConfigureAwait(false);
            cts.Token.ThrowIfCancellationRequested();
            if (pcm.Length > 0) await PlayAsync(pcm, preferences.DeviceId, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // прервано планировщиком: это не ошибка
        }
        catch (Exception ex)
        {
            error = $"Не удалось озвучить ответ: {ex.Message}";
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_current, cts)) _current = null;
            }
        }
        Finished?.Invoke(ticket, cts.IsCancellationRequested ? null : error);
    }

    // ---------- синтез ----------

    private static async Task<byte[]> SynthesizeAsync(string text, VoicePreferences preferences, CancellationToken ct)
    {
        using var synthesizer = new SpeechSynthesizer();
        SelectVoice(synthesizer, preferences.VoiceName);
        synthesizer.Rate = preferences.Rate;
        synthesizer.Volume = 100;

        using var stream = new MemoryStream();
        synthesizer.SetOutputToAudioStream(
            stream, new SpeechAudioFormatInfo(SampleRate, AudioBitsPerSample.Sixteen, System.Speech.AudioFormat.AudioChannel.Mono));

        var completed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        synthesizer.SpeakCompleted += (_, e) => completed.TrySetResult(e.Error);
        using var registration = ct.Register(() => _ = Task.Run(() =>
        {
            try { synthesizer.SpeakAsyncCancelAll(); }
            catch (Exception) { /* синтезатор уже освобождён */ }
        }));

        synthesizer.SpeakAsync(text);
        Exception? error = await completed.Task.ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (error is not null) throw error;
        return stream.ToArray();
    }

    private static void SelectVoice(SpeechSynthesizer synthesizer, string? name)
    {
        var voices = synthesizer.GetInstalledVoices().Where(v => v.Enabled).Select(v => v.VoiceInfo).ToList();
        var chosen = name is null ? null : voices.FirstOrDefault(v => v.Name == name);
        chosen ??= voices.FirstOrDefault(SpeechVoices.IsRussian);       // по умолчанию — первый русский
        if (chosen is null)
        {
            throw new InvalidOperationException(
                "русский голос не найден. Установите русский язык с синтезом речи: Параметры Windows → Время и язык → Речь.");
        }
        synthesizer.SelectVoice(chosen.Name);
    }

    // ---------- воспроизведение ----------

    private static async Task PlayAsync(byte[] pcm, string? deviceId, CancellationToken ct)
    {
        using var enumerator = new MMDeviceEnumerator();
        using MMDevice device = ResolveDevice(enumerator, deviceId);
        var mix = device.AudioClient.MixFormat;

        using var raw = new RawSourceWaveStream(new MemoryStream(pcm), new WaveFormat(SampleRate, 16, 1));
        ISampleProvider samples = raw.ToSampleProvider();
        if (mix.SampleRate != SampleRate) samples = new WdlResamplingSampleProvider(samples, mix.SampleRate);
        if (mix.Channels >= 2) samples = new MonoToStereoSampleProvider(samples);

        using var output = new WasapiOut(device, AudioClientShareMode.Shared, true, 100);
        var stopped = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        output.PlaybackStopped += (_, e) => stopped.TrySetResult(e.Exception);
        output.Init(samples.ToWaveProvider());

        ct.ThrowIfCancellationRequested();
        output.Play();
        using var registration = ct.Register(() => _ = Task.Run(() =>
        {
            try { output.Stop(); }
            catch (Exception) { /* уже остановлено */ }
        }));

        var duration = TimeSpan.FromSeconds(pcm.Length / 2.0 / SampleRate);
        try
        {
            Exception? error = await stopped.Task.WaitAsync(duration + PlaybackSlack).ConfigureAwait(false);
            if (error is not null && !ct.IsCancellationRequested) throw error;
        }
        catch (TimeoutException)
        {
            output.Stop();                                     // устройство не вернуло событие остановки
        }
    }

    /// <summary>Выбранное устройство вывода; если его нет (отключено) — устройство связи по умолчанию.</summary>
    private static MMDevice ResolveDevice(MMDeviceEnumerator enumerator, string? deviceId)
    {
        if (deviceId is not null)
        {
            try
            {
                var device = enumerator.GetDevice(deviceId);
                if (device.DataFlow == DataFlow.Render && device.State == DeviceState.Active) return device;
                device.Dispose();
            }
            catch (Exception ex) when (ex is COMException or ArgumentException)
            {
                // устройство удалено: ниже — по умолчанию
            }
        }
        return enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Communications);
    }
}
