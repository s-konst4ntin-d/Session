using Session.Client.Core.Audio;
using Session.Client.Core.Protocol;

namespace Session.Client.Core.Abstractions;

/// <summary>
/// Источник звука для сессии: микрофон («Вы») или звук процесса звонка («Собеседник»).
/// Реализации — тонкие адаптеры WASAPI в Session.Client.Windows. Отдаёт данные в собственном формате,
/// приведение к 16 кГц mono PCM16 и кадрирование выполняет Core.
/// </summary>
public interface IAudioSource : IAudioCapture
{
    /// <summary>В какой канал протокола попадает звук этого источника.</summary>
    AudioChannel Channel { get; }
}
