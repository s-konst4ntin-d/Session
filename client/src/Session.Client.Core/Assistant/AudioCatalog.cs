using Session.Client.Core.Abstractions;

namespace Session.Client.Core.Assistant;

public sealed record MicrophoneChoice(string Id, string Name, bool IsDefault);

/// <summary>Процесс с аудиосессиями (корень дерева, которое захватывается целиком).</summary>
public sealed record CallProcess(int Pid, string Name, string WindowTitle, bool IsActive, bool IsBrowser);

/// <summary>
/// Перечисление устройств и процессов. Вызовы блокирующие (COM): из UI вызывать через Task.Run.
/// Реализация — в Session.Client.Windows.
/// </summary>
public interface IAudioCatalog
{
    IReadOnlyList<MicrophoneChoice> ListMicrophones();

    IReadOnlyList<CallProcess> ListProcesses();
}

/// <summary>
/// Создаёт источники звука. Создание может быть медленным: контроллер вызывает его вне UI-потока.
/// Ошибки — исключения с понятным пользователю текстом (<see cref="Exception.Message"/>).
/// </summary>
public interface IAudioSourceFactory
{
    /// <param name="deviceId">null — устройство связи по умолчанию.</param>
    IAudioSource CreateMicrophone(string? deviceId);

    IAudioSource CreateRemote(int processId);
}
