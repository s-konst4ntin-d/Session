using System.Buffers.Binary;
using Session.Client.Core.Audio;

namespace WsSmoke;

/// <summary>Минимальный разбор WAV PCM16 (любая частота и число каналов).</summary>
internal static class WavFile
{
    public static (AudioFormat Format, byte[] Data) Read(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        if (bytes.Length < 12 || !bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !bytes.AsSpan(8, 4).SequenceEqual("WAVE"u8))
            throw new InvalidDataException("Это не WAV (RIFF/WAVE)");

        int channels = 0, sampleRate = 0, bits = 0, tag = 0;
        int pos = 12;
        while (pos + 8 <= bytes.Length)
        {
            var id = bytes.AsSpan(pos, 4);
            int size = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(pos + 4)), (uint)(bytes.Length - pos - 8));
            int body = pos + 8;

            if (id.SequenceEqual("fmt "u8))
            {
                tag = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(body));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(body + 2));
                sampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(body + 4));
                bits = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(body + 14));
            }
            else if (id.SequenceEqual("data"u8))
            {
                if (tag != 1 || bits != 16)
                    throw new InvalidDataException($"Нужен WAV PCM16 (формат {tag}, {bits} бит)");
                return (new AudioFormat(sampleRate, channels, SampleEncoding.Pcm16), bytes.AsSpan(body, size).ToArray());
            }
            pos = body + size + (size & 1);
        }
        throw new InvalidDataException("В WAV нет блока data");
    }
}
