using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using XXB.Desktop.Session;

namespace XXB.Desktop.Views;

internal partial class HouseFamilyTransferButtonsOverlayView : UserControl
{
    private readonly HouseFamilyTransferCardTransition transition;

    public HouseFamilyTransferButtonsOverlayView()
    {
        InitializeComponent();
        transition = new HouseFamilyTransferCardTransition(TransferCard, TransferContent, TransferTranslation);
    }

    internal void PlaceBesideDetails(Rect detailsBounds, RunningOverlayOptions options)
    {
        HouseFamilyTransferOverlayView.SetPlacement(TransferCard, detailsBounds, options);
        transition.UpdateScale(options.ScalePercent / 100d);
    }

    internal void SetMerged(bool merged, bool animate, RunningOverlayOptions options) =>
        transition.SetMerged(
            merged,
            animate && options.AnimateTransitions,
            options.OpacityPercent / 100d,
            options.ScalePercent / 100d);
}
