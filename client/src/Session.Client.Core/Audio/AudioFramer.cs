using System.Buffers.Binary;
using Session.Client.Core.Protocol;

namespace Session.Client.Core.Audio;

/// <summary>
/// Кадрировщик одного канала: поток PCM16 16 кГц mono → кадры 20/40 мс с <c>seq</c> и временем захвата
/// первого сэмпла (мкс по общей часам сессии).
/// <para>
/// Время кадра считается от якоря (время прихода первого блока минус его длительность) по числу сэмплов,
/// поэтому соседние кадры различаются ровно на длительность PCM. Если данных нет дольше порога
/// (process loopback не присылает пакеты при тишине), недостающее время заполняется тишиной —
/// серверному VAD нужна тишина, чтобы закрыть фразу. Слишком большой разрыв (&gt; <see cref="MaxFillUs"/>)
/// не заполняется: время переякоряется, следующий кадр помечается RESYNC.
/// </para>
/// <para><see cref="Push"/>, <see cref="Tick"/> и <see cref="Resync"/> потокобезопасны. Обратный вызов
/// кадра выполняется под блокировкой (чтобы seq шёл по порядку) и не должен блокироваться
/// и обращаться к кадровщику.</para>
/// </summary>
public sealed class AudioFramer
{
    public const int SampleRate = AudioFrameCodec.SampleRate;
    public const long DefaultSilenceThresholdUs = 200_000;
    public const long MaxFillUs = 5_000_000;

    private readonly object _gate = new();
    private readonly AudioChannel _channel;
    private readonly int _frameSamples;
    private readonly Action<AudioFrame> _onFrame;
    private readonly long _silenceThresholdUs;
    private readonly short[] _pending;
    private int _pendingCount;
    private uint _nextSeq;
    private bool _anchored;
    private long _baseUs;
    private long _samplesSinceBase;   // всего сэмплов от якоря, включая неполный кадр
    private bool _resyncNext;

    public AudioFramer(
        AudioChannel channel,
        int frameMs,
        Action<AudioFrame> onFrame,
        long silenceThresholdUs = DefaultSilenceThresholdUs,
        uint firstSeq = 0)
    {
        if (frameMs is not (20 or 40))
            throw new ArgumentOutOfRangeException(nameof(frameMs), "Длительность кадра: 20 или 40 мс");
        _channel = channel;
        _frameSamples = frameMs * SampleRate / 1000;
        _pending = new short[_frameSamples];
        _onFrame = onFrame;
        _silenceThresholdUs = silenceThresholdUs;
        _nextSeq = firstSeq;
    }

    /// <summary>Номер, который получит следующий кадр.</summary>
    public uint NextSeq
    {
        get { lock (_gate) return _nextSeq; }
    }

    /// <summary>Принимает 16 кГц mono PCM16, полученный в момент <paramref name="arrivalUs"/> (конец блока).</summary>
    public void Push(ReadOnlySpan<short> samples, long arrivalUs)
    {
        if (samples.IsEmpty) return;
        lock (_gate)
        {
            long chunkStartUs = arrivalUs - SamplesToUs(samples.Length);
            if (!_anchored) Anchor(chunkStartUs);
            else FillTo(chunkStartUs);
            Append(samples);
        }
    }

    /// <summary>Вызывается периодически: если данных нет дольше порога, дописывает тишину до <paramref name="nowUs"/>.</summary>
    public void Tick(long nowUs)
    {
        lock (_gate)
        {
            if (_anchored) FillTo(nowUs);
        }
    }

    /// <summary>
    /// После паузы: отбрасывает неполный кадр и переякоряет время; seq продолжается,
    /// первый следующий кадр получит RESYNC.
    /// </summary>
    public void Resync()
    {
        lock (_gate)
        {
            _pendingCount = 0;
            _anchored = false;
            _resyncNext = true;
        }
    }

    private static long SamplesToUs(long samples) => samples * 125 / 2;   // 62,5 мкс на сэмпл

    private void Anchor(long startUs)
    {
        _baseUs = Math.Max(0, startUs);
        _samplesSinceBase = 0;
        _anchored = true;
    }

    private void FillTo(long timeUs)
    {
        long expectedEndUs = _baseUs + SamplesToUs(_samplesSinceBase);
        long deficitUs = timeUs - expectedEndUs;
        if (deficitUs < _silenceThresholdUs) return;

        if (deficitUs > MaxFillUs)
        {
            // Такой разрыв тишиной не закрываем: новая точка отсчёта и RESYNC.
            _pendingCount = 0;
            _resyncNext = true;
            Anchor(timeUs);
            return;
        }

        long samples = deficitUs * SampleRate / 1_000_000;
        Span<short> zeros = stackalloc short[SampleRate / 10];
        while (samples > 0)
        {
            int n = (int)Math.Min(samples, zeros.Length);
            Append(zeros[..n]);
            samples -= n;
        }
    }

    private void Append(ReadOnlySpan<short> samples)
    {
        while (!samples.IsEmpty)
        {
            int take = Math.Min(_frameSamples - _pendingCount, samples.Length);
            samples[..take].CopyTo(_pending.AsSpan(_pendingCount));
            _pendingCount += take;
            _samplesSinceBase += take;
            samples = samples[take..];
            if (_pendingCount == _frameSamples) EmitFrame();
        }
    }

    private void EmitFrame()
    {
        var pcm = new byte[_frameSamples * 2];
        for (int i = 0; i < _frameSamples; i++)
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), _pending[i]);

        long frameStartSample = _samplesSinceBase - _frameSamples;
        ulong captureUs = (ulong)(_baseUs + SamplesToUs(frameStartSample));
        var frame = new AudioFrame(_channel, _nextSeq, captureUs, _resyncNext, pcm);
        unchecked { _nextSeq++; }   // переполнение uint32 → 0 штатно
        _resyncNext = false;
        _pendingCount = 0;
        _onFrame(frame);
    }
}
