using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using XXB.Desktop.Session;

namespace XXB.Desktop.Views;

internal partial class HouseFamilyTransferOverlayView : UserControl
{
    private readonly HouseFamilyTransferCardTransition transition;

    public HouseFamilyTransferOverlayView()
    {
        InitializeComponent();
        transition = new HouseFamilyTransferCardTransition(TransferCard, TransferContent, TransferTranslation);
    }

    internal void PlaceBesideDetails(Rect detailsBounds, RunningOverlayOptions options)
    {
        SetPlacement(TransferCard, detailsBounds, options);
        transition.UpdateScale(options.ScalePercent / 100d);
    }

    internal void SetMerged(bool merged, bool animate, RunningOverlayOptions options) =>
        transition.SetMerged(
            merged,
            animate && options.AnimateTransitions,
            options.OpacityPercent / 100d,
            options.ScalePercent / 100d);

    internal static void SetPlacement(Border card, Rect detailsBounds, RunningOverlayOptions appearance)
    {
        var options = appearance.Normalize();
        var scale = Math.Max(0.01, options.ScalePercent / 100d);
        if (!detailsBounds.IsEmpty && detailsBounds.Width > 0 && detailsBounds.Height > 0)
        {
            card.HorizontalAlignment = HorizontalAlignment.Left;
            card.VerticalAlignment = VerticalAlignment.Top;
            card.Margin = new Thickness(detailsBounds.Right + 12, detailsBounds.Top, 0, 0);
            card.RenderTransformOrigin = new Point(0, 0);
            card.Height = detailsBounds.Height / scale;
            return;
        }

        var horizontal = options.Anchor switch
        {
            RunningOverlayAnchor.BottomRight or RunningOverlayAnchor.TopRight => HorizontalAlignment.Right,
            RunningOverlayAnchor.BottomCenter or RunningOverlayAnchor.TopCenter => HorizontalAlignment.Center,
            _ => HorizontalAlignment.Left
        };
        var top = options.Anchor is RunningOverlayAnchor.TopLeft or
            RunningOverlayAnchor.TopCenter or RunningOverlayAnchor.TopRight;
        card.HorizontalAlignment = horizontal;
        card.VerticalAlignment = top ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        card.RenderTransformOrigin = new Point(
            horizontal == HorizontalAlignment.Left ? 0 : horizontal == HorizontalAlignment.Center ? 0.5 : 1,
            top ? 0 : 1);
        card.Margin = new Thickness(
            horizontal == HorizontalAlignment.Right ? 0 : options.OffsetX,
            top ? options.OffsetY : 0,
            horizontal == HorizontalAlignment.Right ? options.OffsetX : 0,
            top ? 0 : options.OffsetY);
        card.Height = double.NaN;
    }
}

