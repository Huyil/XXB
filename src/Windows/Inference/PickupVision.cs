using System.IO;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;

namespace XXB.Windows.Inference;

/// <summary>砍树“拾取”提示的图片模板检测，仅搜索游戏窗口右半屏。</summary>
public sealed class PickupVision : IDisposable
{
    public static readonly WindowRegion SearchRegion =
        WindowRegion.FromEdges(WindowRegion.ReferenceWidth / 2, 0,
            WindowRegion.ReferenceWidth, WindowRegion.ReferenceHeight);

    private readonly FishingImageSearch search;

    public PickupVision(string templatePath)
        : this(File.ReadAllBytes(templatePath))
    {
    }

    public PickupVision(byte[] encodedTemplate)
    {
        ArgumentNullException.ThrowIfNull(encodedTemplate);
        search = new FishingImageSearch(encodedTemplate, new ImageSearchOptions(Similarity: 80)
        {
            MinimumScalePercent = 70,
            MaximumScalePercent = 130
        });
    }

    public bool Find(CapturedFrame frame, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!CaptureCoordinateMapper.TryGetClientArea(frame, out _))
            return false;

        using var image = FishingVision.NativeImage(frame);
        cancellationToken.ThrowIfCancellationRequested();
        return search.Find(image, SearchRegion, frame, cancellationToken) is not null;
    }

    public void Dispose() => search.Dispose();
}
