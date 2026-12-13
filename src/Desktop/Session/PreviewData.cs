using XXB.Core.Abstractions;
using XXB.Core.Fishing;
using XXB.Windows.Inference;

namespace XXB.Desktop.Session;

[Flags]
internal enum PreviewMarker
{
    None = 0,
    Fish = 1 << 0, Float = 1 << 1, School = 1 << 2, Center = 1 << 3,
    FindRegion = 1 << 4, OcrRegion = 1 << 5, StaminaRegion = 1 << 6,
    BiteRegion = 1 << 7, ReelRegion = 1 << 8, Feet = 1 << 9,
    Ring = 1 << 10, Direction = 1 << 11, Points = 1 << 12, Mask = 1 << 13,
    TabRegion = 1 << 14,
    NewCatchDialogueRegion = 1 << 15,
    All = (1 << 16) - 1
}

internal sealed record PreviewPreferences(PreviewMarker Markers = PreviewMarker.None, bool PanelOpen = false,
    bool Topmost = true, double? Left = null, double? Top = null, double Width = 900, double Height = 590,
    bool PitBoxes = true, bool PitLine = true, bool PitMiddleRegion = true);

internal sealed record FishingPreviewFrame(CapturedFrame Frame, FishingDetections Detections, PatrolPreview? Patrol,
    WhiteLineSample? Direction, double? CoastHeading, int Radius, long Timestamp, WindowRegion? SearchRegion);
