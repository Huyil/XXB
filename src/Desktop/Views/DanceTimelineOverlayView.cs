using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using XXB.Desktop.Session;
using XXB.Windows.Audio;

namespace XXB.Desktop.Views;

internal sealed class DanceTimelineOverlayView : FrameworkElement
{
    internal const double CapsuleHeight = 64;
    private const double TrackInset = 22;
    private const double MarkerSize = 34;
    private static readonly Brush PassedArrowBrush = FrozenBrush(0xFF8D918B);
    private static readonly Brush PassedFillBrush = FrozenBrush(0x189A9EA3);
    private static readonly Geometry RightArrow = CreateRightArrow();
    private DanceTimelineSnapshot? snapshot;
    private DanceOverlayOptions appearance = DanceOverlayOptions.Default;
    private Brush backgroundBrush = Brushes.Transparent;
    private Brush progressBrush = Brushes.Transparent;
    private Pen borderPen = new(Brushes.Transparent, 0);
    private Lane[] lanes = [];

    internal DanceTimelineOverlayView()
    {
        Height = CapsuleHeight;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
        IsHitTestVisible = false;
        Focusable = false;
        Effect = new DropShadowEffect
        {
            BlurRadius = 14,
            ShadowDepth = 2,
            Direction = 270,
            Color = Color.FromRgb(0x80, 0x6B, 0x52),
            Opacity = .2
        };
        ApplyAppearance();
    }

    internal DanceTimelineSnapshot? Snapshot
    {
        get => snapshot;
        set
        {
            snapshot = value;
            InvalidateVisual();
        }
    }

    internal DanceOverlayOptions Appearance
    {
        get => appearance;
        set
        {
            var normalized = value.Normalize();
            if (appearance == normalized)
                return;
            appearance = normalized;
            ApplyAppearance();
            InvalidateVisual();
        }
    }

    private void ApplyAppearance()
    {
        Height = CapsuleHeight * appearance.ScalePercent / 100d;
        Opacity = appearance.OpacityPercent / 100d;
        backgroundBrush = CreateBackgroundBrush(appearance);
        borderPen = new Pen(CreateBorderBrush(appearance), appearance.BorderWidth);
        borderPen.Freeze();
        progressBrush = CreateProgressBrush(appearance.ProgressColorKey);
        var arrowBrush = CreateArrowBrush(appearance.ArrowColorKey);
        lanes =
        [
            GetLane(DanceDirection.Left, arrowBrush),
            GetLane(DanceDirection.Up, arrowBrush),
            GetLane(DanceDirection.Right, arrowBrush)
        ];
    }

    protected override void OnRender(DrawingContext context)
    {
        base.OnRender(context);
        if (snapshot is not { } info || ActualWidth < 1 || ActualHeight < 1)
            return;

        var scale = appearance.ScalePercent / 100d;
        var width = ActualWidth / scale;
        var height = ActualHeight / scale;
        var trackWidth = Math.Max(1, width - TrackInset * 2);
        var duration = Math.Max(0, info.DurationTicks / (double)Stopwatch.Frequency);
        var position = Math.Max(0, info.PositionTicks / (double)Stopwatch.Frequency);
        var extent = info.IsRecording
            ? Math.Max(2, Math.Ceiling(position / 2) * 2)
            : Math.Max(.001, duration);
        var fraction = Math.Clamp(position / extent, 0, 1);
        var completed = !info.IsRecording && info.PositionTicks >= info.DurationTicks;
        var inset = Math.Max(.5, appearance.BorderWidth / 2d);
        var capsule = new Rect(inset, inset, Math.Max(0, width - inset * 2),
            Math.Max(0, height - inset * 2));
        var radius = capsule.Height / 2;
        context.PushTransform(new ScaleTransform(scale, scale));
        context.DrawRoundedRectangle(backgroundBrush, null, capsule, radius, radius);
        context.PushClip(new RectangleGeometry(capsule, radius, radius));
        if (fraction > 0)
        {
            var progressWidth = fraction >= 1
                ? width
                : TrackInset + trackWidth * fraction;
            context.DrawRectangle(progressBrush, null,
                new Rect(0, 0, progressWidth, height));
        }
        context.Pop();

        var track = new Rect(TrackInset, 0, trackWidth, height);
        DrawNotes(context, info, track, extent, completed);
        context.DrawRoundedRectangle(null, borderPen, capsule, radius, radius);
        context.Pop();
    }

