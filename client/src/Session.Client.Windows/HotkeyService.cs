using System.Runtime.InteropServices;
using Session.Client.Core.Abstractions;

namespace Session.Client.Windows;

/// <summary>
/// Глобальная горячая клавиша через <c>RegisterHotKey</c>. Окна нет: комбинация привязывается к потоку
/// с собственным циклом сообщений (hWnd = NULL), <c>WM_HOTKEY</c> приходит в очередь этого потока.
/// <see cref="Pressed"/> вызывается из этого фонового потока — обработчик не должен блокироваться
/// (UI переходит в свой поток через Dispatcher).
/// </summary>
public sealed class HotkeyService : IHotkeyService
{
    private const int HotkeyId = 0x5E55;               // произвольный идентификатор в пределах потока
    private const uint ModNoRepeat = 0x4000;
    private const uint WmHotkey = 0x0312;
    private const uint WmQuit = 0x0012;
    private const uint WmUser = 0x0400;
    private const uint PmNoRemove = 0;
    private const int ErrorHotkeyAlreadyRegistered = 1409;
    private static readonly TimeSpan ThreadWait = TimeSpan.FromSeconds(5);

    private readonly object _gate = new();
    private Thread? _thread;
    private uint _threadId;

    public event Action? Pressed;

    public bool TryRegister(HotkeyGesture gesture, out string? error)
    {
        Unregister();

        uint modifiers = ModNoRepeat;
        if (gesture.Modifiers.HasFlag(HotkeyModifiers.Alt)) modifiers |= 0x1;
        if (gesture.Modifiers.HasFlag(HotkeyModifiers.Control)) modifiers |= 0x2;
        if (gesture.Modifiers.HasFlag(HotkeyModifiers.Shift)) modifiers |= 0x4;
        if (gesture.Modifiers.HasFlag(HotkeyModifiers.Win)) modifiers |= 0x8;

        var attempt = new Attempt();
        var thread = new Thread(() => MessageLoop(attempt, modifiers, (uint)gesture.VirtualKey))
        {
            IsBackground = true,
            Name = "Hotkey",
        };
        thread.Start();

        // Не Dispose: поток может вызвать Set уже после тайм-аута ожидания.
        if (!attempt.Ready.Wait(ThreadWait))
        {
            // Поток не отозвался вовремя: пометить попытку брошенной и остановить цикл сообщений, когда поток дойдёт до него.
            uint abandonedThreadId;
            lock (attempt)
            {
                attempt.Abandoned = true;
                abandonedThreadId = attempt.ThreadId;
            }
            if (abandonedThreadId != 0) PostThreadMessage(abandonedThreadId, WmQuit, UIntPtr.Zero, IntPtr.Zero);
            error = "Не удалось зарегистрировать горячую клавишу: Windows не ответила вовремя.";
            return false;
        }

        if (!attempt.Registered)
        {
            thread.Join(ThreadWait);
            error = attempt.Error == ErrorHotkeyAlreadyRegistered
                ? $"Сочетание {Describe(gesture)} уже занято другим приложением. Закройте его или освободите сочетание; запрос ответа остаётся доступен кнопкой на панели."
                : $"Не удалось зарегистрировать сочетание {Describe(gesture)} (код Windows {attempt.Error}).";
            return false;
        }

        lock (_gate)
        {
            _thread = thread;
            _threadId = attempt.ThreadId;
        }
        error = null;
        return true;
    }

    /// <summary>Состояние одной попытки регистрации; поля, помеченные lock, читаются и пишутся под <c>lock (attempt)</c>.</summary>
    private sealed class Attempt
    {
        public readonly ManualResetEventSlim Ready = new(false);
        public uint ThreadId;           // lock
        public bool Abandoned;          // lock
        public bool Registered;         // пишется до Ready.Set()
        public int Error;               // пишется до Ready.Set()
    }

    private void MessageLoop(Attempt attempt, uint modifiers, uint virtualKey)
    {
        PeekMessage(out _, IntPtr.Zero, WmUser, WmUser, PmNoRemove);         // создаёт очередь сообщений потока
        lock (attempt) attempt.ThreadId = GetCurrentThreadId();               // с этого момента поток доступен для WM_QUIT

        bool registered = RegisterHotKey(IntPtr.Zero, HotkeyId, modifiers, virtualKey);
        attempt.Registered = registered;
        attempt.Error = registered ? 0 : Marshal.GetLastWin32Error();
        attempt.Ready.Set();
        if (!registered) return;

        try
        {
            bool abandoned;
            lock (attempt) abandoned = attempt.Abandoned;
            // Брошенная попытка (владелец не дождался) не должна оставлять клавишу занятой и поток живым.
            // Если Abandoned выставят позже этой проверки, владелец сам отправит WM_QUIT (ThreadId уже задан).
            while (!abandoned && GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.Message == WmHotkey && (int)msg.WParam == HotkeyId)
                {
                    try { Pressed?.Invoke(); }
                    catch (Exception) { /* сбой обработчика не должен убивать цикл сообщений */ }
                }
            }
        }
        finally
        {
            UnregisterHotKey(IntPtr.Zero, HotkeyId);
        }
    }

    public void Unregister()
    {
        Thread? thread;
        uint threadId;
        lock (_gate)
        {
            thread = _thread;
            threadId = _threadId;
            _thread = null;
            _threadId = 0;
        }
        if (thread is null) return;

        PostThreadMessage(threadId, WmQuit, UIntPtr.Zero, IntPtr.Zero);
        thread.Join(ThreadWait);
    }

    public void Dispose() => Unregister();

    public static string Describe(HotkeyGesture gesture)
    {
        var parts = new List<string>();
        if (gesture.Modifiers.HasFlag(HotkeyModifiers.Control)) parts.Add("Ctrl");
        if (gesture.Modifiers.HasFlag(HotkeyModifiers.Alt)) parts.Add("Alt");
        if (gesture.Modifiers.HasFlag(HotkeyModifiers.Shift)) parts.Add("Shift");
        if (gesture.Modifiers.HasFlag(HotkeyModifiers.Win)) parts.Add("Win");
        parts.Add(gesture.VirtualKey switch
        {
            HotkeyGesture.VkSpace => "Space",
            >= 0x30 and <= 0x5A => ((char)gesture.VirtualKey).ToString(),
            _ => $"VK_{gesture.VirtualKey:X2}",
        });
        return string.Join("+", parts);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr Hwnd;
        public uint Message;
        public UIntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int PtX;
        public int PtY;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out Msg msg, IntPtr hWnd, uint filterMin, uint filterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessage(out Msg msg, IntPtr hWnd, uint filterMin, uint filterMax, uint removeMsg);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessage(uint threadId, uint msg, UIntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
