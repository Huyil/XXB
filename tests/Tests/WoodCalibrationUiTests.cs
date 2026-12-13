using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using XXB.Desktop;
using XXB.Desktop.Controls;
using XXB.Desktop.Session;
using XXB.Desktop.ViewModels;

internal static partial class Program
{
    private static void TestWoodCalibrationPage()
    {
        var app = new App();
        app.InitializeComponent();
        var viewModel = new WorkbenchViewModel(new PreviewSession());
        var window = new MainWindow { DataContext = viewModel, Width = 1060, Height = 665 };
        app.MainWindow = window;
        window.Show();
        try
        {
            viewModel.Navigate.Execute("Wood");
            window.UpdateLayout();

            var page = FindVisual<ContentControl>(window,
                control => ReferenceEquals(control.Content, viewModel) && control.IsVisible)
                ?? throw new InvalidOperationException("砍树页面没有渲染。");
            var tabs = FindVisual<TabControl>(page, tabControl => tabControl.Items.Count == 2)
                ?? throw new InvalidOperationException("砍树分页没有渲染。");
            Check(Equals(((TabItem)tabs.Items[0]).Header, "砍树参数") &&
                Equals(((TabItem)tabs.Items[1]).Header, "辅助校准"),
                "砍树页面包含参数和辅助校准两个分页");
            Check(FindVisual<ButtonBase>(tabs, button => ReferenceEquals(button.Command, viewModel.Wood.Toggle)) is null,
                "砍树参数页不显示模块启停按钮");
            Check(FindVisual<Button>(page, button => button.Content is "暂停" or "继续") is null,
                "砍树参数页顶部不显示暂停按钮");
            Check(FindVisual<IntegerBox>(tabs, box =>
                    box.IsVisible && AutomationProperties.GetName(box) == "水平容差") is null,
                "砍树参数页不重复显示辅助校准参数");
            Check(FindVisual<IntegerBox>(tabs, box =>
                    box.IsVisible && AutomationProperties.GetName(box) == "最慢转速") is null,
                "砍树参数页不重复显示最慢转速");

            tabs.SetCurrentValue(Selector.SelectedIndexProperty, 1);
            window.UpdateLayout();
            Check(FindVisual<PitCalibrationCanvas>(tabs, canvas => canvas.IsVisible) is null,
                "辅助校准分页不显示预览画布");
            Check(FindVisual<IntegerBox>(tabs, box =>
                    box.IsVisible && AutomationProperties.GetName(box) == "坑（id0）") is not null,
                "坑位置信度复用钓鱼百分比字段模板");
            Check(FindVisual<IntegerBox>(tabs, box =>
                    box.IsVisible && AutomationProperties.GetName(box) == "水平容差") is not null,
                "水平容差已放入辅助校准页");
            Check(FindVisual<IntegerBox>(tabs, box =>
                    box.IsVisible && AutomationProperties.GetName(box) == "最大转速") is not null,
                "最大转速已放入辅助校准页");
            Check(FindVisual<IntegerBox>(tabs, box =>
                    box.IsVisible && AutomationProperties.GetName(box) == "最慢转速") is not null,
                "最慢转速已放入辅助校准页");
            Check(FindVisual<IntegerBox>(tabs, box =>
                    box.IsVisible && AutomationProperties.GetName(box) == "鼠标发送周期") is not null,
                "鼠标发送周期已放入辅助校准页");
            Check(FindVisual<IntegerBox>(tabs, box =>
                    box.IsVisible && AutomationProperties.GetName(box) == "中间区域上边界") is not null,
                "中间区域上边界已放入辅助校准页");
            Check(FindVisual<IntegerBox>(tabs, box =>
                    box.IsVisible && AutomationProperties.GetName(box) == "中间区域下边界") is not null,
                "中间区域下边界已放入辅助校准页");
            Check(FindVisual<ToggleSwitch>(tabs, toggle =>
                    toggle.IsVisible && toggle.Content is "土坑框") is null,
                "辅助校准分页不重复显示土坑框开关");
            Check(FindVisual<ToggleSwitch>(tabs, toggle =>
                    toggle.IsVisible && toggle.Content is "砍树校准线") is null,
                "辅助校准分页不重复显示砍树校准线开关");

            viewModel.Navigate.Execute("Run");
            viewModel.SelectedModule = viewModel.Wood;
            window.UpdateLayout();
            Check(FindVisual<ToggleSwitch>(window, toggle =>
                    toggle.IsVisible &&
                    AutomationProperties.GetAutomationId(toggle) == "WoodPitCalibrationSwitch") is { IsEnabled: true },
                "辅助校准启停改为运行详细页开关");

            viewModel.WoodFields[1].Value = 1;
            viewModel.Session.SetSafeMode(false);
            viewModel.Wood.PitCalibrationEnabled = true;
            viewModel.Wood.Toggle.Execute(null);
            Check(viewModel.Wood.IsRunning && viewModel.Wood.PitCalibrationEnabled &&
                viewModel.Session.PitCalibrationRunning,
                "辅助校准偏好随砍树模块启动");
            viewModel.Wood.Toggle.Execute(null);
            Check(!viewModel.Wood.IsRunning && viewModel.Wood.PitCalibrationEnabled,
                "砍树停止后保留辅助校准偏好");
        }
        finally
        {
            window.Close();
            app.Shutdown();
        }

        Console.WriteLine("PASS wood calibration page navigation and parameter placement");
    }
}
