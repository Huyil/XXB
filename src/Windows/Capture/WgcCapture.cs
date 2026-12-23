using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using WinRT;
using XXB.Core.Abstractions;
using ApiInformation = Windows.Foundation.Metadata.ApiInformation;

namespace XXB.Windows.Capture;

public sealed class WgcCapture : IWindowCapture, IDisposable
{
    private static readonly TimeSpan NoFrameTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan EmptyFrameRetryDelay = TimeSpan.FromMilliseconds(33);
    private static readonly TimeSpan PrintWindowFallbackThreshold = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan PrintWindowFallbackInterval = TimeSpan.FromMilliseconds(100);
    private const string CaptureSessionTypeName = "Windows.Graphics.Capture.GraphicsCaptureSession";
    private static string borderSuppressionStatus = "等待 WGC 会话启动";

    public const string UnsupportedReason =
        "当前 Windows 环境不支持 Windows Graphics Capture。该方式要求 Windows 10 版本 1903（内部版本 18362）或更高版本，并且系统图形会话可用。";

    private static readonly Guid GraphicsCaptureItemIid = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid DxgiDeviceIid = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");

    public static bool IsSupported { get; } = ProbeSupport();
    public static string BorderSuppressionStatus => Volatile.Read(ref borderSuppressionStatus);

    public static bool MatchesWindow(CapturedFrame frame) => WindowFinder.MatchesWindow(frame);

    private static bool ProbeSupport()
    {
        try
        {
            return GraphicsCaptureSession.IsSupported();
        }
        catch (Exception)
        {
            return false;
        }
    }

    private readonly object gate = new();
    private readonly PrintWindowCapture windowEnumerator = new();
    private nint window;
    private SizeInt32 size;
    private IDirect3DDevice? device;
    private GraphicsCaptureItem? item;
    private Direct3D11CaptureFramePool? pool;
    private GraphicsCaptureSession? session;
    private Direct3D11CaptureFrame? pending;
    private long sessionStartedAt;
    private long lastFrameAt;
    private long lastPrintWindowAttemptAt;
    private long frameArrivedCount;
    private long frameReceivedCount;
    private string? lastFrameError;
    private string? noFrameTimeoutReason;
    private long sequence;
    private bool disposed;

    public IReadOnlyList<WindowIdentity> ListWindows() => windowEnumerator.ListWindows();

