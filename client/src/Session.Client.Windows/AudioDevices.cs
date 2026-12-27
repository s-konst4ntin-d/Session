using NAudio.CoreAudioApi;

namespace Session.Client.Windows;

public sealed record MicrophoneInfo(string Id, string Name, bool IsDefault);

/// <summary>Устройство вывода (наушники, колонки) для озвучивания ответа.</summary>
public sealed record OutputDeviceInfo(string Id, string Name, bool IsDefault);

public static class AudioDevices
{
    public static IReadOnlyList<MicrophoneInfo> ListMicrophones() =>
        List(DataFlow.Capture).Select(d => new MicrophoneInfo(d.Id, d.Name, d.IsDefault)).ToList();

    /// <summary>Активные устройства вывода; «по умолчанию» — устройство связи (обычно гарнитура).</summary>
    public static IReadOnlyList<OutputDeviceInfo> ListOutputs() =>
        List(DataFlow.Render).Select(d => new OutputDeviceInfo(d.Id, d.Name, d.IsDefault)).ToList();

    private static List<(string Id, string Name, bool IsDefault)> List(DataFlow flow)
    {
        using var enumerator = new MMDeviceEnumerator();
        string? defaultId = null;
        try
        {
            using var def = enumerator.GetDefaultAudioEndpoint(flow, Role.Communications);
            defaultId = def.ID;
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // нет устройства по умолчанию
        }

        var result = new List<(string, string, bool)>();
        foreach (var device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
        {
            using (device)
            {
                result.Add((device.ID, device.FriendlyName, device.ID == defaultId));
            }
        }
        return result;
    }
}
