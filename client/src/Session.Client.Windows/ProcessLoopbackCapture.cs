using System.Runtime.InteropServices;
using Session.Client.Core.Audio;
using Session.Client.Windows.Interop;
using static Session.Client.Windows.Interop.ProcessLoopbackNative;

namespace Session.Client.Windows;

/// <summary>
/// Захват звука процесса (и его дочерних процессов) через process loopback WASAPI.
/// Всё взаимодействие с COM — в одном выделенном MTA-потоке: активация, цикл чтения, освобождение.
/// </summary>
public sealed class ProcessLoopbackCapture : IAudioCapture
{
    // Формат запрашиваем сами: у клиента process loopback нет GetMixFormat.
    public static readonly AudioFormat CaptureFormat = new(48000, 2, SampleEncoding.Pcm16);

    private const int MinSupportedBuild = 19041;        // Windows 10 2004
    private const int DocumentedBuild = 20348;          // с этого билда Microsoft документирует API
    private static readonly TimeSpan ActivationTimeout = TimeSpan.FromSeconds(10);

    private readonly int _processId;
    private readonly object _gate = new();
    private Thread? _thread;
    private volatile bool _stopRequested;
    private TaskCompletionSource? _started;

    public ProcessLoopbackCapture(int processId)
    {
        _processId = processId;
    }

    public AudioFormat Format => CaptureFormat;

    public event Action<ReadOnlyMemory<byte>>? DataAvailable;

