using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Xml;
using System.Xml.Linq;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;
using XXB.Core.Woodcutting;
using XXB.Windows.Input;
using XXB.Windows.Inference;
using XXB.Windows.Ocr;
using XXB.Desktop.Views;

namespace XXB.Desktop.Session;

internal sealed partial class WorkingSession
{
    private static readonly TimeSpan WoodPickupDetectionTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan WoodPickupPollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan WoodStaminaPollInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan WoodStaminaKeyDuration = TimeSpan.FromMilliseconds(80);
    private static readonly WindowRegion WoodCancelEatingSearchRegion = new(1360, 535, 90, 70);
    private const double WoodCancelEatingClickX = 1367;
    private const double WoodCancelEatingClickY = 650;
    private const int WoodStaminaDetectionHitThreshold = 2;

    private enum WoodStaminaScanState
    {
        Unknown,
        Depleted,
        Recovered
    }

    private readonly record struct WoodStaminaScan(
        WoodStaminaScanState State, CapturedFrame? Frame, long LastSequence);

    public WoodOptions WoodOptions => settings.Wood is { IsValid: true } wood ? wood : new();
    public bool WoodPaused { get; private set; }

    public void SetWoodOptions(WoodOptions options)
    {
        if (!options.IsValid || options == WoodOptions || running.ContainsKey(ModuleId.Wood))
            return;
        settings = settings with { Wood = options };
        SetPhase(ModuleId.Wood, "待启动");
        SaveSettings();
    }

    public void ToggleWoodPause()
    {
        if (running.TryGetValue(ModuleId.Wood, out var run) && !run.Source.IsCancellationRequested)
        {
            WoodPaused = !WoodPaused;
            Notify();
        }
    }

    private string? WoodStartError() => SafeMode ? "请先关闭安全模式" :
        CalibrationRunning || running.ContainsKey(ModuleId.Fishing) || running.ContainsKey(ModuleId.Cooking)
            ? "请先停止钓鱼、批量烹饪或校准" :
        WoodOptions.Columns == 0 ? "请设置每行树木数量" : null;

