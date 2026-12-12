using System.Diagnostics;
using XXB.Core.Abstractions;
using XXB.Core.Woodcutting;
using XXB.Windows.Inference;
using XXB.Windows.Input;

namespace XXB.Desktop.Session;

internal sealed partial class WorkingSession
{
    private YoloRoute? pitRoute;
    private MouseMotionController? pitMouse;
    private CancellationTokenSource? pitCancellation;
    private Task<PitCalibrationFrame?>? pitDetection;
    private CapturedFrame? pitDetectionFrame;
    private string? pitModelError;

    public bool PitCalibrationRunning => pitCancellation is not null;
    public bool PitCalibrationEnabled => settings.PitCalibrationEnabled;
    public string PitCalibrationStatus { get; private set; } = "未启动";
    public PitCalibrationFrame? PitCalibrationPreview { get; private set; }
    public PitCalibrationOptions PitCalibrationOptions => settings.PitCalibration is { IsValid: true } options
        ? options
        : new();
    public bool CanEditPitCalibration => !PitCalibrationRunning && !SafeMode &&
        running.Count == 0 && !CalibrationRunning;

    public void SetPitCalibrationOptions(PitCalibrationOptions options)
    {
        if (!options.IsValid || PitCalibrationRunning || options == PitCalibrationOptions)
            return;
        settings = settings with { PitCalibration = options };
        SaveSettings();
        Notify();
    }

    public void SetPitCalibrationEnabled(bool enabled)
    {
        if (settings.PitCalibrationEnabled == enabled || disposed || !CanEditPitCalibration)
            return;

        settings = settings with { PitCalibrationEnabled = enabled };
        SaveSettings();
    }

    public void SetPitCalibration(bool enabled)
    {
        if (!enabled)
        {
            StopPitCalibration();
            return;
        }

        if (disposed || PitCalibrationRunning || SafeMode || CalibrationRunning ||
            !running.ContainsKey(ModuleId.Wood) || running.Keys.Any(module => module != ModuleId.Wood))
            return;

        pitCancellation = new CancellationTokenSource();
        pitRoute = new YoloRoute(this, YoloModelKind.Keng, pitCancellation.Token);
        pitMouse = new MouseMotionController(PitCalibrationOptions.MouseStepMilliseconds);
        pitDetection = null;
        pitDetectionFrame = null;
        pitModelError = null;
        PitCalibrationPreview = null;
        PitCalibrationStatus = "正在连接目标窗口";
        UpdateCapture();
        Log(LogLevel.Normal, "辅助校准", "已启动坑位水平校准");
        Notify();
    }

    private void StopPitCalibration()
    {
        var wasRunning = pitCancellation is not null;
        var route = pitRoute;
        var detection = pitDetection;
        pitCancellation?.Cancel();
        pitCancellation?.Dispose();
        pitCancellation = null;
        pitRoute = null;
        pitMouse?.StopImmediate();
        pitMouse?.Dispose();
        pitMouse = null;
        pitDetection = null;
        pitDetectionFrame = null;
        pitModelError = null;
        if (wasRunning)
        {
            PitCalibrationStatus = "已停止";
            Log(LogLevel.Normal, "辅助校准", "已停止坑位水平校准");
        }
        if (route is not null)
        {
            if (detection is { IsCompleted: false })
                _ = detection.ContinueWith(_ => route.Dispose(), TaskScheduler.Default);
            else
                route.Dispose();
        }
        UpdateCapture();
        Notify();
    }

    private void MonitorPitCalibration(CapturedFrame? frame)
    {
        if (!PitCalibrationRunning || pitCancellation is not { } cancellation)
            return;

        if (pitDetection is { IsCompleted: true } completed)
        {
            pitDetection = null;
            try
            {
                if (completed.IsCompletedSuccessfully && completed.Result is { } result)
                {
                    PitCalibrationPreview = result;
                    ApplyPitCorrection(result);
                    PitCalibrationStatus = result.Status;
                    Notify();
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception error)
            {
                pitModelError = error.GetBaseException().Message;
                PitCalibrationStatus = $"坑位识别失败：{pitModelError}";
                pitMouse?.StopImmediate();
                Notify();
            }
        }

        if (pitRoute is null)
            return;

        if (pitRoute.Poll(GetInference(InferenceTask.Keng)) is { } modelError)
        {
            if (pitModelError != modelError.Message)
            {
                pitModelError = modelError.Message;
                PitCalibrationStatus = $"模型加载失败：{pitModelError}";
                Notify();
            }
            return;
        }

        if (pitRoute.Model is null)
        {
            SetPitStatus("正在加载坑位模型");
            return;
        }

        if (frame is null)
        {
            pitMouse?.StopImmediate();
            SetPitStatus("等待目标窗口画面");
            return;
        }

        if (pitDetection is not null || ReferenceEquals(frame, pitDetectionFrame))
            return;

        pitDetectionFrame = frame;
        var options = PitCalibrationOptions;
        var model = pitRoute.Model;
        pitDetection = Task.Run<PitCalibrationFrame?>(() =>
        {
            var detections = model.DetectKeng(frame, options.Threshold / 100f).Boxes?.ToArray() ?? [];
            var points = detections.Select(box => new PitLinePoint(
                (box.Left + box.Right) / 2,
                (box.Top + box.Bottom) / 2)).ToArray();
            var line = PitLineCalibration.Fit(points);
            var direction = line is { } fitted
                ? PitLineCalibration.MouseDirection(fitted, options.AngleTolerance)
                : 0;
            var speed = line is { } angled
                ? PitLineCalibration.ProportionalSpeed(
                    angled, options.AngleTolerance, options.TurnSpeed, options.MinimumTurnSpeed)
                : 0;
            var status = line is not { } result
                ? $"已识别 {detections.Length} 个坑，至少需要 2 个"
                : $"已识别 {detections.Length} 个坑｜拟合角度 {result.AngleDegrees:+0.0;-0.0;0.0}°｜" +
                  (direction == 0 ? "角度已在容差内" : direction > 0 ? "向右平滑修正" : "向左平滑修正");
            return new PitCalibrationFrame(frame, detections, line, direction, speed, status,
                Environment.TickCount64);
        }, cancellation.Token);
    }

    private void ApplyPitCorrection(PitCalibrationFrame result)
    {
        if (result.Line is null || result.MouseDirection == 0 || SafeMode ||
            !FishingInput.IsForeground(result.Frame))
        {
            pitMouse?.StopImmediate();
            return;
        }

        pitMouse?.SetTargetSpeed(result.MouseDirection * result.MouseSpeed);
    }

    private void SetPitStatus(string status)
    {
        if (PitCalibrationStatus == status)
            return;
        PitCalibrationStatus = status;
        Notify();
    }
}
