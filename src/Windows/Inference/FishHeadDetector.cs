using OpenCvSharp;
using System.Runtime.InteropServices;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;
using XXB.Windows.Capture;

namespace XXB.Windows.Inference;

/// <summary>
/// Estimates the head direction and projects the head-to-tail axis to the fish box
/// boundary. This is deliberately a best-effort helper: an uncertain result
/// returns null so casting can fall back to the box center.
/// </summary>
public static class FishHeadDetector
{
    private const int AnalysisSize = 72;
    private const double BoxPadding = .14;
    private const double MinimumAreaRatio = .04;
    private const double MaximumAreaRatio = .78;
    private const double MinimumDirectionScore = .10;
    private const double StrongDirectionScore = .19;
    private const double DirectionAgreement = .82;

    public static FishingPoint? Find(CapturedFrame frame, FishCandidate candidate)
    {
        if (candidate.Width < 12 || candidate.Height < 12 ||
            !double.IsFinite(candidate.Point.X) || !double.IsFinite(candidate.Point.Y))
            return null;

        var region = Expand(candidate);
        if (!CaptureCoordinateMapper.TryMapReferenceRegionToFrame(
                frame, region, frame.Width, frame.Height, out var bounds))
            return null;

        using var native = CapturedFrameMat.Create(frame);
        using var crop = new Mat(native, new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height));
        using var bgr = new Mat();
        if (crop.Channels() == 4)
            Cv2.CvtColor(crop, bgr, ColorConversionCodes.BGRA2BGR);
        else if (crop.Channels() == 1)
            Cv2.CvtColor(crop, bgr, ColorConversionCodes.GRAY2BGR);
        else
            crop.CopyTo(bgr);

        using var image = new Mat();
        Cv2.Resize(bgr, image, new Size(AnalysisSize, AnalysisSize), 0, 0, InterpolationFlags.Area);
        using var hsv = new Mat();
        using var lab = new Mat();
        Cv2.CvtColor(image, hsv, ColorConversionCodes.BGR2HSV);
        Cv2.CvtColor(image, lab, ColorConversionCodes.BGR2Lab);

        var fishBox = GetAnalysisBox(region, candidate);
        using var bright = new Mat();
        Cv2.InRange(hsv, new Scalar(0, 0, 238), new Scalar(179, 110, 255), bright);
        using var brightInBox = new Mat(bright, fishBox);
        var brightRatio = Cv2.CountNonZero(brightInBox) / (double)(fishBox.Width * fishBox.Height);
        if (brightRatio >= .015 && CoversAllQuadrants(brightInBox))
            return null;

        // Restore the ROI's original aspect ratio for the shape analysis after resizing.
        var analysisScaleX = region.Width / (double)AnalysisSize;
        var analysisScaleY = region.Height / (double)AnalysisSize;
        var masks = BuildAdaptiveMasks(lab, fishBox);
        var analyses = new List<(string Family, bool Loose, DirectionResult Result)>(masks.Count * 2);
        foreach (var method in masks)
        {
            using var strictMask = CreateAdaptiveMask(method.Values, method.MinimumThreshold, fishBox, bright);
            if (TryAnalyzeMask(strictMask, fishBox, analysisScaleX, analysisScaleY, out var strict))
                analyses.Add((method.Name, false, strict));

            using var looseMask = CreateAdaptiveMask(method.Values, method.MinimumThreshold, fishBox, bright, .72);
            if (TryAnalyzeMask(looseMask, fishBox, analysisScaleX, analysisScaleY, out var loose))
                analyses.Add((method.Name, true, loose));
        }

        var direction = SelectConsensus(analyses, includeLoose: false)
            ?? SelectConsensus(analyses, includeLoose: true)
            ?? SelectStrongSingle(analyses);
        if (direction is { } quick)
            return ProjectToFishBox(region, candidate, quick);

        // Run the slower segmentation only when the lightweight methods disagree.
        using var foreground = GrabForeground(image);
        if (foreground is null)
            return null;
        using var brightMask = new Mat();
        using var notBright = new Mat();
        Cv2.InRange(hsv, new Scalar(0, 0, 238), new Scalar(179, 110, 255), brightMask);
        Cv2.BitwiseNot(brightMask, notBright);
        Cv2.BitwiseAnd(foreground, notBright, foreground);
        if (!TryAnalyzeMask(foreground, fishBox, analysisScaleX, analysisScaleY, out var grabCut))
            return null;

