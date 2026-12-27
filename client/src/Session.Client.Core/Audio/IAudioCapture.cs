namespace Session.Client.Core.Audio;

/// <summary>
/// Источник аудио (микрофон или звук процесса). Реализации живут в Windows-проекте.
/// </summary>
public interface IAudioCapture : IDisposable
{
    /// <summary>Формат данных в <see cref="DataAvailable"/>; известен сразу после создания.</summary>
    AudioFormat Format { get; }

    /// <summary>
    /// Новая порция данных в <see cref="Format"/>. Вызывается из потока захвата;
    /// буфер действителен только на время вызова.
    /// </summary>
    event Action<ReadOnlyMemory<byte>>? DataAvailable;

    /// <summary>Захват остановлен: null — штатно, иначе причина ошибки.</summary>
    event Action<Exception?>? Stopped;

    /// <summary>Запускает захват; завершается, когда захват реально пошёл, или падает с понятной ошибкой.</summary>
    Task StartAsync(CancellationToken cancellationToken = default);

    void Stop();
}
