using System.Buffers.Binary;

namespace Session.Client.Core.Audio;

/// <summary>
/// Потоковое преобразование в 16 кГц mono PCM16: микширование каналов (среднее) и
/// ресемплинг оконным sinc-фильтром (срез ниже частоты Найквиста выхода, чтобы не было алиасинга).
/// Позиции выходных отсчётов считаются от начала потока, поэтому результат не зависит от разбиения на порции.
/// </summary>
public sealed class StreamResampler
{
    public const int OutputSampleRate = 16000;

    private const int ZeroCrossings = 8;        // боковых лепестков sinc с каждой стороны
    private const double CutoffFactor = 0.92;   // доля от частоты Найквиста выхода
    private const int TableResolution = 256;    // шагов таблицы на один входной отсчёт

    private readonly AudioFormat _format;
    private readonly bool _passthrough;
    private readonly double _ratio;             // входных отсчётов на один выходной
    private readonly double _halfWidth;         // полуширина ядра в входных отсчётах
    private readonly float[] _kernel = [];

    private float[] _buf = new float[4096];     // моно-отсчёты входа
    private int _count;
    private long _bufStart;                     // абсолютный индекс _buf[0]
    private long _totalIn;                      // всего моно-отсчётов (включая добавленные нули)
    private long _nextOut;                      // индекс следующего выходного отсчёта
    private readonly byte[] _carry;             // неполный кадр на стыке порций
    private int _carryLen;

    public StreamResampler(AudioFormat input)
    {
        if (input.SampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(input), "Частота должна быть положительной");
        if (input.Channels <= 0) throw new ArgumentOutOfRangeException(nameof(input), "Число каналов должно быть положительным");

        _format = input;
        _carry = new byte[input.BlockAlign];
        _passthrough = input.SampleRate == OutputSampleRate;
        _ratio = (double)input.SampleRate / OutputSampleRate;
        if (_passthrough) return;

        double scale = Math.Min(1.0, (double)OutputSampleRate / input.SampleRate) * CutoffFactor;
        _halfWidth = ZeroCrossings / scale;
        _kernel = new float[(int)Math.Ceiling(_halfWidth * TableResolution) + 2];
        for (int i = 0; i < _kernel.Length; i++)
        {
            double x = (double)i / TableResolution;
            if (x >= _halfWidth) { _kernel[i] = 0; continue; }
            double sx = Math.PI * scale * x;
            double sinc = x == 0 ? 1.0 : Math.Sin(sx) / sx;
            double hann = 0.5 * (1.0 + Math.Cos(Math.PI * x / _halfWidth));
            _kernel[i] = (float)(scale * sinc * hann);
        }
    }

    /// <summary>Обрабатывает порцию входных байт, возвращает готовые выходные отсчёты.</summary>
    public short[] Process(ReadOnlySpan<byte> input)
    {
        AppendMono(input);
        return Generate(limit: null);
    }

    /// <summary>Дописывает «хвост» фильтра. После вызова ресемплер больше использовать нельзя.</summary>
    public short[] Flush()
    {
        if (_passthrough) return [];
        long real = _totalIn;
        int pad = (int)Math.Ceiling(_halfWidth) + 2;
        EnsureCapacity(pad);
        for (int i = 0; i < pad; i++) _buf[_count++] = 0f;
        _totalIn += pad;
        return Generate(limit: real);
    }

    /// <summary>Преобразует весь буфер целиком (удобно для тестов и коротких записей).</summary>
    public static short[] ResampleAll(ReadOnlySpan<byte> input, AudioFormat format)
    {
        var r = new StreamResampler(format);
        var head = r.Process(input);
        var tail = r.Flush();
        var all = new short[head.Length + tail.Length];
        head.CopyTo(all, 0);
        tail.CopyTo(all, head.Length);
        return all;
    }

