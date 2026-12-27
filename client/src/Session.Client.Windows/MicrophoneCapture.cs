using NAudio.CoreAudioApi;
using NAudio.Wave;
using Session.Client.Core.Audio;

namespace Session.Client.Windows;

/// <summary>Захват микрофона через WASAPI (NAudio) в формате микширования устройства.</summary>
public sealed class MicrophoneCapture : IAudioCapture
{
    // KSDATAFORMAT_SUBTYPE_PCM / KSDATAFORMAT_SUBTYPE_IEEE_FLOAT
    private static readonly Guid SubtypePcm = new("00000001-0000-0010-8000-00aa00389b71");
    private static readonly Guid SubtypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");

    private readonly MMDevice _device;
    private readonly WasapiCapture _capture;
    private bool _disposed;

    /// <param name="deviceId">Идентификатор устройства из <see cref="AudioDevices.ListMicrophones"/>; null — устройство связи по умолчанию.</param>
    public MicrophoneCapture(string? deviceId = null)
    {
        using var enumerator = new MMDeviceEnumerator();
        try
        {
            _device = deviceId == null
                ? enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications)
                : enumerator.GetDevice(deviceId);
            _capture = new WasapiCapture(_device);
        }
        catch (Exception ex)
        {
            throw new AudioCaptureException(
                "Не удалось открыть микрофон. Проверьте, что он подключён и разрешён в «Параметры → Конфиденциальность → Микрофон».", ex);
        }

        Format = ToAudioFormat(_capture.WaveFormat);
        _capture.DataAvailable += (_, e) =>
        {
            if (e.BytesRecorded > 0) DataAvailable?.Invoke(new ReadOnlyMemory<byte>(e.Buffer, 0, e.BytesRecorded));
        };
        _capture.RecordingStopped += (_, e) => Stopped?.Invoke(e.Exception);
    }

    public AudioFormat Format { get; }

    public string DeviceName => _device.FriendlyName;

    public event Action<ReadOnlyMemory<byte>>? DataAvailable;

    public event Action<Exception?>? Stopped;

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            _capture.StartRecording();
        }
        catch (Exception ex)
        {
            throw new AudioCaptureException("Не удалось запустить захват микрофона (устройство занято или недоступно).", ex);
        }
        return Task.CompletedTask;
    }

    public void Stop()
    {
        if (_disposed) return;
        try { _capture.StopRecording(); }
        catch (InvalidOperationException) { /* уже остановлен */ }
    }

    public void Dispose()
    {
        if (_disposed) return;
        Stop();
        _disposed = true;
        _capture.Dispose();
        _device.Dispose();
    }

    private static AudioFormat ToAudioFormat(WaveFormat wf)
    {
        var encoding = wf.Encoding;
        if (wf is WaveFormatExtensible ext)
        {
            if (ext.SubFormat == SubtypeIeeeFloat) encoding = WaveFormatEncoding.IeeeFloat;
            else if (ext.SubFormat == SubtypePcm) encoding = WaveFormatEncoding.Pcm;
        }

        SampleEncoding sample = (encoding, wf.BitsPerSample) switch
        {
            (WaveFormatEncoding.IeeeFloat, 32) => SampleEncoding.Float32,
            (WaveFormatEncoding.Pcm, 16) => SampleEncoding.Pcm16,
            (WaveFormatEncoding.Pcm, 24) => SampleEncoding.Pcm24,
            (WaveFormatEncoding.Pcm, 32) => SampleEncoding.Pcm32,
            _ => throw new AudioCaptureException(
                $"Формат микрофона не поддерживается: {encoding}, {wf.BitsPerSample} бит. Смените формат в свойствах устройства Windows."),
        };
        return new AudioFormat(wf.SampleRate, wf.Channels, sample);
    }
}