internal sealed class HouseFamilyTransferCardTransition(
    Border card,
    FrameworkElement content,
    TranslateTransform translation)
{
    private static readonly TimeSpan TextFadeOutDuration = TimeSpan.FromMilliseconds(85);
    private static readonly TimeSpan CardMoveDuration = TimeSpan.FromMilliseconds(280);
    private static readonly TimeSpan TextFadeInDuration = TimeSpan.FromMilliseconds(150);
    private const double CardGap = 12;
    private int version;
    private bool? merged;
    private bool animating;
    private double scale = 1;
    private double visibleOpacity = 1;
    private double lastMeasuredWidth;

    public void UpdateScale(double value)
    {
        scale = Math.Max(0.01, value);
        CaptureWidth();
        if (merged == true && !animating)
            translation.X = GetMergedOffset();
    }

    public void SetMerged(bool shouldMerge, bool animate, double opacity, double newScale)
    {
        visibleOpacity = Math.Clamp(opacity, 0, 1);
        scale = Math.Max(0.01, newScale);
        CaptureWidth();
        if (merged == shouldMerge)
        {
            if (shouldMerge && !animating)
                translation.X = GetMergedOffset();
            return;
        }

        var wasCollapsed = card.Visibility == Visibility.Collapsed;
        var currentX = translation.X;
        var currentOpacity = wasCollapsed ? 0 : card.Opacity;
        var currentContentOpacity = wasCollapsed ? 0 : content.Opacity;
        version++;
        ClearAnimations();
        translation.X = currentX;
        content.Opacity = currentContentOpacity;
        merged = shouldMerge;

        if (!animate || !card.IsLoaded)
        {
            ApplyImmediately(shouldMerge);
            return;
        }

        animating = true;
        if (shouldMerge)
        {
            card.Visibility = Visibility.Visible;
            card.IsHitTestVisible = false;
            Animate(
                content,
                UIElement.OpacityProperty,
                currentContentOpacity,
                0,
                TextFadeOutDuration,
                CreateEase(EasingMode.EaseIn),
                () => BeginMergeMotion(version, currentX, currentOpacity));
            return;
        }

        card.Visibility = Visibility.Visible;
        card.IsHitTestVisible = true;
        if (wasCollapsed)
        {
            content.Opacity = 0;
            card.Measure(new Size(card.MaxWidth, double.PositiveInfinity));
            CaptureWidth();
            currentX = GetMergedOffset();
            translation.X = currentX;
            currentOpacity = 0;
            currentContentOpacity = 0;
        }

        Animate(
            translation,
            TranslateTransform.XProperty,
            currentX,
            0,
            CardMoveDuration,
            CreateEase(EasingMode.EaseOut));
        Animate(
            card,
            UIElement.OpacityProperty,
            currentOpacity,
            visibleOpacity,
            CardMoveDuration,
            CreateEase(EasingMode.EaseOut),
            () => CompleteSeparation(version));
        Animate(
            content,
            UIElement.OpacityProperty,
            currentContentOpacity,
            1,
            TextFadeInDuration,
            CreateEase(EasingMode.EaseOut),
            beginTime: TimeSpan.FromMilliseconds(70));
    }

    private void BeginMergeMotion(int transitionVersion, double startingX, double startingOpacity)
    {
        if (transitionVersion != version || merged != true)
            return;

        var targetX = GetMergedOffset();
        Animate(
            translation,
            TranslateTransform.XProperty,
            startingX,
            targetX,
            CardMoveDuration,
            CreateEase(EasingMode.EaseInOut));
        Animate(
            card,
            UIElement.OpacityProperty,
            startingOpacity,
            0,
            CardMoveDuration,
            CreateEase(EasingMode.EaseInOut),
            () => CompleteMerge(transitionVersion, targetX));
    }

    private void CompleteMerge(int transitionVersion, double targetX)
    {
        if (transitionVersion != version || merged != true)
            return;

        animating = false;
        ClearAnimations();
        translation.X = targetX;
        content.Opacity = 1;
        card.Visibility = Visibility.Collapsed;
        card.IsHitTestVisible = false;
    }

    private void CompleteSeparation(int transitionVersion)
    {
        if (transitionVersion != version || merged != false)
            return;

        animating = false;
        ClearAnimations();
        translation.X = 0;
        content.Opacity = 1;
        card.Visibility = Visibility.Visible;
        card.IsHitTestVisible = true;
    }

    private void ApplyImmediately(bool shouldMerge)
    {
        animating = false;
        if (shouldMerge)
        {
            translation.X = GetMergedOffset();
            content.Opacity = 0;
            card.Visibility = Visibility.Collapsed;
            card.IsHitTestVisible = false;
            return;
        }

        translation.X = 0;
        content.Opacity = 1;
        card.Visibility = Visibility.Visible;
        card.IsHitTestVisible = true;
    }

    private double GetMergedOffset() => -(GetCardWidth() * scale + CardGap);

    private double GetCardWidth()
    {
        CaptureWidth();
        if (lastMeasuredWidth > 0.5)
            return lastMeasuredWidth;

        var visibility = card.Visibility;
        card.Visibility = Visibility.Visible;
        card.Measure(new Size(card.MaxWidth, double.PositiveInfinity));
        CaptureWidth();
        card.Visibility = visibility;
        return lastMeasuredWidth > 0.5 ? lastMeasuredWidth : card.MaxWidth;
    }

    private void CaptureWidth()
    {
        if (card.ActualWidth > 0.5)
            lastMeasuredWidth = card.ActualWidth;
        else if (card.DesiredSize.Width > 0.5)
            lastMeasuredWidth = card.DesiredSize.Width;
    }

    private void ClearAnimations()
    {
        translation.BeginAnimation(TranslateTransform.XProperty, null);
        card.BeginAnimation(UIElement.OpacityProperty, null);
        content.BeginAnimation(UIElement.OpacityProperty, null);
    }

    private static void Animate(
        DependencyObject target,
        DependencyProperty property,
        double from,
        double to,
        TimeSpan duration,
        IEasingFunction? easing,
        Action? completed = null,
        TimeSpan? beginTime = null)
    {
        var animation = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = new Duration(duration),
            EasingFunction = easing,
            BeginTime = beginTime
        };
        if (completed is not null)
            animation.Completed += (_, _) => completed();
        ((IAnimatable)target).BeginAnimation(property, animation);
    }

    private static CubicEase CreateEase(EasingMode mode) => new() { EasingMode = mode };
}
