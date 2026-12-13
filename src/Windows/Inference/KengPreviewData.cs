using XXB.Core.Abstractions;
using XXB.Core.Woodcutting;

namespace XXB.Windows.Inference;

public readonly record struct KengDetections(IReadOnlyList<DetectionBox>? Boxes);

public sealed record PitCalibrationOptions(
    int Threshold = 50,
    int AngleTolerance = 5,
    int TurnSpeed = 900,
    int MouseStepMilliseconds = 8,
    int MinimumTurnSpeed = 300,
    int MiddleRegionTopPercent = 25,
    int MiddleRegionBottomPercent = 75)
{
    public bool IsValid => Threshold is >= 1 and <= 99 &&
                           AngleTolerance is >= 0 and <= 45 &&
                           TurnSpeed is > 0 and <= 6000 &&
                           MouseStepMilliseconds is >= 2 and <= 200 &&
                           MinimumTurnSpeed is > 0 and <= 6000 &&
                           MinimumTurnSpeed <= TurnSpeed &&
                           MiddleRegionTopPercent is >= 0 and < 100 &&
                           MiddleRegionBottomPercent is > 0 and <= 100 &&
                           MiddleRegionTopPercent < MiddleRegionBottomPercent;

    public bool IsInMiddleRegion(double centerY)
    {
        if (!double.IsFinite(centerY) || !IsValid)
            return false;

        var top = MiddleRegionTopPercent * WindowRegion.ReferenceHeight / 100d;
        var bottom = MiddleRegionBottomPercent * WindowRegion.ReferenceHeight / 100d;
        return centerY >= top && centerY <= bottom;
    }
}

public sealed record PitCalibrationFrame(
    CapturedFrame Frame,
    IReadOnlyList<DetectionBox> Detections,
    PitLineFit? Line,
    int MouseDirection,
    double MouseSpeed,
    string Status,
    long Timestamp);
