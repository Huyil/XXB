using System.IO;
using OpenCvSharp;
using XXB.Core.Abstractions;
using XXB.Windows.Capture;

namespace XXB.Windows.Inference;

internal enum DanceJudgment
{
    None,
    Perfect,
    Great,
    Wrong
}

internal readonly record struct DanceJudgmentObservation(
    DanceJudgment Judgment, double Score, double RunnerUpScore)
{
    internal static readonly DanceJudgmentObservation None = new(DanceJudgment.None, 0, 0);
}

/// <summary>跳舞判定识别：开头用顶部数字的金黄色确定本人位置，再只在对应位置的判定带里匹配三档字样。</summary>
internal sealed class DanceJudgeVision : IDisposable
{
    // 1920x1080 参考坐标：四个槽位头像左沿（实测 402/746/1090/1435，数字在头像右侧统一居中）。
    private static readonly int[] SlotLefts = [402, 746, 1090, 1435];

    // 判定文字会随机横向/纵向漂移，按位置中点分带并扩大上下范围，避免邻座玩家串扰。
    private static readonly WindowRegion[] JudgmentBands =
    [
        WindowRegion.FromEdges(40, 235, 423, 420),
        WindowRegion.FromEdges(423, 235, 958, 420),
        WindowRegion.FromEdges(958, 235, 1494, 420),
        WindowRegion.FromEdges(1494, 235, 1880, 420)
    ];

    private static readonly DanceJudgment[] Tiers = [DanceJudgment.Perfect, DanceJudgment.Great, DanceJudgment.Wrong];

    private const double PerfectThreshold = 0.60;
    private const double GreatThreshold = 0.55;
    private const double WrongThreshold = 0.70;
    private const double MinimumTierMargin = 0.08;
    // 与按键前基线帧比较：基线中已存在的字样属于旧弹窗，不能归给本次按键。
    private const double OldPopupPresentScore = 0.45;
    private const double MinimumNewScoreRise = 0.18;
    private const int BaselineNeighborhoodRadius = 1;
    private const int PeakSuppressionRadius = 6;
    private const int MaxPeaksPerTemplate = 3;
    private const double FeatureSmallSigma = 0.8;
    private const double FeatureLargeSigma = 6.0;
    private const int MinimumDigitPixels = 20;
    private const double MinimumGoldYellowness = 45;
    private const double MinimumGoldMargin = 20;

    private readonly List<(DanceJudgment Tier, Mat Template)> templates = [];

