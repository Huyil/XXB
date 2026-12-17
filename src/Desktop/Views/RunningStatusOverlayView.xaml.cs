using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using XXB.Desktop.Session;

namespace XXB.Desktop.Views;

public partial class RunningStatusOverlayView : UserControl
{
    private static readonly TimeSpan CapsuleMoveDuration = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan DetailsTransitionDuration = TimeSpan.FromMilliseconds(340);
    private static readonly TimeSpan OpacityTransitionDuration = TimeSpan.FromMilliseconds(180);
    private static readonly TimeSpan HoverTrackingInterval = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan StateFadeOutDuration = TimeSpan.FromMilliseconds(90);
    private static readonly TimeSpan StateResizeDuration = TimeSpan.FromMilliseconds(260);
    private static readonly TimeSpan StateFadeInDuration = TimeSpan.FromMilliseconds(150);
    private readonly RectangleGeometry _detailsPanelClip = new()
    {
        RadiusX = 12,
        RadiusY = 12
    };
    private int _transitionVersion;
    private int _contentTransitionVersion;
    private object? _capsuleStatusDataContext;
    private object? _pendingDataContext;
    private bool _detailsTransitioning;
    private bool _contentTransitioning;
    private bool _isHovered;
    private bool _reportedHoverState;
    private readonly bool _isInteractiveLayer;
    private readonly DispatcherTimer _hoverTrackingTimer;
    private Brush _transferButtonForeground = Brushes.White;

    public static readonly DependencyProperty IsDetailsExpandedProperty =
        DependencyProperty.RegisterAttached(
            "IsDetailsExpanded",
            typeof(bool),
            typeof(RunningStatusOverlayView),
            new PropertyMetadata(false, OnIsDetailsExpandedChanged));

    public static readonly DependencyProperty AppearanceProperty =
        DependencyProperty.Register(
            nameof(Appearance),
            typeof(RunningOverlayOptions),
            typeof(RunningStatusOverlayView),
            new PropertyMetadata(RunningOverlayOptions.Default, OnAppearanceChanged));

    public static readonly DependencyProperty HouseFamilyTransferCommandProperty =
        DependencyProperty.Register(
            nameof(HouseFamilyTransferCommand),
            typeof(ICommand),
            typeof(RunningStatusOverlayView));

