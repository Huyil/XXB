using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Xml;
using System.Xml.Linq;
using XXB.Core.Abstractions;
using XXB.Core.Woodcutting;
using XXB.Windows.Input;
using XXB.Windows.Inference;
using XXB.Desktop.Views;

namespace XXB.Desktop.Session;

internal sealed partial class WorkingSession
{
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

    private async Task RunWoodAsync(CancellationToken cancellationToken)
    {
        var startedAt = Stopwatch.GetTimestamp();
        var options = WoodOptions;
        var progress = "等待坑位直线调平";
        var controls = new WoodInput(TargetIdentity, () => WoodPaused, ToggleWoodPause,
            () => SetModuleRunning(ModuleId.Wood, false),
            hint => SetPhase(ModuleId.Wood, hint ?? progress));
        var viewport = new WoodViewport(FishingOptions.WhiteLine.FeetX, FishingOptions.WhiteLine.FeetY);
        using var pickupVision = options.PickupEnabled
            ? new PickupVision(Path.Combine(AppContext.BaseDirectory, "assets", "templates", "pickup.png"))
            : null;
        SetPhase(ModuleId.Wood, "调整启动视角");
        try
        {
            await controls.MoveMouseAsync(0, options.InitialMouseDown, cancellationToken);
            await controls.MoveMouseAsync(0, -options.InitialMouseLift, cancellationToken);
            SetPitCorrectionPaused(false);
            SetPhase(ModuleId.Wood, "等待坑位直线调平");
            await WaitForWoodLineAlignmentAsync(
                controls, PitVision, PitCalibrationOptions.AngleTolerance, cancellationToken);
            var result = await WoodRoute.RunAsync(options, controls, PitVision, viewport, (row, tree) =>
            {
                progress = $"第 {row}/{options.Rows} 行 · 第 {tree}/{options.Columns} 棵";
                SetPhase(ModuleId.Wood, progress);
            }, cancellationToken, options.PickupEnabled
                ? token => WaitForWoodPickupAsync(controls, pickupVision!, token)
                : null,
                waitForStaminaRecovery: async token =>
                {
                    if (staminaWorker is { } worker)
                        await worker.WaitForRecoveryAsync(token);
                    SetPhase(ModuleId.Wood, progress);
                });
            ShowWoodSummary(result, Stopwatch.GetElapsedTime(startedAt));
        }
        finally
        {
            await controls.ReleaseAllAsync(CancellationToken.None);
        }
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

        throw new TimeoutException("等待坑位直线调平超时，尚未开始砍树。请检查辅助校准与坑位识别。");
    }

    private async Task WaitForWoodPickupAsync(WoodInput input, PickupVision vision,
        CancellationToken cancellationToken)
    {
        SetPhase(ModuleId.Wood, "等待识别“拾取”图片");
        long lastSequence = -1;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await input.DelayAsync(250, cancellationToken);
            if (capture.Latest.Frame is not { } frame || frame.Sequence == lastSequence)
                continue;

            lastSequence = frame.Sequence;
            var matched = await Task.Run(
                () => vision.Find(frame),
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!matched)
                continue;

            SetPhase(ModuleId.Wood, "识别到拾取，按住 F");
            Log(LogLevel.Normal, "砍树", "识别到拾取提示，按住 F 1 秒");
            await input.HoldPickupAsync(1000, cancellationToken);
            SetPhase(ModuleId.Wood, "拾取完成，继续砍树");
            Log(LogLevel.Normal, "砍树", "拾取按键完成，继续砍树路线");
            return;
        }
    }

    private static void ShowWoodSummary(WoodRunResult result, TimeSpan elapsed)
    {
        var message = $"本次砍树完成\n\n" +
            $"砍伐路线：{result.Rows} 行 × {result.Columns} 棵\n" +
            $"完成数量：{result.Total} 棵\n" +
            $"总用时：{FormatWoodElapsed(elapsed)}";
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is { } pending && !pending.CheckAccess())
        {
            pending.Invoke(() => ShowWoodSummary(result, elapsed));
            return;
        }

        ForegroundDialogPresenter.ShowModal(
            new NotificationDialog("砍树完成", message),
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
                    InitialMouseLift = Read("InitialMouseLift", defaults.InitialMouseLift)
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