    internal DanceJudgeVision(string templateDirectory)
    {
        try
        {
            LoadTemplate(templateDirectory, "dance_judge_perfect.png", DanceJudgment.Perfect);
            LoadTemplate(templateDirectory, "dance_judge_perfect_alt.png", DanceJudgment.Perfect);
            LoadTemplate(templateDirectory, "dance_judge_great.png", DanceJudgment.Great);
            LoadTemplate(templateDirectory, "dance_judge_wrong.png", DanceJudgment.Wrong);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        foreach (var (_, template) in templates)
            template.Dispose();
        templates.Clear();
    }

    private void LoadTemplate(string directory, string fileName, DanceJudgment tier)
    {
        var path = Path.Combine(directory, fileName);
        using var gray = Cv2.ImRead(path, ImreadModes.Grayscale);
        if (gray.Empty())
            throw new InvalidDataException($"跳舞判定模板缺失或无法读取：{fileName}");
        var template = new Mat();
        try
        {
            using var grayFloat = new Mat();
            gray.ConvertTo(grayFloat, MatType.CV_32F);
            template = CreateFeature(grayFloat);
            templates.Add((tier, template));
        }
        catch
        {
            template.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 去掉背景亮度和整体色偏后保留文字高亮边缘（正半波带通）。聚光灯导致文字变白或换色时，
    /// 字符轮廓仍保持稳定，比直接对灰度做相关更不容易把不同档位或背景误认。
    /// </summary>
    private static Mat CreateFeature(Mat grayFloat)
    {
        using var small = new Mat();
        using var large = new Mat();
        var feature = new Mat();
        try
        {
            Cv2.GaussianBlur(grayFloat, small, new Size(0, 0), FeatureSmallSigma);
            Cv2.GaussianBlur(grayFloat, large, new Size(0, 0), FeatureLargeSigma);
            Cv2.Subtract(small, large, feature);
            Cv2.Threshold(feature, feature, 0, 0, ThresholdTypes.Tozero);
            return feature;
        }
        catch
        {
            feature.Dispose();
            throw;
        }
    }

    /// <summary>按顶部四个数字槽的“金黄色度”找出本人所在槽位（0..3）；不可判定时返回 -1。</summary>
    internal static int DetectPlayerSlot(Mat image, CapturedFrame coordinateFrame)
    {
        if (image.Empty() || image.Type() != MatType.CV_8UC4)
            return -1;
        var bestSlot = -1;
        var best = double.MinValue;
        var second = double.MinValue;
        for (var slot = 0; slot < SlotLefts.Length; slot++)
        {
            var left = SlotLefts[slot];
            var region = WindowRegion.FromEdges(left + 52, 54, left + 128, 88);
            if (!CaptureCoordinateMapper.TryMapReferenceRegionToFrame(coordinateFrame, region,
                    image.Width, image.Height, out var bounds))
                return -1;
            using var digits = new Mat(image, new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height));
            if (!TryMeasureYellowness(digits, out var yellowness))
                continue;
            if (yellowness > best)
            {
                second = best;
                best = yellowness;
                bestSlot = slot;
            }
            else if (yellowness > second)
            {
                second = yellowness;
            }
        }
        if (bestSlot < 0 || best < MinimumGoldYellowness ||
            best - Math.Max(second, 0) < MinimumGoldMargin)
            return -1;
        return bestSlot;
    }

    private static bool TryMeasureYellowness(Mat digits, out double yellowness)
    {
        yellowness = 0;
        double total = 0;
        var count = 0;
        var rows = digits.Rows;
        var cols = digits.Cols;
        for (var y = 0; y < rows; y++)
        {
            for (var x = 0; x < cols; x++)
            {
                var pixel = digits.At<Vec4b>(y, x);
                // BGRA：白色与金色数字都是高亮像素；金色偏黄，((R+G)/2-B) 明显更大。
                if (pixel.Item2 <= 190 || pixel.Item1 <= 140 || pixel.Item0 <= 80)
                    continue;
                total += (pixel.Item2 + pixel.Item1) / 2d - pixel.Item0;
                count++;
            }
        }
        if (count < MinimumDigitPixels)
            return false;
        yellowness = total / count;
        return true;
    }

    /// <summary>
    /// 识别指定位置判定带里当前最可信的判定字样。传入按键前的基线帧时，只在
    /// 相对基线“新出现/明显增强”的字样里选择，避免把上一拍的残留弹窗算给本次按键。
    /// 无把握时返回 None，分数供日志使用。
    /// </summary>
    internal DanceJudgmentObservation Observe(Mat image, CapturedFrame coordinateFrame, int playerSlot,
        CapturedFrame? baselineFrame = null)
    {
        if (image.Empty() || image.Type() != MatType.CV_8UC4 ||
            playerSlot < 0 || playerSlot >= JudgmentBands.Length)
            return DanceJudgmentObservation.None;
        if (!CaptureCoordinateMapper.TryMapReferenceRegionToFrame(coordinateFrame,
                JudgmentBands[playerSlot], image.Width, image.Height, out var bounds))
            return DanceJudgmentObservation.None;

        using var roi = new Mat(image, new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height));
        using var gray = new Mat();
        Cv2.CvtColor(roi, gray, ColorConversionCodes.BGRA2GRAY);
        using var input = new Mat();
        gray.ConvertTo(input, MatType.CV_32F);
        using var currentFeature = CreateFeature(input);
        Cv2.MeanStdDev(currentFeature, out _, out var deviation);
        if (deviation.Val0 < 1e-3)
            return DanceJudgmentObservation.None;

        Mat? baselineImage = null;
        Mat? baselineFeature = null;
        try
        {
            if (baselineFrame is { } bFrame &&
                bFrame.Width == image.Width && bFrame.Height == image.Height &&
                CaptureCoordinateMapper.TryMapReferenceRegionToFrame(bFrame,
                    JudgmentBands[playerSlot], image.Width, image.Height, out var baselineBounds) &&
                baselineBounds == bounds)
            {
                try
                {
                    baselineImage = CapturedFrameMat.Create(bFrame);
                    using var baselineRoi = new Mat(baselineImage,
                        new Rect(baselineBounds.X, baselineBounds.Y, baselineBounds.Width, baselineBounds.Height));
                    using var baselineGray = new Mat();
                    Cv2.CvtColor(baselineRoi, baselineGray, ColorConversionCodes.BGRA2GRAY);
                    using var baselineInput = new Mat();
                    baselineGray.ConvertTo(baselineInput, MatType.CV_32F);
                    baselineFeature = CreateFeature(baselineInput);
                }
                catch (ArgumentException)
                {
                    baselineFeature?.Dispose();
                    baselineFeature = null;
                }
            }

            var scores = new double[Tiers.Length];
            Array.Fill(scores, double.NegativeInfinity);
            foreach (var (tier, template) in templates)
            {
                if (template.Rows > currentFeature.Rows || template.Cols > currentFeature.Cols)
                    continue;
                var index = Array.IndexOf(Tiers, tier);
                if (index < 0)
                    continue;
                using var result = new Mat();
                Cv2.MatchTemplate(currentFeature, template, result, TemplateMatchModes.CCoeffNormed);
                Mat? baselineResult = null;
                try
                {
                    if (baselineFeature is not null &&
                        template.Rows <= baselineFeature.Rows && template.Cols <= baselineFeature.Cols)
                    {
                        baselineResult = new Mat();
                        Cv2.MatchTemplate(baselineFeature, template, baselineResult,
                            TemplateMatchModes.CCoeffNormed);
                    }
                    var threshold = ThresholdFor(tier);
                    using var working = result.Clone();
                    for (var peak = 0; peak < MaxPeaksPerTemplate; peak++)
                    {
                        Cv2.MinMaxLoc(working, out _, out var maximum, out _, out var location);
                        if (!double.IsFinite(maximum) || maximum < threshold)
                            break;
                        var isNew = true;
                        if (baselineResult is not null)
                        {
                            var oldScore = MaxInNeighborhood(baselineResult, location,
                                BaselineNeighborhoodRadius);
                            isNew = oldScore < OldPopupPresentScore ||
                                    maximum - oldScore >= MinimumNewScoreRise;
                        }
                        if (isNew && maximum > scores[index])
                            scores[index] = maximum;
                        SuppressPeak(working, location, PeakSuppressionRadius);
                    }
                }
                finally
                {
                    baselineResult?.Dispose();
                }
            }

            var bestIndex = -1;
            var best = double.NegativeInfinity;
            var second = double.NegativeInfinity;
            for (var index = 0; index < scores.Length; index++)
            {
                if (scores[index] > best)
                {
                    second = best;
                    best = scores[index];
                    bestIndex = index;
                }
                else if (scores[index] > second)
                {
                    second = scores[index];
                }
            }
            if (bestIndex < 0 || !double.IsFinite(best))
                return DanceJudgmentObservation.None;
            if (!double.IsFinite(second))
                second = 0;
            if (best < ThresholdFor(Tiers[bestIndex]) || best - second < MinimumTierMargin)
                return new(DanceJudgment.None, best, second);
            return new(Tiers[bestIndex], best, second);
        }
        finally
        {
            baselineFeature?.Dispose();
            baselineImage?.Dispose();
        }
    }

    private static double MaxInNeighborhood(Mat map, Point location, int radius)
    {
        var x = Math.Max(0, location.X - radius);
        var y = Math.Max(0, location.Y - radius);
        var right = Math.Min(map.Cols, location.X + radius + 1);
        var bottom = Math.Min(map.Rows, location.Y + radius + 1);
        if (right <= x || bottom <= y)
            return double.NegativeInfinity;
        using var region = new Mat(map, new Rect(x, y, right - x, bottom - y));
        Cv2.MinMaxLoc(region, out _, out var maximum, out _, out _);
        return maximum;
    }

    private static void SuppressPeak(Mat map, Point location, int radius)
    {
        var x = Math.Max(0, location.X - radius);
        var y = Math.Max(0, location.Y - radius);
        var right = Math.Min(map.Cols, location.X + radius + 1);
        var bottom = Math.Min(map.Rows, location.Y + radius + 1);
        if (right <= x || bottom <= y)
            return;
        using var region = new Mat(map, new Rect(x, y, right - x, bottom - y));
        region.SetTo(new Scalar(-1));
    }

    private static double ThresholdFor(DanceJudgment tier) => tier switch
    {
        DanceJudgment.Perfect => PerfectThreshold,
        DanceJudgment.Great => GreatThreshold,
        DanceJudgment.Wrong => WrongThreshold,
        _ => double.PositiveInfinity
    };
}