    private void DrawNotes(DrawingContext context, DanceTimelineSnapshot info, Rect track,
        double extent, bool completed)
    {
        if (info.Notes.Count == 0)
            return;

        foreach (var marker in LayoutNotes(info.Notes, track, extent))
        {
            var lane = lanes.First(candidate => candidate.Direction == marker.Note.Direction);
            if (Math.Abs(marker.Center.X - marker.TimeX) > 2)
                context.DrawLine(new Pen(lane.Border, .8),
                    new Point(marker.TimeX, track.Bottom - 9),
                    new Point(marker.Center.X, marker.Center.Y + marker.Size / 2));
            context.DrawLine(new Pen(lane.Border, .8),
                new Point(marker.TimeX, track.Bottom - 12), new Point(marker.TimeX, track.Bottom - 7));

            var distance = (marker.Note.OffsetTicks - info.PositionTicks) /
                           (double)Stopwatch.Frequency;
            var passed = !info.IsRecording && (completed || distance < -.08);
            var highlighted = !info.IsRecording && !completed && distance is >= -.08 and <= .45;
            DrawArrow(context, lane, marker.Center, marker.Size, passed, highlighted);
        }
    }

    internal static NoteMarker[] LayoutNotes(IReadOnlyList<DanceNote> notes, Rect track, double extent)
    {
        if (notes.Count == 0)
            return [];

        var size = Math.Min(MarkerSize, Math.Max(.1, (track.Width - 8) / notes.Count - 2));
        var gap = size + 2;
        var left = track.Left + size / 2 + 4;
        var right = track.Right - size / 2 - 4;
        var markers = notes.OrderBy(note => note.OffsetTicks).Select(note =>
        {
            var timeX = track.Left + track.Width *
                Math.Clamp(note.OffsetTicks / (double)Stopwatch.Frequency / extent, 0, 1);
            return new NoteMarker(note, new Point(Math.Clamp(timeX, left, right),
                track.Top + track.Height / 2), Math.Clamp(timeX, track.Left + 1, track.Right - 1), size);
        }).ToArray();

        // Spread close arrows on the same row. Their ticks retain the original event times.
        for (var index = 1; index < markers.Length; index++)
            markers[index] = markers[index] with
            {
                Center = new Point(Math.Max(markers[index].Center.X, markers[index - 1].Center.X + gap),
                    markers[index].Center.Y)
            };
        markers[^1] = markers[^1] with { Center = new Point(Math.Min(markers[^1].Center.X, right),
            markers[^1].Center.Y) };
        for (var index = markers.Length - 2; index >= 0; index--)
            markers[index] = markers[index] with
            {
                Center = new Point(Math.Min(markers[index].Center.X, markers[index + 1].Center.X - gap),
                    markers[index].Center.Y)
            };
        return markers;
    }

