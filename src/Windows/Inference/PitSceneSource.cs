using XXB.Core.Woodcutting;

namespace XXB.Windows.Inference;

/// <summary>
/// 砖位场景的只读发布点：由视觉检测线程写入，砍树路线线程读取。
/// 真实框与预测框都发布，路线只把框的 x 中心当作经过砖位的参考点。
/// </summary>
public sealed class PitSceneSource : IWoodVision
{
    private WoodScene? scene;
    private long sequence;

    public WoodScene? Scene => Volatile.Read(ref scene);

    public void Publish(IReadOnlyList<DetectionBox> detections, PitLineFit? line)
    {
        var pits = new List<WoodPit>(detections.Count);
        foreach (var box in detections)
        {
            if (box.Right <= box.Left || box.Bottom <= box.Top)
                continue;
            pits.Add(new WoodPit(box.X, box.Y, box.Right - box.Left, box.Bottom - box.Top, box.IsPredicted));
        }

        var next = new WoodScene(pits, line, Interlocked.Increment(ref sequence));
        Volatile.Write(ref scene, next);
    }

    public void Clear() => Volatile.Write(ref scene, null);
}
