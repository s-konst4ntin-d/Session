namespace Session.Client.Core.Processes;

public sealed record ProcessEntry(int Pid, int ParentPid, string Name);

public static class ProcessTree
{
    private static readonly string[] BrowserNames =
        ["chrome", "msedge", "firefox", "opera", "brave", "vivaldi", "browser", "yandex", "iexplore"];

    /// <summary>
    /// Корень дерева, которое нужно захватывать. Аудиосессия браузера обычно принадлежит дочернему
    /// «аудио-процессу», а захват режима INCLUDE_TARGET_PROCESS_TREE берёт цель и её потомков, поэтому
    /// поднимаемся вверх, пока родитель — процесс с тем же именем.
    /// </summary>
    public static int FindCaptureRoot(int pid, IReadOnlyDictionary<int, ProcessEntry> processes)
    {
        if (!processes.TryGetValue(pid, out var current)) return pid;
        var seen = new HashSet<int> { pid };
        while (processes.TryGetValue(current.ParentPid, out var parent)
               && string.Equals(parent.Name, current.Name, StringComparison.OrdinalIgnoreCase)
               && seen.Add(parent.Pid))
        {
            current = parent;
        }
        return current.Pid;
    }

    public static bool IsBrowser(string processName)
    {
        string name = processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? processName[..^4]
            : processName;
        return BrowserNames.Contains(name, StringComparer.OrdinalIgnoreCase);
    }
}
