using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using XXB.Core.Abstractions;
using XXB.Desktop.Session;
using XXB.Windows.Capture;
using XXB.Windows.Input;

namespace XXB.Desktop.Views;

internal sealed class DanceTimelineOverlayWindow : Window
{
    private const double PreferredWidth = 660;
    private const double WindowHeight = DanceTimelineOverlayView.CapsuleHeight + 20;
    private const int GwlExStyle = -20;
    private const int WmMouseActivate = 0x0021;
    private const int WmCaptureChanged = 0x0215;
    private const int MaNoActivate = 3;
    private const long WsExToolWindow = 0x00000080;
    private const long WsExNoActivate = 0x08000000;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private const uint SwpNoOwnerZOrder = 0x0200;
    private readonly DanceTimelineOverlayView timelineView = new();
    private nint gameWindow;
    private uint gameProcessId;
    private long lastSequence = long.MinValue;
    private long frameSeenAt;
    private FrameBounds? lastBounds;
    private Vector offsetDip;
    private bool dragging;
    private NativePoint dragPointer;
    private Vector dragOffsetDip;

    internal DanceTimelineOverlayWindow()
    {
        Width = PreferredWidth;
        Height = WindowHeight;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = -32000;
        Top = -32000;

        var root = new Grid { Background = Brushes.Transparent, Focusable = false };
        root.Children.Add(timelineView);
        var dragHandle = new Border
        {
            Background = Brushes.Transparent,
            Focusable = false,
            Cursor = Cursors.SizeAll
        };
        dragHandle.PreviewMouseLeftButtonDown += OnDragHandleMouseDown;
        root.Children.Add(dragHandle);
        KeyboardNavigation.SetTabNavigation(root, KeyboardNavigationMode.None);
        Content = root;
        SourceInitialized += OnSourceInitialized;
    }

    internal DanceTimelineSnapshot? Snapshot
    {
        get => timelineView.Snapshot;
        set => timelineView.Snapshot = value;
    }

    internal void ShowFor(CapturedFrame frame, DanceTimelineSnapshot snapshot,
        DanceOverlayOptions? appearance = null)
    {
        appearance = (appearance ?? DanceOverlayOptions.Default).Normalize();
        if (frame.Window != gameWindow || frame.ProcessId != gameProcessId)
        {
            StopDragging();
            gameWindow = frame.Window;
            gameProcessId = frame.ProcessId;
            offsetDip = default;
            lastSequence = long.MinValue;
            lastBounds = null;
        }

        var now = Stopwatch.GetTimestamp();
        if (lastSequence != frame.Sequence)
        {
            lastSequence = frame.Sequence;
            frameSeenAt = now;
        }
        var capturedAt = frame.CapturedAtTimestamp != 0 ? frame.CapturedAtTimestamp : frameSeenAt;
        if (Stopwatch.GetElapsedTime(capturedAt, now) > TimeSpan.FromSeconds(1) ||
            !FishingInput.IsForeground(frame) || IsIconic(frame.Window) ||
            !WindowGeometry.TryGetClientAreaOnScreen(frame, out var client))
        {
            HideTimeline();
            return;
        }

        var dpi = GetDpiForWindow(gameWindow);
        var scale = dpi > 0 ? dpi / 96d : 1;
        if (dragging)
        {
            if (GetCursorPos(out var pointer))
                offsetDip = dragOffsetDip + new Vector(
                    (pointer.X - dragPointer.X) / scale, (pointer.Y - dragPointer.Y) / scale);
            if ((GetAsyncKeyState(0x01) & 0x8000) == 0)
                StopDragging();
        }

        var visualScale = appearance.ScalePercent / 100d;
        var bounds = CalculateBounds(client, scale, offsetDip, visualScale);
        if (bounds.Width < 280 * scale || client.Height < bounds.Height)
        {
            HideTimeline();
            return;
        }

        Width = bounds.Width / scale;
        Height = bounds.Height / scale;
        timelineView.Margin = new Thickness(10 * visualScale);
        timelineView.Appearance = appearance;
        Snapshot = snapshot;
        var newlyVisible = !IsVisible;
        if (newlyVisible)
            Show();
        if (!newlyVisible && lastBounds == bounds)
            return;

        if (!TrySetBounds(new WindowInteropHelper(this).Handle, bounds))
        {
            HideTimeline();
            return;
        }
        lastBounds = bounds;
    }

