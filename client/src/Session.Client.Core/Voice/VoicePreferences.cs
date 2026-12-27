namespace Session.Client.Core.Voice;

/// <summary>Как озвучивать: голос, скорость, устройство вывода. Хранится в настройках (без секретов).</summary>
/// <param name="VoiceName">Имя установленного голоса; null — первый русский.</param>
/// <param name="Rate">Скорость речи в шагах SAPI (0 — обычная).</param>
/// <param name="DeviceId">Идентификатор устройства вывода; null — устройство связи по умолчанию (обычно наушники).</param>
public sealed record VoicePreferences(string? VoiceName, int Rate, string? DeviceId)
{
    public const int MinRate = -2;
    public const int MaxRate = 4;
    public const int DefaultRate = 1;

    public static VoicePreferences Default { get; } = new(null, DefaultRate, null);

    public static int ClampRate(int rate) => Math.Clamp(rate, MinRate, MaxRate);

    /// <summary>Скорость приводится к допустимому диапазону (файл настроек могли править вручную).</summary>
    public VoicePreferences Normalize() => this with { Rate = ClampRate(Rate) };
}
