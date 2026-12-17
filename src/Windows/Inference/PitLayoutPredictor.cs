using XXB.Core.Abstractions;
using XXB.Core.Woodcutting;

namespace XXB.Windows.Inference;

public sealed record PitLayoutPrediction(
    IReadOnlyList<DetectionBox> Detections,
    PitLineFit? Line,
    bool UsedPrediction,
    int PredictedCount);

/// <summary>
/// Uses a short, stable history of real brick boxes to fill only obvious gaps.
/// Predictions are deliberately bounded so a fully lost target cannot drive the camera forever.
/// </summary>
public sealed class PitLayoutPredictor
{
    private const int RequiredStableObservations = 2;
    private const int MaximumPredictedBoxesPerFrame = 4;
    private const int MaximumPredictionFrames = 12;
    private const double MaximumAngleDriftDegrees = 8;
    private const double MaximumSpacingDriftRatio = .35;
    private const double MaximumSizeDriftRatio = .35;

    private LayoutModel? model;
    private IReadOnlyList<DetectionBox> lastOutput = [];
    private int stableObservations;
    private int predictionFrames;

    public void Reset()
    {
        model = null;
        lastOutput = [];
        stableObservations = 0;
        predictionFrames = 0;
    }

    public PitLayoutPrediction Observe(IReadOnlyList<DetectionBox> detections)
    {
        var real = detections
            .Where(IsUsableRealBox)
            .ToArray();
        return real.Length switch
        {
            >= 2 => ObserveMultiple(real),
            1 => ObserveSingle(real[0]),
            _ => ObserveMissing()
        };
    }

    private PitLayoutPrediction ObserveMultiple(IReadOnlyList<DetectionBox> real)
    {
        var fit = PitLineCalibration.Fit(real
            .Select(box => new PitLinePoint(box.X, box.Y))
            .ToArray());
        if (fit is null)
            return Remember(real, null, false, 0);

        var layout = Describe(real, fit);
        if (layout is null)
        {
            stableObservations = 0;
            model = null;
            return Remember(real, fit, false, 0);
        }

        var previous = model;
        if (previous is not null)
            layout = NormalizeSpacing(previous, layout);
        stableObservations = previous is not null && Compatible(previous, layout)
            ? stableObservations + 1
            : 1;
        var maximumObservedCount = Math.Max(real.Count, previous?.MaximumObservedCount ?? 0);
        model = layout with { MaximumObservedCount = maximumObservedCount };
        predictionFrames = 0;

        var output = real.ToList();
        var predicted = stableObservations >= RequiredStableObservations
            ? AddMissingSlots(output, fit, layout.Spacing, layout.Width, layout.Height,
                maximumObservedCount, real.Count)
            : 0;
        return Remember(output, fit, predicted > 0, predicted);
    }

    private PitLayoutPrediction ObserveSingle(DetectionBox real)
    {
        if (model is null || stableObservations < RequiredStableObservations ||
            predictionFrames >= MaximumPredictionFrames)
            return Remember([real], null, false, 0);

        predictionFrames++;
        var predicted = new List<DetectionBox> { real };
        var targetCount = Math.Clamp(model.MaximumObservedCount, 2, MaximumPredictedBoxesPerFrame + 1);
        var line = AnchoredLine(model.Fit, real.X, real.Y, model.Spacing, targetCount);
        var predictedCount = 0;
        for (var index = 1; index < targetCount && predictedCount < MaximumPredictedBoxesPerFrame; index++)
        {
            var side = index % 2 == 1 ? -1 : 1;
            var distance = (index + 1) / 2d * model.Spacing;
            predicted.Add(CreatePrediction(line, side * distance, model.Width, model.Height));
            predictedCount++;
        }

        return Remember(predicted, line, true, predictedCount);
    }

    private PitLayoutPrediction ObserveMissing()
    {
        if (model is null || stableObservations < RequiredStableObservations ||
            predictionFrames >= MaximumPredictionFrames || lastOutput.Count == 0)
            return Remember([], null, false, 0);

        predictionFrames++;
        var held = lastOutput
            .Select(box => box with
            {
                Score = Math.Min(box.Score, .35f),
                IsPredicted = true
            })
            .ToArray();
        return Remember(held, model.Fit, true, held.Length);
    }

    private int AddMissingSlots(List<DetectionBox> output, PitLineFit fit, double spacing,
        double width, double height, int maximumObservedCount, int realCount)
    {
        if (!(spacing > 0) || maximumObservedCount <= realCount)
            return 0;

        var ordered = output
            .OrderBy(box => Projection(fit, box.X, box.Y))
            .ToArray();
        var predicted = 0;
        for (var index = 1; index < ordered.Length && predicted < MaximumPredictedBoxesPerFrame; index++)
        {
            var previousProjection = Projection(fit, ordered[index - 1].X, ordered[index - 1].Y);
            var currentProjection = Projection(fit, ordered[index].X, ordered[index].Y);
            var gap = currentProjection - previousProjection;
            var slots = (int)Math.Round(gap / spacing) - 1;
            if (slots < 1 || gap > spacing * 3.1)
                continue;

            for (var slot = 1; slot <= slots && predicted < MaximumPredictedBoxesPerFrame; slot++)
            {
                var projection = previousProjection + spacing * slot;
                if (output.Any(box => Math.Abs(Projection(fit, box.X, box.Y) - projection) < spacing * .35))
                    continue;
                output.Add(CreatePrediction(fit, projection, width, height));
                predicted++;
            }
        }

        var remaining = Math.Min(
            MaximumPredictedBoxesPerFrame - predicted,
            Math.Max(0, maximumObservedCount - realCount - predicted));
        if (remaining == 0)
            return predicted;

        var projections = output.Select(box => Projection(fit, box.X, box.Y)).ToArray();
        var minimum = projections.Min();
        var maximum = projections.Max();
        for (var index = 0; index < remaining; index++)
        {
            var side = index % 2 == 0 ? -1 : 1;
            var distance = (index / 2 + 1) * spacing;
            var projection = side < 0 ? minimum - distance : maximum + distance;
            output.Add(CreatePrediction(fit, projection, width, height));
            predicted++;
        }

        return predicted;
    }