    private static void DrawArrow(DrawingContext context, Lane lane, Point center,
        double size, bool passed, bool highlighted)
    {
        var radius = size / 2;
        var fill = passed ? PassedFillBrush : lane.Fill;
        var arrow = passed ? PassedArrowBrush : lane.Arrow;
        var border = passed ? null : new Pen(highlighted ? lane.Arrow : lane.Border,
            highlighted ? 1.2 : .8);
        context.DrawEllipse(fill, border, center, radius, radius);

        context.PushTransform(new TranslateTransform(center.X, center.Y));
        context.PushTransform(new RotateTransform(lane.Rotation));
        context.PushTransform(new ScaleTransform(size * .78 / 24, size * .78 / 24));
        context.DrawGeometry(null, new Pen(arrow, 6)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        }, RightArrow);
        context.Pop();
        context.Pop();
        context.Pop();
    }

    private static Brush CreateProgressBrush(string colorKey)
    {
        var (start, end) = colorKey switch
        {
            "blue" => (Color.FromRgb(0x58, 0x83, 0xBD), Color.FromRgb(0x76, 0xA1, 0xD2)),
            "pink" => (Color.FromRgb(0xC8, 0x76, 0x9D), Color.FromRgb(0xE0, 0xA1, 0xBA)),
            "orange" => (Color.FromRgb(0xC5, 0x82, 0x44), Color.FromRgb(0xE0, 0xAB, 0x6A)),
            _ => (Color.FromRgb(0x39, 0x83, 0x61), Color.FromRgb(0x47, 0x9B, 0x70))
        };
        var brush = new LinearGradientBrush(
            start, end, 0);
        brush.Freeze();
        return brush;
    }

    private static Brush CreateBackgroundBrush(DanceOverlayOptions options)
    {
        var color = options.BackgroundColorKey switch
        {
            "charcoal" => Color.FromRgb(40, 41, 38),
            "moss" => Color.FromRgb(47, 60, 52),
            "blue" => Color.FromRgb(51, 65, 74),
            "light" => Color.FromRgb(242, 242, 238),
            _ => Color.FromRgb(255, 250, 240)
        };
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Brush CreateBorderBrush(DanceOverlayOptions options)
    {
        var color = options.BorderColorKey switch
        {
            "referenceDark" => Color.FromRgb(0x42, 0x40, 0x3D),
            "warm" => Color.FromRgb(0xD6, 0xCB, 0xB9),
            "moss" => Color.FromRgb(0x82, 0x91, 0x84),
            _ => Colors.White
        };
        var brush = new SolidColorBrush(Color.FromArgb(
            (byte)Math.Min(255, options.OpacityPercent * 255 / 100 + 25),
            color.R, color.G, color.B));
        brush.Freeze();
        return brush;
    }

    private static Lane GetLane(DanceDirection direction, SolidColorBrush arrow)
    {
        var rotation = direction switch
        {
            DanceDirection.Left => 180,
            DanceDirection.Up => -90,
            _ => 0
        };
        var fill = new SolidColorBrush(Color.FromArgb(0x39, arrow.Color.R, arrow.Color.G, arrow.Color.B));
        var border = new SolidColorBrush(Color.FromArgb(0xB0, arrow.Color.R, arrow.Color.G, arrow.Color.B));
        fill.Freeze();
        border.Freeze();
        return new Lane(direction, rotation, arrow, fill, border);
    }

    private static SolidColorBrush CreateArrowBrush(string colorKey)
    {
        var color = colorKey switch
        {
            "warm" => Color.FromRgb(0x4A, 0x3F, 0x35),
            "white" => Color.FromRgb(0xFF, 0xF8, 0xEC),
            "green" => Color.FromRgb(0xDC, 0xE8, 0xDC),
            _ => Color.FromRgb(0xE7, 0xE5, 0xDE)
        };
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Geometry CreateRightArrow()
    {
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(new Point(-7.5, 0), false, false);
            context.LineTo(new Point(7.5, 0), true, false);
            context.BeginFigure(new Point(.5, -7), false, false);
            context.LineTo(new Point(7.5, 0), true, false);
            context.LineTo(new Point(.5, 7), true, false);
        }
        geometry.Freeze();
        return geometry;
    }

    private static Brush FrozenBrush(uint argb)
    {
        var brush = new SolidColorBrush(Color.FromArgb(
            (byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
        brush.Freeze();
        return brush;
    }

    private sealed record Lane(
        DanceDirection Direction,
        double Rotation,
        Brush Arrow,
        Brush Fill,
        Brush Border);

    internal readonly record struct NoteMarker(DanceNote Note, Point Center, double TimeX, double Size);
}
