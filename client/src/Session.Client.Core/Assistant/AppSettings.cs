using System.Text.Json;
using System.Text.Json.Serialization;
using Session.Client.Core.Voice;

namespace Session.Client.Core.Assistant;

/// <summary>
/// Настройки приложения. Секретов здесь нет (токен — отдельно, через DPAPI); аудио и текст разговора
/// сюда не попадают. Хранятся в JSON-файле пользователя.
/// </summary>
public sealed record AppSettings
{
    public string ServerAddress { get; init; } = "";

    /// <summary>Идентификатор микрофона; null — устройство связи по умолчанию.</summary>
    public string? MicrophoneId { get; init; }

    /// <summary>Имя процесса звонка (например, «Telegram», «chrome»). PID при каждом запуске определяется заново.</summary>
    public string? CallProcessName { get; init; }

    public double? PanelLeft { get; init; }

    public double? PanelTop { get; init; }

    /// <summary>Ширина окна «Разговор»; null — по умолчанию.</summary>
    public double? PanelWidth { get; init; }

    /// <summary>Высота окна: задана, только если пользователь растянул окно по вертикали (иначе высота по содержимому).</summary>
    public double? PanelHeight { get; init; }

    // Выводы этапа 2. Файл без этих полей (настройки версии этапа 1) даёт значения по умолчанию.
    public bool ShortText { get; init; } = true;

    public bool Details { get; init; }

    public bool AutoAnswer { get; init; } = true;

    // Озвучивание (этап 3). По умолчанию выключено; голос — первый русский, скорость +1, устройство вывода — связи по умолчанию.
    public bool Voice { get; init; }

    /// <summary>Имя установленного голоса; null — первый русский.</summary>
    public string? VoiceName { get; init; }

    /// <summary>Скорость речи (шаги SAPI): от <see cref="VoicePreferences.MinRate"/> до <see cref="VoicePreferences.MaxRate"/>.</summary>
    public int VoiceRate { get; init; } = VoicePreferences.DefaultRate;

    /// <summary>Идентификатор устройства вывода; null — устройство связи по умолчанию.</summary>
    public string? VoiceDeviceId { get; init; }

    /// <summary>Выводы в виде допустимого набора (выключить все три нельзя, даже правкой файла).</summary>
    [JsonIgnore]
    public OutputSettings Outputs => new OutputSettings(ShortText, Details, AutoAnswer, Voice).Normalize();

    /// <summary>Голос, скорость и устройство вывода (скорость приведена к допустимому диапазону).</summary>
    [JsonIgnore]
    public VoicePreferences VoicePrefs => new VoicePreferences(VoiceName, VoiceRate, VoiceDeviceId).Normalize();
}

/// <summary>JSON-файл настроек. Повреждённый или отсутствующий файл даёт настройки по умолчанию.</summary>
public sealed class JsonSettingsStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    private readonly string _path;

    public JsonSettingsStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
    }

    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(_path)) return new AppSettings();
            using var stream = File.OpenRead(_path);
            return JsonSerializer.Deserialize<AppSettings>(stream, Options) ?? new AppSettings();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new AppSettings();
        }
    }

    /// <summary>Атомарная запись: во временный файл, затем замена.</summary>
    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        string? directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        string temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, Options));
        File.Move(temp, _path, overwrite: true);
    }
}