    private void AppendMono(ReadOnlySpan<byte> input)
    {
        int frame = _format.BlockAlign;
        if (_carryLen > 0)
        {
            int take = Math.Min(frame - _carryLen, input.Length);
            input[..take].CopyTo(_carry.AsSpan(_carryLen));
            _carryLen += take;
            input = input[take..];
            if (_carryLen < frame) return;
            PushFrame(_carry);
            _carryLen = 0;
        }

        int whole = input.Length / frame * frame;
        EnsureCapacity(whole / frame);
        for (int o = 0; o < whole; o += frame) PushFrame(input.Slice(o, frame));

        var rest = input[whole..];
        rest.CopyTo(_carry);
        _carryLen = rest.Length;
    }

    private void PushFrame(ReadOnlySpan<byte> frame)
    {
        EnsureCapacity(1);
        int bps = _format.BytesPerSample;
        float sum = 0f;
        for (int c = 0; c < _format.Channels; c++)
            sum += ReadSample(frame.Slice(c * bps, bps));
        _buf[_count++] = sum / _format.Channels;
        _totalIn++;
    }

    private float ReadSample(ReadOnlySpan<byte> s)
    {
        switch (_format.Encoding)
        {
            case SampleEncoding.Float32:
                float f = BinaryPrimitives.ReadSingleLittleEndian(s);
                return float.IsFinite(f) ? f : 0f;
            case SampleEncoding.Pcm16:
                return BinaryPrimitives.ReadInt16LittleEndian(s) / 32768f;
            case SampleEncoding.Pcm24:
                int v = ((sbyte)s[2] << 16) | (s[1] << 8) | s[0];
                return v / 8388608f;
            default:
                return BinaryPrimitives.ReadInt32LittleEndian(s) / 2147483648f;
        }
    }

    private void EnsureCapacity(int extra)
    {
        if (_count + extra > _buf.Length)
            Array.Resize(ref _buf, Math.Max(_buf.Length * 2, _count + extra));
    }

    private short[] Generate(long? limit)
    {
        if (_passthrough)
        {
            var direct = new short[_count];
            for (int i = 0; i < _count; i++) direct[i] = ToInt16(_buf[i]);
            _bufStart += _count;
            _count = 0;
            return direct;
        }

        var output = new List<short>((int)(_count / _ratio) + 2);
        while (true)
        {
            double p = _nextOut * _ratio;
            if (limit is long l && p >= l) break;
            if ((long)Math.Floor(p + _halfWidth) >= _totalIn) break;
            output.Add(ToInt16(Interpolate(p)));
            _nextOut++;
        }

        long keep = Math.Max(0, (long)Math.Ceiling(_nextOut * _ratio - _halfWidth));
        int drop = (int)Math.Min(keep - _bufStart, _count);
        if (drop > 0)
        {
            Array.Copy(_buf, drop, _buf, 0, _count - drop);
            _count -= drop;
            _bufStart += drop;
        }
        return output.ToArray();
    }

    private float Interpolate(double p)
    {
        long lo = (long)Math.Ceiling(p - _halfWidth);
        long hi = (long)Math.Floor(p + _halfWidth);
        double acc = 0, wsum = 0;
        for (long n = lo; n <= hi; n++)
        {
            double w = Kernel(Math.Abs(p - n));
            wsum += w;
            if (n >= 0) acc += w * _buf[(int)(n - _bufStart)];   // до начала потока — нули
        }
        return wsum > 1e-9 ? (float)(acc / wsum) : 0f;
    }

    private double Kernel(double x)
    {
        double idx = x * TableResolution;
        int i = (int)idx;
        double frac = idx - i;
        return _kernel[i] + (_kernel[i + 1] - _kernel[i]) * frac;
    }

    private static short ToInt16(float v)
    {
        double scaled = Math.Round(v * 32768.0);
        if (scaled > short.MaxValue) return short.MaxValue;
        if (scaled < short.MinValue) return short.MinValue;
        return (short)scaled;
    }
}
