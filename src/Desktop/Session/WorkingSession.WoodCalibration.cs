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
    private PitLayoutPredictor? pitPredictor;
    private volatile bool pitCorrectionPaused;
    private readonly PitSceneSource pitScene = new();

    public bool PitCalibrationRunning => pitCancellation is not null;
    public bool PitCalibrationEnabled => settings.PitCalibrationEnabled || running.ContainsKey(ModuleId.Wood);
    /// <summary>供砍树路线读取的砖位实时快照，与校准开关无关。</summary>
    public IWoodVision PitVision => pitScene;
    public string PitCalibrationStatus { get; private set; } = "未启动";
    public PitCalibrationFrame? PitCalibrationPreview { get; private set; }
    public PitCalibrationOptions PitCalibrationOptions => settings.PitCalibration is { IsValid: true } options
        ? options
        : new();
    public bool CanEditPitCalibration => !PitCalibrationRunning && !SafeMode &&
        running.Count == 0 && !CalibrationRunning && !HouseFamilyAutomationRunning;

    public void SetPitCalibrationOptions(PitCalibrationOptions options)
    {
        if (options.MinimumTurnSpeed > options.TurnSpeed)
            options = options with { MinimumTurnSpeed = options.TurnSpeed };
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
            HouseFamilyAutomationRunning ||
            !running.ContainsKey(ModuleId.Wood) || running.Keys.Any(module => module != ModuleId.Wood))
            return;

        pitCancellation = new CancellationTokenSource();
        pitRoute = new YoloRoute(this, YoloModelKind.Keng, pitCancellation.Token);
        pitMouse = new MouseMotionController(PitCalibrationOptions.MouseStepMilliseconds);
        pitDetection = null;
        pitDetectionFrame = null;
        pitModelError = null;
        pitPredictor = new PitLayoutPredictor();
        PitCalibrationPreview = null;
        PitCalibrationStatus = PitCalibrationEnabled ? "正在连接目标窗口" : "正在连接目标窗口（仅识别，不修正视角）";
        UpdateCapture();
        Log(LogLevel.Normal, "辅助校准",
            PitCalibrationEnabled ? "已启动砖位水平校准" : "已启动砖位识别（水平校准已关闭）");
        Notify();
    }

    private void SetPitCorrectionPaused(bool paused)
    {
        pitCorrectionPaused = paused;
        if (paused)
            pitMouse?.StopImmediate();
    }

    private void StopPitCalibration()
    {
        var wasRunning = pitCancellation is not null;
        pitCorrectionPaused = false;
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
        pitPredictor = null;
        pitScene.Clear();
        if (wasRunning)
        {
            PitCalibrationStatus = "已停止";
            Log(LogLevel.Normal, "辅助校准", "已停止砖位水平校准");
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
                    pitScene.Publish(result.Detections, result.Line);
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
                PitCalibrationStatus = $"砖位识别失败：{pitModelError}";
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
            SetPitStatus("正在加载砖位模型");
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
        var predictor = pitPredictor ?? new PitLayoutPredictor();
        pitDetection = Task.Run<PitCalibrationFrame?>(() =>
        {
            var realDetections = model.DetectKeng(frame, options.Threshold / 100f).Boxes?
                .Where(box => options.IsInMiddleRegion((box.Top + box.Bottom) / 2))
                .ToArray() ?? [];
            var prediction = predictor.Observe(realDetections);
            var detections = prediction.Detections
                .Where(box => options.IsInMiddleRegion((box.Top + box.Bottom) / 2))
                .ToArray();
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
            var predictedCount = detections.Count(box => box.IsPredicted);
            var status = line is not { } result
                ? $"已识别 {realDetections.Length} 个砖块，至少需要 2 个"
                : $"已识别 {realDetections.Length} 个砖块" +
                  (predictedCount > 0 ? $"，预测补齐 {predictedCount} 个" : "") +
                  $"｜拟合角度 {result.AngleDegrees:+0.0;-0.0;0.0}°｜" +
                  (direction == 0 ? "角度已在容差内" : direction > 0 ? "向右平滑修正" : "向左平滑修正");
            return new PitCalibrationFrame(frame, detections, line, direction, speed, status,
                Environment.TickCount64);
        }, cancellation.Token);
    }

    private void ApplyPitCorrection(PitCalibrationFrame result)
    {
        if (pitCorrectionPaused || !PitCalibrationEnabled || result.Line is null ||
            result.MouseDirection == 0 || SafeMode ||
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