    public event Action<Exception?>? Stopped;

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_thread != null) throw new InvalidOperationException("Захват уже запущен");
            _started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _thread = new Thread(Run) { IsBackground = true, Name = $"ProcessLoopback-{_processId}" };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }
        cancellationToken.Register(() => _started.TrySetCanceled(cancellationToken));
        return _started.Task;
    }

    public void Stop()
    {
        Thread? thread;
        lock (_gate) thread = _thread;
        _stopRequested = true;
        if (thread != null && thread != Thread.CurrentThread) thread.Join(TimeSpan.FromSeconds(3));
    }

    public void Dispose() => Stop();

    private void Run()
    {
        IAudioClient? client = null;
        IAudioCaptureClient? capture = null;
        EventWaitHandle? dataEvent = null;
        bool started = false;
        Exception? error = null;
        try
        {
            client = Activate(_processId);
            InitializeClient(client);

            dataEvent = new EventWaitHandle(false, EventResetMode.AutoReset);
            Check(client.SetEventHandle(dataEvent.SafeWaitHandle.DangerousGetHandle()), "SetEventHandle");

            Check(client.GetService(IidAudioCaptureClient, out object service), "GetService(IAudioCaptureClient)");
            capture = (IAudioCaptureClient)service;

            Check(client.Start(), "Start");
            started = true;
            _started!.TrySetResult();

            var scratch = new byte[CaptureFormat.BlockAlign * 4800];
            while (!_stopRequested)
            {
                dataEvent.WaitOne(100);
                Drain(capture, ref scratch);
            }
            client.Stop();
        }
        catch (Exception ex)
        {
            error = ex;
            _started!.TrySetException(ex);
        }
        finally
        {
            Release(capture);
            Release(client);
            dataEvent?.Dispose();
        }

        if (started) Stopped?.Invoke(error);
    }

    private void Drain(IAudioCaptureClient capture, ref byte[] scratch)
    {
        while (true)
        {
            Check(capture.GetNextPacketSize(out uint packetFrames), "GetNextPacketSize");
            if (packetFrames == 0) return;

            Check(capture.GetBuffer(out IntPtr data, out uint frames, out uint flags, out _, out _), "GetBuffer");
            try
            {
                int length = checked((int)frames * CaptureFormat.BlockAlign);
                if (scratch.Length < length) scratch = new byte[length];
                if ((flags & BufferFlagsSilent) != 0 || data == IntPtr.Zero)
                    Array.Clear(scratch, 0, length);
                else
                    Marshal.Copy(data, scratch, 0, length);
                DataAvailable?.Invoke(new ReadOnlyMemory<byte>(scratch, 0, length));
            }
            finally
            {
                capture.ReleaseBuffer(frames);
            }
        }
    }

    private static IAudioClient Activate(int processId)
    {
        int build = Environment.OSVersion.Version.Build;
        if (build < MinSupportedBuild)
        {
            throw new AudioCaptureException(
                $"Захват звука процесса не поддерживается: сборка Windows {build}, нужна Windows 10 версии 2004 " +
                $"(сборка {MinSupportedBuild}) или новее; Microsoft документирует API с сборки {DocumentedBuild} (Windows 11).");
        }

        IntPtr paramsPtr = IntPtr.Zero;
        IntPtr propPtr = IntPtr.Zero;
        try
        {
            paramsPtr = Marshal.AllocHGlobal(Marshal.SizeOf<AudioClientActivationParams>());
            Marshal.StructureToPtr(new AudioClientActivationParams
            {
                ActivationType = ActivationTypeProcessLoopback,
                TargetProcessId = (uint)processId,
                ProcessLoopbackMode = ModeIncludeTargetProcessTree,
            }, paramsPtr, false);

            // PROPVARIANT: vt (offset 0), cbSize (offset 8), pBlobData (offset 8 + размер указателя)
            propPtr = Marshal.AllocHGlobal(PropVariantSize);
            for (int i = 0; i < PropVariantSize; i += 8) Marshal.WriteInt64(propPtr, i, 0);
            Marshal.WriteInt16(propPtr, 0, unchecked((short)VtBlob));
            Marshal.WriteInt32(propPtr, 8, Marshal.SizeOf<AudioClientActivationParams>());
            Marshal.WriteIntPtr(propPtr, 8 + IntPtr.Size, paramsPtr);

            var handler = new ActivationCompletionHandler();
            int hr;
            IActivateAudioInterfaceAsyncOperation operation;
            try
            {
                hr = ActivateAudioInterfaceAsync(VirtualDeviceProcessLoopback, IidAudioClient, propPtr, handler, out operation);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                throw new AudioCaptureException(
                    $"Эта версия Windows (сборка {build}) не поддерживает захват звука процесса (нет ActivateAudioInterfaceAsync).", ex);
            }

            if (hr < 0) throw new AudioCaptureException(DescribeActivationFailure(hr, processId, build));

            if (!handler.Completed.Wait(ActivationTimeout))
                throw new AudioCaptureException($"Активация захвата процесса {processId} не завершилась за {ActivationTimeout.TotalSeconds:0} с.");
            GC.KeepAlive(handler);

            try
            {
                hr = operation.GetActivateResult(out int activateResult, out object activated);
                if (hr < 0) throw new AudioCaptureException(DescribeActivationFailure(hr, processId, build));
                if (activateResult < 0)
                {
                    Release(activated);
                    throw new AudioCaptureException(DescribeActivationFailure(activateResult, processId, build));
                }
                return (IAudioClient)activated;
            }
            finally
            {
                Release(operation);
            }
        }
        finally
        {
            if (propPtr != IntPtr.Zero) Marshal.FreeHGlobal(propPtr);
            if (paramsPtr != IntPtr.Zero) Marshal.FreeHGlobal(paramsPtr);
        }
    }

    private static void InitializeClient(IAudioClient client)
    {
        int bytesPerFrame = CaptureFormat.BlockAlign;
        IntPtr format = Marshal.AllocHGlobal(Marshal.SizeOf<WaveFormatEx>());
        try
        {
            Marshal.StructureToPtr(new WaveFormatEx
            {
                FormatTag = 1,   // WAVE_FORMAT_PCM
                Channels = (ushort)CaptureFormat.Channels,
                SamplesPerSec = (uint)CaptureFormat.SampleRate,
                BitsPerSample = (ushort)(CaptureFormat.BytesPerSample * 8),
                BlockAlign = (ushort)bytesPerFrame,
                AvgBytesPerSec = (uint)(CaptureFormat.SampleRate * bytesPerFrame),
                CbSize = 0,
            }, format, false);

            // Флаги как в примере Microsoft ApplicationLoopback. Виртуальное устройство process loopback
            // отклоняет NOPERSIST (AUDCLNT_E_INVALID_STREAM_FLAG, 0x88890021), а формат движок
            // преобразует сам (AUTOCONVERTPCM), поэтому запрашиваем его сразу.
            const uint flags = StreamFlagsLoopback | StreamFlagsEventCallback | StreamFlagsAutoConvertPcm | StreamFlagsSrcDefaultQuality;
            int hr = client.Initialize(0 /* SHARED */, flags, 200000, 0, format, IntPtr.Zero);
            Check(hr, "Initialize");
        }
        finally
        {
            Marshal.FreeHGlobal(format);
        }
    }

    private static string DescribeActivationFailure(int hr, int processId, int build) => hr switch
    {
        EInvalidArg =>
            $"Не удалось захватить процесс {processId}: он не существует, уже завершился или Windows (сборка {build}) не поддерживает захват по процессу. " +
            $"Выберите процесс заново. ({AudioCaptureException.DescribeHResult(hr)})",
        EAccessDenied =>
            $"Нет доступа к процессу {processId}. Если приложение запущено от администратора, запустите пробник тоже от администратора. " +
            $"({AudioCaptureException.DescribeHResult(hr)})",
        ENotImpl =>
            $"Windows (сборка {build}) не поддерживает захват звука процесса. ({AudioCaptureException.DescribeHResult(hr)})",
        _ => $"Не удалось активировать захват звука процесса {processId}. {AudioCaptureException.DescribeHResult(hr)}",
    };

    private static void Check(int hr, string stage)
    {
        if (hr >= 0) return;
        string hint = hr switch
        {
            AudclntEUnsupportedFormat => " (формат не поддерживается)",
            AudclntEDeviceInvalidated => " (устройство отключено или процесс завершился)",
            _ => "",
        };
        throw new AudioCaptureException($"Ошибка WASAPI на шаге {stage}: {AudioCaptureException.DescribeHResult(hr)}{hint}");
    }

    private static void Release(object? com)
    {
        if (com != null && Marshal.IsComObject(com)) Marshal.ReleaseComObject(com);
    }
}
