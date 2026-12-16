using System.Windows.Threading;
using XXB.Desktop.Session;
using XXB.Desktop.Views;

namespace XXB.Desktop.ViewModels;

internal sealed partial class WorkbenchViewModel
{
    private const string RunningStatusOverlayLayerKey = "running-status";
    private const string HouseFamilyTransferOverlayLayerKey = "house-family-transfer";
    private readonly DispatcherTimer runningStatusOverlayTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(250)
    };
    private readonly RunningStatusOverlayView runningStatusOverlayView = new();
    private readonly HouseFamilyTransferOverlayView houseFamilyTransferOverlayView = new();
    private readonly HouseFamilyTransferButtonsOverlayView houseFamilyTransferButtonsOverlayView = new();
    private RunningStatusOverlayIdleState? idleRunningStatusOverlay;
    private long? lastRunningStatusOverlaySequence;
    private long? lastHouseFamilyTransferOverlaySequence;
    private object? currentRunningStatusOverlayState;
    private bool floatingOverlayDisposed;
    private UiCommand? resetRunningOverlayAppearance;

    public IReadOnlyList<OverlayColorChoice> RunningOverlayBackgroundColors { get; } =
    [
        new("warm", "暖白", "#E6FFFAF0"),
        new("charcoal", "炭灰", "#E6282926"),
        new("moss", "苔绿", "#E62F3C34"),
        new("blue", "雾蓝", "#E633414A"),
        new("light", "浅灰", "#E6F2F2EE")
    ];

    public IReadOnlyList<OverlayColorChoice> RunningOverlayTextColors { get; } =
    [
        new("warm", "暖棕", "#FF4A3F35"),
        new("white", "柔白", "#FFFFF8EC"),
        new("soft", "浅灰", "#FFE7E5DE"),
        new("green", "浅绿", "#FFDCE8DC")
    ];

    public IReadOnlyList<string> RunningOverlayAnchorChoices { get; } =
        ["左下", "底部居中", "右下", "左上", "顶部居中", "右上"];

    public RunningOverlayOptions RunningOverlayAppearance => session.RunningOverlayAppearance;

    public int RunningOverlayOpacity
    {
        get => RunningOverlayAppearance.OpacityPercent;
        set => UpdateRunningOverlayAppearance(options => options with { OpacityPercent = value });
    }

    public int RunningOverlayFontSize
    {
        get => RunningOverlayAppearance.FontSize;
        set => UpdateRunningOverlayAppearance(options => options with { FontSize = value });
    }

    public string RunningOverlayBackgroundColorKey
    {
        get => RunningOverlayAppearance.BackgroundColorKey;
        set => UpdateRunningOverlayAppearance(options => options with { BackgroundColorKey = value });
    }

    public string RunningOverlayTextColorKey
    {
        get => RunningOverlayAppearance.TextColorKey;
        set => UpdateRunningOverlayAppearance(options => options with { TextColorKey = value });
    }

    public int RunningOverlayScale
    {
        get => RunningOverlayAppearance.ScalePercent;
        set => UpdateRunningOverlayAppearance(options => options with { ScalePercent = value });
    }

    public int RunningOverlayAnchorIndex
    {
        get => (int)RunningOverlayAppearance.Anchor;
        set
        {
            if (Enum.IsDefined(typeof(RunningOverlayAnchor), value))
                UpdateRunningOverlayAppearance(options => options with { Anchor = (RunningOverlayAnchor)value });
        }
    }

    public int RunningOverlayOffsetX
    {
        get => RunningOverlayAppearance.OffsetX;
        set => UpdateRunningOverlayAppearance(options => options with { OffsetX = value });
    }

    public int RunningOverlayOffsetY
    {
        get => RunningOverlayAppearance.OffsetY;
        set => UpdateRunningOverlayAppearance(options => options with { OffsetY = value });
    }

    public bool RunningOverlayShowWhenIdle
    {
        get => RunningOverlayAppearance.ShowWhenIdle;
        set => UpdateRunningOverlayAppearance(options => options with { ShowWhenIdle = value });
    }

    public bool RunningOverlayAnimateTransitions
    {
        get => RunningOverlayAppearance.AnimateTransitions;
        set => UpdateRunningOverlayAppearance(options => options with { AnimateTransitions = value });
    }

    public UiCommand ResetRunningOverlayAppearance =>
        resetRunningOverlayAppearance ??= new UiCommand(_ =>
            session.SetRunningOverlayAppearance(RunningOverlayOptions.Default));

    private void UpdateRunningOverlayAppearance(Func<RunningOverlayOptions, RunningOverlayOptions> update) =>
        session.SetRunningOverlayAppearance(update(RunningOverlayAppearance));

    private void InitializeRunningStatusOverlay()
    {
        idleRunningStatusOverlay = new RunningStatusOverlayIdleState(Modules);
        runningStatusOverlayTimer.Tick += OnRunningStatusOverlayTick;
        UpdateRunningStatusOverlay();
    }

    private void UpdateRunningStatusOverlay()
    {
        if (floatingOverlayDisposed)
            return;

        var activeModule = Fishing.IsRunning ? Fishing
            : Wood.IsRunning ? Wood
            : Cooking.IsRunning ? Cooking
            : Recognition.IsRunning ? Recognition
            : null;
        var showRunningOverlay = session.RunningStatusOverlayEnabled &&
                                 (activeModule is not null || session.RunningOverlayAppearance.ShowWhenIdle);
        if (showRunningOverlay)
        {
            runningStatusOverlayView.Appearance = session.RunningOverlayAppearance;
            var overlayState = (object?)activeModule ?? idleRunningStatusOverlay;
            if (!ReferenceEquals(currentRunningStatusOverlayState, overlayState))
            {
                currentRunningStatusOverlayState = overlayState;
                runningStatusOverlayView.TransitionToState(overlayState);
            }
        }
        else
        {
            lastRunningStatusOverlaySequence = null;
            FloatingOverlay.RemoveLayer(RunningStatusOverlayLayerKey);
        }

        var showTransferOverlay = session.HouseFamilyOverlayEnabled && session.HouseFamilyEntries.Count > 0;
        if (showTransferOverlay)
        {
            houseFamilyTransferOverlayView.DataContext = this;
            houseFamilyTransferButtonsOverlayView.DataContext = this;
        }
        else
        {
            lastHouseFamilyTransferOverlaySequence = null;
            FloatingOverlay.RemoveLayer(HouseFamilyTransferOverlayLayerKey);
        }

        if (showRunningOverlay || showTransferOverlay)
        {
            if (!runningStatusOverlayTimer.IsEnabled)
                runningStatusOverlayTimer.Start();
            RefreshRunningStatusOverlayFrame();
            RefreshHouseFamilyTransferOverlayFrame();
        }
        else
        {
            runningStatusOverlayTimer.Stop();
        }
    }

    private void OnRunningStatusOverlayTick(object? sender, EventArgs e)
    {
        RefreshRunningStatusOverlayFrame();
        RefreshHouseFamilyTransferOverlayFrame();
    }

    private void RefreshRunningStatusOverlayFrame()
    {
        if (!session.RunningStatusOverlayEnabled ||
            !session.RunningOverlayAppearance.ShowWhenIdle &&
            !Fishing.IsRunning && !Wood.IsRunning && !Cooking.IsRunning && !Recognition.IsRunning)
        {
            FloatingOverlay.RemoveLayer(RunningStatusOverlayLayerKey);
            return;
        }

        if (session.LatestCapturedFrame is not { } frame ||
            lastRunningStatusOverlaySequence == frame.Sequence)
            return;

        lastRunningStatusOverlaySequence = frame.Sequence;
        FloatingOverlay.SetLayer(RunningStatusOverlayLayerKey, frame, runningStatusOverlayView);
    }

    private void RefreshHouseFamilyTransferOverlayFrame()
    {
        if (!session.HouseFamilyOverlayEnabled || session.HouseFamilyEntries.Count == 0)
        {
            FloatingOverlay.RemoveLayer(HouseFamilyTransferOverlayLayerKey);
            return;
        }

        if (session.LatestCapturedFrame is not { } frame ||
            lastHouseFamilyTransferOverlaySequence == frame.Sequence)
            return;

        lastHouseFamilyTransferOverlaySequence = frame.Sequence;
        FloatingOverlay.SetLayer(
            HouseFamilyTransferOverlayLayerKey,
            frame,
            houseFamilyTransferOverlayView,
            houseFamilyTransferButtonsOverlayView);
    }

    internal void DisposeFloatingOverlay()
    {
        if (floatingOverlayDisposed)
            return;

        floatingOverlayDisposed = true;
        runningStatusOverlayTimer.Stop();
        runningStatusOverlayTimer.Tick -= OnRunningStatusOverlayTick;
        FloatingOverlay.RemoveLayer(RunningStatusOverlayLayerKey);
        FloatingOverlay.RemoveLayer(HouseFamilyTransferOverlayLayerKey);
        FloatingOverlay.Dispose();
    }

    private sealed class RunningStatusOverlayIdleState(IReadOnlyList<ModuleRow> modules)
    {
        public bool IsRunning => false;
        public bool HasOverlayDetails => true;
        public bool ShowIdleHotkeyList => true;
        public IReadOnlyList<ModuleRow> IdleOverlayModules => modules;
        public string OverlayTitle => "无运行模块";
        public string OverlayHotkeyLabel => string.Empty;
        public string FishingEnabledSteps => string.Empty;
        public bool ShowFishingOverlayDetails => false;
        public bool ShowRecognitionOverlayDetails => false;
        public bool RecognitionEnabled => false;
        public string RecognitionRunRuntime => string.Empty;
        public int RecognitionRunTotalCount => 0;
        public bool ShowWoodOverlayDetails => false;
        public string CurrentWoodPosition => string.Empty;
        public string WoodCompletionSummary => string.Empty;
        public bool ShowCookingOverlayDetails => false;
        public string CookingBatchSummary => string.Empty;
        public bool ShowOverlayPhase => false;
        public string OverlayPhase => string.Empty;
    }

}

internal sealed record OverlayColorChoice(string Key, string Name, string Swatch);
