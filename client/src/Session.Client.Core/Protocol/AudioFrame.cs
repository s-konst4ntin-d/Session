using System.Buffers.Binary;

namespace Session.Client.Core.Protocol;

/// <summary>Источник звука: «Вы» (микрофон) или «Собеседник» (звук процесса звонка).</summary>
public enum AudioChannel : byte
{
    Mic = 0,
    Remote = 1,
}

/// <summary>Один аудиокадр протокола: заголовок + PCM16 mono 16 кГц (20–40 мс).</summary>
/// <param name="Seq">Номер внутри канала (uint32, переполнение по модулю 2^32).</param>
/// <param name="CaptureTimeUs">Время первого сэмпла, мкс от начала сессии.</param>
/// <param name="Resync">Бит RESYNC: разрешён разрыв времени с предыдущим кадром.</param>
public sealed record AudioFrame(AudioChannel Channel, uint Seq, ulong CaptureTimeUs, bool Resync, byte[] Pcm)
{
    public int DurationMs => Pcm.Length / AudioFrameCodec.BytesPerMs;
}

/// <summary>Бинарная упаковка кадра: <c>&lt;BBBBIQ</c> (16 байт, little-endian) + PCM.</summary>
public static class AudioFrameCodec
{
    public const int HeaderSize = 16;
    public const byte Version = 1;
    public const byte ResyncFlag = 1;
    public const int SampleRate = 16_000;
    public const int BytesPerMs = SampleRate * 2 / 1000;      // 32
    public const int MinPcmBytes = 20 * BytesPerMs;           // 640
    public const int MaxPcmBytes = 40 * BytesPerMs;           // 1280
    public const int MaxMessageSize = HeaderSize + MaxPcmBytes;

    public static int PackedSize(AudioFrame frame) => HeaderSize + frame.Pcm.Length;

    public static byte[] Pack(AudioFrame frame)
    {
        var buffer = new byte[PackedSize(frame)];
        Pack(frame, buffer);
        return buffer;
    }

    /// <summary>Записывает кадр в <paramref name="destination"/>; возвращает число записанных байт.</summary>
    public static int Pack(AudioFrame frame, Span<byte> destination)
    {
        ValidatePcmLength(frame.Pcm.Length);
        int total = HeaderSize + frame.Pcm.Length;
        if (destination.Length < total)
            throw new ArgumentException("Буфер меньше размера кадра", nameof(destination));

        destination[0] = Version;
        destination[1] = (byte)frame.Channel;
        destination[2] = frame.Resync ? ResyncFlag : (byte)0;
        destination[3] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(destination[4..], frame.Seq);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[8..], frame.CaptureTimeUs);
        frame.Pcm.CopyTo(destination[HeaderSize..]);
        return total;
    }

    /// <summary>Строгий разбор: версия 1, source 0/1, flags только бит 0, reserved 0, PCM чётный 640–1280 байт.</summary>
    public static AudioFrame Unpack(ReadOnlySpan<byte> message)
    {
        if (message.Length < HeaderSize)
            throw new ProtocolException("Кадр короче заголовка");
        if (message[0] != Version)
            throw new ProtocolException($"Неподдерживаемая версия кадра: {message[0]}");
        if (message[1] > 1)
            throw new ProtocolException($"Неизвестный source: {message[1]}");
        if ((message[2] & ~ResyncFlag) != 0)
            throw new ProtocolException("Неизвестные биты flags");
        if (message[3] != 0)
            throw new ProtocolException("reserved должен быть 0");

        int pcmLength = message.Length - HeaderSize;
        if (pcmLength % 2 != 0 || pcmLength < MinPcmBytes || pcmLength > MaxPcmBytes)
            throw new ProtocolException($"Недопустимый размер PCM: {pcmLength}");

        return new AudioFrame(
            (AudioChannel)message[1],
            BinaryPrimitives.ReadUInt32LittleEndian(message[4..]),
            BinaryPrimitives.ReadUInt64LittleEndian(message[8..]),
            (message[2] & ResyncFlag) != 0,
            message[HeaderSize..].ToArray());
    }

    private static void ValidatePcmLength(int length)
    {
        if (length % 2 != 0 || length < MinPcmBytes || length > MaxPcmBytes)
            throw new ArgumentException($"Размер PCM должен быть чётным в диапазоне {MinPcmBytes}–{MaxPcmBytes} байт, получено {length}");
    }
}
