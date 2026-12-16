using System.Runtime.InteropServices;
using XXB.Core.Abstractions;

namespace XXB.Windows.Capture;

public static class WindowGeometry
{
    private const int DpiAwarenessContextPerMonitorAwareV2 = -4;
    private const int DwmExtendedFrameBounds = 9;

    public static bool TryResolveWindow(WindowIdentity target, out nint window, out uint processId)
    {
        window = WindowFinder.Resolve(target);
        processId = 0;
        if (window == 0 || !WindowFinder.IsVisibleWindow(window))
        {
            window = 0;
            return false;
        }

        WindowFinder.GetProcessId(window, out processId);
        if (processId == 0 || !IsCurrentWindow(window, processId))
        {
            window = 0;
            processId = 0;
            return false;
        }

        return true;
    }

    public static bool TryGetClientAreaOnScreen(CapturedFrame frame, out FrameBounds bounds)
        => TryGetClientAreaOnScreen(frame.Window, frame.ProcessId, out bounds);

    public static bool TryGetClientAreaOnScreen(nint window, uint processId, out FrameBounds bounds)
    {
        bounds = default;
        if (window == 0 || processId == 0 || !IsCurrentWindow(window, processId))
            return false;

        var previousContext = SetThreadDpiAwarenessContext((nint)DpiAwarenessContextPerMonitorAwareV2);
        if (previousContext == 0)
            return false;

        try
        {
            if (!GetClientRect(window, out var clientRect))
                return false;

            var width = clientRect.Right - clientRect.Left;
            var height = clientRect.Bottom - clientRect.Top;
            if (width <= 0 || height <= 0)
                return false;

            var topLeft = new Point { X = clientRect.Left, Y = clientRect.Top };
            var bottomRight = new Point { X = clientRect.Right, Y = clientRect.Bottom };
            if (!ClientToScreen(window, ref topLeft) ||
                !ClientToScreen(window, ref bottomRight) ||
                bottomRight.X <= topLeft.X || bottomRight.Y <= topLeft.Y ||
                !IsCurrentWindow(window, processId))
                return false;

            bounds = new FrameBounds(topLeft.X, topLeft.Y,
                bottomRight.X - topLeft.X, bottomRight.Y - topLeft.Y);
            return true;
        }
        finally
        {
            SetThreadDpiAwarenessContext(previousContext);
        }
    }

    /// <summary>
    /// Reads the distance from the window's outer top edge to its client area's top edge.
    /// This includes the title bar and top border on standard framed windows.
    /// </summary>
    public static bool TryGetTopNonClientHeight(CapturedFrame frame, out int height)
    {
        height = 0;
        if (frame.Window == 0 || frame.ProcessId == 0 ||
            GetWindowThreadProcessId(frame.Window, out var processId) == 0 ||
            processId != frame.ProcessId ||
            !GetWindowRect(frame.Window, out var windowRect))
            return false;

        var clientOrigin = new Point();
        if (!ClientToScreen(frame.Window, ref clientOrigin))
            return false;

        var measuredHeight = clientOrigin.Y - windowRect.Top;
        if (measuredHeight < 0 || measuredHeight > 8192)
            return false;

        height = measuredHeight;
        return true;
    }

