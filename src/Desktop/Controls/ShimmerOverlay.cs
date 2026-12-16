using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace XXB.Desktop.Controls;

public sealed class ShimmerOverlay : Border
{
    private const double SweepExtent = 156;
    private const double AnimatedOpacity = 0.38;
    private const double FallbackOpacity = 0.18;
    private static readonly Duration SweepDuration = new(TimeSpan.FromSeconds(2.8));

    private TranslateTransform? _sweepTransform;
    private TranslateTransform? _backgroundSweepTransform;
    private TranslateTransform? _borderSweepTransform;
    private bool _animationFailed;

    public static readonly DependencyProperty HasShimmerProperty = DependencyProperty.Register(
        nameof(HasShimmer),
        typeof(bool),
        typeof(ShimmerOverlay),
        new PropertyMetadata(false, OnHasShimmerChanged));

    public static readonly DependencyProperty SweepBrushesInPlaceProperty = DependencyProperty.Register(
        nameof(SweepBrushesInPlace),
        typeof(bool),
        typeof(ShimmerOverlay),
        new PropertyMetadata(false, OnSweepBrushesInPlaceChanged));

    public ShimmerOverlay()
    {
        Opacity = 0;
        Loaded += (_, _) => UpdateAnimation();
        Unloaded += (_, _) => StopAnimation();
    }

    public bool HasShimmer
    {
        get => (bool)GetValue(HasShimmerProperty);
        set => SetValue(HasShimmerProperty, value);
    }

    public bool SweepBrushesInPlace
    {
        get => (bool)GetValue(SweepBrushesInPlaceProperty);
        set => SetValue(SweepBrushesInPlaceProperty, value);
    }

    private static void OnHasShimmerChanged(DependencyObject dependencyObject, DependencyPropertyChangedEventArgs e)
    {
        ((ShimmerOverlay)dependencyObject).UpdateAnimation();
    }

    private static void OnSweepBrushesInPlaceChanged(
        DependencyObject dependencyObject,
        DependencyPropertyChangedEventArgs e)
    {
        var overlay = (ShimmerOverlay)dependencyObject;
        overlay.StopAnimation();
        overlay.UpdateAnimation();
    }

    private void UpdateAnimation()
    {
        if (!IsLoaded)
            return;

        if (!HasShimmer)
        {
            StopAnimation();
            return;
        }

        if (_animationFailed)
        {
            ShowStaticFallback();
            return;
        }

        if (_sweepTransform is not null ||
            _backgroundSweepTransform is not null ||
            _borderSweepTransform is not null)
            return;

        try
        {
            Opacity = AnimatedOpacity;
            if (SweepBrushesInPlace)
            {
                _backgroundSweepTransform = StartBrushSweep(Background, brush => Background = brush);
                if (BorderThickness != default && BorderBrush is { } borderBrush)
                    _borderSweepTransform = StartBrushSweep(borderBrush, brush => BorderBrush = brush);
                return;
            }

            var transform = new TranslateTransform(-SweepExtent, 0);
            var animation = CreateSweepAnimation(-SweepExtent, SweepExtent);
            RenderTransform = transform;
            _sweepTransform = transform;
            transform.BeginAnimation(TranslateTransform.XProperty, animation, HandoffBehavior.SnapshotAndReplace);
        }
        catch (Exception error)
        {
            _animationFailed = true;
            StopFailedAnimation();
            ShowStaticFallback();
            TryLogError($"Could not start the statistics shimmer animation: {error}");
        }
    }

    private void StopAnimation()
    {
        StopActiveAnimations();
        Opacity = 0;
    }

    private void StopActiveAnimations()
    {
        StopTransform(_sweepTransform);
        StopTransform(_backgroundSweepTransform);
        StopTransform(_borderSweepTransform);
        _sweepTransform = null;
        _backgroundSweepTransform = null;
        _borderSweepTransform = null;
    }

    private void StopFailedAnimation()
    {
        StopActiveAnimations();
    }

    private void ShowStaticFallback()
    {
        RenderTransform = new TranslateTransform();
        Opacity = FallbackOpacity;
    }

    private static TranslateTransform StartBrushSweep(Brush source, Action<Brush> applyBrush)
    {
        if (source is not LinearGradientBrush gradient)
            throw new InvalidOperationException("The statistics shimmer requires linear gradient brushes.");

        var sweepTransform = new TranslateTransform(-1, 0);
        var animatedBrush = gradient.CloneCurrentValue();
        animatedBrush.RelativeTransform = sweepTransform;
        applyBrush(animatedBrush);
        sweepTransform.BeginAnimation(
            TranslateTransform.XProperty,
            CreateSweepAnimation(-1, 1),
            HandoffBehavior.SnapshotAndReplace);
        return sweepTransform;
    }

    private static DoubleAnimation CreateSweepAnimation(double from, double to) =>
        new(from, to, SweepDuration)
        {
            RepeatBehavior = RepeatBehavior.Forever
        };

    private static void StopTransform(TranslateTransform? transform)
    {
        if (transform is null)
            return;

        try
        {
            transform.BeginAnimation(TranslateTransform.XProperty, null);
            transform.X = 0;
        }
        catch (Exception error)
        {
            TryLogError($"Could not stop the statistics shimmer animation: {error}");
        }
    }

    private static void TryLogError(string message)
    {
        try
        {
            Trace.TraceError(message);
        }
        catch
        {
            // Diagnostics must not escape the animation failure boundary.
        }
    }
}
