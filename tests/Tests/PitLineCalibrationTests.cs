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
}
