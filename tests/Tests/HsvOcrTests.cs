using System.Runtime.InteropServices;
using NUnit.Framework;
using OpenCvSharp;
using XXB.Core.Abstractions;
using XXB.Desktop.Session;
using XXB.Windows.Ocr;

[TestFixture]
public sealed class HsvOcrTests
{
    [Test]
    public void HsvOcrUsesPerCallColorRangesAndGroupsNearbyGlyphFragments()
    {
        using var image = new Mat(32, 40, MatType.CV_8UC4, new Scalar(0, 0, 0, 255));
        var orange = new Scalar(0, 128, 255, 255);
        var blue = new Scalar(255, 0, 0, 255);
        Cv2.Rectangle(image, new Rect(4, 8, 3, 12), orange, Cv2.FILLED);
        Cv2.Rectangle(image, new Rect(9, 8, 3, 12), orange, Cv2.FILLED);
        Cv2.Rectangle(image, new Rect(26, 8, 3, 12), blue, Cv2.FILLED);

        using var ocr = new HsvOcr(crop =>
        {
            var mean = Cv2.Mean(crop);
            return mean.Val2 > mean.Val0 ? "0" : "2";
        });
        var frame = CreateFrame(image);

        var orangeResults = ocr.Recognize(frame, WindowRegion.Full,
            new HsvOcrOptions(8, 18, 110, 255, 130, 255));
        Assert.That(orangeResults.Select(result => result.Text), Is.EqualTo(new[] { "0" }));
        Assert.That(orangeResults[0].Bounds.X, Is.EqualTo(4));
        Assert.That(orangeResults[0].Bounds.Width, Is.GreaterThanOrEqualTo(8));

        var blueResults = ocr.Recognize(frame, WindowRegion.Full,
            new HsvOcrOptions(110, 130, 100, 255, 100, 255));
        Assert.That(blueResults.Select(result => result.Text), Is.EqualTo(new[] { "2" }));
        Assert.That(blueResults[0].Bounds.X, Is.EqualTo(26));
    }

    [Test]
    public void StaminaRulesUseSeparateFishingAndWoodDigitSets()
    {
        foreach (var digit in new[] { "0", "1", "2", "3", "4", "5", "10", "" })
        {
            var result = new HsvOcrResult(digit, new Rect(0, 0, 1, 1));
            var expectedFishing = digit == "0";
            var expectedWood = digit is "0" or "1" or "2";

            Assert.That(StaminaDepletionRules.IsFishingDepleted([result]), Is.EqualTo(expectedFishing), digit);
            Assert.That(StaminaDepletionRules.IsWoodDepleted([result]), Is.EqualTo(expectedWood), digit);
        }
    }

    private static CapturedFrame CreateFrame(Mat image)
    {
        var pixels = new byte[checked(image.Width * image.Height * 4)];
        Marshal.Copy(image.Data, pixels, 0, pixels.Length);
        return new(1, image.Width, image.Height, pixels);
    }
}
