using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using XXB.Core.Abstractions;
using XXB.Windows.Capture;

namespace XXB.Desktop.Services;

public sealed class FloatingOverlayService : IDisposable
{
    private const int GwlExStyle = -20;
    private const int WmMouseActivate = 0x0021;
    private const int MaNoActivate = 3;
    private const int DpiAwarenessContextPerMonitorAwareV2 = -4;
    private const long WsExTransparent = 0x00000020;
    private const long WsExToolWindow = 0x00000080;
    private const long WsExNoActivate = 0x08000000;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpShowWindow = 0x0040;
    private const uint SwpNoOwnerZOrder = 0x0200;
    private static readonly nint HwndTopmost = new(-1);
    private static readonly TimeSpan MaximumLayerAge = TimeSpan.FromSeconds(1);

    private readonly Dispatcher dispatcher;
    private readonly DispatcherTimer timer;
    private readonly Dictionary<string, OverlayLayer> layers = new(StringComparer.Ordinal);
    private OverlayLayerWindow? visualWindow;
    private OverlayLayerWindow? interactiveWindow;
    private FrameworkElement[] visibleElements = [];
    private FrameworkElement[] interactiveElements = [];
    private long nextLayerOrder;
    private bool disposed;

    public FloatingOverlayService()
    {
        dispatcher = Dispatcher.CurrentDispatcher;
        timer = new DispatcherTimer(DispatcherPriority.Render, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(50)
        };
        timer.Tick += OnTimerTick;
    }

    /// <summary>
    /// Adds or updates a module layer. Call this again with fresh frames while the
    /// module is active; transparent pixels in interactiveContent pass input through.
    /// </summary>
    public void SetLayer(string key, CapturedFrame frame,
        FrameworkElement? visualContent, FrameworkElement? interactiveContent = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(frame);
        if (ReferenceEquals(visualContent, interactiveContent) && visualContent is not null)
            throw new ArgumentException("显示内容与交互内容必须使用不同的 WPF 元素。");

        if (!dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(new Action(() =>
                SetLayer(key, frame, visualContent, interactiveContent)), DispatcherPriority.Render);
            return;
        }

        SetLayerCore(key, frame.Window, frame.ProcessId, visualContent, interactiveContent);
    }

    /// <summary>Positions an idle layer from window metadata without requiring a captured frame.</summary>
    public void SetLayer(string key, WindowIdentity target,
        FrameworkElement? visualContent, FrameworkElement? interactiveContent = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (ReferenceEquals(visualContent, interactiveContent) && visualContent is not null)
            throw new ArgumentException("显示内容与交互内容必须使用不同的 WPF 元素。");

        if (!dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(new Action(() =>
                SetLayer(key, target, visualContent, interactiveContent)), DispatcherPriority.Render);
            return;
        }

        ObjectDisposedException.ThrowIf(disposed, this);
        if (!WindowGeometry.TryResolveWindow(target, out var window, out var processId))
        {
            RemoveLayerCore(key);
            return;
        }

        SetLayerCore(key, window, processId, visualContent, interactiveContent);
    }

    private void SetLayerCore(string key, nint window, uint processId,
        FrameworkElement? visualContent, FrameworkElement? interactiveContent)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (visualContent is null && interactiveContent is null)
        {
            RemoveLayerCore(key);
            return;
        }

        EnsureContentDispatcher(visualContent);
        EnsureContentDispatcher(interactiveContent);

        var contentChanged = true;
        if (layers.TryGetValue(key, out var layer))
        {
            contentChanged = !ReferenceEquals(layer.VisualContent, visualContent) ||
                             !ReferenceEquals(layer.InteractiveContent, interactiveContent);
            layer.Window = window;
            layer.ProcessId = processId;
            layer.VisualContent = visualContent;
            layer.InteractiveContent = interactiveContent;
            layer.UpdatedAt = Stopwatch.GetTimestamp();
        }
        else
        {
            layers.Add(key, new OverlayLayer(window, processId, visualContent, interactiveContent,
                Stopwatch.GetTimestamp(), nextLayerOrder++));
        }