    public CaptureResult Capture(WindowIdentity target)
    {
        if (!IsSupported)
            return new(null, UnsupportedReason);
        if (Volatile.Read(ref disposed))
            return new(null, "WGC 截图器已释放");

        try
        {
            var hwnd = WindowFinder.Resolve(target);
            if (hwnd == 0)
                return new(null, "等待目标窗口");
            if (WindowFinder.IsMinimized(hwnd))
                return new(null, "目标窗口已最小化");
            if (!WindowFinder.TryGetClientSize(hwnd, out _, out _))
                return new(null, "目标窗口尺寸无效");

            EnsureSession(hwnd);

            Direct3D11CaptureFrame? frame;
            lock (gate)
            {
                frame = pending;
                pending = null;
            }

            if (frame is null)
            {
                var reason = GetNoFrameReason();
                if (ShouldAttemptPrintWindowFallback())
                {
                    var fallback = windowEnumerator.Capture(target);
                    if (fallback.Frame is { } fallbackFrame &&
                        fallbackFrame.Window == hwnd &&
                        PrintWindowCapture.MatchesClient(fallbackFrame))
                        return fallback with { IsFallback = true };
                }

                return new CaptureResult(null, reason) { RetryDelay = EmptyFrameRetryDelay };
            }

            using (frame)
            {
                // SystemRelativeTime 是该帧呈现给合成器的时间（100ns），比拷贝完成后打点更接近画面实际时刻。
                var contentTimestamp = frame.SystemRelativeTime > TimeSpan.Zero
                    ? (long)Math.Round(frame.SystemRelativeTime.TotalSeconds * Stopwatch.Frequency)
                    : 0;
                using var bitmap = SoftwareBitmap
                    .CreateCopyFromSurfaceAsync(frame.Surface, BitmapAlphaMode.Ignore)
                    .AsTask()
                    .GetAwaiter()
                    .GetResult();
                var contentSize = frame.ContentSize;
                var frameWidth = Math.Min(bitmap.PixelWidth, contentSize.Width);
                var frameHeight = Math.Min(bitmap.PixelHeight, contentSize.Height);
                if (frameWidth <= 0 || frameHeight <= 0)
                    return new(null, "WGC 返回的有效画面尺寸无效");
                var contentExceedsSurface = contentSize.Width > bitmap.PixelWidth ||
                                            contentSize.Height > bitmap.PixelHeight;

                var pixels = GC.AllocateUninitializedArray<byte>(checked(frameWidth * frameHeight * 4));
                using (var buffer = bitmap.LockBuffer(BitmapBufferAccessMode.Read))
                using (var reference = buffer.CreateReference())
                {
                    var access = reference.As<IMemoryBufferByteAccess>();
                    var plane = buffer.GetPlaneDescription(0);
                    CopyOut(access, pixels, frameWidth, frameHeight, plane.StartIndex, plane.Stride);
                }

                WindowFinder.GetProcessId(hwnd, out var processId);
                var frameSequence = ++sequence;
                var fullFrame = new CapturedFrame(frameSequence, frameWidth, frameHeight, pixels, hwnd, processId)
                {
                    CapturedContentTimestamp = contentTimestamp
                };
                if (contentExceedsSurface)
                    return new(fullFrame with { ClientAreaMappingFailed = true },
                        "WGC 有效画面超出帧缓冲区，客户区坐标暂不可用");

                if (!WindowGeometry.TryGetClientAreaInFrame(fullFrame, out var clientArea, out var mappingFailure))
                    return new(fullFrame with { ClientAreaMappingFailed = true },
                        $"无法确认 WGC 客户区坐标，已保留完整帧：{mappingFailure}");

                return new(fullFrame with { ClientAreaInFrame = clientArea }, null);
            }
        }
        catch (Exception error)
        {
            lock (gate)
            {
                ReleaseSession();
            }

            return new(null, $"Windows Graphics Capture 截图失败：{error.Message}");
        }
    }

    private void EnsureSession(nint hwnd)
    {
        lock (gate)
        {
            if (disposed)
                throw new InvalidOperationException("WGC 截图器已释放");

            if (item is not null && window == hwnd && session is not null && pool is not null)
            {
                var itemSize = item.Size;
                if (itemSize.Width <= 0 || itemSize.Height <= 0)
                    throw new InvalidOperationException("WGC 捕获项尺寸无效");
                if (size.Width != itemSize.Width || size.Height != itemSize.Height)
                {
                    size = itemSize;
                    pool.Recreate(device!, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, size);
                }
                return;
            }

            ReleaseSession();

            device ??= CreateDevice();
            item = CreateItem(hwnd);
            size = item.Size;
            if (size.Width <= 0 || size.Height <= 0)
                throw new InvalidOperationException("WGC 捕获项尺寸无效");
            window = hwnd;

            pool = Direct3D11CaptureFramePool.CreateFreeThreaded(device,
                DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, size);
            pool.FrameArrived += (sender, _) => PublishFrame(sender);
            session = pool.CreateCaptureSession(item);
            TryDisableCursor(session);
            TryDisableCaptureBorder(session);
            Interlocked.Exchange(ref frameArrivedCount, 0);
            Interlocked.Exchange(ref frameReceivedCount, 0);
            Interlocked.Exchange(ref lastFrameAt, 0);
            Volatile.Write(ref lastFrameError, null);
            noFrameTimeoutReason = null;
            Interlocked.Exchange(ref sessionStartedAt, Stopwatch.GetTimestamp());
            session.StartCapture();
        }
    }