        var aligned = analyses.Select(item => item.Result).ToArray();
        var sameDirection = aligned.Any(item => Dot(grabCut, item) >= DirectionAgreement);
        var oppositeDirection = aligned.Any(item => Dot(grabCut, item) < 0);
        var strongOpposition = aligned.Any(item =>
            Dot(grabCut, item) < 0 && item.Confidence >= .12);
        var accepted = (sameDirection && !oppositeDirection) ||
            (grabCut.Confidence >= .20 && !strongOpposition) ||
            (grabCut.Confidence >= MinimumDirectionScore && aligned.Length == 0);
        return accepted ? ProjectToFishBox(region, candidate, grabCut) : null;
    }

    private static Mat? GrabForeground(Mat image)
    {
        using var labels = new Mat(image.Rows, image.Cols, MatType.CV_8UC1, new Scalar(2));
        using var bgModel = new Mat();
        using var fgModel = new Mat();
        var width = image.Cols - 6;
        var height = image.Rows - 6;
        if (width <= 0 || height <= 0)
            return null;

        try
        {
            Cv2.GrabCut(image, labels, new Rect(3, 3, width, height), bgModel, fgModel, 2,
                GrabCutModes.InitWithRect);
        }
        catch (OpenCvSharpException)
        {
            return null;
        }

        using var definite = new Mat();
        using var probable = new Mat();
        var foreground = new Mat();
        Cv2.InRange(labels, new Scalar(1), new Scalar(1), definite);
        Cv2.InRange(labels, new Scalar(3), new Scalar(3), probable);
        Cv2.BitwiseOr(definite, probable, foreground);
        return foreground;
    }

    private static bool CoversAllQuadrants(Mat brightInBox)
    {
        using var continuous = brightInBox.Clone();
        continuous.GetArray(out byte[] pixels);
        var width = brightInBox.Width;
        var height = brightInBox.Height;
        var halfWidth = width / 2;
        var halfHeight = height / 2;
        var counts = new int[4];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            if (pixels[y * width + x] == 0)
                continue;

            var quadrant = (y < halfHeight ? 0 : 2) + (x < halfWidth ? 0 : 1);
            counts[quadrant]++;
        }

        return counts.All(count => count >= 2);
    }

    private static List<AdaptiveMask> BuildAdaptiveMasks(Mat lab, Rect fishBox)
    {
        using var lightness = new Mat();
        using var channelA = new Mat();
        using var channelB = new Mat();
        Cv2.ExtractChannel(lab, lightness, 0);
        Cv2.ExtractChannel(lab, channelA, 1);
        Cv2.ExtractChannel(lab, channelB, 2);
        lightness.GetArray(out byte[] l);
        channelA.GetArray(out byte[] a);
        channelB.GetArray(out byte[] b);

        var ringL = new List<byte>(AnalysisSize * 4);
        var ringA = new List<byte>(AnalysisSize * 4);
        var ringB = new List<byte>(AnalysisSize * 4);
        for (var y = 0; y < AnalysisSize; y++)
        for (var x = 0; x < AnalysisSize; x++)
        {
            if (x >= fishBox.X && x < fishBox.Right && y >= fishBox.Y && y < fishBox.Bottom)
                continue;
            var index = y * AnalysisSize + x;
            ringL.Add(l[index]);
            ringA.Add(a[index]);
            ringB.Add(b[index]);
        }

        if (ringL.Count == 0)
            return [];

        var backgroundL = Median(ringL);
        var backgroundA = Median(ringA);
        var backgroundB = Median(ringB);
        var dark = new byte[l.Length];
        var light = new byte[l.Length];
        var labDistance = new byte[l.Length];
        var chromaDistance = new byte[l.Length];
        for (var index = 0; index < l.Length; index++)
        {
            var deltaL = l[index] - backgroundL;
            var deltaA = a[index] - backgroundA;
            var deltaB = b[index] - backgroundB;
            dark[index] = (byte)Math.Clamp(-deltaL, 0, 255);
            light[index] = (byte)Math.Clamp(deltaL, 0, 255);
            labDistance[index] = (byte)Math.Clamp(
                Math.Sqrt(deltaL * deltaL + .8 * deltaA * deltaA + .8 * deltaB * deltaB), 0, 255);
            chromaDistance[index] = (byte)Math.Clamp(
                Math.Sqrt(deltaA * deltaA + deltaB * deltaB), 0, 255);
        }

        return
        [
            new("dark", dark, 3),
            new("light", light, 3),
            new("lab", labDistance, 5),
            new("chroma", chromaDistance, 4)
        ];
    }

    private static Mat CreateAdaptiveMask(byte[] feature, byte minimumThreshold, Rect fishBox,
        Mat bright, double thresholdScale = 1)
    {
        var threshold = Math.Max(minimumThreshold, OtsuThreshold(feature, fishBox));
        threshold = (byte)Math.Clamp(Math.Round(threshold * thresholdScale), minimumThreshold, 255);
        var maskPixels = new byte[feature.Length];
        bright.GetArray(out byte[] brightPixels);
        for (var index = 0; index < feature.Length; index++)
            if (feature[index] > threshold && brightPixels[index] == 0)
                maskPixels[index] = 255;

        var mask = new Mat(AnalysisSize, AnalysisSize, MatType.CV_8UC1);
        Marshal.Copy(maskPixels, 0, mask.Data, maskPixels.Length);
        return mask;
    }

    private static byte OtsuThreshold(byte[] values, Rect region)
    {
        Span<int> histogram = stackalloc int[256];
        for (var y = region.Y; y < region.Bottom; y++)
        for (var x = region.X; x < region.Right; x++)
            histogram[values[y * AnalysisSize + x]]++;

        var total = region.Width * region.Height;
        long totalSum = 0;
        for (var value = 0; value < histogram.Length; value++)
            totalSum += (long)value * histogram[value];

        var backgroundWeight = 0;
        long backgroundSum = 0;
        double maximumVariance = -1;
        var bestThreshold = 0;
        for (var threshold = 0; threshold < histogram.Length; threshold++)
        {
            backgroundWeight += histogram[threshold];
            if (backgroundWeight == 0)
                continue;

            var foregroundWeight = total - backgroundWeight;
            if (foregroundWeight == 0)
                break;

            backgroundSum += (long)threshold * histogram[threshold];
            var backgroundMean = backgroundSum / (double)backgroundWeight;
            var foregroundMean = (totalSum - backgroundSum) / (double)foregroundWeight;
            var difference = backgroundMean - foregroundMean;
            var variance = (double)backgroundWeight * foregroundWeight * difference * difference;
            if (variance <= maximumVariance)
                continue;

            maximumVariance = variance;
            bestThreshold = threshold;
        }

        return (byte)bestThreshold;
    }

    private static Rect GetAnalysisBox(WindowRegion region, FishCandidate candidate)
    {
        var left = (candidate.Point.X - candidate.Width / 2 - region.X) / region.Width * AnalysisSize;
        var top = (candidate.Point.Y - candidate.Height / 2 - region.Y) / region.Height * AnalysisSize;
        var right = (candidate.Point.X + candidate.Width / 2 - region.X) / region.Width * AnalysisSize;
        var bottom = (candidate.Point.Y + candidate.Height / 2 - region.Y) / region.Height * AnalysisSize;
        var x = Math.Clamp((int)Math.Floor(left), 0, AnalysisSize - 1);
        var y = Math.Clamp((int)Math.Floor(top), 0, AnalysisSize - 1);
        var r = Math.Clamp((int)Math.Ceiling(right), x + 1, AnalysisSize);
        var b = Math.Clamp((int)Math.Ceiling(bottom), y + 1, AnalysisSize);
        return new Rect(x, y, r - x, b - y);
    }

    private static double Median(List<byte> values)
    {
        values.Sort();
        var middle = values.Count / 2;
        return values.Count % 2 == 0
            ? (values[middle - 1] + values[middle]) / 2d
            : values[middle];
    }

    private static bool TryAnalyzeMask(
        Mat source, Rect fishBox, double analysisScaleX, double analysisScaleY, out DirectionResult result)
    {
        result = default;
        using var mask = source.Clone();
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(3, 3));
        Cv2.MorphologyEx(mask, mask, MorphTypes.Close, kernel);
        Cv2.MorphologyEx(mask, mask, MorphTypes.Open, kernel);

        using var labels = new Mat();
        using var stats = new Mat();
        using var centers = new Mat();
        var count = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centers);
        if (count <= 1)
            return false;

        var best = 0;
        var bestArea = 0;
        for (var component = 1; component < count; component++)
        {
            var area = stats.At<int>(component, 4);
            if (area > bestArea)
            {
                best = component;
                bestArea = area;
            }
        }

        var areaRatio = bestArea / (double)(fishBox.Width * fishBox.Height);
        if (best == 0 || areaRatio < MinimumAreaRatio || areaRatio > MaximumAreaRatio)
            return false;

        using var componentMask = new Mat(mask.Rows, mask.Cols, MatType.CV_8UC1, new Scalar(0));
        Cv2.InRange(labels, new Scalar(best), new Scalar(best), componentMask);
        using var nonzero = new Mat();
        Cv2.FindNonZero(componentMask, nonzero);
        nonzero.GetArray(out Point[] pixels);
        if (pixels.Length < 20)
            return false;

        var insideCount = 0;
        var meanX = 0d;
        var meanY = 0d;
        foreach (var pixel in pixels)
        {
            if (pixel.X < fishBox.X || pixel.X >= fishBox.Right ||
                pixel.Y < fishBox.Y || pixel.Y >= fishBox.Bottom)
                continue;
            insideCount++;
            meanX += pixel.X * analysisScaleX;
            meanY += pixel.Y * analysisScaleY;
        }

        if (insideCount < pixels.Length * .81)
            return false;
        meanX /= insideCount;
        meanY /= insideCount;
        double varianceX = 0;
        double varianceY = 0;
        double covariance = 0;
        foreach (var pixel in pixels)
        {
            var dx = pixel.X * analysisScaleX - meanX;
            var dy = pixel.Y * analysisScaleY - meanY;
            varianceX += dx * dx;
            varianceY += dy * dy;
            covariance += dx * dy;
        }

        var varianceSum = varianceX + varianceY;
        if (varianceSum < 40)
            return false;
        var anisotropy = Math.Sqrt(
            (varianceX - varianceY) * (varianceX - varianceY) + 4 * covariance * covariance) /
            varianceSum;
        if (anisotropy < .16)
            return false;

        var angle = Math.Atan2(2 * covariance, varianceX - varianceY) / 2;
        var axisX = Math.Cos(angle);
        var axisY = Math.Sin(angle);
        var normalX = -axisY;
        var normalY = axisX;
        var projections = new double[pixels.Length];
        var perpendicular = new double[pixels.Length];
        var minimum = double.PositiveInfinity;
        var maximum = double.NegativeInfinity;
        for (var index = 0; index < pixels.Length; index++)
        {
            var dx = pixels[index].X * analysisScaleX - meanX;
            var dy = pixels[index].Y * analysisScaleY - meanY;
            var projection = dx * axisX + dy * axisY;
            projections[index] = projection;
            perpendicular[index] = dx * normalX + dy * normalY;
            minimum = Math.Min(minimum, projection);
            maximum = Math.Max(maximum, projection);
        }

        var span = maximum - minimum;
        if (span < 10)
            return false;
        var spreadX = pixels.Max(pixel => pixel.X) - pixels.Min(pixel => pixel.X);
        var spreadY = pixels.Max(pixel => pixel.Y) - pixels.Min(pixel => pixel.Y);
        if (Math.Min(spreadX / (double)fishBox.Width, spreadY / (double)fishBox.Height) < .34 ||
            Math.Max(spreadX / (double)fishBox.Width, spreadY / (double)fishBox.Height) < .55)
            return false;

        var centerX = (fishBox.X + fishBox.Width / 2d) * analysisScaleX;
        var centerY = (fishBox.Y + fishBox.Height / 2d) * analysisScaleY;
        var centerOffset = Math.Abs(axisX * (meanY - centerY) - axisY * (meanX - centerX));
        if (centerOffset > AnalysisSize * Math.Min(analysisScaleX, analysisScaleY) * .21)
            return false;

        var counts = new int[12];
        var widths = new List<double>[12];
        for (var bin = 0; bin < widths.Length; bin++)
            widths[bin] = [];
        for (var index = 0; index < pixels.Length; index++)
        {
            var relative = (projections[index] - minimum) / span;
            var bin = Math.Clamp((int)(relative * 12), 0, 11);
            counts[bin]++;
            widths[bin].Add(perpendicular[index]);
        }

        var lowMass = counts[1] + counts[2] + counts[3] + counts[4];
        var highMass = counts[7] + counts[8] + counts[9] + counts[10];
        var lowWidth = AverageInteriorWidth(widths, 1, 4);
        var highWidth = AverageInteriorWidth(widths, 7, 10);
        if (lowMass < 4 || highMass < 4 || lowWidth <= 0 || highWidth <= 0)
            return false;

        var massScore = (highMass - lowMass) / (double)(highMass + lowMass);
        var widthScore = (highWidth - lowWidth) / (highWidth + lowWidth);
        var directionScore = .60 * massScore + .40 * widthScore;
        if (Math.Abs(directionScore) < MinimumDirectionScore || massScore * widthScore < -.015)
            return false;

        var lowMean = MeanInProjectionRange(pixels, projections, minimum + span * .06,
            minimum + span * .38);
        var highMean = MeanInProjectionRange(pixels, projections, minimum + span * .62,
            minimum + span * .94);
        if (lowMean.Count < 4 || highMean.Count < 4)
            return false;
        var head = directionScore > 0 ? highMean : lowMean;
        var tail = directionScore > 0 ? lowMean : highMean;
        var directionX = (head.X - tail.X) * analysisScaleX;
        var directionY = (head.Y - tail.Y) * analysisScaleY;
        var length = Math.Sqrt(directionX * directionX + directionY * directionY);
        if (length < 2)
            return false;

        result = new DirectionResult(head.X, head.Y, tail.X, tail.Y,
            directionX / length, directionY / length, Math.Abs(directionScore));
        return true;
    }

    private static double AverageInteriorWidth(IReadOnlyList<List<double>> widths, int first, int last)
    {
        var values = new List<double>(last - first + 1);
        for (var bin = first; bin <= last; bin++)
        {
            if (widths[bin].Count < 4)
                continue;
            var sorted = widths[bin].Order().ToArray();
            var low = sorted[(int)Math.Floor((sorted.Length - 1) * .08)];
            var high = sorted[(int)Math.Ceiling((sorted.Length - 1) * .92)];
            values.Add(high - low);
        }

        return values.Count < 2 ? 0 : values.Order().Skip(1).Average();
    }

    private static (double X, double Y, int Count) MeanInProjectionRange(
        IReadOnlyList<Point> pixels, IReadOnlyList<double> projections, double minimum, double maximum)
    {
        var x = 0d;
        var y = 0d;
        var count = 0;
        for (var index = 0; index < pixels.Count; index++)
        {
            if (projections[index] < minimum || projections[index] > maximum)
                continue;
            x += pixels[index].X;
            y += pixels[index].Y;
            count++;
        }

        return count == 0 ? (0, 0, 0) : (x / count, y / count, count);
    }

    private static DirectionResult? SelectConsensus(
        IReadOnlyList<(string Family, bool Loose, DirectionResult Result)> analyses, bool includeLoose)
    {
        var representatives = new List<DirectionResult>();
        foreach (var family in analyses.Where(item => includeLoose || !item.Loose).GroupBy(item => item.Family))
        {
            var candidates = family.Select(item => item.Result).ToArray();
            if (candidates.Length > 1 &&
                candidates[0].DirectionX * candidates[1].DirectionX +
                candidates[0].DirectionY * candidates[1].DirectionY < DirectionAgreement)
                continue;
            representatives.Add(candidates.MaxBy(result => result.Confidence));
        }

        if (representatives.Count < 2)
            return null;
        var best = representatives
            .OrderByDescending(candidate => representatives.Count(other =>
                Dot(candidate, other) >= DirectionAgreement))
            .ThenByDescending(candidate => candidate.Confidence)
            .First();
        var agreeing = representatives.Count(candidate => Dot(best, candidate) >= DirectionAgreement);
        var opposing = representatives.Count(candidate => Dot(best, candidate) < 0);
        if (agreeing < 2 || agreeing <= representatives.Count / 2d ||
            opposing > 0 && agreeing < opposing + 2)
            return null;
        return best;
    }

    private static DirectionResult? SelectStrongSingle(
        IReadOnlyList<(string Family, bool Loose, DirectionResult Result)> analyses)
    {
        var representatives = new List<DirectionResult>();
        foreach (var family in analyses.GroupBy(item => item.Family))
        {
            var candidates = family.Select(item => item.Result).ToArray();
            if (candidates.Length > 1 &&
                candidates[0].DirectionX * candidates[1].DirectionX +
                candidates[0].DirectionY * candidates[1].DirectionY < DirectionAgreement)
                continue;
            representatives.Add(candidates.MaxBy(result => result.Confidence));
        }

        if (representatives.Count == 0)
            return null;

        var best = representatives.MaxBy(result => result.Confidence);
        return best.Confidence >= StrongDirectionScore &&
               representatives.All(candidate => Dot(best, candidate) >= DirectionAgreement)
            ? best
            : null;
    }

    private static double Dot(DirectionResult left, DirectionResult right) =>
        left.DirectionX * right.DirectionX + left.DirectionY * right.DirectionY;

    private static FishingPoint? ProjectToFishBox(WindowRegion region, FishCandidate candidate,
        DirectionResult direction)
    {
        var headReferenceX = region.X + direction.HeadX / AnalysisSize * region.Width;
        var headReferenceY = region.Y + direction.HeadY / AnalysisSize * region.Height;
        var tailReferenceX = region.X + direction.TailX / AnalysisSize * region.Width;
        var tailReferenceY = region.Y + direction.TailY / AnalysisSize * region.Height;
        if (!TryIntersectHeadRayWithBox(tailReferenceX, tailReferenceY, headReferenceX, headReferenceY,
                candidate, out var referenceX, out var referenceY))
            return null;
        return new FishingPoint(referenceX, referenceY, candidate.Point.ClassId);
    }

    private static bool TryIntersectHeadRayWithBox(
        double tailX, double tailY, double headX, double headY,
        FishCandidate candidate, out double intersectionX, out double intersectionY)
    {
        intersectionX = intersectionY = 0;
        var directionX = headX - tailX;
        var directionY = headY - tailY;
        if (directionX * directionX + directionY * directionY < 1e-6)
            return false;

        var left = candidate.Point.X - candidate.Width / 2;
        var top = candidate.Point.Y - candidate.Height / 2;
        var right = candidate.Point.X + candidate.Width / 2;
        var bottom = candidate.Point.Y + candidate.Height / 2;
        var intersections = new List<(double T, double X, double Y)>(4);
        const double epsilon = 1e-6;

        if (Math.Abs(directionX) > epsilon)
        {
            AddIntersection((left - tailX) / directionX);
            AddIntersection((right - tailX) / directionX);
        }

        if (Math.Abs(directionY) > epsilon)
        {
            AddIntersection((top - tailY) / directionY);
            AddIntersection((bottom - tailY) / directionY);
        }

        var headSideCandidates = intersections
            .Where(intersection => intersection.T >= 0)
            .OrderByDescending(intersection => intersection.T)
            .ToArray();
        if (headSideCandidates.Length == 0)
            return false;

        var headSide = headSideCandidates[0];
        intersectionX = headSide.X;
        intersectionY = headSide.Y;
        return true;

        void AddIntersection(double t)
        {
            var x = tailX + t * directionX;
            var y = tailY + t * directionY;
            if (x >= left - epsilon && x <= right + epsilon &&
                y >= top - epsilon && y <= bottom + epsilon)
            {
                intersections.Add((t, Math.Clamp(x, left, right), Math.Clamp(y, top, bottom)));
            }
        }
    }

    private static WindowRegion Expand(FishCandidate candidate)
    {
        var padX = Math.Max(4, candidate.Width * BoxPadding);
        var padY = Math.Max(4, candidate.Height * BoxPadding);
        return WindowRegion.FromEdges(
            (int)Math.Floor(candidate.Point.X - candidate.Width / 2 - padX),
            (int)Math.Floor(candidate.Point.Y - candidate.Height / 2 - padY),
            (int)Math.Ceiling(candidate.Point.X + candidate.Width / 2 + padX),
            (int)Math.Ceiling(candidate.Point.Y + candidate.Height / 2 + padY));
    }

    private readonly record struct AdaptiveMask(string Name, byte[] Values, byte MinimumThreshold);

    private readonly record struct DirectionResult(
        double HeadX,
        double HeadY,
        double TailX,
        double TailY,
        double DirectionX,
        double DirectionY,
        double Confidence);
}
