using System.IO;
using NUnit.Framework;
using XXB.Core.Woodcutting;
using XXB.Desktop.Session;
using XXB.Windows.Inference;

namespace XXB.Tests;

[TestFixture]
public sealed class PitLineCalibrationTests
{
    [Test]
    public void Positive_screen_slope_moves_right_and_negative_moves_left()
    {
        var downRight = PitLineCalibration.Fit(
            [new(100, 100), new(200, 130), new(300, 160)]);
        var upRight = PitLineCalibration.Fit(
            [new(100, 160), new(200, 130), new(300, 100)]);

        Assert.That(downRight, Is.Not.Null);
        Assert.That(upRight, Is.Not.Null);
        Assert.That(PitLineCalibration.MouseDirection(downRight!, 5), Is.EqualTo(1));
        Assert.That(PitLineCalibration.MouseDirection(upRight!, 5), Is.EqualTo(-1));
        Assert.That(PitLineCalibration.MouseDirection(
            PitLineCalibration.Fit([new(100, 100), new(200, 102)])!, 5), Is.EqualTo(0));
    }

    [Test]
    public void Proportional_speed_uses_minimum_after_tolerance()
    {
        var fit = PitLineCalibration.Fit(
            [new(100, 100), new(200, 130), new(300, 160)])!;

        var speed = PitLineCalibration.ProportionalSpeed(fit, 5, 900, 300);
        Assert.That(speed, Is.GreaterThanOrEqualTo(300));
        Assert.That(speed, Is.LessThanOrEqualTo(900));
        Assert.That(PitLineCalibration.ProportionalSpeed(fit, 45, 900, 300), Is.EqualTo(0));
    }

    [Test]
    public void Proportional_speed_changes_with_angle_before_full_speed()
    {
        var shallow = FitAngle(10);
        var medium = FitAngle(25);
        var steep = FitAngle(45);

        var shallowSpeed = PitLineCalibration.ProportionalSpeed(shallow, 5, 900, 300);
        var mediumSpeed = PitLineCalibration.ProportionalSpeed(medium, 5, 900, 300);
        var steepSpeed = PitLineCalibration.ProportionalSpeed(steep, 5, 900, 300);

        Assert.That(shallowSpeed, Is.LessThan(mediumSpeed));
        Assert.That(mediumSpeed, Is.LessThan(steepSpeed));
        Assert.That(steepSpeed, Is.EqualTo(900).Within(.001));
    }

    [Test]
    public void Pit_layout_predictor_fills_one_missing_middle_box_after_stable_history()
    {
        var predictor = new PitLayoutPredictor();
        DetectionBox[] baseline =
        [
            Box(100, 300),
            Box(200, 300),
            Box(300, 300)
        ];

        predictor.Observe(baseline);
        predictor.Observe(baseline);
        var result = predictor.Observe([Box(100, 300), Box(300, 300)]);

        Assert.That(result.UsedPrediction, Is.True);
        Assert.That(result.PredictedCount, Is.EqualTo(1));
        Assert.That(result.Detections.Count, Is.EqualTo(3));
        Assert.That(result.Detections.Count(box => box.IsPredicted), Is.EqualTo(1));
        Assert.That(result.Line, Is.Not.Null);
    }

    [Test]
    public void Pit_layout_predictor_is_bounded_when_all_boxes_are_hidden()
    {
        var predictor = new PitLayoutPredictor();
        DetectionBox[] baseline = [Box(100, 300), Box(200, 300), Box(300, 300)];
        predictor.Observe(baseline);
        predictor.Observe(baseline);
        predictor.Observe([Box(200, 300)]);

        PitLayoutPrediction? last = null;
        for (var index = 0; index < 20; index++)
            last = predictor.Observe([]);

        Assert.That(last, Is.Not.Null);
        Assert.That(last!.Detections.Count, Is.EqualTo(0));
        Assert.That(last.UsedPrediction, Is.False);
    }

    [Test]
    public void Pit_calibration_options_reject_minimum_speed_above_maximum()
    {
        Assert.That(new PitCalibrationOptions(TurnSpeed: 900, MinimumTurnSpeed: 901).IsValid, Is.False);
        Assert.That(new PitCalibrationOptions(TurnSpeed: 900, MinimumTurnSpeed: 900).IsValid, Is.True);
    }

    [Test]
    public void Pit_calibration_uses_only_the_configured_middle_region()
    {
        var options = new PitCalibrationOptions(MiddleRegionTopPercent: 25, MiddleRegionBottomPercent: 75);

        Assert.That(options.IsInMiddleRegion(270), Is.True);
        Assert.That(options.IsInMiddleRegion(810), Is.True);
        Assert.That(options.IsInMiddleRegion(200), Is.False);
        Assert.That(options.IsInMiddleRegion(900), Is.False);
        Assert.That(new PitCalibrationOptions(MiddleRegionTopPercent: 80, MiddleRegionBottomPercent: 20).IsValid,
            Is.False);
    }

    [Test]
    public void Keng_model_is_installed_in_its_own_catalog_folder()
    {
        var models = YoloModelCatalog.Application.List(YoloModelKind.Keng);
        Assert.That(models, Does.Contain("keng1212.20.onnx"));
        Assert.That(YoloModelCatalog.Application.RequirePath(YoloModelKind.Keng, "keng1212.20.onnx"),
            Does.EndWith(Path.Combine("assets", "keng", "keng1212.20.onnx")));
    }

    [Test]
    public void Keng_model_can_be_loaded_by_onnx_runtime()
    {
        var path = YoloModelCatalog.Application.RequirePath(YoloModelKind.Keng, "keng1212.20.onnx");
        using var model = new YoloModel(path, false);
    }

    private static DetectionBox Box(double x, double y) => new(0, x - 20, y - 12, x + 20, y + 12, .9f);

    private static PitLineFit FitAngle(double degrees)
    {
        var radians = degrees * Math.PI / 180;
        return PitLineCalibration.Fit(
            [new(0, 0), new(Math.Cos(radians) * 100, Math.Sin(radians) * 100)])!;
    }
}
