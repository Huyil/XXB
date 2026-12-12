using System.Windows.Controls;
using System.Windows;
using XXB.Desktop.Session;
using XXB.Desktop.ViewModels;

namespace XXB.Desktop.Views;

public partial class AuxiliaryCalibrationView : ResourceDictionary
{
    public AuxiliaryCalibrationView() => InitializeComponent();

    private void RefreshModelChoices(object sender, EventArgs e)
    {
        if (sender is ComboBox { DataContext: WorkbenchViewModel workbench })
            workbench.RefreshModels(YoloModelKind.Keng);
    }
}