    private async Task RunWoodAsync(CancellationToken cancellationToken, WoodRunSummaryState woodSummary)
    {
        var options = woodSummary.Options;
        var progress = "等待砖位直线调平";
        var controls = new WoodInput(TargetIdentity, () => WoodPaused, ToggleWoodPause,
            () => SetModuleRunning(ModuleId.Wood, false),
            hint => SetPhase(ModuleId.Wood, hint ?? progress));
        var staminaInput = new FishingInput();
        HsvOcr? staminaOcr = null;
        var viewport = new WoodViewport(FishingOptions.WhiteLine.FeetX, FishingOptions.WhiteLine.FeetY);
        using var pickupVision = options.PickupEnabled
            ? new PickupVision(Path.Combine(AppContext.BaseDirectory, "assets", "templates", "pickup.png"))
            : null;
        FishingImageSearch? cancelEatingSearch = null;
        var cancelEatingTemplatePath = Path.Combine(AppContext.BaseDirectory,
            "assets", "templates", "cancel_eating.png");
        try
        {
            if (File.Exists(cancelEatingTemplatePath))
            {
                cancelEatingSearch = new FishingImageSearch(
                    File.ReadAllBytes(cancelEatingTemplatePath), new ImageSearchOptions());
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            OpenCvSharp.OpenCvSharpException)
        {
            Log(LogLevel.Error, "体力", $"初始化误食取消提示识别失败：{error.Message}");
        }

        bool CancelEatingPrompt(CapturedFrame frame, CancellationToken token) =>
            TryCancelWoodEatingPrompt(frame, staminaInput, cancelEatingSearch, token);

        SetPhase(ModuleId.Wood, "调整启动视角");
        try
        {
            await controls.MoveMouseImmediatelyAsync(0, options.InitialMouseDown, cancellationToken);
            await controls.DelayAsync(33, cancellationToken);
            await controls.MoveMouseImmediatelyAsync(0, -options.InitialMouseLift, cancellationToken);
            await controls.DelayAsync(33, cancellationToken);
            SetPitCorrectionPaused(false);
            SetPhase(ModuleId.Wood, "等待砖位直线调平");
            await WaitForWoodLineAlignmentAsync(
                controls, PitVision, PitCalibrationOptions.AngleTolerance, cancellationToken);
            var result = await WoodRoute.RunAsync(options, controls, PitVision, viewport, (row, tree) =>
            {
                woodSummary.RecordTreeChopped();
                currentWoodRow = row;
                currentWoodTree = tree;
                completedWoodTreeCount = woodSummary.TreesChopped;
                progress = $"第 {row}/{options.Rows} 行 · 第 {tree}/{options.Columns} 棵";
                SetPhase(ModuleId.Wood, progress);
            }, cancellationToken, options.PickupEnabled
                ? token => PerformWoodPickupAsync(controls, options.PickupHoldMilliseconds, token)
                : null,
                waitForStaminaRecovery: async token =>
                {
                    await WaitForWoodStaminaRecoveryAsync(controls, staminaInput,
                        options.StaminaMonitorWindowMilliseconds, options.StaminaPostKeyDelayMilliseconds,
                        (frame, staminaOptions) =>
                        {
                            var recognizer = staminaOcr ??= new HsvOcr(
                                Path.Combine(AppContext.BaseDirectory, "assets", "ocr"));
                            var results = recognizer.Recognize(
                                frame, staminaOptions.Region, StaminaDepletionRules.HsvOptions);
                            return StaminaDepletionRules.IsWoodDepleted(results);
                        }, token, CancelEatingPrompt);
                    SetPhase(ModuleId.Wood, progress);
                },
                detectPickup: options.PickupEnabled
                    ? token => WaitForWoodPickupAsync(controls, pickupVision!, token)
                    : null);
            ShowWoodSummary(result, woodSummary.Elapsed);
        }
        finally
        {
            staminaOcr?.Dispose();
            cancelEatingSearch?.Dispose();
            staminaInput.ReleaseStamina();
            await controls.ReleaseAllAsync(CancellationToken.None);
        }
    }

    private sealed class WoodRunSummaryState(WoodOptions options)
    {
        private readonly long startedAt = Stopwatch.GetTimestamp();

        public WoodOptions Options { get; } = options;
        public int TreesChopped { get; private set; }
        public TimeSpan Elapsed => Stopwatch.GetElapsedTime(startedAt);
        public WoodRunResult Result => new(Options.Rows, Options.Columns, TreesChopped);

        public void RecordTreeChopped() => TreesChopped++;
    }

    private async Task WaitForWoodStaminaRecoveryAsync(WoodInput input, FishingInput staminaInput,
        int monitorWindowMilliseconds, int postKeyDelayMilliseconds,
        Func<CapturedFrame, StaminaVisionOptions, bool> detectStamina,
        CancellationToken cancellationToken,
        Func<CapturedFrame, CancellationToken, bool> cancelEatingPrompt)
    {
        SetPhase(ModuleId.Wood, "监测体力");
        var options = FishingOptions.StaminaVision;
        var lastSequence = capture.Latest.Frame?.Sequence ?? -1;
        var scan = await ScanWoodStaminaWindowAsync(input, options, monitorWindowMilliseconds,
            lastSequence, detectStamina, cancellationToken, cancelEatingPrompt);
        lastSequence = scan.LastSequence;
        if (scan.State != WoodStaminaScanState.Depleted || scan.Frame is not { } depletedFrame)
            return;

        SetPhase(ModuleId.Wood, "体力耗尽，正在补充");
        async Task<bool> PressStaminaAsync(CapturedFrame frame)
        {
            var sent = staminaInput.PressStamina(frame, SafeMode || CalibrationRunning);
            try
            {
                if (sent)
                    await Task.Delay(WoodStaminaKeyDuration, cancellationToken);
            }
            finally
            {
                staminaInput.ReleaseStamina();
            }

            if (sent)
                await Task.Delay(postKeyDelayMilliseconds, cancellationToken);

            return sent;
        }

        var sent = await PressStaminaAsync(depletedFrame);

        Log(LogLevel.Normal, "体力", sent
            ? "砍树后检测到体力耗尽，已发送 Z，等待体力恢复"
            : "砍树后检测到体力耗尽，但当前无法发送 Z");

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            scan = await ScanWoodStaminaWindowAsync(input, options, monitorWindowMilliseconds,
                lastSequence, detectStamina, cancellationToken, cancelEatingPrompt);
            lastSequence = scan.LastSequence;
            if (scan.State == WoodStaminaScanState.Recovered)
            {
                Log(LogLevel.Normal, "体力", "检测到体力恢复，继续砍树流程");
                return;
            }

            if (scan.State == WoodStaminaScanState.Depleted && scan.Frame is { } stillDepletedFrame)
                await PressStaminaAsync(stillDepletedFrame);
        }
    }

