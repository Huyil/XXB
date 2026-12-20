using System.Diagnostics;
using System.Runtime.InteropServices;

namespace XXB.Windows.Audio;

internal static class ProcessLoopbackCapture
{
    private const string ProcessLoopbackDevice = "VAD\\Process_Loopback";
    private const uint LoopbackFlags = 0x00020000 | 0x00040000 | 0x80000000 | 0x08000000;
    private const uint SilentBufferFlag = 0x2;
    private const uint TimestampErrorFlag = 0x4;
    private static readonly Guid AudioClientId = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    private static readonly Guid AudioCaptureClientId = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");

    internal static bool IsSupported =>
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041);

    internal static void Run(uint processId, CancellationToken cancellationToken, Action<short[]> onSamples) =>
        Run(processId, cancellationToken, (samples, _) => onSamples(samples));

    internal static void Run(uint processId, CancellationToken cancellationToken, Action<short[], long> onSamples,
        Action<long>? onPacketsDrained = null)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("进程音频捕获仅支持 Windows。");
        if (!IsSupported)
            throw new PlatformNotSupportedException("进程音频捕获需要 Windows 10 Build 19041 或更高版本。");
        if (processId == 0)
            throw new ArgumentOutOfRangeException(nameof(processId));
        cancellationToken.ThrowIfCancellationRequested();

        var initializeResult = CoInitializeEx(IntPtr.Zero, 0);
        Marshal.ThrowExceptionForHR(initializeResult);

        IAudioClientNative? audioClient = null;
        IAudioCaptureClientNative? captureClient = null;
        var started = false;
        using var ready = new AutoResetEvent(false);

        try
        {
            audioClient = ActivateAudioClient(processId, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var format = new WaveFormatEx
            {
                FormatTag = 1,
                Channels = 2,
                SamplesPerSecond = 48_000,
                AverageBytesPerSecond = 192_000,
                BlockAlign = 4,
                BitsPerSample = 16
            };
            var formatMemory = Marshal.AllocHGlobal(Marshal.SizeOf<WaveFormatEx>());
            try
            {
                Marshal.StructureToPtr(format, formatMemory, false);
                Marshal.ThrowExceptionForHR(audioClient.Initialize(0, LoopbackFlags, 0, 0, formatMemory, IntPtr.Zero));
            }
            finally
            {
                Marshal.FreeHGlobal(formatMemory);
            }

            Marshal.ThrowExceptionForHR(audioClient.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle()));
            var captureClientId = AudioCaptureClientId;
            Marshal.ThrowExceptionForHR(audioClient.GetService(ref captureClientId, out var captureService));
            captureClient = (IAudioCaptureClientNative)captureService;
            Marshal.ThrowExceptionForHR(audioClient.Start());
            started = true;

            using var cancellationRegistration = cancellationToken.Register(
                static state => ((AutoResetEvent)state!).Set(), ready);

            while (!cancellationToken.IsCancellationRequested)
            {
                ready.WaitOne(100);
                cancellationToken.ThrowIfCancellationRequested();
                ReadAvailablePackets(captureClient, onSamples, cancellationToken);
                onPacketsDrained?.Invoke(Stopwatch.GetTimestamp());
            }
        }
        finally
        {
            if (started && audioClient is not null)
                audioClient.Stop();
            ReleaseComObject(captureClient);
            ReleaseComObject(audioClient);
            CoUninitialize();
        }
    }

    private static IAudioClientNative ActivateAudioClient(uint processId, CancellationToken cancellationToken)
    {
        var activationParameters = ActivationParameters.Create(new AudioClientActivationParams
        {
            ActivationType = AudioClientActivationType.ProcessLoopback,
            ProcessLoopback = new ProcessLoopbackParams
            {
                TargetProcessId = processId,
                Mode = ProcessLoopbackMode.IncludeProcessTree
            }
        });
        var completion = new ActivationCompletionHandler(activationParameters);
        IActivateAudioInterfaceAsyncOperation? operation = null;
        var activationRequested = false;
        try
        {
            var audioClientId = AudioClientId;
            var result = ActivateAudioInterfaceAsync(
                ProcessLoopbackDevice, ref audioClientId, activationParameters.VariantMemory,
                completion, out operation);
            Marshal.ThrowExceptionForHR(result);
            activationRequested = true;
            var audioClient = completion.Completion.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken)
                .GetAwaiter().GetResult();
            return audioClient;
        }
        finally
        {
            if (operation is not null)
                ReleaseComObject(operation);
            if (!activationRequested)
                completion.ReleaseActivationParameters();
        }
    }

    private static void ReadAvailablePackets(IAudioCaptureClientNative captureClient,
        Action<short[], long> onSamples, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Marshal.ThrowExceptionForHR(captureClient.GetNextPacketSize(out var nextPacketFrames));
            if (nextPacketFrames == 0)
                return;

            Marshal.ThrowExceptionForHR(captureClient.GetBuffer(
                out var data, out var frameCount, out var flags, out _, out var qpcPosition));
            var timestamp = (flags & TimestampErrorFlag) == 0 && qpcPosition != 0
                ? (long)Math.Round(qpcPosition * (double)Stopwatch.Frequency / 10_000_000)
                : Stopwatch.GetTimestamp() -
                  (long)Math.Round(frameCount * (double)Stopwatch.Frequency / 48_000);
            short[] samples;
            try
            {
                samples = new short[checked((int)frameCount * 2)];
                if ((flags & SilentBufferFlag) == 0 && data != IntPtr.Zero)
                    Marshal.Copy(data, samples, 0, samples.Length);
            }
            finally
            {
                Marshal.ThrowExceptionForHR(captureClient.ReleaseBuffer(frameCount));
            }
            onSamples(samples, timestamp);
        }
    }

    private static void ReleaseComObject(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
            Marshal.FinalReleaseComObject(value);
    }

    [DllImport("Mmdevapi.dll", CharSet = CharSet.Unicode)]
    private static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        ref Guid interfaceId,
        IntPtr activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation activationOperation);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(IntPtr variant);

    private enum AudioClientActivationType
    {
        Default = 0,
        ProcessLoopback = 1
    }

    private enum ProcessLoopbackMode
    {
        IncludeProcessTree = 0,
        ExcludeProcessTree = 1
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioClientActivationParams
    {
        public AudioClientActivationType ActivationType;
        public ProcessLoopbackParams ProcessLoopback;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessLoopbackParams
    {
        public uint TargetProcessId;
        public ProcessLoopbackMode Mode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort Type;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public PropVariantUnion Value;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct PropVariantUnion
    {
        [FieldOffset(0)]
        public PropVariantBlob Blob;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariantBlob
    {
        public uint Size;
        public IntPtr Data;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormatEx
    {
        public ushort FormatTag;
        public ushort Channels;
        public uint SamplesPerSecond;
        public uint AverageBytesPerSecond;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort ExtraSize;
    }

    private sealed class ActivationParameters : IDisposable
    {
        private IntPtr variantMemory;
        private IntPtr activationMemory;
        private bool variantInitialized;
        private int disposed;

        private ActivationParameters()
        {
        }

        public IntPtr VariantMemory => variantMemory;

        public static ActivationParameters Create(AudioClientActivationParams activation)
        {
            var parameters = new ActivationParameters();
            try
            {
                parameters.variantMemory = Marshal.AllocCoTaskMem(Marshal.SizeOf<PropVariant>());
                parameters.activationMemory =
                    Marshal.AllocCoTaskMem(Marshal.SizeOf<AudioClientActivationParams>());
                Marshal.StructureToPtr(default(PropVariant), parameters.variantMemory, false);
                parameters.variantInitialized = true;
                Marshal.StructureToPtr(activation, parameters.activationMemory, false);
                var variant = new PropVariant
                {
                    Type = 65,
                    Value = new PropVariantUnion
                    {
                        Blob = new PropVariantBlob
                        {
                            Size = (uint)Marshal.SizeOf<AudioClientActivationParams>(),
                            Data = parameters.activationMemory
                        }
                    }
                };
                Marshal.StructureToPtr(variant, parameters.variantMemory, false);
                return parameters;
            }
            catch
            {
                parameters.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;

            var variant = variantMemory;
            var activation = activationMemory;
            variantMemory = IntPtr.Zero;
            activationMemory = IntPtr.Zero;
            if (variant != IntPtr.Zero)
            {
                if (variantInitialized && PropVariantClear(variant) >= 0)
                    activation = IntPtr.Zero;
                Marshal.FreeCoTaskMem(variant);
            }
            if (activation != IntPtr.Zero)
                Marshal.FreeCoTaskMem(activation);
        }
    }

    [ComVisible(true)]
    [Guid("41D949AB-9862-444A-80F6-C261334DA5EB")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceCompletionHandler
    {
        [PreserveSig]
        int ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation);
    }

    [ComImport]
    [Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceAsyncOperation
    {
        [PreserveSig]
        int GetActivateResult(out int activationResult,
            [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
    }

    [ComImport]
    [Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClientNative
    {
        [PreserveSig]
        int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity,
            IntPtr format, IntPtr audioSessionGuid);

        [PreserveSig] int GetBufferSize(out uint bufferSize);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint currentPadding);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid serviceId, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport]
    [Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClientNative
    {
        [PreserveSig]
        int GetBuffer(out IntPtr data, out uint framesToRead, out uint flags,
            out ulong devicePosition, out ulong qpcPosition);

        [PreserveSig] int ReleaseBuffer(uint framesRead);
        [PreserveSig] int GetNextPacketSize(out uint nextPacketFrames);
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    private sealed class ActivationCompletionHandler : IActivateAudioInterfaceCompletionHandler
    {
        private ActivationParameters? activationParameters;

        public ActivationCompletionHandler(ActivationParameters activationParameters) =>
            this.activationParameters = activationParameters;

        public TaskCompletionSource<IAudioClientNative> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
        {
            try
            {
                Marshal.ThrowExceptionForHR(operation.GetActivateResult(out var activationResult,
                    out var activatedInterface));
                Marshal.ThrowExceptionForHR(activationResult);
                if (activatedInterface is not IAudioClientNative audioClient)
                    throw new InvalidOperationException("进程音频接口没有返回 IAudioClient。");
                Completion.TrySetResult(audioClient);
                return 0;
            }
            catch (Exception error)
            {
                Completion.TrySetException(error);
                return Marshal.GetHRForException(error);
            }
            finally
            {
                ReleaseActivationParameters();
            }
        }

        public void ReleaseActivationParameters() =>
            Interlocked.Exchange(ref activationParameters, null)?.Dispose();
    }
}
