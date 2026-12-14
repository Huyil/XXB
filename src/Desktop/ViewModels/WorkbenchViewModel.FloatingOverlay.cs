using System.Windows.Threading;
using XXB.Desktop.Views;

namespace XXB.Desktop.ViewModels;

internal sealed partial class WorkbenchViewModel
{
    private const string RunningStatusOverlayLayerKey = "running-status";
    private readonly DispatcherTimer runningStatusOverlayTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(250)
    };
    private readonly RunningStatusOverlayView runningStatusOverlayView = new();
    private static readonly RunningStatusOverlayIdleState IdleRunningStatusOverlay = new();
    private long? lastRunningStatusOverlaySequence;
    private bool floatingOverlayDisposed;

    private void InitializeRunningStatusOverlay()
    {
        runningStatusOverlayTimer.Tick += OnRunningStatusOverlayTick;
        UpdateRunningStatusOverlay();
    }

    private void UpdateRunningStatusOverlay()
    {
        if (floatingOverlayDisposed)
            return;

        if (!session.RunningStatusOverlayEnabled)
        {
            runningStatusOverlayTimer.Stop();
            lastRunningStatusOverlaySequence = null;
            FloatingOverlay.RemoveLayer(RunningStatusOverlayLayerKey);
            return;
        }

        var activeModule = Fishing.IsRunning ? Fishing
            : Wood.IsRunning ? Wood
            : Cooking.IsRunning ? Cooking
            : null;
        var overlayState = (object?)activeModule ?? IdleRunningStatusOverlay;
        if (!ReferenceEquals(runningStatusOverlayView.DataContext, overlayState))
            runningStatusOverlayView.DataContext = overlayState;
        if (!runningStatusOverlayTimer.IsEnabled)
            runningStatusOverlayTimer.Start();
        RefreshRunningStatusOverlayFrame();
    }

    private void OnRunningStatusOverlayTick(object? sender, EventArgs e)
    {
        RefreshRunningStatusOverlayFrame();
    }

    private void RefreshRunningStatusOverlayFrame()
    {
        if (session.LatestCapturedFrame is not { } frame ||
            lastRunningStatusOverlaySequence == frame.Sequence)
            return;

        lastRunningStatusOverlaySequence = frame.Sequence;
        FloatingOverlay.SetLayer(RunningStatusOverlayLayerKey, frame, runningStatusOverlayView);
    }

    internal void DisposeFloatingOverlay()
    {
        if (floatingOverlayDisposed)
            return;

        floatingOverlayDisposed = true;
        runningStatusOverlayTimer.Stop();
        runningStatusOverlayTimer.Tick -= OnRunningStatusOverlayTick;
        FloatingOverlay.RemoveLayer(RunningStatusOverlayLayerKey);
        FloatingOverlay.Dispose();
    }

    private sealed class RunningStatusOverlayIdleState
    {
        public string OverlayTitle => "当前无运行模块";
        public string FishingEnabledSteps => string.Empty;
        public bool ShowFishingOverlayDetails => false;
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
