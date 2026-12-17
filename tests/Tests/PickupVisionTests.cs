using System.IO;
using System.Runtime.InteropServices;
using NUnit.Framework;
using OpenCvSharp;
using XXB.Core.Abstractions;
using XXB.Windows.Inference;

[TestFixture]
public sealed class PickupVisionTests
{
    [Test]
    public void Pickup_template_matches_only_in_the_configured_window_region()
    {
        var templatePath = Path.Combine(
            TestContext.CurrentContext.TestDirectory, "assets", "templates", "pickup.png");
        Assert.That(File.Exists(templatePath), Is.True, $"missing pickup template: {templatePath}");

        using var template = Cv2.ImDecode(File.ReadAllBytes(templatePath), ImreadModes.Color);
        Assert.That(template.Empty(), Is.False);
        using var vision = new PickupVision(templatePath);

        var insideFrame = CreateFrame(template, x: 1400, y: 650, sequence: 1);
        Assert.That(vision.Find(insideFrame), Is.True, "the pickup image should match inside the search region");

        var outsideFrame = CreateFrame(template, x: 300, y: 650, sequence: 2);
        Assert.That(vision.Find(outsideFrame), Is.False, "the pickup image should not match outside the search region");
    }

    private static CapturedFrame CreateFrame(Mat template, int x, int y, long sequence)
    {
        using var frame = new Mat(WindowRegion.ReferenceHeight, WindowRegion.ReferenceWidth,
            MatType.CV_8UC4, new Scalar(17, 31, 49, 255));
        using var target = new Mat(frame, new Rect(x, y, template.Width, template.Height));
        using var bgra = new Mat();
        Cv2.CvtColor(template, bgra, ColorConversionCodes.BGR2BGRA);
        bgra.CopyTo(target);

        var pixels = GC.AllocateUninitializedArray<byte>(frame.Width * frame.Height * 4);
        Marshal.Copy(frame.Data, pixels, 0, pixels.Length);
        return new CapturedFrame(sequence, frame.Width, frame.Height, pixels);
    }
}