    private static void TryDisableCaptureBorder(GraphicsCaptureSession captureSession)
    {
        try
        {
            if (!ApiInformation.IsWriteablePropertyPresent(CaptureSessionTypeName, "IsBorderRequired"))
            {
                Volatile.Write(ref borderSuppressionStatus,
                    "当前 Windows 不支持关闭 WGC 捕获边框，黄色边框可能保留。");
                return;
            }

            var property = captureSession.GetType().GetProperty("IsBorderRequired");
            if (property?.CanWrite != true)
            {
                Volatile.Write(ref borderSuppressionStatus,
                    "当前 WGC 运行时未公开边框设置，黄色边框可能保留。");
                return;
            }

            property.SetValue(captureSession, false);
            Volatile.Write(ref borderSuppressionStatus,
                "已请求关闭 WGC 黄色边框；当前便携版未声明无边框捕获包能力，Windows 可能仍显示边框。");
        }
        catch (Exception error)
        {
            Volatile.Write(ref borderSuppressionStatus,
                $"关闭 WGC 黄色边框失败：{error.GetBaseException().Message}");
        }
    }

    private static void TryDisableCursor(GraphicsCaptureSession captureSession)
    {
        try
        {
            typeof(GraphicsCaptureSession).GetProperty("IsCursorCaptureEnabled")?.SetValue(captureSession, false);
        }
        catch (Exception)
        {
            // Cursor control is optional on Windows versions below build 19041.
        }
    }

    private string GetNoFrameReason()
    {
        var lastFrame = Interlocked.Read(ref lastFrameAt);
        var referenceTime = lastFrame != 0
            ? lastFrame
            : Interlocked.Read(ref sessionStartedAt);
        if (referenceTime == 0 || Stopwatch.GetElapsedTime(referenceTime) < NoFrameTimeout)
            return "等待 WGC 画面";

        lock (gate)
        {
            if (noFrameTimeoutReason is not null)
                return noFrameTimeoutReason;

            var callbacks = Interlocked.Read(ref frameArrivedCount);
            var frames = Interlocked.Read(ref frameReceivedCount);
            var state = frames == 0
                ? callbacks == 0
                    ? "FrameArrived 回调尚未触发"
                    : $"FrameArrived 已触发 {callbacks} 次，但没有取得可用帧"
                : $"此前收到 {frames} 帧，最近一帧已停止更新";
            var callbackError = Volatile.Read(ref lastFrameError);
            var errorDetail = string.IsNullOrWhiteSpace(callbackError) ? "" : $"；最近回调错误：{callbackError}";

            noFrameTimeoutReason =
                $"WGC 已超过 5 秒没有新画面（{state}{errorDetail}）。请确认游戏窗口未最小化并处于窗口或无边框模式；若游戏以管理员身份运行，请用管理员模式启动 XXB。仍无画面时可在设置中切换到 PrintWindow。";
            return noFrameTimeoutReason;
        }
    }

    private bool ShouldAttemptPrintWindowFallback()
    {
        var referenceTime = Interlocked.Read(ref lastFrameAt);
        if (referenceTime == 0)
            referenceTime = Interlocked.Read(ref sessionStartedAt);
        if (referenceTime == 0 || Stopwatch.GetElapsedTime(referenceTime) < PrintWindowFallbackThreshold)
            return false;

        var now = Stopwatch.GetTimestamp();
        var lastAttempt = Interlocked.Read(ref lastPrintWindowAttemptAt);
        if (lastAttempt != 0 && Stopwatch.GetElapsedTime(lastAttempt) < PrintWindowFallbackInterval)
            return false;

        Interlocked.Exchange(ref lastPrintWindowAttemptAt, now);
        return true;
    }

