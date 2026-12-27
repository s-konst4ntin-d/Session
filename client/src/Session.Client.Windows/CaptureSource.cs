using System.ComponentModel;
using System.Diagnostics;
using Session.Client.Core.Abstractions;
using Session.Client.Core.Audio;
using Session.Client.Core.Protocol;

namespace Session.Client.Windows;

/// <summary>
/// Адаптер <see cref="IAudioCapture"/> → <see cref="IAudioSource"/> для канала протокола.
/// Для звука процесса дополнительно следит за завершением процесса: при его закрытии захват может
/// молча отдавать тишину, поэтому <see cref="Stopped"/> поднимается по событию выхода процесса.
/// <see cref="Stopped"/> срабатывает не более одного раза.
/// </summary>
public sealed class CaptureSource : IAudioSource
{
    private readonly IAudioCapture _inner;
    private Process? _watched;
    private int _stoppedRaised;
    private int _disposed;

    /// <param name="watchedProcessId">Если задан — следить за завершением этого процесса.</param>
    public CaptureSource(AudioChannel channel, IAudioCapture inner, int? watchedProcessId = null)
    {
        Channel = channel;
        _inner = inner;

        if (watchedProcessId is { } pid)
        {
            try
            {
                _watched = Process.GetProcessById(pid);
                _watched.EnableRaisingEvents = true;
                _watched.Exited += OnProcessExited;
                if (_watched.HasExited) throw new AudioCaptureException("Приложение звонка уже завершилось.");
            }
            catch (ArgumentException ex)
            {
                _inner.Dispose();
                throw new AudioCaptureException("Приложение звонка уже завершилось.", ex);
            }
            catch (AudioCaptureException)
            {
                ReleaseWatcher();
                _inner.Dispose();
                throw;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                // Нет прав следить за процессом (например, он запущен от администратора): полагаемся на ошибки захвата.
                ReleaseWatcher();
            }
        }

        _inner.DataAvailable += OnData;
        _inner.Stopped += OnInnerStopped;
    }

    public AudioChannel Channel { get; }

    public AudioFormat Format => _inner.Format;

    public event Action<ReadOnlyMemory<byte>>? DataAvailable;

    public event Action<Exception?>? Stopped;

    public Task StartAsync(CancellationToken cancellationToken = default) => _inner.StartAsync(cancellationToken);

    public void Stop() => _inner.Stop();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _inner.DataAvailable -= OnData;
        _inner.Stopped -= OnInnerStopped;
        ReleaseWatcher();
        _inner.Dispose();
    }

    private void OnData(ReadOnlyMemory<byte> data) => DataAvailable?.Invoke(data);

    private void OnInnerStopped(Exception? error) => RaiseStopped(error);

    private void OnProcessExited(object? sender, EventArgs e) =>
        RaiseStopped(new AudioCaptureException("Приложение звонка завершилось."));

    private void RaiseStopped(Exception? error)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (Interlocked.Exchange(ref _stoppedRaised, 1) != 0) return;
        Stopped?.Invoke(error);
    }

    private void ReleaseWatcher()
    {
        // Обнуляем поле: повторный вызов (ошибка в конструкторе, затем Dispose) не освобождает процесс дважды.
        var watched = Interlocked.Exchange(ref _watched, null);
        if (watched is null) return;
        watched.Exited -= OnProcessExited;
        watched.Dispose();
    }
}