    private async Task<WoodStaminaScan> ScanWoodStaminaWindowAsync(WoodInput input,
        StaminaVisionOptions options, int monitorWindowMilliseconds, long afterSequence,
        Func<CapturedFrame, StaminaVisionOptions, bool> detectStamina,
        CancellationToken cancellationToken,
        Func<CapturedFrame, CancellationToken, bool>? cancelEatingPrompt = null)
    {
        var elapsedMilliseconds = 0;
        var lastSequence = afterSequence;
        var lastWindow = nint.Zero;
        uint lastProcessId = 0;
        var depletedFrames = 0;
        var recoveredFrames = 0;

        while (elapsedMilliseconds < monitorWindowMilliseconds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var delay = (int)Math.Min(WoodStaminaPollInterval.TotalMilliseconds,
                monitorWindowMilliseconds - elapsedMilliseconds);
            await input.DelayAsync(delay, cancellationToken);
            elapsedMilliseconds += delay;

            if (capture.Latest.Frame is not { } frame || frame.Sequence <= lastSequence)
                continue;
            lastSequence = frame.Sequence;

            if (frame.Window != lastWindow || frame.ProcessId != lastProcessId)
            {
                lastWindow = frame.Window;
                lastProcessId = frame.ProcessId;
                depletedFrames = 0;
                recoveredFrames = 0;
            }

            if (cancelEatingPrompt?.Invoke(frame, cancellationToken) == true)
            {
                depletedFrames = 0;
                recoveredFrames = 0;
                continue;
            }

            if (detectStamina(frame, options))
            {
                recoveredFrames = 0;
                if (++depletedFrames >= WoodStaminaDetectionHitThreshold)
                    return new(WoodStaminaScanState.Depleted, frame, lastSequence);
            }
            else
            {
                depletedFrames = 0;
                if (++recoveredFrames >= WoodStaminaDetectionHitThreshold)
                    return new(WoodStaminaScanState.Recovered, null, lastSequence);
            }
        }

        return new(WoodStaminaScanState.Unknown, null, lastSequence);
    }

    private bool TryCancelWoodEatingPrompt(CapturedFrame frame, FishingInput input,
        FishingImageSearch? search, CancellationToken cancellationToken)
    {
        if (search is null)
            return false;

        using var image = FishingVision.NativeImage(frame);
        if (search.Find(image, WoodCancelEatingSearchRegion, frame, cancellationToken) is null)
            return false;

        fishingInputGate.TryRun(() => input.ClickReferencePoint(
            frame, WoodCancelEatingClickX, WoodCancelEatingClickY, SafeMode || CalibrationRunning), out _);
        return true;
    }