    public static bool TryGetClientAreaInFrame(CapturedFrame frame, out FrameBounds clientArea, out string reason)
    {
        clientArea = default;
        reason = "";
        if (frame.Window == 0 || frame.ProcessId == 0 || frame.Width <= 0 || frame.Height <= 0 ||
            GetWindowThreadProcessId(frame.Window, out var processId) == 0 || processId != frame.ProcessId)
        {
            reason = "窗口句柄或进程身份无效";
            return false;
        }

        var previousContext = SetThreadDpiAwarenessContext((nint)DpiAwarenessContextPerMonitorAwareV2);
        if (previousContext == 0)
        {
            reason = "无法设置一致的每显示器 DPI 坐标";
            return false;
        }

        try
        {
            if (!GetClientRect(frame.Window, out var clientRect))
            {
                reason = "读取窗口客户区失败";
                return false;
            }

            var clientWidth = clientRect.Right - clientRect.Left;
            var clientHeight = clientRect.Bottom - clientRect.Top;
            if (clientWidth <= 0 || clientHeight <= 0)
            {
                reason = "窗口客户区尺寸无效";
                return false;
            }

            var clientTopLeft = new Point { X = clientRect.Left, Y = clientRect.Top };
            var clientBottomRight = new Point { X = clientRect.Right, Y = clientRect.Bottom };
            if (!ClientToScreen(frame.Window, ref clientTopLeft) ||
                !ClientToScreen(frame.Window, ref clientBottomRight))
            {
                reason = "转换客户区屏幕坐标失败";
                return false;
            }

            if (DwmGetWindowAttribute(frame.Window, DwmExtendedFrameBounds, out var windowBounds,
                    (uint)Marshal.SizeOf<Rect>()) < 0)
            {
                reason = "读取窗口可见边界失败";
                return false;
            }

            var boundsWidth = windowBounds.Right - windowBounds.Left;
            var boundsHeight = windowBounds.Bottom - windowBounds.Top;
            if (boundsWidth <= 0 || boundsHeight <= 0 ||
                clientTopLeft.X < windowBounds.Left || clientTopLeft.Y < windowBounds.Top ||
                clientBottomRight.X > windowBounds.Right || clientBottomRight.Y > windowBounds.Bottom ||
                clientBottomRight.X <= clientTopLeft.X || clientBottomRight.Y <= clientTopLeft.Y)
            {
                reason = "客户区与窗口可见边界不匹配";
                return false;
            }

            var clientScaleX = frame.Width / (double)clientWidth;
            var clientScaleY = frame.Height / (double)clientHeight;
            var windowScaleX = frame.Width / (double)boundsWidth;
            var windowScaleY = frame.Height / (double)boundsHeight;
            var clientMismatch = ScaleMismatch(clientScaleX, clientScaleY);
            var windowMismatch = ScaleMismatch(windowScaleX, windowScaleY);
            if (clientMismatch <= .01 && clientMismatch + .002 < windowMismatch)
            {
                if (!IsCurrentWindow(frame.Window, frame.ProcessId))
                {
                    reason = "读取期间窗口句柄已变更";
                    return false;
                }

                clientArea = new FrameBounds(0, 0, frame.Width, frame.Height);
                return true;
            }

            var clientMatchesWindow = clientTopLeft.X == windowBounds.Left &&
                                     clientTopLeft.Y == windowBounds.Top &&
                                     clientBottomRight.X == windowBounds.Right &&
                                     clientBottomRight.Y == windowBounds.Bottom;
            if (clientMatchesWindow && clientMismatch <= .01)
            {
                if (!IsCurrentWindow(frame.Window, frame.ProcessId))
                {
                    reason = "坐标映射期间窗口句柄已变更";
                    return false;
                }

                clientArea = new FrameBounds(0, 0, frame.Width, frame.Height);
                return true;
            }

            if (windowMismatch > .01 || windowMismatch + .002 >= clientMismatch)
            {
                reason = "无法区分 WGC 帧对应客户区还是窗口边界";
                return false;
            }

            var mappedLeft = (clientTopLeft.X - windowBounds.Left) * (double)frame.Width / boundsWidth;
            var mappedTop = (clientTopLeft.Y - windowBounds.Top) * (double)frame.Height / boundsHeight;
            var mappedRight = (clientBottomRight.X - windowBounds.Left) * (double)frame.Width / boundsWidth;
            var mappedBottom = (clientBottomRight.Y - windowBounds.Top) * (double)frame.Height / boundsHeight;
            var left = (int)Math.Round(mappedLeft, MidpointRounding.AwayFromZero);
            var top = (int)Math.Round(mappedTop, MidpointRounding.AwayFromZero);
            var right = (int)Math.Round(mappedRight, MidpointRounding.AwayFromZero);
            var bottom = (int)Math.Round(mappedBottom, MidpointRounding.AwayFromZero);
            clientArea = new FrameBounds(left, top, right - left, bottom - top);
            if (!clientArea.IsWithin(frame.Width, frame.Height))
            {
                clientArea = default;
                reason = "映射后的客户区超出 WGC 帧范围";
                return false;
            }

            if (!IsCurrentWindow(frame.Window, frame.ProcessId))
            {
                reason = "坐标映射期间窗口句柄已变更";
                clientArea = default;
                return false;
            }

            return true;
        }
        finally
        {
            SetThreadDpiAwarenessContext(previousContext);
        }
    }

    private static double ScaleMismatch(double scaleX, double scaleY) =>
        double.IsFinite(scaleX) && double.IsFinite(scaleY) && scaleX > 0 && scaleY > 0
            ? Math.Abs(Math.Log(scaleX / scaleY))
            : double.PositiveInfinity;

    private static bool IsCurrentWindow(nint window, uint expectedProcessId) =>
        GetWindowThreadProcessId(window, out var processId) != 0 && processId == expectedProcessId;

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint window, out Rect rect);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(nint window, ref Point point);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(nint window, out Rect rect);

    [DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint dpiContext);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint window, int attribute, out Rect value, uint size);
}
