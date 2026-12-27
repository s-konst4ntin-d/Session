using System.Diagnostics;
using Session.Client.Core.Abstractions;
using Session.Client.Core.Audio;
using Session.Client.Core.Protocol;

namespace WsSmoke;

/// <summary>
/// «Захват» из WAV-файла: отдаёт данные блоками по 20 мс в темпе реального времени (с коэффициентом
/// <c>speed</c>), затем тишину в конце, чтобы VAD сервера закрыл фразу, и сообщает <see cref="Stopped"/>.
/// </summary>
internal sealed class WavSource : IAudioSource
{
    private const int BlockMs = 20;

    private readonly byte[] _data;
    private readonly double _speed;
    private readonly int _tailMs;
    private CancellationTokenSource? _cts;
    private Task? _task;

    public WavSource(AudioChannel channel, AudioFormat format, byte[] data, double speed, int tailMs)
    {
        Channel = channel;
        Format = format;
        _data = data;
        _speed = speed;
        _tailMs = tailMs;
    }

    public AudioChannel Channel { get; }

    public AudioFormat Format { get; }

    public event Action<ReadOnlyMemory<byte>>? DataAvailable;

    public event Action<Exception?>? Stopped;

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _task = Task.Run(() => FeedAsync(_cts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public void Stop() => _cts?.Cancel();

    public void Dispose()
    {
        Stop();
        _cts?.Dispose();
    }

    private async Task FeedAsync(CancellationToken ct)
    {
        try
        {
            int blockBytes = Format.SampleRate * BlockMs / 1000 * Format.BlockAlign;
            int tailBlocks = _tailMs / BlockMs;
            int dataBlocks = (_data.Length + blockBytes - 1) / blockBytes;
            var silence = new byte[blockBytes];
            var clock = Stopwatch.StartNew();

            for (int i = 0; i < dataBlocks + tailBlocks; i++)
            {
                var target = TimeSpan.FromMilliseconds(i * BlockMs / _speed);
                var wait = target - clock.Elapsed;
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct).ConfigureAwait(false);

                if (i < dataBlocks)
                {
                    int offset = i * blockBytes;
                    int length = Math.Min(blockBytes, _data.Length - offset);
                    var block = new byte[blockBytes];       // последний неполный блок дополняется тишиной
                    Array.Copy(_data, offset, block, 0, length);
                    DataAvailable?.Invoke(block);
                }
                else
                {
                    DataAvailable?.Invoke(silence);
                }
            }
            Stopped?.Invoke(null);
        }
        catch (OperationCanceledException)
        {
            Stopped?.Invoke(null);
        }
        catch (Exception ex)
        {
            Stopped?.Invoke(ex);
        }
    }
}
