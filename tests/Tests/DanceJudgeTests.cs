using System.IO;
using System.Runtime.InteropServices;
using NUnit.Framework;
using OpenCvSharp;
using XXB.Core.Abstractions;
using XXB.Windows.Capture;
using XXB.Windows.Inference;

[TestFixture]
public sealed class DanceJudgeTests
{
    private readonly record struct Popup(int PlayerSlot, string TemplateFileName, int XOffset = 0, int YOffset = 0);

    private static readonly int[] SlotLefts = [402, 746, 1090, 1435];
    private static readonly int[] BandLefts = [40, 423, 958, 1494];
    private static readonly int[] BandRights = [423, 958, 1494, 1880];

    private static string TemplateDirectory =>
        Path.Combine(TestContext.CurrentContext.TestDirectory, "assets", "templates");

    private static DanceJudgeVision CreateVision() => new(TemplateDirectory);

    private static (Mat Image, CapturedFrame Frame) CreateFrame(
        int? highlightedPlayerSlot = null, params Popup[] popups)
    {
        var image = new Mat(
            WindowRegion.ReferenceHeight,
            WindowRegion.ReferenceWidth,
            MatType.CV_8UC4,
            new Scalar(40, 40, 40, 255));
        try
        {
            FillDeterministicTexture(image);
            if (highlightedPlayerSlot is { } playerSlot)
                DrawPlayerScores(image, playerSlot);

            foreach (var popup in popups)
                PlacePopup(image, popup);

            var pixels = new byte[image.Width * image.Height * 4];
            Marshal.Copy(image.Data, pixels, 0, pixels.Length);
            return (image, new CapturedFrame(1, image.Width, image.Height, pixels));
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    private static void FillDeterministicTexture(Mat image)
    {
        var random = new Random(12345);
        var pixels = new byte[image.Width * image.Height * 4];
        for (var offset = 0; offset < pixels.Length; offset += 4)
        {
            var shade = (byte)random.Next(20, 61);
            pixels[offset] = shade;
            pixels[offset + 1] = shade;
            pixels[offset + 2] = shade;
            pixels[offset + 3] = 255;
        }
        Marshal.Copy(pixels, 0, image.Data, pixels.Length);
    }

    private static void DrawPlayerScores(Mat image, int highlightedPlayerSlot)
    {
        Assert.That(highlightedPlayerSlot, Is.InRange(0, SlotLefts.Length - 1));
        for (var slot = 0; slot < SlotLefts.Length; slot++)
        {
            var score = slot == highlightedPlayerSlot ? "615" : "960";
            var color = slot == highlightedPlayerSlot
                ? new Scalar(100, 190, 255, 255)
                : new Scalar(255, 255, 255, 255);
            Cv2.PutText(
                image,
                score,
                new Point(SlotLefts[slot] + 57, 82),
                HersheyFonts.HersheySimplex,
                .65,
                color,
                2,
                LineTypes.AntiAlias);
        }
    }

    private static void PlacePopup(Mat image, Popup popup)
    {
        Assert.That(popup.PlayerSlot, Is.InRange(0, BandLefts.Length - 1));
        var path = Path.Combine(TemplateDirectory, popup.TemplateFileName);
        using var gray = Cv2.ImRead(path, ImreadModes.Grayscale);
        Assert.That(gray.Empty(), Is.False, popup.TemplateFileName);
        using var bgra = new Mat();
        Cv2.CvtColor(gray, bgra, ColorConversionCodes.GRAY2BGRA);

        var bandWidth = BandRights[popup.PlayerSlot] - BandLefts[popup.PlayerSlot];
        var x = BandLefts[popup.PlayerSlot] + (bandWidth - bgra.Width) / 2 + popup.XOffset;
        var y = 270 + popup.YOffset;
        Assert.That(x, Is.GreaterThanOrEqualTo(BandLefts[popup.PlayerSlot]));
        Assert.That(x + bgra.Width, Is.LessThanOrEqualTo(BandRights[popup.PlayerSlot]));
        Assert.That(y + bgra.Height, Is.LessThanOrEqualTo(420));
        using var target = new Mat(image, new Rect(x, y, bgra.Width, bgra.Height));
        bgra.CopyTo(target);
    }

    [TestCase(1)]
    [TestCase(3)]
    public void Player_slot_is_detected_from_the_highlighted_score(int playerSlot)
    {
        var sample = CreateFrame(playerSlot);
        using var image = sample.Image;
        Assert.That(image.Width, Is.EqualTo(WindowRegion.ReferenceWidth));
        Assert.That(image.Height, Is.EqualTo(WindowRegion.ReferenceHeight));
        Assert.That(DanceJudgeVision.DetectPlayerSlot(image, sample.Frame), Is.EqualTo(playerSlot));
    }

    [Test]
    public void Judgment_bands_recognize_perfect_and_wrong_without_cross_position_noise()
    {
        var sample = CreateFrame(
            null,
            new Popup(0, "dance_judge_perfect.png"),
            new Popup(1, "dance_judge_wrong.png"));
        using var image = sample.Image;
        using var judge = CreateVision();

        var wrong = judge.Observe(image, sample.Frame, 1);
        Assert.That(wrong.Judgment, Is.EqualTo(DanceJudgment.Wrong),
            $"score={wrong.Score:F3}, runner-up={wrong.RunnerUpScore:F3}");
        Assert.That(wrong.Score, Is.GreaterThanOrEqualTo(.70));
        Assert.That(wrong.RunnerUpScore, Is.LessThan(wrong.Score - .08));

        var perfect = judge.Observe(image, sample.Frame, 0);
        Assert.That(perfect.Judgment, Is.EqualTo(DanceJudgment.Perfect));
        Assert.That(perfect.Score, Is.GreaterThanOrEqualTo(.60));

        var empty = judge.Observe(image, sample.Frame, 3);
        Assert.That(empty.Judgment, Is.EqualTo(DanceJudgment.None));
    }

    [Test]
    public void Empty_synthetic_frames_stay_below_the_acceptance_threshold()
    {
        var sample = CreateFrame();
        using var image = sample.Image;
        using var judge = CreateVision();

        for (var slot = 0; slot < 4; slot++)
        {
            var observation = judge.Observe(image, sample.Frame, slot);
            Assert.That(observation.Judgment, Is.EqualTo(DanceJudgment.None), $"slot {slot}");
            Assert.That(observation.Score, Is.LessThan(.60), $"slot {slot}");
        }
    }

    [Test]
    public void Overlapping_wrong_popups_still_resolve_to_wrong()
    {
        var sample = CreateFrame(
            null,
            new Popup(1, "dance_judge_wrong.png", -8, -5),
            new Popup(1, "dance_judge_wrong.png", 8, 5));
        using var image = sample.Image;
        using var judge = CreateVision();

        var observation = judge.Observe(image, sample.Frame, 1);
        Assert.That(observation.Judgment, Is.EqualTo(DanceJudgment.Wrong),
            $"score={observation.Score:F3}, runner-up={observation.RunnerUpScore:F3}");
        Assert.That(observation.Score, Is.GreaterThanOrEqualTo(.70));
    }

    [Test]
    public void Great_judgment_is_recognized_on_the_player_slot()
    {
        var sample = CreateFrame(3, new Popup(3, "dance_judge_great.png"));
        using var image = sample.Image;
        using var judge = CreateVision();

        Assert.That(DanceJudgeVision.DetectPlayerSlot(image, sample.Frame), Is.EqualTo(3));
        var observation = judge.Observe(image, sample.Frame, 3);
        Assert.That(observation.Judgment, Is.EqualTo(DanceJudgment.Great),
            $"score={observation.Score:F3}, runner-up={observation.RunnerUpScore:F3}");
        Assert.That(observation.Score, Is.GreaterThanOrEqualTo(.55));
        Assert.That(observation.RunnerUpScore, Is.LessThan(observation.Score - .08));
    }

    [Test]
    public void Popup_already_present_in_the_press_baseline_is_not_attributed_again()
    {
        var current = CreateFrame(null, new Popup(0, "dance_judge_perfect.png"));
        var emptyBaseline = CreateFrame();
        using var image = current.Image;
        using var judge = CreateVision();

        var stale = judge.Observe(image, current.Frame, 0, baselineFrame: current.Frame);
        Assert.That(stale.Judgment, Is.EqualTo(DanceJudgment.None));

        var fresh = judge.Observe(image, current.Frame, 0, baselineFrame: emptyBaseline.Frame);
        Assert.That(fresh.Judgment, Is.EqualTo(DanceJudgment.Perfect),
            $"score={fresh.Score:F3}, runner-up={fresh.RunnerUpScore:F3}");
        Assert.That(fresh.Score, Is.GreaterThanOrEqualTo(.60));
    }
}
