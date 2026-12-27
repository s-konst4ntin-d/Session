using System.Buffers.Binary;

namespace Session.Client.Core.Audio;

/// <summary>
/// Потоковая запись WAV (PCM16). Заголовок пишется сразу и обновляется в <see cref="Flush"/>
/// и <see cref="Complete"/>, поэтому даже прерванная запись остаётся читаемой.
/// </summary>
public sealed class WavWriter : IDisposable
{
    public const int HeaderSize = 44;

    private readonly Stream _stream;
    private readonly int _sampleRate;
    private readonly int _channels;
    private readonly bool _leaveOpen;
    private long _dataBytes;
    private bool _completed;

    public WavWriter(Stream stream, int sampleRate = 16000, int channels = 1, bool leaveOpen = false)
    {
        if (!stream.CanSeek || !stream.CanWrite)
            throw new ArgumentException("Поток должен поддерживать запись и позиционирование", nameof(stream));
        _stream = stream;
        _sampleRate = sampleRate;
        _channels = channels;
        _leaveOpen = leaveOpen;
        WriteHeaderAtStart();
    }

    public long SamplesWritten => _dataBytes / (2L * _channels);

    public void Write(ReadOnlySpan<short> samples)
    {
        ObjectDisposedException.ThrowIf(_completed, this);
        if (samples.IsEmpty) return;
        long newTotal = _dataBytes + (long)samples.Length * 2;
        if (newTotal > uint.MaxValue - 36)
            throw new InvalidOperationException("Превышен максимальный размер WAV (4 ГБ)");

        var bytes = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2), samples[i]);
        _stream.Write(bytes);
        _dataBytes = newTotal;
    }

    /// <summary>Обновляет размеры в заголовке и сбрасывает буферы на диск.</summary>
    public void Flush()
    {
        ObjectDisposedException.ThrowIf(_completed, this);
        long pos = _stream.Position;
        WriteHeaderAtStart();
        _stream.Position = pos;
        _stream.Flush();
    }

    /// <summary>Финализирует файл. Повторный вызов безопасен.</summary>
    public void Complete()
    {
        if (_completed) return;
        Flush();
        _completed = true;
        if (!_leaveOpen) _stream.Dispose();
    }

    public void Dispose() => Complete();

    private void WriteHeaderAtStart()
    {
        Span<byte> header = stackalloc byte[HeaderSize];
        WriteHeader(header, _sampleRate, _channels, _dataBytes);
        _stream.Position = 0;
        _stream.Write(header);
    }

    /// <summary>Формирует 44-байтный заголовок WAV PCM16.</summary>
    public static void WriteHeader(Span<byte> header, int sampleRate, int channels, long dataBytes)
    {
        if (header.Length < HeaderSize) throw new ArgumentException("Нужно минимум 44 байта", nameof(header));
        int blockAlign = channels * 2;
        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], (uint)(36 + dataBytes));
        "WAVE"u8.CopyTo(header[8..]);
        "fmt "u8.CopyTo(header[12..]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(header[20..], 1);                       // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(header[22..], (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(header[24..], (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(header[28..], (uint)(sampleRate * blockAlign));
        BinaryPrimitives.WriteUInt16LittleEndian(header[32..], (ushort)blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(header[34..], 16);                      // бит на отсчёт
        "data"u8.CopyTo(header[36..]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[40..], (uint)dataBytes);
    }
}
