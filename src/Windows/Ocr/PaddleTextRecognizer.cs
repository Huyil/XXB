using System.IO;
using OpenCvSharp;
using XXB.Core.Abstractions;
using XXB.Windows.Capture;
using XXB.Windows.Inference;

namespace XXB.Windows.Ocr;

public sealed class PaddleTextRecognizer : IDisposable
{
    private readonly OnnxModel? detector;
    private readonly OnnxModel recognizer;
    private readonly string[] characters;

    public PaddleTextRecognizer(string modelDirectory) : this(modelDirectory, loadDetector: true)
    {
    }

    internal PaddleTextRecognizer(string modelDirectory, bool loadDetector)
    {
        characters = new[] { "" }.Concat(File.ReadAllLines(Path.Combine(modelDirectory, "ppocrv6_tiny_dict.txt"))).Append(" ").ToArray();
        if (loadDetector)
            detector = new OnnxModel(Path.Combine(modelDirectory, "ch_PP-OCRv6_det.onnx"));
        try
        {
            recognizer = new OnnxModel(Path.Combine(modelDirectory, "ch_PP-OCRv6_rec.onnx"));
        }
        catch
        {
            detector?.Dispose();
            throw;
        }
    }

    public string Recognize(CapturedFrame frame, WindowRegion area, int maxDetectionDimension = 320)
    {
        if (maxDetectionDimension < 32)
            throw new ArgumentOutOfRangeException(nameof(maxDetectionDimension));

        area = area.Normalize();
        var (width, height) = (area.Width, area.Height);
        if (!CaptureCoordinateMapper.TryMapReferenceRegionToFrame(frame, area, frame.Width, frame.Height,
                out var bounds))
            return "";

        using var bgra = CapturedFrameMat.Create(frame);
        using var mappedRegion = new Mat(bgra, new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height));
        using var region = new Mat();
        Cv2.Resize(mappedRegion, region, new Size(width, height));
        using var bgr = new Mat();
        Cv2.CvtColor(region, bgr, ColorConversionCodes.BGRA2BGR);
        using var enlarged = new Mat();
        Cv2.Resize(bgr, enlarged, new Size(width * 3, height * 3), interpolation: InterpolationFlags.Cubic);

        var textDetector = detector ?? throw new InvalidOperationException(
            "当前 OCR 实例只加载了识别模型，不能运行文本检测。");
        var scale = Math.Min(1, (double)maxDetectionDimension / Math.Max(enlarged.Width, enlarged.Height));
        var dw = Math.Max(32, (int)Math.Round(enlarged.Width * scale / 32) * 32);
        var dh = Math.Max(32, (int)Math.Round(enlarged.Height * scale / 32) * 32);
        using var detectorImage = new Mat();
        Cv2.Resize(enlarged, detectorImage, new Size(dw, dh));
        var detection = textDetector.Run(ToTensor(detectorImage, dw, detectorInput: true), dh, dw);
        var maskHeight = detection.Dimensions[2];
        var maskWidth = detection.Dimensions[3];
        using var mask = Mat.FromPixelData(maskHeight, maskWidth, MatType.CV_8UC1,
            detection.Select(probability => probability >= 0.3f ? (byte)255 : (byte)0).ToArray());
        Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.List, ContourApproximationModes.ApproxSimple);
        var boxes = contours.Select(Cv2.BoundingRect).Where(rect => rect.Width >= 3 && rect.Height >= 3)
            .OrderBy(rect => rect.Y / 8).ThenBy(rect => rect.X);
        var recognized = new List<string>();
        foreach (var box in boxes)
        {
            var padding = Math.Max(1, Math.Min(box.Width, box.Height) / 3);
            var left = Math.Max(0, (box.X - padding) * enlarged.Width / maskWidth);
            var top = Math.Max(0, (box.Y - padding) * enlarged.Height / maskHeight);
            var right = Math.Min(enlarged.Width, (box.Right + padding) * enlarged.Width / maskWidth);
            var bottom = Math.Min(enlarged.Height, (box.Bottom + padding) * enlarged.Height / maskHeight);
            if (right <= left || bottom <= top)
                continue;
            using var text = new Mat(enlarged, new Rect(left, top, right - left, bottom - top));
            var line = ReadLine(text);
            if (line.Length > 0)
                recognized.Add(line);
        }
        return string.Join(' ', recognized);
    }

    internal string RecognizeLine(Mat line) => ReadLine(line);

    private string ReadLine(Mat line)
    {
        const int height = 48;
        var width = Math.Clamp((int)Math.Ceiling(line.Width * (double)height / line.Height), 8, 960);
        var padded = Math.Max(width, 320);
        using var resized = new Mat();
        Cv2.Resize(line, resized, new Size(width, height));
        var output = recognizer.Run(ToTensor(resized, padded, detectorInput: false), height, padded);
        var classes = output.Dimensions[2];
        if (classes != characters.Length)
            throw new InvalidDataException($"OCR 字典大小不匹配（{characters.Length}/{classes}）。");

        var last = 0;
        var scores = new List<float>();
        var text = new System.Text.StringBuilder();
        for (var time = 0; time < output.Dimensions[1]; time++)
        {
            var best = 0;
            for (var label = 1; label < classes; label++)
                if (output[0, time, label] > output[0, time, best])
                    best = label;
            if (best > 0 && best != last)
            {
                text.Append(characters[best]);
                scores.Add(output[0, time, best]);
            }
            last = best;
        }
        return scores.Count > 0 && scores.Average() >= 0.5f ? text.ToString().Trim() : "";
    }

    private static float[] ToTensor(Mat image, int width, bool detectorInput)
    {
        var height = image.Height;
        var columns = image.Width;
        var size = height * width;
        var data = new float[3 * size];
        var means = new[] { 0.485f, 0.456f, 0.406f };
        var deviations = new[] { 0.229f, 0.224f, 0.225f };
        for (var row = 0; row < height; row++)
        for (var column = 0; column < columns; column++)
        {
            var pixel = image.At<Vec3b>(row, column);
            for (var channel = 0; channel < 3; channel++)
            {
                var value = pixel[channel] / 255f;
                data[channel * size + row * width + column] = detectorInput
                    ? (value - means[channel]) / deviations[channel]
                    : (value - 0.5f) * 2;
            }
        }
        return data;
    }

    public void Dispose()
    {
        recognizer.Dispose();
        detector?.Dispose();
    }
}