    private void PublishFrame(Direct3D11CaptureFramePool sender)
    {
        Interlocked.Increment(ref frameArrivedCount);
        Direct3D11CaptureFrame? next;
        try
        {
            next = sender.TryGetNextFrame();
        }
        catch (Exception error)
        {
            var detail = $"{error.GetType().Name}: {error.GetBaseException().Message}";
            if (detail.Length > 240)
                detail = detail[..240];
            Volatile.Write(ref lastFrameError, detail);
            return;
        }

        if (next is null)
            return;

        Interlocked.Increment(ref frameReceivedCount);
        Interlocked.Exchange(ref lastFrameAt, Stopwatch.GetTimestamp());
        Volatile.Write(ref lastFrameError, null);

        Direct3D11CaptureFrame? previous;
        lock (gate)
        {
            noFrameTimeoutReason = null;
            if (disposed)
            {
                previous = next;
            }
            else
            {
                previous = pending;
                pending = next;
                next = null;
            }
        }

        DisposeResource(previous);
    }

    private static unsafe void CopyOut(IMemoryBufferByteAccess access, byte[] destination, int width, int height,
        int startIndex, int stride)
    {
        access.GetBuffer(out var source, out var capacity);
        var rowBytes = checked(width * 4);
        if (startIndex < 0 || stride < rowBytes)
            throw new InvalidOperationException("WGC 帧缓冲区行布局无效");
        var requiredCapacity = (long)startIndex + (long)(height - 1) * stride + rowBytes;
        if (requiredCapacity > capacity || destination.Length != checked(rowBytes * height))
            throw new InvalidOperationException("WGC 帧缓冲区小于图像尺寸");

        for (var row = 0; row < height; row++)
        {
            var sourceOffset = checked(startIndex + row * stride);
            var destinationOffset = checked(row * rowBytes);
            new ReadOnlySpan<byte>((byte*)source + sourceOffset, rowBytes)
                .CopyTo(destination.AsSpan(destinationOffset, rowBytes));
        }
    }

    private static IDirect3DDevice CreateDevice()
    {
        var hr = D3D11CreateDevice(0, 1, 0, 0x20, 0, 0, 7,
            out var d3dDevice, out _, out var d3dContext);
        if (hr < 0)
        {
            if (d3dContext != 0)
                Marshal.Release(d3dContext);
            if (d3dDevice != 0)
                Marshal.Release(d3dDevice);
            throw new COMException($"D3D11CreateDevice failed: 0x{hr:X8}", hr);
        }

        try
        {
            var dxgiIid = DxgiDeviceIid;
            Marshal.QueryInterface(d3dDevice, in dxgiIid, out var dxgiDevice);
            try
            {
                hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice, out var inspectable);
                if (hr < 0)
                    throw new COMException($"CreateDirect3D11DeviceFromDXGIDevice failed: 0x{hr:X8}", hr);
                try
                {
                    return MarshalInterface<IDirect3DDevice>.FromAbi(inspectable);
                }
                finally
                {
                    Marshal.Release(inspectable);
                }
            }
            finally
            {
                Marshal.Release(dxgiDevice);
            }
        }
        finally
        {
            if (d3dContext != 0)
                Marshal.Release(d3dContext);
            Marshal.Release(d3dDevice);
        }
    }

    private static GraphicsCaptureItem CreateItem(nint hwnd)
    {
        var factory = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem",
            typeof(IGraphicsCaptureItemInterop).GUID);
        var interop = factory.ThisPtr;
        unsafe
        {
            var vtable = *(nint**)interop;
            var createForWindow = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)vtable[3];
            nint result;
            var iid = GraphicsCaptureItemIid;
            var hr = createForWindow(interop, hwnd, &iid, &result);
            if (hr < 0)
                throw new COMException($"CreateForWindow failed: 0x{hr:X8}", hr);
            try
            {
                return MarshalInterface<GraphicsCaptureItem>.FromAbi(result);
            }
            finally
            {
                Marshal.Release(result);
            }
        }
    }

    private void ReleaseSession()
    {
        DisposeResource(pending);
        pending = null;
        DisposeResource(session);
        session = null;
        DisposeResource(pool);
        pool = null;
        item = null;
        window = 0;
        size = default;
        Interlocked.Exchange(ref sessionStartedAt, 0);
        Interlocked.Exchange(ref lastFrameAt, 0);
        Interlocked.Exchange(ref lastPrintWindowAttemptAt, 0);
        Interlocked.Exchange(ref frameArrivedCount, 0);
        Interlocked.Exchange(ref frameReceivedCount, 0);
        Volatile.Write(ref lastFrameError, null);
        noFrameTimeoutReason = null;
    }

    private static void DisposeResource(IDisposable? resource)
    {
        try
        {
            resource?.Dispose();
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            ReleaseSession();
            DisposeResource(device);
            device = null;
        }

        windowEnumerator.Dispose();
    }

    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        nint CreateForWindow(nint window, ref Guid iid);
        nint CreateForMonitor(nint monitor, ref Guid iid);
    }

    [ComImport, Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private unsafe interface IMemoryBufferByteAccess
    {
        void GetBuffer(out byte* buffer, out uint capacity);
    }

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(nint adapter, int driverType, nint software, uint flags,
        nint featureLevels, uint featureLevelCount, uint sdkVersion, out nint device, out int featureLevel, out nint context);

    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint graphicsDevice);
}

