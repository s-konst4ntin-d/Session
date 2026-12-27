using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using Session.Client.Core.Processes;

namespace Session.Client.Windows;

/// <summary>Процесс, который можно захватывать: корень дерева, содержащего аудиосессии.</summary>
/// <param name="Pid">PID цели захвата (корень дерева процессов).</param>
public sealed record AudioProcessInfo(
    int Pid, string Name, string WindowTitle, bool IsActive, double PeakNow, bool IsBrowser, int SessionCount);

public static class AudioProcesses
{
    /// <summary>Процессы с аудиосессиями на всех активных устройствах вывода (без системных звуков).</summary>
    public static IReadOnlyList<AudioProcessInfo> List()
    {
        var snapshot = ProcessSnapshot.Take();
        var byRoot = new Dictionary<int, (bool active, double peak, int sessions)>();

        using var enumerator = new MMDeviceEnumerator();
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            using (device)
            {
                try
                {
                    var sessions = device.AudioSessionManager.Sessions;
                    for (int i = 0; i < sessions.Count; i++)
                    {
                        var session = sessions[i];
                        if (session.IsSystemSoundsSession) continue;
                        if (session.State == AudioSessionState.AudioSessionStateExpired) continue;
                        int pid = (int)session.GetProcessID;
                        if (pid <= 0) continue;

                        double peak = 0;
                        try { peak = session.AudioMeterInformation.MasterPeakValue; }
                        catch (COMException) { /* счётчик недоступен */ }

                        int root = ProcessTree.FindCaptureRoot(pid, snapshot);
                        byRoot.TryGetValue(root, out var cur);
                        byRoot[root] = (
                            cur.active || session.State == AudioSessionState.AudioSessionStateActive,
                            Math.Max(cur.peak, peak),
                            cur.sessions + 1);
                    }
                }
                catch (COMException)
                {
                    // устройство исчезло во время перечисления
                }
            }
        }

        var result = new List<AudioProcessInfo>();
        foreach (var (root, info) in byRoot)
        {
            string name = snapshot.TryGetValue(root, out var entry) ? entry.Name : $"pid {root}";
            result.Add(new AudioProcessInfo(
                root, name, GetWindowTitle(root), info.active, info.peak, ProcessTree.IsBrowser(name), info.sessions));
        }
        return result
            .OrderByDescending(p => p.IsActive)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string GetWindowTitle(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.MainWindowTitle;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return "";
        }
    }
}

internal static class ProcessSnapshot
{
    private const uint Th32csSnapProcess = 0x2;
    private static readonly IntPtr InvalidHandle = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public UIntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriClassBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    public static Dictionary<int, ProcessEntry> Take()
    {
        var result = new Dictionary<int, ProcessEntry>();
        IntPtr snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
        if (snapshot == InvalidHandle || snapshot == IntPtr.Zero) return result;
        try
        {
            var entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>(), ExeFile = "" };
            for (bool ok = Process32FirstW(snapshot, ref entry); ok; ok = Process32NextW(snapshot, ref entry))
            {
                string name = entry.ExeFile;
                if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
                result[(int)entry.ProcessId] = new ProcessEntry((int)entry.ProcessId, (int)entry.ParentProcessId, name);
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return result;
    }
}