    private static async Task WaitForWoodLineAlignmentAsync(IWoodInput input, IWoodVision vision,
        int angleTolerance, CancellationToken cancellationToken)
    {
        const int pollInterval = 100;
        const int timeout = 60_000;
        const int requiredFrames = 3;
        var elapsed = 0;
        var alignedFrames = 0;
        long lastSequence = -1;

        while (elapsed < timeout)
        {
            await input.DelayAsync(pollInterval, cancellationToken);
            elapsed += pollInterval;

            var scene = vision.Scene;
            if (scene is null || scene.Sequence == lastSequence)
                continue;

            lastSequence = scene.Sequence;
            if (!scene.HasLine || scene.Line is not { } line ||
                scene.Pits.Count(pit => !pit.IsPredicted) < 2 ||
                PitLineCalibration.MouseDirection(line, angleTolerance) != 0)
            {
                alignedFrames = 0;
                continue;
            }

            if (++alignedFrames >= requiredFrames)
                return;
        }

        throw new TimeoutException("等待砖位直线调平超时，尚未开始砍树。请检查辅助校准与砖位识别。");
    }

    private async Task<bool> WaitForWoodPickupAsync(WoodInput input, PickupVision vision,
        CancellationToken cancellationToken)
    {
        SetPhase(ModuleId.Wood, "正在拾取");
        var startedAt = Stopwatch.GetTimestamp();
        long lastSequence = -1;
        while (Stopwatch.GetElapsedTime(startedAt) < WoodPickupDetectionTimeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (capture.Latest.Frame is { } frame && frame.Sequence != lastSequence)
            {
                lastSequence = frame.Sequence;
                var remaining = WoodPickupDetectionTimeout - Stopwatch.GetElapsedTime(startedAt);
                if (remaining <= TimeSpan.Zero)
                    break;

                using var matchDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                matchDeadline.CancelAfter(remaining);
                bool matched;
                try
                {
                    matched = await Task.Run(
                        () => vision.Find(frame, matchDeadline.Token),
                        matchDeadline.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return false;
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (Stopwatch.GetElapsedTime(startedAt) >= WoodPickupDetectionTimeout)
                    break;
                if (matched)
                {
                    SetPhase(ModuleId.Wood, "正在拾取");
                    Log(LogLevel.Normal, "砍树", "识别到拾取提示，等待体力流程结束后按 F");
                    return true;
                }
            }

            var delay = WoodPickupDetectionTimeout - Stopwatch.GetElapsedTime(startedAt);
            if (delay <= TimeSpan.Zero)
                break;
            var pollDelay = delay < WoodPickupPollInterval ? delay : WoodPickupPollInterval;
            var delayMilliseconds = (int)Math.Clamp(
                Math.Ceiling(pollDelay.TotalMilliseconds), 1, 250);
            await input.DelayAsync(delayMilliseconds, cancellationToken);
        }

        SetPhase(ModuleId.Wood, "未识别到拾取，继续砍树");
        return false;
    }

    private async Task PerformWoodPickupAsync(
        WoodInput input, int holdMilliseconds, CancellationToken cancellationToken)
    {
        SetPhase(ModuleId.Wood, "正在拾取");
        Log(LogLevel.Normal, "砍树", $"识别到拾取提示，按住 F {holdMilliseconds}ms");
        await input.HoldPickupAsync(holdMilliseconds, cancellationToken);
        SetPhase(ModuleId.Wood, "拾取完成，继续砍树");
        Log(LogLevel.Normal, "砍树", "拾取按键完成，继续砍树路线");
    }

    private static void ShowWoodSummary(WoodRunResult result, TimeSpan elapsed, bool stoppedManually = false)
    {
        var title = stoppedManually ? "砍树已停止" : "砍树完成";
        var outcome = stoppedManually ? "本次砍树已手动停止" : "本次砍树完成";
        var message = $"{outcome}\n\n" +
            $"计划路线：{result.Rows} 行，每行最多 {result.Columns} 棵\n" +
            $"实际砍伐：{result.Total} 棵\n" +
            $"总用时：{FormatWoodElapsed(elapsed)}";
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is { } pending && !pending.CheckAccess())
        {
            pending.Invoke(() => ShowWoodSummary(result, elapsed, stoppedManually));
            return;
        }

        ForegroundDialogPresenter.ShowModal(
            new NotificationDialog(title, message),
            Application.Current?.MainWindow);
    }

    private static string FormatWoodElapsed(TimeSpan elapsed)
    {
        var totalSeconds = Math.Max(0, (long)elapsed.TotalSeconds);
        var hours = totalSeconds / 3600;
        var minutes = totalSeconds / 60 % 60;
        var seconds = totalSeconds % 60;
        return hours > 0
            ? $"{hours} 小时 {minutes} 分 {seconds} 秒"
            : minutes > 0
                ? $"{minutes} 分 {seconds} 秒"
                : $"{seconds} 秒";
    }

    private void RestoreWoodSettings(JsonElement document)
    {
        try
        {
            var path = Path.Combine(store.DataDirectory, "wood-settings.xml");
            if (settings.Wood is null && File.Exists(path) && XDocument.Load(path).Root is { Name.LocalName: "WoodSettings" } xml)
            {
                var defaults = new WoodOptions();
                int Read(string name, int fallback) =>
                    int.TryParse(xml.Element(name)?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                        ? value : fallback;
                bool ReadFlag(string name, bool fallback) =>
                    bool.TryParse(xml.Element(name)?.Value, out var value) ? value : fallback;
                // 旧版参数（伐木间隔、拾取等待、同行/换行移动等）已随路线重写废弃，只迁移行数与每行树木数量。
                var options = new WoodOptions(Read("Rows", defaults.Rows), Read("Columns", defaults.Columns))
                {
                    RisePulse = Read("RisePulse", defaults.RisePulse),
                    RowAdvance = Read("RowAdvance", defaults.RowAdvance),
                    BaselineDistance = Read("BaselineDistance", defaults.BaselineDistance),
                    ChopHold = Read("ChopHold", defaults.ChopHold),
                    PickupEnabled = ReadFlag("PickupEnabled", defaults.PickupEnabled),
                    InitialMouseDown = Read("InitialMouseDown", defaults.InitialMouseDown),
                    InitialMouseLift = Read("InitialMouseLift", defaults.InitialMouseLift),
                    StaminaMonitorWindowMilliseconds = Read(
                        "StaminaMonitorWindowMilliseconds", defaults.StaminaMonitorWindowMilliseconds),
                    StaminaPostKeyDelayMilliseconds = Read(
                        "StaminaPostKeyDelayMilliseconds", defaults.StaminaPostKeyDelayMilliseconds),
                    PickupHoldMilliseconds = Read(
                        "PickupHoldMilliseconds", defaults.PickupHoldMilliseconds)
                };
                if (options.IsValid)
                    settings = settings with { Wood = options };
            }

            path = Path.Combine(store.DataDirectory, "wood-hotkey.txt");
            var hasHotkey = document.ValueKind == JsonValueKind.Object && document.TryGetProperty("WoodHotkey", out _);
            if (!hasHotkey && File.Exists(path) &&
                File.ReadAllText(path).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    is [var keyName, var modifiers] &&
                Enum.TryParse<Key>(keyName, out var key) && Enum.TryParse<ModifierKeys>(modifiers, out var flags))
            {
                var hotkey = new ModuleHotkey(key, flags);
                if (hotkey.IsSupported())
                    settings = settings with { WoodHotkey = hotkey };
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or XmlException)
        {
            Log(LogLevel.Warning, "砍树", $"读取原版设置失败：{error.Message}");
        }
    }
}