internal static class WindowFinder
{
    private delegate bool WindowCallback(nint window, nint data);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    public static nint Resolve(WindowIdentity target)
    {
        nint found = 0;
        EnumWindows((window, _) =>
        {
            if (Identify(window) is not { } candidate || !Matches(target, candidate))
                return true;
            found = window;
            return false;
        }, 0);
        return found;
    }

    public static bool IsMinimized(nint window) => IsIconic(window);

    public static bool IsVisibleWindow(nint window) => window != 0 && IsWindowVisible(window);

    public static bool MatchesWindow(CapturedFrame frame)
    {
        if (!IsVisibleWindow(frame.Window) || IsMinimized(frame.Window) ||
            !TryGetClientSize(frame.Window, out _, out _))
            return false;

        GetProcessId(frame.Window, out var processId);
        return processId == frame.ProcessId;
    }

    public static bool TryGetClientSize(nint window, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (!GetClientRect(window, out var rect))
            return false;
        width = rect.Right;
        height = rect.Bottom;
        return width > 0 && height > 0 && width <= 8192 && height <= 8192;
    }

    public static void GetProcessId(nint window, out uint processId) =>
        GetWindowThreadProcessId(window, out processId);

    private static bool Matches(WindowIdentity requested, WindowIdentity actual) =>
        (requested.Process.Length == 0 || string.Equals(requested.Process, actual.Process, StringComparison.OrdinalIgnoreCase)) &&
        (requested.Title.Length == 0 || requested.Title == actual.Title) &&
        (requested.ClassName.Length == 0 || requested.ClassName == actual.ClassName);

    private static WindowIdentity? Identify(nint window)
    {
        if (!IsVisibleWindow(window))
            return null;
        GetWindowThreadProcessId(window, out var processId);
        if (processId == 0 || processId == Environment.ProcessId)
            return null;
        try
        {
            using var process = Process.GetProcessById((int)processId);
            var title = new System.Text.StringBuilder(1024);
            var windowClass = new System.Text.StringBuilder(256);
            GetWindowText(window, title, title.Capacity);
            GetClassName(window, windowClass, windowClass.Capacity);
            return new WindowIdentity(title.ToString(), process.ProcessName + ".exe", windowClass.ToString());
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or
            System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, nint data);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint id);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint window, System.Text.StringBuilder text, int length);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, System.Text.StringBuilder text, int length);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint window, out Rect rect);
}
