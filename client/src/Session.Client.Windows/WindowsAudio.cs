using Session.Client.Core.Abstractions;
using Session.Client.Core.Assistant;
using Session.Client.Core.Protocol;

namespace Session.Client.Windows;

/// <summary>Каталог устройств/процессов и фабрика источников на WASAPI. Вызовы блокирующие — не из UI-потока.</summary>
public sealed class WindowsAudio : IAudioCatalog, IAudioSourceFactory
{
    public IReadOnlyList<MicrophoneChoice> ListMicrophones() =>
        AudioDevices.ListMicrophones().Select(m => new MicrophoneChoice(m.Id, m.Name, m.IsDefault)).ToList();

    public IReadOnlyList<CallProcess> ListProcesses() =>
        AudioProcesses.List()
            .Select(p => new CallProcess(p.Pid, p.Name, p.WindowTitle, p.IsActive, p.IsBrowser))
            .ToList();

    public IAudioSource CreateMicrophone(string? deviceId) =>
        new CaptureSource(AudioChannel.Mic, new MicrophoneCapture(deviceId));

    public IAudioSource CreateRemote(int processId) =>
        new CaptureSource(AudioChannel.Remote, new ProcessLoopbackCapture(processId), watchedProcessId: processId);
}
