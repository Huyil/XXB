using System.IO;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;
using XXB.Windows.Capture;

namespace XXB.Windows.Inference;

internal enum DanceCue
{
    None,
    Remember,
    Start
}

internal sealed class DanceVision : IDisposable
{
    internal static readonly WindowRegion SearchRegion = WindowRegion.FromEdges(890, 280, 990, 370);
    private readonly FishingImageSearch remember;
    private readonly FishingImageSearch start;

    internal DanceVision(string templateDirectory)
    {
        remember = new(File.ReadAllBytes(Path.Combine(templateDirectory, "dance_remember.png")),
            new ImageSearchOptions(Similarity: 90));
        try
        {
            start = new(File.ReadAllBytes(Path.Combine(templateDirectory, "dance_start.png")),
                new ImageSearchOptions(Similarity: 90));
        }
        catch
        {
            remember.Dispose();
            throw;
        }
    }

    internal DanceCue Observe(CapturedFrame frame, CancellationToken cancellationToken = default)
    {
        using var image = CapturedFrameMat.Create(frame);
        var rememberHit = remember.Find(image, SearchRegion, frame, cancellationToken);
        var startHit = start.Find(image, SearchRegion, frame, cancellationToken);
        if (rememberHit.HasValue && startHit.HasValue &&
            Math.Abs(rememberHit.Value.Score - startHit.Value.Score) < .05)
            return DanceCue.None;
        if (rememberHit.HasValue && (!startHit.HasValue || rememberHit.Value.Score > startHit.Value.Score))
            return DanceCue.Remember;
        return startHit.HasValue ? DanceCue.Start : DanceCue.None;
    }

    public void Dispose()
    {
        remember.Dispose();
        start.Dispose();
    }
}