    internal static FrameBounds CalculateBounds(
        FrameBounds client, double scale, Vector offsetDip, double visualScale = 1)
    {
        var combinedScale = scale * visualScale;
        var width = Math.Max(1, (int)Math.Round(
            Math.Min(PreferredWidth * combinedScale, client.Width - 36 * scale)));
        var height = Math.Max(1, (int)Math.Round(WindowHeight * combinedScale));
        var left = client.X + (client.Width - width) / 2 + (int)Math.Round(offsetDip.X * scale);
        var top = client.Bottom - height - (int)Math.Round(24 * scale) +
                  (int)Math.Round(offsetDip.Y * scale);
        return new FrameBounds(
            Math.Clamp(left, client.X, Math.Max(client.X, client.Right - width)),
            Math.Clamp(top, client.Y, Math.Max(client.Y, client.Bottom - height)),
            width, height);
    }

    internal void HideTimeline()
    {
        StopDragging();
        Snapshot = null;
        if (IsVisible)
            Hide();
    }

    protected override void OnClosed(EventArgs e)
    {
        StopDragging();
        Snapshot = null;
        SourceInitialized -= OnSourceInitialized;
        base.OnClosed(e);
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        var style = (long)GetWindowLongPtr(handle, GwlExStyle) | WsExNoActivate | WsExToolWindow;
        Marshal.SetLastPInvokeError(0);
        SetWindowLongPtr(handle, GwlExStyle, (nint)style);
        var error = Marshal.GetLastPInvokeError();
        if (error != 0)
            throw new System.ComponentModel.Win32Exception(error);
        HwndSource.FromHwnd(handle)?.AddHook(WindowProc);
        SetWindowPos(handle, 0, 0, 0, 0, 0,
            0x0001 | 0x0002 | 0x0004 | SwpNoActivate | 0x0020);
    }

    private void OnDragHandleMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || lastBounds is not { } bounds ||
            !GetCursorPos(out dragPointer) ||
            !WindowGeometry.TryGetClientAreaOnScreen(gameWindow, gameProcessId, out var client))
            return;

        var dpi = GetDpiForWindow(gameWindow);
        var scale = dpi > 0 ? dpi / 96d : 1;
        var initial = CalculateBounds(client, scale, default,
            timelineView.Appearance.ScalePercent / 100d);
        dragOffsetDip = new Vector((bounds.X - initial.X) / scale, (bounds.Y - initial.Y) / scale);
        dragging = true;
        SetCapture(new WindowInteropHelper(this).Handle);
        e.Handled = true;
    }

    private void StopDragging()
    {
        if (!dragging)
            return;
        dragging = false;
        var handle = new WindowInteropHelper(this).Handle;
        if (GetCapture() == handle)
            ReleaseCapture();
    }

    private nint WindowProc(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == WmCaptureChanged)
            StopDragging();
        if (message != WmMouseActivate)
            return 0;

        handled = true;
        return (nint)MaNoActivate;
    }

    private static bool TrySetBounds(nint handle, FrameBounds bounds)
    {
        var previousContext = SetThreadDpiAwarenessContext(new nint(-4));
        if (previousContext == 0)
            return false;
        try
        {
            return SetWindowPos(handle, new nint(-1), bounds.X, bounds.Y, bounds.Width, bounds.Height,
                SwpNoActivate | SwpNoOwnerZOrder | SwpShowWindow);
        }
        finally
        {
            SetThreadDpiAwarenessContext(previousContext);
        }
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern nint SetWindowLongPtr(nint window, int index, nint value);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint window, nint insertAfter,
        int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")]
    private static extern nint SetCapture(nint window);
    [DllImport("user32.dll")]
    private static extern nint GetCapture();
    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint context);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }
}
