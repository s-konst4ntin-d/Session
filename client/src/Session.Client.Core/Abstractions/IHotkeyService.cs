namespace Session.Client.Core.Abstractions;

[Flags]
public enum HotkeyModifiers
{
    None = 0,
    Alt = 1,
    Control = 2,
    Shift = 4,
    Win = 8,
}

/// <summary>Комбинация клавиш: модификаторы + код виртуальной клавиши Windows (VK_*).</summary>
public readonly record struct HotkeyGesture(HotkeyModifiers Modifiers, int VirtualKey)
{
    public const int VkSpace = 0x20;

    /// <summary>Горячая клавиша запроса ответа по умолчанию (PLAN.md): Ctrl+Alt+Space.</summary>
    public static HotkeyGesture CtrlAltSpace => new(HotkeyModifiers.Control | HotkeyModifiers.Alt, VkSpace);
}

/// <summary>Глобальная горячая клавиша. Реализация — RegisterHotKey в Windows-проекте.</summary>
public interface IHotkeyService : IDisposable
{
    /// <summary>Комбинация нажата. Может вызываться из потока UI.</summary>
    event Action? Pressed;

    /// <summary>
    /// Регистрирует комбинацию. Возвращает false и понятное сообщение, если она занята или недоступна;
    /// исключений для этого случая нет.
    /// </summary>
    bool TryRegister(HotkeyGesture gesture, out string? error);

    void Unregister();
}
