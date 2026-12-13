using System.Numerics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using XXB.Core.Abstractions;
using XXB.Desktop.Controls;
using XXB.Desktop.Session;

namespace XXB.Desktop.Views;

public partial class PreviewWindow : WorkbenchWindow
{
    private readonly IWorkbenchSession session;
    private readonly Func<string?> currentTemplate;
    private readonly DispatcherTimer refresh;
    private readonly List<(Button Button, string Title, PreviewMarker Mask)> groups = [];
    private readonly Dictionary<PreviewMarker, CheckBox> switches = [];
    private PreviewMarker flags;
    private PreviewMarker regionFlags;
    private CheckBox? pitBoxesSwitch;
    private CheckBox? pitLineSwitch;
    private CheckBox? pitRegionSwitch;
    private Button? pitGroupButton;
    private bool pitBoxes;
    private bool pitLine;
    private bool pitRegion;
    private bool markerPanelOpen;
    private bool changing;
    private RegionEdit? regionEdit;
    private CapturedFrame? skippedFrame;

    internal PreviewWindow(IWorkbenchSession session, Func<string?>? currentTemplate = null)
    {
        this.session = session;
        this.currentTemplate = currentTemplate ?? (() => null);
        changing = true;
        InitializeComponent();
        RegionTarget.ItemsSource = Enum.GetValues<RecognitionRegion>().Select(kind => new RegionChoice(kind, kind.Label())).ToArray();
        RegionTarget.SelectedIndex = 0;
        Canvas.RegionSelected += (_, _) => ShowCoordinates();
        AddGroup("检测", (PreviewMarker.Fish, "鱼框"), (PreviewMarker.Float, "水漂框"),
            (PreviewMarker.School, "鱼群框"), (PreviewMarker.Center, "中心点"));
        AddGroup("基准", (PreviewMarker.FindRegion, "找鱼范围"), (PreviewMarker.OcrRegion, "OCR 识别范围"),
            (PreviewMarker.StaminaRegion, "体力范围"), (PreviewMarker.BiteRegion, "咬钩范围"),
            (PreviewMarker.ReelRegion, "拉线范围"), (PreviewMarker.TabRegion, "Tab监测范围"),
            (PreviewMarker.NewCatchDialogueRegion, "新鱼对话模板范围"),
            (PreviewMarker.Feet, "人物基准点"));
        AddGroup("寻路", (PreviewMarker.Ring, "采样环"), (PreviewMarker.Direction, "方向线"),
            (PreviewMarker.Points, "采样点"), (PreviewMarker.Mask, "掩码叠加"));
        AddPitGroup();
        var preferences = session.PreviewPreferences;
        RestorePlacement(preferences);
        flags = preferences.Markers & PreviewMarker.All;
        pitBoxes = preferences.PitBoxes;
        pitLine = preferences.PitLine;
        pitRegion = preferences.PitMiddleRegion;
        Pin.IsChecked = Topmost = preferences.Topmost;
        Markers.IsChecked = markerPanelOpen = preferences.PanelOpen;
        UpdateMarkerControls();
        changing = false;
        refresh = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(16) };
        refresh.Tick += (_, _) => Refresh();
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        Refresh();
        refresh.Start();
    }

    protected override void OnClosed(EventArgs e)
    {
        refresh.Stop();
        Persist();
        base.OnClosed(e);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (RegionMode.IsChecked == true)
            {
                RegionTarget.IsDropDownOpen = false;
                RegionMode.IsChecked = false;
            }
            else
                Close();
        }
        base.OnPreviewKeyDown(e);
    }

    private void RestorePlacement(PreviewPreferences preferences)
    {
        var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        Width = double.IsFinite(preferences.Width) ? Math.Clamp(preferences.Width, MinWidth, Math.Max(MinWidth, screen.Width)) : 900;
        Height = double.IsFinite(preferences.Height) ? Math.Clamp(preferences.Height, MinHeight, Math.Max(MinHeight, screen.Height)) : 590;
        if (preferences.Left is not { } left || preferences.Top is not { } top || !double.IsFinite(left) || !double.IsFinite(top))
            return;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = Math.Clamp(left, screen.Left, Math.Max(screen.Left, screen.Right - Width));
        Top = Math.Clamp(top, screen.Top, Math.Max(screen.Top, screen.Bottom - 80));
    }

    private void Refresh()
    {
        var frame = session.PreviewFrame;
        if (RegionMode.IsChecked == true && RegionTarget.SelectedItem is RegionChoice choice)
        {
            if (regionEdit is { } editing)
            {
                if (EditInvalidReason(editing, frame) is not { } reason)
                    return;
                ResetSelection();
                skippedFrame = frame;
                ShowRegionStatus(reason);
            }
            RefreshLive(frame);
            if (!session.CanEditRegion(choice.Kind))
                ShowRegionStatus("请先停止相关模块");
            else if (frame is null)
                ShowRegionStatus(session.PreviewStatus);
            else if (!ReferenceEquals(frame, skippedFrame) && Canvas.DisplayedFrame is { } displayed && SameSource(frame, displayed))
            {
                var original = session.ReadRegion(choice.Kind);
                regionEdit = new(choice.Kind, displayed, session.Target, currentTemplate(), original);
                Canvas.SetRegionEditing(original);
                ShowCoordinates();
            }
            return;
        }
        RefreshLive(frame);
    }

    private void RefreshLive(CapturedFrame? frame)
    {
        var detail = session.FishingPreview;
        if (frame is null || detail is null || !SameSource(detail.Frame, frame) ||
            Environment.TickCount64 - detail.Timestamp > 800)
            detail = null;
        var pit = session.PitCalibrationPreview;
        if (frame is null || pit is null || !SameSource(pit.Frame, frame) ||
            Environment.TickCount64 - pit.Timestamp > 800)
            pit = null;

        var fishing = session.FishingOptions;
        var findRegion = session.GetModule(ModuleId.Fishing).IsRunning
            ? detail?.SearchRegion
            : fishing.AutoFind ? fishing.Find.Region(fishing.AutoPatrol) : null;
        Canvas.UpdateFrame(frame, detail, fishing, session.Region, findRegion, ActiveMarkers,
            pit, pitBoxes, pitLine, session.PitCalibrationOptions, pitRegion);
        Waiting.Text = session.PreviewStatus;
        Waiting.Visibility = frame is null ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void OpenRegionPicker(RecognitionRegion kind)
    {
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        RegionTarget.SelectedIndex = (int)kind;
        RegionMode.IsChecked = true;
        Activate();
    }

    private void OnRegionModeChanged(object sender, RoutedEventArgs e)
    {
        if (changing)
            return;
        var active = RegionMode.IsChecked == true;
        regionFlags = 0;
        changing = true;
        Markers.IsChecked = !active && markerPanelOpen;
        changing = false;
        RegionPanel.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        if (active)
            MoveRegionPanel(RegionPanelOffset.X, RegionPanelOffset.Y);
        UpdateMarkerControls();
        ResetSelection();
        Refresh();
    }

    private void OnRegionPanelDrag(object sender, DragDeltaEventArgs e) =>
        MoveRegionPanel(RegionPanelOffset.X + e.HorizontalChange, RegionPanelOffset.Y + e.VerticalChange);

    private void OnRegionOverlaySizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (RegionPanel is { IsVisible: true })
            MoveRegionPanel(RegionPanelOffset.X, RegionPanelOffset.Y);
    }

    private void MoveRegionPanel(double x, double y)
    {
        var margin = RegionPanel.Margin;
        var horizontalRoom = Math.Max(0, PreviewSurface.ActualWidth - RegionPanel.ActualWidth - margin.Left - margin.Right);
        var verticalRoom = Math.Max(0, PreviewSurface.ActualHeight - RegionPanel.ActualHeight - margin.Top - margin.Bottom);
        RegionPanelOffset.X = Math.Clamp(x, 0, horizontalRoom);
        RegionPanelOffset.Y = Math.Clamp(y, -verticalRoom, 0);
    }

    private void OnRegionTargetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!changing && RegionMode.IsChecked == true)
        {
            ResetSelection();
            Refresh();
        }
    }

    private void OnCancelRegion(object sender, RoutedEventArgs e) => RegionMode.IsChecked = false;

    private void OnApplyRegion(object sender, RoutedEventArgs e)
    {
        if (regionEdit is not { } edit || Canvas.SelectedRegion is not { } draft || Canvas.IsMouseCaptured)
            return;

        var frame = session.PreviewFrame;
        var reason = EditInvalidReason(edit, frame);
        if (reason is not null || !session.IsRegionFrameCurrent(edit.Frame))
        {
            ResetSelection();
            skippedFrame = frame;
            ShowRegionStatus(reason ?? "目标窗口已变化，请重新框选");
            return;
        }

        if (session.ApplyRegion(edit.Kind, draft) is { } error)
            ShowRegionStatus(error);
        else
            RegionMode.IsChecked = false;
    }

    private string? EditInvalidReason(RegionEdit edit, CapturedFrame? frame)
    {
        if (!session.CanEditRegion(edit.Kind))
            return "请先停止相关模块";
        if (session.Target != edit.Target || frame is null || !SameSource(frame, edit.Frame))
            return "目标窗口已变化，请重新框选";
        if (currentTemplate() != edit.Template || session.ReadRegion(edit.Kind) != edit.Original)
            return "区域参数已变化，请重新框选";
        return null;
    }

    private static bool SameSource(CapturedFrame first, CapturedFrame second) =>
        first.Window == second.Window && first.ProcessId == second.ProcessId &&
        first.Width == second.Width && first.Height == second.Height;

    private void ResetSelection()
    {
        regionEdit = null;
        skippedFrame = null;
        Canvas.SetRegionEditing(null);
        ShowCoordinates();
    }

    private void ShowCoordinates()
    {
        var draft = Canvas.SelectedRegion;
        ApplyRegionButton.IsEnabled = draft is not null;
        RegionCoordinates.Text = (draft ?? regionEdit?.Original) is { } region
            ? $"X {region.X}    Y {region.Y}    宽 {region.Width}    高 {region.Height}" : "";
        ShowRegionStatus(null);
    }

    private void ShowRegionStatus(string? message)
    {
        RegionStatus.Text = message ?? "";
        RegionStatus.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
        RegionCoordinates.Visibility = RegionCoordinates.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private sealed record RegionChoice(RecognitionRegion Kind, string Label);
    private sealed record RegionEdit(RecognitionRegion Kind, CapturedFrame Frame, WindowTarget Target,
        string? Template, WindowRegion Original);

    private void AddGroup(string title, params (PreviewMarker Marker, string Label)[] entries)
    {
        PreviewMarker mask = entries.Aggregate((PreviewMarker)0, (current, entry) => current | entry.Marker);
        var row = new WrapPanel { Margin = new Thickness(0, 1, 0, 1) };
        var button = new Button
        {
            Width = 82,
            MinHeight = 26,
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(0, 0, 8, 0),
            ToolTip = $"切换全部{title}标记"
        };
        button.SetResourceReference(StyleProperty, "QuietButton");
        button.Click += (_, _) => ChangeFlags((ActiveMarkers & mask) == mask ? ActiveMarkers & ~mask : ActiveMarkers | mask);
        row.Children.Add(button);
        groups.Add((button, title, mask));
        foreach (var (marker, label) in entries)
        {
            var toggle = new CheckBox
            {
                Content = label,
                MinHeight = 26,
                Padding = new Thickness(4, 0, 0, 0),
                Margin = new Thickness(0, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            toggle.Checked += (_, _) => ChangeFlags(ActiveMarkers | marker);
            toggle.Unchecked += (_, _) => ChangeFlags(ActiveMarkers & ~marker);
            switches.Add(marker, toggle);
            row.Children.Add(toggle);
        }
        MarkerGroups.Children.Add(row);
    }

    private void AddPitGroup()
    {
        var row = new WrapPanel { Margin = new Thickness(0, 1, 0, 1) };
        pitGroupButton = new Button
        {
            Width = 82,
            MinHeight = 26,
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(0, 0, 8, 0),
            ToolTip = "切换全部砍树标记"
        };
        pitGroupButton.SetResourceReference(StyleProperty, "QuietButton");
        pitGroupButton.Click += (_, _) =>
        {
            var showBoth = pitBoxes && pitLine;
            pitBoxes = pitLine = !showBoth;
            UpdateMarkerControls();
            Persist();
            Refresh();
        };
        row.Children.Add(pitGroupButton);
        pitBoxesSwitch = CreatePitSwitch("土坑框");
        pitLineSwitch = CreatePitSwitch("砍树校准线");
        pitRegionSwitch = CreatePitSwitch("土坑中间区域");
        row.Children.Add(pitBoxesSwitch);
        row.Children.Add(pitLineSwitch);
        row.Children.Add(pitRegionSwitch);
        MarkerGroups.Children.Add(row);

        CheckBox CreatePitSwitch(string label)
        {
            var toggle = new CheckBox
            {
                Content = label,
                MinHeight = 26,
                Padding = new Thickness(4, 0, 0, 0),
                Margin = new Thickness(0, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            toggle.Checked += OnPitOverlayChanged;
            toggle.Unchecked += OnPitOverlayChanged;
            return toggle;
        }
    }

    private void OnPitOverlayChanged(object sender, RoutedEventArgs e)
    {
        if (changing)
            return;
        pitBoxes = pitBoxesSwitch?.IsChecked == true;
        pitLine = pitLineSwitch?.IsChecked == true;
        pitRegion = pitRegionSwitch?.IsChecked == true;
        UpdateMarkerControls();
        Persist();
        Refresh();
    }

    private PreviewMarker ActiveMarkers => RegionMode.IsChecked == true ? regionFlags : flags;

    private void ChangeFlags(PreviewMarker value)
    {
        if (changing || value == ActiveMarkers)
            return;
        if (RegionMode.IsChecked == true)
        {
            regionFlags = value;
            Canvas.SetMarkers(value);
        }
        else
        {
            flags = value;
            Persist();
            Refresh();
        }
        UpdateMarkerControls();
    }

    private void UpdateMarkerControls()
    {
        var wasChanging = changing;
        changing = true;
        var visible = ActiveMarkers;
        foreach (var (marker, toggle) in switches)
            toggle.IsChecked = (visible & marker) != 0;
        foreach (var (button, title, mask) in groups)
            button.Content = $"{title} {BitOperations.PopCount((uint)(visible & mask))}/{BitOperations.PopCount((uint)mask)}";
        if (pitBoxesSwitch is not null)
            pitBoxesSwitch.IsChecked = pitBoxes;
        if (pitLineSwitch is not null)
            pitLineSwitch.IsChecked = pitLine;
        if (pitRegionSwitch is not null)
            pitRegionSwitch.IsChecked = pitRegion;
        if (pitGroupButton is not null)
            pitGroupButton.Content = $"砍树 {(pitBoxes ? 1 : 0) + (pitLine ? 1 : 0) + (pitRegion ? 1 : 0)}/3";
        MarkerPanel.Visibility = Markers.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        changing = wasChanging;
    }

    private void OnPreferencesChanged(object sender, RoutedEventArgs e)
    {
        if (changing)
            return;
        Topmost = Pin.IsChecked == true;
        UpdateMarkerControls();
        if (ReferenceEquals(sender, Markers))
        {
            if (RegionMode.IsChecked == true)
                return;
            markerPanelOpen = Markers.IsChecked == true;
        }
        Persist();
    }

    private void Persist()
    {
        var bounds = RestoreBounds;
        var preferences = session.PreviewPreferences with
        {
            Markers = flags,
            PanelOpen = markerPanelOpen,
            Topmost = Topmost,
            PitBoxes = pitBoxes,
            PitLine = pitLine,
            PitMiddleRegion = pitRegion
        };
        if (!bounds.IsEmpty && double.IsFinite(bounds.Left) && double.IsFinite(bounds.Top))
            preferences = preferences with { Left = bounds.Left, Top = bounds.Top, Width = bounds.Width, Height = bounds.Height };
        session.SavePreviewPreferences(preferences);
    }
}
