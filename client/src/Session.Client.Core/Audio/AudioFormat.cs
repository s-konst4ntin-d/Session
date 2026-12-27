namespace Session.Client.Core.Audio;

/// <summary>Кодирование отсчётов во входном потоке (little-endian, interleaved).</summary>
public enum SampleEncoding
{
    Float32,
    Pcm16,
    Pcm24,
    Pcm32,
}

/// <summary>Формат входного аудиопотока от адаптера захвата.</summary>
public readonly record struct AudioFormat(int SampleRate, int Channels, SampleEncoding Encoding)
{
    public int BytesPerSample => Encoding switch
    {
        SampleEncoding.Float32 => 4,
        SampleEncoding.Pcm16 => 2,
        SampleEncoding.Pcm24 => 3,
        SampleEncoding.Pcm32 => 4,
        _ => throw new InvalidOperationException($"Неизвестное кодирование: {Encoding}"),
    };

    public int BlockAlign => BytesPerSample * Channels;

    public override string ToString() => $"{SampleRate} Гц, {Channels} кан., {Encoding}";
}
