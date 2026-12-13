using XXB.Core.Fishing;

namespace XXB.Windows.Inference;

public readonly record struct DetectionBox(int ClassId, double Left, double Top, double Right, double Bottom, float Score,
    bool IsPredicted = false)
{
    public double X => (Left + Right) / 2;
    public double Y => (Top + Bottom) / 2;
}

public readonly record struct FishingDetections(FishingPoint? Fish, FishingPoint? Float, IReadOnlyList<DetectionBox>? Boxes)
{
    public IReadOnlyList<FishCandidate>? FishCandidates { get; init; }
    public FishCandidate? SelectedFish { get; init; }
}

public sealed record PatrolMask(byte[] Pixels, int Width, int Left, int Top, int Scale = 1, bool Coastline = false);

public sealed class PatrolPreview
{
    public PatrolMask? Mask { get; set; }
    public List<FishingPoint> Points { get; } = [];
}