    public RunningStatusOverlayView(bool isInteractiveLayer = false)
    {
        _isInteractiveLayer = isInteractiveLayer;
        _hoverTrackingTimer = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = HoverTrackingInterval
        };
        _hoverTrackingTimer.Tick += OnHoverTrackingTick;
        InitializeComponent();
        IsHitTestVisible = isInteractiveLayer;
        if (isInteractiveLayer)
        {
            Loaded += OnInteractiveViewLoaded;
            Unloaded += OnInteractiveViewUnloaded;
        }
        DataContextChanged += OnOverlayDataContextChanged;
        DetailsContent.LayoutUpdated += OnDetailsContentLayoutUpdated;
        DetailsPanel.Clip = _detailsPanelClip;
        DetailsPanel.SizeChanged += OnDetailsPanelSizeChanged;
        UpdateDetailsPanelClip(DetailsPanel.RenderSize);
        ApplyAppearance();
    }

    public ICommand? HouseFamilyTransferCommand
    {
        get => (ICommand?)GetValue(HouseFamilyTransferCommandProperty);
        set => SetValue(HouseFamilyTransferCommandProperty, value);
    }

    private void OnDetailsContentLayoutUpdated(object? sender, EventArgs e)
    {
        ApplyLayerAppearance();
    }

    private void OnDetailsPanelSizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateDetailsPanelClip(e.NewSize);

    internal void SetCapsuleStatus(object? status) =>
        SetCapsuleDataContext(status);

    private void OnOverlayDataContextChanged(object sender, DependencyPropertyChangedEventArgs e) =>
        SetCapsuleDataContext(_capsuleStatusDataContext);

    private void SetCapsuleDataContext(object? status)
    {
        _capsuleStatusDataContext = status;
        CapsuleBorder.DataContext = status ?? DataContext;
    }

    private void UpdateDetailsPanelClip(Size size) =>
        _detailsPanelClip.Rect = new Rect(new Point(), size);

    internal RunningOverlayOptions Appearance
    {
        get => (RunningOverlayOptions)GetValue(AppearanceProperty);
        set => SetValue(AppearanceProperty, value);
    }

    internal Action<bool>? HoverStateChanged { get; set; }

    internal void SetHoverState(bool isHovered)
    {
        if (_isInteractiveLayer || _isHovered == isHovered)
            return;

        _isHovered = isHovered;
        ApplyOverlayOpacity(animate: true);
    }

    private void OnInteractiveViewLoaded(object sender, RoutedEventArgs e)
    {
        _hoverTrackingTimer.Start();
        UpdateHoverStateFromCursor();
    }

    private void OnInteractiveViewUnloaded(object sender, RoutedEventArgs e)
    {
        _hoverTrackingTimer.Stop();
        ReportHoverState(false);
    }

    private void OnHoverTrackingTick(object? sender, EventArgs e) =>
        UpdateHoverStateFromCursor();

    private void UpdateHoverStateFromCursor()
    {
        if (!IsLoaded || !IsVisible || !GetCursorPos(out var cursor))
        {
            ReportHoverState(false);
            return;
        }

        var screenPoint = new Point(cursor.X, cursor.Y);
        var isOverOverlay =
            IsPointerWithin(CapsuleBorder, screenPoint) ||
            IsPointerWithin(DetailsCard, screenPoint);
        if (!isOverOverlay)
        {
            ReportHoverState(false);
            return;
        }

        var isOverTransferButton = FindVisuals<Button>(OverlayStack)
            .Any(button => IsPointerWithin(button, screenPoint));
        ReportHoverState(!isOverTransferButton);
    }

    private void ReportHoverState(bool isHovered)
    {
        if (_reportedHoverState == isHovered)
            return;

        _reportedHoverState = isHovered;
        HoverStateChanged?.Invoke(isHovered);
    }

    private static bool IsPointerWithin(FrameworkElement element, Point screenPoint)
    {
        if (!element.IsVisible || element.ActualWidth <= 0 || element.ActualHeight <= 0)
            return false;

        try
        {
            var topLeft = element.PointToScreen(new Point(0, 0));
            var bottomRight = element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight));
            return screenPoint.X >= Math.Min(topLeft.X, bottomRight.X) &&
                   screenPoint.X <= Math.Max(topLeft.X, bottomRight.X) &&
                   screenPoint.Y >= Math.Min(topLeft.Y, bottomRight.Y) &&
                   screenPoint.Y <= Math.Max(topLeft.Y, bottomRight.Y);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    public static bool GetIsDetailsExpanded(DependencyObject target) =>
        (bool)target.GetValue(IsDetailsExpandedProperty);

    public static void SetIsDetailsExpanded(DependencyObject target, bool value) =>
        target.SetValue(IsDetailsExpandedProperty, value);

    internal void TransitionToState(object? state)
    {
        if (ReferenceEquals(DataContext, state))
        {
            if (_pendingDataContext is not null)
                CancelContentTransition(applyPendingState: false);
            return;
        }

        if (ReferenceEquals(_pendingDataContext, state))
            return;

        _pendingDataContext = state;
        StartPendingContentTransition();
    }

    private void StartPendingContentTransition()
    {
        if (_pendingDataContext is not { } nextState || _detailsTransitioning)
            return;

        if (!Appearance.AnimateTransitions || !IsLoaded ||
            !GetIsDetailsExpanded(this) || DetailsPanel.Visibility != Visibility.Visible)
        {
            ApplyPendingDataContextImmediately();
            return;
        }

        _contentTransitioning = true;
        var version = ++_contentTransitionVersion;
        FreezeContentAnimations();
        Animate(
            DetailsContent,
            UIElement.OpacityProperty,
            DetailsContent.Opacity,
            0,
            StateFadeOutDuration,
            CreateSmoothEase(EasingMode.EaseIn),
            () => BeginContentResize(nextState, version));
    }

    private void BeginContentResize(object nextState, int version)
    {
        if (!IsCurrentContentTransition(version))
            return;

        if (ReferenceEquals(_pendingDataContext, nextState))
            _pendingDataContext = null;

        var initialWidth = Math.Max(1, DetailsPanel.ActualWidth);
        var initialHeight = Math.Max(1, DetailsPanel.ActualHeight);
        DataContext = nextState;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            if (!IsCurrentContentTransition(version))
                return;

            var targetSize = MeasureDetailsSize();
            DetailsPanel.Width = initialWidth;
            DetailsPanel.Height = initialHeight;
            DetailsContent.Opacity = 0;
            Animate(
                DetailsPanel,
                FrameworkElement.WidthProperty,
                initialWidth,
                targetSize.Width,
                StateResizeDuration,
                CreateSmoothEase(EasingMode.EaseInOut));
            Animate(
                DetailsPanel,
                FrameworkElement.HeightProperty,
                initialHeight,
                targetSize.Height,
                StateResizeDuration,
                CreateSmoothEase(EasingMode.EaseInOut),
                () => FadeInNewContent(version));
        }));
    }

    private void FadeInNewContent(int version)
    {
        if (!IsCurrentContentTransition(version))
            return;

        SetBaseValue(DetailsPanel, FrameworkElement.WidthProperty, double.NaN);
        SetBaseValue(DetailsPanel, FrameworkElement.HeightProperty, double.NaN);
        Animate(
            DetailsContent,
            UIElement.OpacityProperty,
            DetailsContent.Opacity,
            1,
            StateFadeInDuration,
            CreateSmoothEase(EasingMode.EaseOut),
            () =>
            {
                if (!IsCurrentContentTransition(version))
                    return;

                SetBaseValue(DetailsContent, UIElement.OpacityProperty, 1);
                _contentTransitioning = false;
                StartPendingContentTransition();
            });
    }

    private bool IsCurrentContentTransition(int version) =>
        version == _contentTransitionVersion && _contentTransitioning;

    private void ApplyPendingDataContextImmediately()
    {
        if (_pendingDataContext is not { } nextState)
            return;

        _pendingDataContext = null;
        _contentTransitionVersion++;
        _contentTransitioning = false;
        SetBaseValue(DetailsContent, UIElement.OpacityProperty, 1);
        SetBaseValue(DetailsPanel, FrameworkElement.WidthProperty, double.NaN);
        SetBaseValue(DetailsPanel, FrameworkElement.HeightProperty, double.NaN);
        DataContext = nextState;
    }

    private void CancelContentTransition(bool applyPendingState)
    {
        if (!_contentTransitioning && _pendingDataContext is null)
            return;

        _contentTransitionVersion++;
        if (_contentTransitioning)
            FreezeContentAnimations();
        _contentTransitioning = false;

        if (applyPendingState && _pendingDataContext is { } nextState)
            DataContext = nextState;
        _pendingDataContext = null;

        SetBaseValue(DetailsContent, UIElement.OpacityProperty, 1);
        SetBaseValue(DetailsPanel, FrameworkElement.WidthProperty, double.NaN);
        SetBaseValue(DetailsPanel, FrameworkElement.HeightProperty, double.NaN);
    }

    private void FreezeContentAnimations()
    {
        SetBaseValue(DetailsPanel, FrameworkElement.WidthProperty, DetailsPanel.ActualWidth);
        SetBaseValue(DetailsPanel, FrameworkElement.HeightProperty, DetailsPanel.ActualHeight);
        SetBaseValue(DetailsContent, UIElement.OpacityProperty, DetailsContent.Opacity);
    }

    private static void OnIsDetailsExpandedChanged(DependencyObject dependencyObject, DependencyPropertyChangedEventArgs e)
    {
        if (dependencyObject is RunningStatusOverlayView view)
            view.QueueTransition((bool)e.NewValue);
    }

    private static void OnAppearanceChanged(DependencyObject dependencyObject, DependencyPropertyChangedEventArgs e)
    {
        if (dependencyObject is not RunningStatusOverlayView view)
            return;

        view.CancelContentTransition(applyPendingState: true);
        view._transitionVersion++;
        view.ApplyAppearance();
        view.ApplyExpandedState(GetIsDetailsExpanded(view));
    }

    private void ApplyAppearance()
    {
        if (OverlayStack is null)
            return;

        var options = Appearance.Normalize();
        var anchor = options.Anchor;
        var horizontalAlignment = anchor switch
        {
            RunningOverlayAnchor.BottomLeft or RunningOverlayAnchor.TopLeft => HorizontalAlignment.Left,
            RunningOverlayAnchor.BottomRight or RunningOverlayAnchor.TopRight => HorizontalAlignment.Right,
            _ => HorizontalAlignment.Center
        };
        var top = anchor is RunningOverlayAnchor.TopLeft or RunningOverlayAnchor.TopCenter or RunningOverlayAnchor.TopRight;
        var centered = horizontalAlignment == HorizontalAlignment.Center;

        OverlayRoot.HorizontalAlignment = horizontalAlignment;
        OverlayRoot.VerticalAlignment = top ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        OverlayRoot.Margin = new Thickness(0);
        OverlayStack.HorizontalAlignment = horizontalAlignment;
        OverlayStack.VerticalAlignment = top ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        OverlayStack.RenderTransformOrigin = new Point(
            centered ? 0.5 : horizontalAlignment == HorizontalAlignment.Left ? 0 : 1,
            top ? 0 : 1);

        var scale = options.ScalePercent / 100d;
        ContentScale.ScaleX = scale;
        ContentScale.ScaleY = scale;
        PositionTransform.X = centered || horizontalAlignment == HorizontalAlignment.Left
            ? options.OffsetX
            : -options.OffsetX;
        PositionTransform.Y = top ? options.OffsetY : -options.OffsetY;
        ApplyOverlayOpacity(animate: IsLoaded);

        var fontSize = options.FontSize;
        var foreground = new SolidColorBrush(options.TextColorKey switch
        {
            "white" => Color.FromRgb(255, 248, 236),
            "soft" => Color.FromRgb(231, 229, 222),
            "green" => Color.FromRgb(220, 232, 220),
            _ => Color.FromRgb(74, 63, 53)
        });
        _transferButtonForeground = foreground;
        foreach (var text in FindTextBlocks(OverlayStack))
            text.FontSize = fontSize;

        var background = options.BackgroundColorKey switch
        {
            "charcoal" => Color.FromRgb(40, 41, 38),
            "moss" => Color.FromRgb(47, 60, 52),
            "blue" => Color.FromRgb(51, 65, 74),
            "light" => Color.FromRgb(242, 242, 238),
            _ => Color.FromRgb(255, 250, 240)
        };
        var alpha = (byte)Math.Clamp(options.OpacityPercent * 255 / 100, 0, 255);
        var outline = options.BorderColorKey switch
        {
            "referenceDark" => Color.FromRgb(0x42, 0x40, 0x3D),
            "warm" => Color.FromRgb(0xD6, 0xCB, 0xB9),
            "moss" => Color.FromRgb(0x82, 0x91, 0x84),
            _ => Colors.White
        };
        var backgroundBrush = new SolidColorBrush(Color.FromRgb(background.R, background.G, background.B));
        var borderBrush = new SolidColorBrush(Color.FromArgb(
            (byte)Math.Min(255, alpha + 25), outline.R, outline.G, outline.B));
        backgroundBrush.Freeze();
        borderBrush.Freeze();

        CapsuleBorder.Background = backgroundBrush;
        DetailsCard.Background = backgroundBrush;
        CapsuleBorder.BorderBrush = borderBrush;
        DetailsCard.BorderBrush = borderBrush;
        CapsuleBorder.BorderThickness = new Thickness(options.BorderWidth);
        DetailsCard.BorderThickness = new Thickness(options.BorderWidth);
        foreach (var text in FindTextBlocks(OverlayStack))
            text.Foreground = foreground;
        if (GetIsDetailsExpanded(this))
            DetailsPanel.Visibility = Visibility.Visible;
        ApplyLayerAppearance();
    }

    private void ApplyOverlayOpacity(bool animate)
    {
        var options = Appearance.Normalize();
        var opacityPercent = !_isInteractiveLayer && _isHovered
            ? options.HoverOpacityPercent
            : options.OpacityPercent;
        var targetOpacity = opacityPercent / 100d;
        if (!animate || !IsLoaded)
        {
            OverlayStack.BeginAnimation(UIElement.OpacityProperty, null);
            OverlayStack.Opacity = targetOpacity;
            return;
        }

        var currentOpacity = OverlayStack.Opacity;
        OverlayStack.BeginAnimation(
            UIElement.OpacityProperty,
            new DoubleAnimation
            {
                From = currentOpacity,
                To = targetOpacity,
                Duration = new Duration(OpacityTransitionDuration),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
            });
    }

    private void ApplyLayerAppearance()
    {
        if (_isInteractiveLayer)
        {
            foreach (var text in FindTextBlocks(OverlayStack))
            {
                if (!IsWithinButton(text) && text.Foreground != Brushes.Transparent)
                    text.Foreground = Brushes.Transparent;
            }

            foreach (var ellipse in FindVisuals<Ellipse>(OverlayStack))
                ellipse.Fill = Brushes.Transparent;

            foreach (var border in FindVisuals<Border>(OverlayStack))
            {
                if (IsWithinButton(border))
                    continue;

                border.Background = Brushes.Transparent;
                border.BorderBrush = Brushes.Transparent;
                border.BorderThickness = new Thickness(0);
                border.Effect = null;
            }
        }

        foreach (var button in FindVisuals<Button>(OverlayStack))
        {
            button.Focusable = false;
            button.IsTabStop = false;
            button.IsHitTestVisible = _isInteractiveLayer;
            button.Foreground = _transferButtonForeground;
            button.Opacity = _isInteractiveLayer ? 1 : 0;
        }
    }

    private static bool IsWithinButton(DependencyObject element)
    {
        for (var parent = VisualTreeHelper.GetParent(element); parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is Button)
                return true;
        }

        return false;
    }

    private static IEnumerable<TextBlock> FindTextBlocks(DependencyObject root)
        => FindVisuals<TextBlock>(root);

    private static IEnumerable<T> FindVisuals<T>(DependencyObject root)
        where T : DependencyObject
    {
        if (root is T item)
            yield return item;

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            foreach (var child in FindVisuals<T>(VisualTreeHelper.GetChild(root, index)))
                yield return child;
        }
    }

    private void QueueTransition(bool expanded)
    {
        var version = ++_transitionVersion;
        CancelContentTransition(applyPendingState: true);
        Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            if (!IsCurrentTransition(version, expanded))
                return;

            if (!Appearance.AnimateTransitions)
            {
                ApplyExpandedState(expanded);
                StartPendingContentTransition();
                return;
            }

            _detailsTransitioning = true;
            FreezeCurrentAnimations();
            if (expanded)
                ExpandDetails(version);
            else
                CollapseDetails(version);
        }));
    }

    private bool IsCurrentTransition(int version, bool expanded) =>
        version == _transitionVersion && GetIsDetailsExpanded(this) == expanded;

    private void FreezeCurrentAnimations()
    {
        var capsuleY = CapsuleTransform.Y;
        var panelWidth = DetailsPanel.Visibility == Visibility.Visible
            ? DetailsPanel.ActualWidth
            : 0;
        var panelHeight = DetailsPanel.Visibility == Visibility.Visible
            ? DetailsPanel.ActualHeight
            : 0;
        var opacity = DetailsPanel.Opacity;

        SetBaseValue(CapsuleTransform, TranslateTransform.YProperty, capsuleY);
        SetBaseValue(DetailsPanel, FrameworkElement.WidthProperty, panelWidth);
        SetBaseValue(DetailsPanel, FrameworkElement.HeightProperty, panelHeight);
        SetBaseValue(DetailsPanel, UIElement.OpacityProperty, opacity);
    }

    private void ExpandDetails(int version)
    {
        var initialWidth = DetailsPanel.Visibility == Visibility.Visible
            ? DetailsPanel.ActualWidth
            : 0;
        var initialHeight = DetailsPanel.Visibility == Visibility.Visible
            ? DetailsPanel.ActualHeight
            : 0;
        var targetSize = MeasureDetailsSize();
        var initialCapsuleY = CapsuleTransform.Y;
        if (IsTopAnchor)
        {
            DetailsPanel.Visibility = Visibility.Visible;
            DetailsPanel.Width = initialWidth;
            DetailsPanel.Height = initialHeight;
            AnimateDetailsExpansion(initialWidth, targetSize.Width, initialHeight, targetSize.Height, version);
            return;
        }

        var capsuleYBeforeExpansion = initialHeight - targetSize.Height;

        Animate(
            CapsuleTransform,
            TranslateTransform.YProperty,
            initialCapsuleY,
            capsuleYBeforeExpansion,
            CapsuleMoveDuration,
            CreateSmoothEase(EasingMode.EaseInOut),
            () =>
            {
                if (!IsCurrentTransition(version, expanded: true))
                    return;

                SetBaseValue(CapsuleTransform, TranslateTransform.YProperty, capsuleYBeforeExpansion);
                DetailsPanel.Visibility = Visibility.Visible;
                DetailsPanel.Width = initialWidth;
                DetailsPanel.Height = initialHeight;

                // The panel's growth and this offset cancel, keeping the capsule in place while details unfold.
                AnimateDetailsExpansion(
                    initialWidth,
                    targetSize.Width,
                    initialHeight,
                    targetSize.Height,
                    version,
                    capsuleYBeforeExpansion);
            });
    }

    private void AnimateDetailsExpansion(
        double initialWidth,
        double targetWidth,
        double initialHeight,
        double targetHeight,
        int version,
        double? capsuleYBeforeExpansion = null)
    {
        Animate(
            DetailsPanel,
            FrameworkElement.WidthProperty,
            initialWidth,
            targetWidth,
            DetailsTransitionDuration,
            CreateSmoothEase(EasingMode.EaseOut));
        Animate(
            DetailsPanel,
            FrameworkElement.HeightProperty,
            initialHeight,
            targetHeight,
            DetailsTransitionDuration,
            CreateSmoothEase(EasingMode.EaseOut),
            capsuleYBeforeExpansion is null
                ? () => CompleteExpansion(version)
                : null);
        Animate(
            DetailsPanel,
            UIElement.OpacityProperty,
            DetailsPanel.Opacity,
            1,
            DetailsTransitionDuration,
            null);
        if (capsuleYBeforeExpansion is { } startingY)
        {
            Animate(
                CapsuleTransform,
                TranslateTransform.YProperty,
                startingY,
                0,
                DetailsTransitionDuration,
                CreateSmoothEase(EasingMode.EaseOut),
                () =>
                {
                    if (!IsCurrentTransition(version, expanded: true))
                        return;

                    SetBaseValue(DetailsPanel, FrameworkElement.WidthProperty, double.NaN);
                    SetBaseValue(DetailsPanel, FrameworkElement.HeightProperty, double.NaN);
                    SetBaseValue(DetailsPanel, UIElement.OpacityProperty, 1);
                    SetBaseValue(CapsuleTransform, TranslateTransform.YProperty, 0);
                    _detailsTransitioning = false;
                    StartPendingContentTransition();
                });
        }
    }

    private void CompleteExpansion(int version)
    {
        if (!IsCurrentTransition(version, expanded: true))
            return;
        SetBaseValue(DetailsPanel, FrameworkElement.WidthProperty, double.NaN);
        SetBaseValue(DetailsPanel, FrameworkElement.HeightProperty, double.NaN);
        SetBaseValue(DetailsPanel, UIElement.OpacityProperty, 1);
        _detailsTransitioning = false;
        StartPendingContentTransition();
    }

    private void CollapseDetails(int version)
    {
        var panelWidth = DetailsPanel.Visibility == Visibility.Visible
            ? DetailsPanel.ActualWidth
            : 0;
        var panelHeight = DetailsPanel.Visibility == Visibility.Visible
            ? DetailsPanel.ActualHeight
            : 0;
        var capsuleY = CapsuleTransform.Y;

        if (IsTopAnchor)
        {
            AnimateDetailsCollapse(panelWidth, panelHeight, version);
            return;
        }

        if (panelWidth <= 0.5 && panelHeight <= 0.5 && DetailsPanel.Opacity <= 0.01)
        {
            DetailsPanel.Visibility = Visibility.Collapsed;
            SetBaseValue(DetailsPanel, FrameworkElement.WidthProperty, double.NaN);
            SetBaseValue(DetailsPanel, FrameworkElement.HeightProperty, double.NaN);
            CompleteCollapse(version, capsuleY);
            return;
        }

        var capsuleYAfterCollapse = capsuleY - panelHeight;
        AnimateDetailsCollapse(panelWidth, panelHeight, version, capsuleYAfterCollapse, capsuleY);
    }

    private void AnimateDetailsCollapse(
        double panelWidth,
        double panelHeight,
        int version,
        double? capsuleYAfterCollapse = null,
        double? capsuleY = null)
    {
        Animate(
            DetailsPanel,
            FrameworkElement.WidthProperty,
            panelWidth,
            0,
            DetailsTransitionDuration,
            CreateSmoothEase(EasingMode.EaseIn));
        Animate(
            DetailsPanel,
            FrameworkElement.HeightProperty,
            panelHeight,
            0,
            DetailsTransitionDuration,
            CreateSmoothEase(EasingMode.EaseIn),
            capsuleYAfterCollapse is null
                ? () => CompleteCollapse(version, 0)
                : null);
        Animate(
            DetailsPanel,
            UIElement.OpacityProperty,
            DetailsPanel.Opacity,
            0,
            DetailsTransitionDuration,
            null);
        if (capsuleYAfterCollapse is { } collapsedY && capsuleY is { } currentY)
        {
            Animate(
                CapsuleTransform,
                TranslateTransform.YProperty,
                currentY,
                collapsedY,
                DetailsTransitionDuration,
                CreateSmoothEase(EasingMode.EaseIn),
                () => CompleteCollapse(version, collapsedY));
        }
    }

    private void CompleteCollapse(int version, double collapsedY)
    {
        if (!IsCurrentTransition(version, expanded: false))
            return;

        SetBaseValue(DetailsPanel, FrameworkElement.WidthProperty, double.NaN);
        SetBaseValue(DetailsPanel, FrameworkElement.HeightProperty, double.NaN);
        SetBaseValue(DetailsPanel, UIElement.OpacityProperty, 0);
        DetailsPanel.Visibility = Visibility.Collapsed;
        if (IsTopAnchor)
        {
            SetBaseValue(CapsuleTransform, TranslateTransform.YProperty, 0);
            _detailsTransitioning = false;
            StartPendingContentTransition();
            return;
        }

        Animate(
            CapsuleTransform,
            TranslateTransform.YProperty,
            collapsedY,
            0,
            CapsuleMoveDuration,
            CreateSmoothEase(EasingMode.EaseInOut),
            () =>
            {
                if (IsCurrentTransition(version, expanded: false))
                {
                    SetBaseValue(CapsuleTransform, TranslateTransform.YProperty, 0);
                    _detailsTransitioning = false;
                    StartPendingContentTransition();
                }
            });
    }

    private bool IsTopAnchor =>
        Appearance.Anchor is RunningOverlayAnchor.TopLeft or RunningOverlayAnchor.TopCenter or RunningOverlayAnchor.TopRight;

    private void ApplyExpandedState(bool expanded)
    {
        _contentTransitionVersion++;
        _contentTransitioning = false;
        _pendingDataContext = null;
        _detailsTransitioning = false;
        foreach (var target in new DependencyObject[] { CapsuleTransform, DetailsPanel })
            foreach (var property in target switch
                     {
                         TranslateTransform => new[] { TranslateTransform.YProperty },
                         _ => new[]
                         {
                             FrameworkElement.WidthProperty,
                             FrameworkElement.HeightProperty,
                             UIElement.OpacityProperty
                         }
                     })
                ((IAnimatable)target).BeginAnimation(property, null);

        CapsuleTransform.Y = 0;
        DetailsContent.Opacity = 1;
        if (!expanded)
        {
            DetailsPanel.Visibility = Visibility.Collapsed;
            DetailsPanel.Width = double.NaN;
            DetailsPanel.Height = double.NaN;
            DetailsPanel.Opacity = 0;
            return;
        }

        DetailsPanel.Visibility = Visibility.Visible;
        DetailsPanel.Width = double.NaN;
        DetailsPanel.Height = double.NaN;
        DetailsPanel.Opacity = 1;
    }

    private Size MeasureDetailsSize()
    {
        var visibility = DetailsPanel.Visibility;
        var width = DetailsPanel.Width;
        var height = DetailsPanel.Height;

        DetailsPanel.Visibility = Visibility.Visible;
        DetailsPanel.Width = double.NaN;
        DetailsPanel.Height = double.NaN;
        DetailsPanel.Measure(new Size(DetailsPanel.MaxWidth, double.PositiveInfinity));
        var desiredSize = DetailsPanel.DesiredSize;

        DetailsPanel.Width = width;
        DetailsPanel.Height = height;
        DetailsPanel.Visibility = visibility;
        return new Size(Math.Max(1, desiredSize.Width), Math.Max(1, desiredSize.Height));
    }

    private static CubicEase CreateSmoothEase(EasingMode mode) =>
        new()
        {
            EasingMode = mode
        };

    private static void SetBaseValue(DependencyObject target, DependencyProperty property, double value)
    {
        ((IAnimatable)target).BeginAnimation(property, null);
        target.SetValue(property, value);
    }

    private static void Animate(
        DependencyObject target,
        DependencyProperty property,
        double from,
        double to,
        TimeSpan duration,
        IEasingFunction? easingFunction,
        Action? completed = null)
    {
        var animation = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = new Duration(duration),
            EasingFunction = easingFunction
        };
        if (completed is not null)
            animation.Completed += (_, _) => completed();

        ((IAnimatable)target).BeginAnimation(property, animation);
    }
}