    private PitLayoutPrediction Remember(IReadOnlyList<DetectionBox> detections, PitLineFit? line,
        bool usedPrediction, int predictedCount)
    {
        lastOutput = detections.ToArray();
        return new(lastOutput, line, usedPrediction, predictedCount);
    }

    private static LayoutModel? Describe(IReadOnlyList<DetectionBox> boxes, PitLineFit fit)
    {
        var widths = boxes.Select(box => box.Right - box.Left).Where(value => value > 0).ToArray();
        var heights = boxes.Select(box => box.Bottom - box.Top).Where(value => value > 0).ToArray();
        var projections = boxes
            .Select(box => Projection(fit, box.X, box.Y))
            .OrderBy(value => value)
            .ToArray();
        var gaps = projections.Zip(projections.Skip(1), (left, right) => right - left)
            .Where(value => value > 4)
            .ToArray();
        if (widths.Length == 0 || heights.Length == 0 || gaps.Length == 0)
            return null;

        var spacing = Median(gaps);
        return spacing > 4
            ? new LayoutModel(fit, spacing, Median(widths), Median(heights), boxes.Count)
            : null;
    }

    private static bool Compatible(LayoutModel previous, LayoutModel current) =>
        AngleDifference(previous.Fit.AngleDegrees, current.Fit.AngleDegrees) <= MaximumAngleDriftDegrees &&
        RelativeDifference(previous.Spacing, current.Spacing) <= MaximumSpacingDriftRatio &&
        RelativeDifference(previous.Width, current.Width) <= MaximumSizeDriftRatio &&
        RelativeDifference(previous.Height, current.Height) <= MaximumSizeDriftRatio;

    private static LayoutModel NormalizeSpacing(LayoutModel previous, LayoutModel current)
    {
        var multiple = Math.Round(current.Spacing / Math.Max(1, previous.Spacing));
        if (multiple is >= 2 and <= 3 &&
            RelativeDifference(current.Spacing, previous.Spacing * multiple) <= MaximumSpacingDriftRatio)
            return current with { Spacing = previous.Spacing };
        return current;
    }

    private static PitLineFit AnchoredLine(PitLineFit source, double x, double y, double spacing, int count)
    {
        var span = Math.Max(spacing, spacing * Math.Max(1, count - 1));
        return new(source.AngleDegrees, x, y, source.DirectionX, source.DirectionY, -span, span);
    }

    private static DetectionBox CreatePrediction(PitLineFit fit, double projection, double width, double height)
    {
        var x = fit.CenterX + fit.DirectionX * projection;
        var y = fit.CenterY + fit.DirectionY * projection;
        var left = Math.Clamp(x - width / 2, 0, WindowRegion.ReferenceWidth);
        var top = Math.Clamp(y - height / 2, 0, WindowRegion.ReferenceHeight);
        var right = Math.Clamp(x + width / 2, 0, WindowRegion.ReferenceWidth);
        var bottom = Math.Clamp(y + height / 2, 0, WindowRegion.ReferenceHeight);
        return new DetectionBox(0, Math.Min(left, right), Math.Min(top, bottom),
            Math.Max(left, right), Math.Max(top, bottom), .25f, true);
    }

    private static double Projection(PitLineFit fit, double x, double y) =>
        (x - fit.CenterX) * fit.DirectionX + (y - fit.CenterY) * fit.DirectionY;

    private static bool IsUsableRealBox(DetectionBox box) =>
        !box.IsPredicted && box.ClassId == 0 &&
        box.Right > box.Left && box.Bottom > box.Top &&
        double.IsFinite(box.X) && double.IsFinite(box.Y);

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(value => value).ToArray();
        var middle = sorted.Length / 2;
        return sorted.Length % 2 == 0
            ? (sorted[middle - 1] + sorted[middle]) / 2
            : sorted[middle];
    }

    private static double RelativeDifference(double first, double second) =>
        Math.Abs(first - second) / Math.Max(1, Math.Max(Math.Abs(first), Math.Abs(second)));

    private static double AngleDifference(double first, double second)
    {
        var difference = Math.Abs(first - second);
        return Math.Min(difference, 180 - difference);
    }

    private sealed record LayoutModel(PitLineFit Fit, double Spacing, double Width, double Height,
        int MaximumObservedCount);
}
