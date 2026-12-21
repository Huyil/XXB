using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime.Tensors;
using NUnit.Framework;
using OpenCvSharp;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;
using XXB.Windows.Inference;

[TestFixture]
public sealed class FishHeadDetectorTests
{
    [TestCase(0)]
    [TestCase(30)]
    [TestCase(45)]
    [TestCase(60)]
    [TestCase(90)]
    [TestCase(120)]
    [TestCase(135)]
    [TestCase(150)]
    [TestCase(180)]
    [TestCase(210)]
    [TestCase(225)]
    [TestCase(240)]
    [TestCase(270)]
    [TestCase(300)]
    [TestCase(315)]
    [TestCase(330)]
    public void Fish_head_projection_follows_the_wide_end_at_different_angles(double angleDegrees)
    {
        var frame = CreateFishFrame(angleDegrees, visibleFish: true);
        var candidate = CreateCandidate(angleDegrees);

        var point = FishHeadDetector.Find(frame, candidate);

        Assert.That(point, Is.Not.Null);
        var angle = angleDegrees * Math.PI / 180;
        var headX = -Math.Cos(angle);
        var headY = -Math.Sin(angle);
        var halfWidth = candidate.Width / 2;
        var halfHeight = candidate.Height / 2;
        var distance = Math.Min(
            halfWidth / Math.Max(1e-6, Math.Abs(headX)),
            halfHeight / Math.Max(1e-6, Math.Abs(headY)));
        var expectedX = candidate.Point.X + headX * distance;
        var expectedY = candidate.Point.Y + headY * distance;

        Assert.That(Math.Abs(point!.Value.X - expectedX), Is.LessThan(45));
        Assert.That(Math.Abs(point.Value.Y - expectedY), Is.LessThan(45));
        Assert.That(point.Value.ClassId, Is.EqualTo(candidate.Point.ClassId));
    }

    [Test]
    public void Uniform_low_contrast_frame_returns_no_head_target()
    {
        var frame = CreateFishFrame(45, visibleFish: false);

        Assert.That(FishHeadDetector.Find(frame, CreateCandidate(45)), Is.Null);
    }

    [Test]
    public void Bright_bobber_ring_over_the_fish_box_returns_no_head_target()
    {
        var frame = CreateFishFrame(45, visibleFish: true, addBrightRing: true);

        Assert.That(FishHeadDetector.Find(frame, CreateCandidate(45)), Is.Null);
    }

    [Test]
    public void Yolo_decoded_candidate_projects_to_the_head_side_of_the_same_box()
    {
        var frame = CreateFishFrame(0, visibleFish: true);
        var expected = CreateCandidate(0);
        var tensor = new DenseTensor<float>(new[] { 1, 1, 6 });
        tensor[0, 0, 0] = (float)((expected.Point.X - expected.Width / 2) / 2);
        tensor[0, 0, 1] = (float)((expected.Point.Y - expected.Height / 2) / 2);
        tensor[0, 0, 2] = (float)((expected.Point.X + expected.Width / 2) / 2);
        tensor[0, 0, 3] = (float)((expected.Point.Y + expected.Height / 2) / 2);
        tensor[0, 0, 4] = .95f;
        var detections = YoloModel.DecodeFish(frame, tensor, 1, 0, 0, .3f, null, null,
            includeBoxes: true, searchRegion: null, overlapThreshold: 50, includeFishCandidates: true);
        var candidate = detections.FishCandidates!.Single();

        Assert.That(candidate.Point, Is.EqualTo(expected.Point));
        Assert.That(candidate.Width, Is.EqualTo(expected.Width));
        Assert.That(candidate.Height, Is.EqualTo(expected.Height));

        var point = FishHeadDetector.Find(frame, candidate);

        Assert.That(point, Is.Not.Null);
        Assert.That(point!.Value.X, Is.EqualTo(expected.Point.X - expected.Width / 2).Within(1));
        Assert.That(point.Value.Y, Is.EqualTo(expected.Point.Y).Within(45));
    }

    private static FishCandidate CreateCandidate(double angleDegrees)
    {
        var angle = angleDegrees * Math.PI / 180;
        var halfWidth = 2 * (88 * Math.Abs(Math.Cos(angle)) + 30 * Math.Abs(Math.Sin(angle))) + 20;
        var halfHeight = 2 * (88 * Math.Abs(Math.Sin(angle)) + 30 * Math.Abs(Math.Cos(angle))) + 20;
        return new FishCandidate(new FishingPoint(960, 540, 0), .95, halfWidth * 2, halfHeight * 2);
    }

    private static CapturedFrame CreateFishFrame(
        double angleDegrees, bool visibleFish, bool addBrightRing = false)
    {
        const int width = 960;
        const int height = 540;
        using var bgr = new Mat(height, width, MatType.CV_8UC3, new Scalar(125, 82, 48));
        if (visibleFish)
        {
            var angle = angleDegrees * Math.PI / 180;
            var cos = Math.Cos(angle);
            var sin = Math.Sin(angle);
            var outline = new (double X, double Y)[]
            {
                (-78, -17), (-69, -25), (-49, -30), (-20, -25), (8, -18), (34, -11),
                (57, -7), (73, -5), (84, -3), (88, 0), (84, 3), (73, 5), (57, 7),
                (34, 11), (8, 18), (-20, 25), (-49, 30), (-69, 25)
            };
            var polygon = outline.Select(point => new Point(
                (int)Math.Round(width / 2d + point.X * cos - point.Y * sin),
                (int)Math.Round(height / 2d + point.X * sin + point.Y * cos))).ToArray();
            Cv2.FillPoly(bgr, [polygon], new Scalar(42, 61, 67), LineTypes.AntiAlias);
        }
        if (addBrightRing)
            Cv2.Circle(bgr, new Point(width / 2, height / 2), 35, new Scalar(255, 255, 255), 5);

        using var bgra = new Mat();
        Cv2.CvtColor(bgr, bgra, ColorConversionCodes.BGR2BGRA);
        var pixels = GC.AllocateUninitializedArray<byte>(width * height * 4);
        Marshal.Copy(bgra.Data, pixels, 0, pixels.Length);
        return new CapturedFrame(1, width, height, pixels)
        {
            ClientAreaInFrame = new FrameBounds(0, 0, width, height)
        };
    }
}
