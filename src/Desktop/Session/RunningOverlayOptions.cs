namespace XXB.Desktop.Session;

internal enum RunningOverlayAnchor
{
    BottomLeft,
    BottomCenter,
    BottomRight,
    TopLeft,
    TopCenter,
    TopRight
}

internal sealed record RunningOverlayOptions(
    int OpacityPercent = 92,
    int FontSize = 12,
    string BackgroundColorKey = "warm",
    string TextColorKey = "warm",
    int ScalePercent = 100,
    RunningOverlayAnchor Anchor = RunningOverlayAnchor.BottomLeft,
    int OffsetX = 18,
    int OffsetY = 18,
    bool ShowWhenIdle = true,
    bool AnimateTransitions = true)
{
    public int BorderWidth { get; init; } = 1;
    public string BorderColorKey { get; init; } = "white";
    public int HoverOpacityPercent { get; init; } = 30;

    public static RunningOverlayOptions Default { get; } = new();

    public RunningOverlayOptions Normalize()
    {
        var opacityPercent = Math.Clamp(OpacityPercent, 0, 100);
        var normalized = this with
        {
            OpacityPercent = opacityPercent,
            HoverOpacityPercent = Math.Clamp(HoverOpacityPercent, 0, 100),
            FontSize = Math.Clamp(FontSize, 9, 20),
            BackgroundColorKey = BackgroundColorKey is "warm" or "charcoal" or "moss" or "blue" or "light"
                ? BackgroundColorKey
                : Default.BackgroundColorKey,
            TextColorKey = TextColorKey is "warm" or "white" or "soft" or "green"
                ? TextColorKey
                : Default.TextColorKey,
            ScalePercent = Math.Clamp(ScalePercent, 70, 150),
            BorderWidth = Math.Clamp(BorderWidth, 0, 5),
            BorderColorKey = BorderColorKey is "white" or "referenceDark" or "warm" or "moss"
                ? BorderColorKey
                : Default.BorderColorKey,
            Anchor = Enum.IsDefined(Anchor) ? Anchor : Default.Anchor,
        OffsetX = Math.Clamp(OffsetX, -500, 500),
        OffsetY = Math.Clamp(OffsetY, -500, 500)
        };
        return normalized == this ? this : normalized;
    }
}

internal sealed record DanceOverlayOptions(
    int OpacityPercent = 92,
    string BackgroundColorKey = "warm",
    string ArrowColorKey = "warm",
    string ProgressColorKey = "green",
    int BorderWidth = 1,
    string BorderColorKey = "white",
    int ScalePercent = 100)
{
    public static DanceOverlayOptions Default { get; } = new();

    public DanceOverlayOptions Normalize()
    {
        var normalized = this with
        {
            OpacityPercent = Math.Clamp(OpacityPercent, 0, 100),
            BackgroundColorKey = BackgroundColorKey is "warm" or "charcoal" or "moss" or "blue" or "light"
                ? BackgroundColorKey
                : Default.BackgroundColorKey,
            ArrowColorKey = ArrowColorKey is "warm" or "white" or "soft" or "green"
                ? ArrowColorKey
                : Default.ArrowColorKey,
            ProgressColorKey = ProgressColorKey is "green" or "blue" or "pink" or "orange"
                ? ProgressColorKey
                : Default.ProgressColorKey,
            BorderWidth = Math.Clamp(BorderWidth, 0, 5),
            BorderColorKey = BorderColorKey is "white" or "referenceDark" or "warm" or "moss"
                ? BorderColorKey
                : Default.BorderColorKey,
            ScalePercent = Math.Clamp(ScalePercent, 70, 150)
        };
        return normalized == this ? this : normalized;
    }
}
