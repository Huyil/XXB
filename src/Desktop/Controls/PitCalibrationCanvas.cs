using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using XXB.Core.Abstractions;
using XXB.Windows.Inference;

namespace XXB.Desktop.Controls;

public sealed class PitCalibrationCanvas : FrameworkElement
{
    public static readonly DependencyProperty FrameProperty =
        DependencyProperty.Register(nameof(Frame), typeof(CapturedFrame), typeof(PitCalibrationCanvas),
            new PropertyMetadata(null, OnFrameChanged));
    public static readonly DependencyProperty DetailProperty =
        DependencyProperty.Register(nameof(Detail), typeof(PitCalibrationFrame), typeof(PitCalibrationCanvas),
            new PropertyMetadata(null, OnDetailChanged));
    public static readonly DependencyProperty ShowBoxesProperty =
        DependencyProperty.Register(nameof(ShowBoxes), typeof(bool), typeof(PitCalibrationCanvas),
            new PropertyMetadata(true, OnOverlayChanged));
    public static readonly DependencyProperty ShowLineProperty =
        DependencyProperty.Register(nameof(ShowLine), typeof(bool), typeof(PitCalibrationCanvas),
            new PropertyMetadata(true, OnOverlayChanged));

    private static readonly Pen BoxPen = MakePen(Colors.OrangeRed, 3);
    private static readonly Pen LinePen = MakePen(Colors.Yellow, 4);
    private WriteableBitmap? bitmap;
    private CapturedFrame? frame;
    private PitCalibrationFrame? detail;

    public CapturedFrame? Frame
    {
        get => (CapturedFrame?)GetValue(FrameProperty);
        set => SetValue(FrameProperty, value);
    }

    public PitCalibrationFrame? Detail
    {
        get => (PitCalibrationFrame?)GetValue(DetailProperty);
        set => SetValue(DetailProperty, value);
    }

    public bool ShowBoxes
    {
        get => (bool)GetValue(ShowBoxesProperty);
        set => SetValue(ShowBoxesProperty, value);
    }

    public bool ShowLine
    {
        get => (bool)GetValue(ShowLineProperty);
        set => SetValue(ShowLineProperty, value);
    }

    private static void OnFrameChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        var canvas = (PitCalibrationCanvas)target;
        canvas.frame = (CapturedFrame?)args.NewValue;
        canvas.UpdateBitmap();
        canvas.InvalidateVisual();
    }

    private static void OnDetailChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        var canvas = (PitCalibrationCanvas)target;
        canvas.detail = (PitCalibrationFrame?)args.NewValue;
        canvas.InvalidateVisual();
    }

    private static void OnOverlayChanged(DependencyObject target, DependencyPropertyChangedEventArgs args) =>
        ((PitCalibrationCanvas)target).InvalidateVisual();

    private void UpdateBitmap()
    {
        if (frame is null)
        {
            bitmap = null;
            return;
        }
        if (bitmap is null || bitmap.PixelWidth != frame.Width || bitmap.PixelHeight != frame.Height)
            bitmap = new WriteableBitmap(frame.Width, frame.Height, 96, 96, PixelFormats.Bgr32, null);
        var bounds = new Int32Rect(0, 0, frame.Width, frame.Height);
        if (MemoryMarshal.TryGetArray(frame.Bgra, out var data) && data.Array is { } pixels)
            bitmap.WritePixels(bounds, pixels, frame.Width * 4, data.Offset);
        else
            bitmap.WritePixels(bounds, frame.Bgra.ToArray(), frame.Width * 4, 0);
    }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        if (bitmap is null || frame is null)
            return;
        var bounds = new Rect(0, 0, ActualWidth, ActualHeight);
        var scale = Math.Min(bounds.Width / bitmap.PixelWidth, bounds.Height / bitmap.PixelHeight);
        var image = new Rect((bounds.Width - bitmap.PixelWidth * scale) / 2,
            (bounds.Height - bitmap.PixelHeight * scale) / 2,
            bitmap.PixelWidth * scale, bitmap.PixelHeight * scale);
        drawing.DrawImage(bitmap, image);
        if (detail is null || !CaptureCoordinateMapper.TryGetClientArea(frame, out var client))
            return;
        var sx = image.Width / frame.Width * client.Width / WindowRegion.ReferenceWidth;
        var sy = image.Height / frame.Height * client.Height / WindowRegion.ReferenceHeight;
        var tx = image.Left + client.X * image.Width / frame.Width;
        var ty = image.Top + client.Y * image.Height / frame.Height;
        drawing.PushTransform(new MatrixTransform(sx, 0, 0, sy, tx, ty));
        if (ShowBoxes)
        {
            foreach (var box in detail.Detections)
                drawing.DrawRectangle(null, BoxPen, new Rect(box.Left, box.Top, box.Right - box.Left, box.Bottom - box.Top));
        }
        if (ShowLine && detail.Line is { } line)
            drawing.DrawLine(LinePen, new Point(line.Start.X, line.Start.Y), new Point(line.End.X, line.End.Y));
        drawing.Pop();
    }

    private static Pen MakePen(Color color, double thickness)
    {
        var pen = new Pen(new SolidColorBrush(color), thickness);
        pen.Freeze();
        return pen;
    }
}