        EnsureWindows();
        if (contentChanged)
            RefreshContent(layers.Values.OrderBy(item => item.Order).ToArray());
        if (!timer.IsEnabled)
            timer.Start();
        RefreshWindows();
    }

    public void RemoveLayer(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(new Action(() => RemoveLayer(key)), DispatcherPriority.Render);
            return;
        }

        if (disposed)
            return;
        RemoveLayerCore(key);
    }

    public void Hide()
    {
        if (!dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(new Action(Hide), DispatcherPriority.Render);
            return;
        }

        if (disposed)
            return;
        layers.Clear();
        timer.Stop();
        RefreshContent([]);
        HideWindows();
    }

    public void Dispose()
    {
        if (!dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(new Action(Dispose), DispatcherPriority.Send);
            return;
        }

        if (disposed)
            return;
        disposed = true;
        timer.Stop();
        timer.Tick -= OnTimerTick;
        layers.Clear();
        visualWindow?.Close();
        interactiveWindow?.Close();
        visualWindow = null;
        interactiveWindow = null;
        visibleElements = [];
        interactiveElements = [];
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        PruneStaleLayers();
        RefreshWindows();
    }

    private void RemoveLayerCore(string key)
    {
        if (!layers.Remove(key))
            return;

        RefreshContent(layers.Values.OrderBy(item => item.Order).ToArray());
        if (layers.Count == 0)
        {
            timer.Stop();
            HideWindows();
            return;
        }
        RefreshWindows();
    }

    private void PruneStaleLayers()
    {
        var removed = layers
            .Where(pair => Stopwatch.GetElapsedTime(pair.Value.UpdatedAt) > MaximumLayerAge)
            .Select(pair => pair.Key)
            .ToArray();
        if (removed.Length == 0)
            return;

        foreach (var key in removed)
            layers.Remove(key);
        RefreshContent(layers.Values.OrderBy(item => item.Order).ToArray());
        if (layers.Count == 0)
            timer.Stop();
    }

    private void RefreshWindows()
    {
        if (layers.Count == 0)
        {
            HideWindows();
            return;
        }

        var foregroundWindow = GetForegroundWindow();
        if (foregroundWindow == 0 ||
            GetWindowThreadProcessId(foregroundWindow, out var foregroundProcessId) == 0 ||
            foregroundProcessId == 0)
        {
            HideWindows();
            return;
        }

        var target = layers.Values.MaxBy(item => item.UpdatedAt);
        if (target is null || IsIconic(target.Window) ||
            !WindowGeometry.TryGetClientAreaOnScreen(target.Window, target.ProcessId, out var bounds))
        {
            HideWindows();
            return;
        }

        if (foregroundProcessId != target.ProcessId)
        {
            HideWindows();
            return;
        }

        var activeLayers = layers.Values
            .Where(item => item.Window == target.Window &&
                           item.ProcessId == target.ProcessId)
            .OrderBy(item => item.Order)
            .ToArray();
        RefreshContent(activeLayers);

        if (visibleElements.Length == 0)
            HideWindow(visualWindow);
        else
            ShowWindowAt(visualWindow, bounds);

        if (interactiveElements.Length == 0)
            HideWindow(interactiveWindow);
        else
            ShowWindowAt(interactiveWindow, bounds);
    }

    private void RefreshContent(IReadOnlyList<OverlayLayer> contentLayers)
    {
        var nextVisual = contentLayers
            .Select(item => item.VisualContent)
            .Where(item => item is not null)
            .Cast<FrameworkElement>()
            .ToArray();
        var nextInteractive = contentLayers
            .Select(item => item.InteractiveContent)
            .Where(item => item is not null)
            .Cast<FrameworkElement>()
            .ToArray();

        if (!visibleElements.SequenceEqual(nextVisual))
        {
            visualWindow?.SetContent(null);
            visualWindow?.SetContent(CreateContentRoot(nextVisual, isInteractive: false));
            visibleElements = nextVisual;
        }

        if (!interactiveElements.SequenceEqual(nextInteractive))
        {
            interactiveWindow?.SetContent(null);
            interactiveWindow?.SetContent(CreateContentRoot(nextInteractive, isInteractive: true));
            interactiveElements = nextInteractive;
        }
    }

    private void EnsureWindows()
    {
        if (visualWindow is not null)
            return;

        visualWindow = new OverlayLayerWindow(isInteractive: false);
        interactiveWindow = new OverlayLayerWindow(isInteractive: true);
        _ = new WindowInteropHelper(visualWindow).EnsureHandle();
        _ = new WindowInteropHelper(interactiveWindow).EnsureHandle();
    }

    private static Grid CreateContentRoot(IReadOnlyList<FrameworkElement> elements, bool isInteractive)
    {
        var root = new Grid
        {
            Background = Brushes.Transparent,
            Focusable = false,
            IsHitTestVisible = isInteractive
        };
        KeyboardNavigation.SetTabNavigation(root, KeyboardNavigationMode.None);
        var uniqueElements = new HashSet<FrameworkElement>(ReferenceEqualityComparer.Instance);
        foreach (var element in elements)
        {
            if (!uniqueElements.Add(element))
                throw new InvalidOperationException("同一个 WPF 元素不能同时用于多个浮窗模块层。");
            if (element.Parent is not null || VisualTreeHelper.GetParent(element) is not null)
                throw new InvalidOperationException("浮窗内容元素必须先从其他 WPF 容器中移除。");

            if (isInteractive)
                DisableKeyboardFocus(element);
            root.Children.Add(element);
        }
        return root;
    }

    private static void DisableKeyboardFocus(FrameworkElement element)
    {
        element.Focusable = false;
        if (element is Control control)
            control.IsTabStop = false;

        element.Loaded += OnInteractiveElementLoaded;
    }

    private static void OnInteractiveElementLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element)
            return;
        element.Loaded -= OnInteractiveElementLoaded;
        DisableKeyboardFocusInTree(element);
    }

    private static void DisableKeyboardFocusInTree(DependencyObject root)
    {
        if (root is FrameworkElement element)
        {
            element.Focusable = false;
            if (element is Control control)
                control.IsTabStop = false;
        }

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            DisableKeyboardFocusInTree(VisualTreeHelper.GetChild(root, index));
    }

    private static void EnsureContentDispatcher(FrameworkElement? element)
    {
        if (element is not null && !element.Dispatcher.CheckAccess())
            throw new InvalidOperationException("浮窗 WPF 内容必须在其所属 Dispatcher 上创建和更新。");
    }

    private static void ShowWindowAt(OverlayLayerWindow? window, FrameBounds bounds)
    {
        window?.ShowAt(bounds);
    }

    private static void HideWindow(OverlayLayerWindow? window)
    {
        if (window?.IsVisible == true)
            window.Hide();
    }

    private void HideWindows()
    {
        HideWindow(visualWindow);
        HideWindow(interactiveWindow);
    }

    private static bool TrySetWindowBounds(nint window, FrameBounds bounds)
    {
        var previousContext = SetThreadDpiAwarenessContext((nint)DpiAwarenessContextPerMonitorAwareV2);
        if (previousContext == 0)
            return false;

        try
        {
            return SetWindowPos(window, HwndTopmost, bounds.X, bounds.Y,
                bounds.Width, bounds.Height,
                SwpNoActivate | SwpNoOwnerZOrder | SwpShowWindow);
        }
        finally
        {
            SetThreadDpiAwarenessContext(previousContext);
        }
    }

    private sealed class OverlayLayerWindow : Window
    {
        private readonly bool isInteractive;
        private FrameBounds? lastBounds;

        public OverlayLayerWindow(bool isInteractive)
        {
            this.isInteractive = isInteractive;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = -32000;
            Top = -32000;
            Width = double.NaN;
            Height = double.NaN;
            SizeToContent = SizeToContent.Manual;
            SourceInitialized += OnSourceInitialized;
        }

        public void SetContent(FrameworkElement? content)
        {
            if (Content is Panel previousRoot)
                previousRoot.Children.Clear();

            Content = content;
        }

        public void ShowAt(FrameBounds bounds)
        {
            var newlyVisible = !IsVisible;
            if (newlyVisible)
                Show();

            if (!newlyVisible && lastBounds == bounds)
                return;

            var handle = new WindowInteropHelper(this).Handle;
            if (!TrySetWindowBounds(handle, bounds))
            {
                Hide();
                return;
            }

            lastBounds = bounds;
        }

        private void OnSourceInitialized(object? sender, EventArgs e)
        {
            var handle = new WindowInteropHelper(this).Handle;
            var extendedStyle = (long)GetWindowLongPtr(handle, GwlExStyle) |
                                WsExNoActivate | WsExToolWindow;
            if (!isInteractive)
                extendedStyle |= WsExTransparent;

            Marshal.SetLastPInvokeError(0);
            SetWindowLongPtr(handle, GwlExStyle, (nint)extendedStyle);
            var error = Marshal.GetLastPInvokeError();
            if (error != 0)
                throw new System.ComponentModel.Win32Exception(error);

            HwndSource.FromHwnd(handle)?.AddHook(WindowProc);
            SetWindowPos(handle, 0, 0, 0, 0, 0,
                SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
        }

        private nint WindowProc(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
        {
            if (message != WmMouseActivate)
                return 0;

            handled = true;
            return (nint)MaNoActivate;
        }
    }

    private sealed class OverlayLayer(
        nint window,
        uint processId,
        FrameworkElement? visualContent,
        FrameworkElement? interactiveContent,
        long updatedAt,
        long order)
    {
        public nint Window { get; set; } = window;
        public uint ProcessId { get; set; } = processId;
        public FrameworkElement? VisualContent { get; set; } = visualContent;
        public FrameworkElement? InteractiveContent { get; set; } = interactiveContent;
        public long UpdatedAt { get; set; } = updatedAt;
        public long Order { get; } = order;
    }

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint window);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern nint GetWindowLongPtr(nint window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern nint SetWindowLongPtr(nint window, int index, nint value);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint window, nint insertAfter,
        int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint dpiContext);
}
