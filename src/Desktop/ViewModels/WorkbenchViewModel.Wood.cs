using System.ComponentModel;
using XXB.Core.Woodcutting;

namespace XXB.Desktop.ViewModels;

internal sealed partial class WorkbenchViewModel
{
    private int woodTab;

    public ModuleRow Wood { get; }
    public bool CanEditWood => !Wood.IsRunning;
    public IReadOnlyList<WoodField> WoodFields { get; private set; } = [];
    public int WoodTab
    {
        get => woodTab;
        set
        {
            value = Math.Clamp(value, 0, 1);
            if (woodTab == value)
                return;
            woodTab = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(WoodTab)));
        }
    }

    private void InitializeWoodControls()
    {
        WoodFields =
        [
            Field("树场行数", 1, "", o => o.Rows, (o, v) => o with { Rows = v }),
            Field("每行树木数量", 1, "", o => o.Columns, (o, v) => o with { Columns = v }),
            Field("小循环 W 时长", 1, "ms", o => o.RisePulse, (o, v) => o with { RisePulse = v }),
            Field("换行 W 最长按住", WoodOptions.MinimumRowAdvance, "ms",
                o => o.EffectiveRowAdvance, (o, v) => o with { RowAdvance = v },
                maximum: WoodOptions.MaximumRowAdvance),
            Field("基线距离", 0, "px", o => o.BaselineDistance, (o, v) => o with { BaselineDistance = v }),
            Field("砍伐长按", 1, "ms", o => o.ChopHold, (o, v) => o with { ChopHold = v }),
            Field("换行前 D/A 移动时长", 1, "ms", o => o.RowShift, (o, v) => o with { RowShift = v }),
            Field("换行后首棵树 W 时长", 1, "ms",
                o => o.RowEntryPulse, (o, v) => o with { RowEntryPulse = v }),
            Field("边缘砖位横向偏移", 0, "px",
                o => o.PitSideDistance, (o, v) => o with { PitSideDistance = v }),
            Field("基线后 A/D 横移时长", 1, "ms",
                o => o.PitSideAlignHold, (o, v) => o with { PitSideAlignHold = v }),
            Field("启动鼠标下移", 0, "px",
                o => o.InitialMouseDown, (o, v) => o with { InitialMouseDown = v }),
            Field("启动鼠标回抬", 0, "px",
                o => o.InitialMouseLift, (o, v) => o with { InitialMouseLift = v }),
            Field("体力监测时间", WoodOptions.MinimumStaminaMonitorWindow, "ms",
                o => o.StaminaMonitorWindowMilliseconds,
                (o, v) => o with { StaminaMonitorWindowMilliseconds = v },
                maximum: WoodOptions.MaximumStaminaMonitorWindow),
            Field("小循环负向阈值", -WoodOptions.MaximumPitCenterTolerance, "px",
                o => o.PitCenterNegativeTolerance,
                (o, v) => o with { PitCenterNegativeTolerance = v }, maximum: 0),
            Field("小循环正向阈值", 0, "px",
                o => o.PitCenterPositiveTolerance,
                (o, v) => o with { PitCenterPositiveTolerance = v },
                maximum: WoodOptions.MaximumPitCenterTolerance),
            Field("按z后停止检测时间", 0, "ms",
                o => o.StaminaPostKeyDelayMilliseconds,
                (o, v) => o with { StaminaPostKeyDelayMilliseconds = v },
                maximum: WoodOptions.MaximumStaminaPostKeyDelay),
            Field("拾取 F 按住时长", WoodOptions.MinimumPickupHold, "ms",
                o => o.PickupHoldMilliseconds,
                (o, v) => o with { PickupHoldMilliseconds = v },
                maximum: WoodOptions.MaximumPickupHold)
        ];
    }

    /// <summary>拾取开关：识别到拾取提示后按参数时长按住 F。</summary>
    public bool WoodPickupEnabled
    {
        get => session.WoodOptions.PickupEnabled;
        set => session.SetWoodOptions(session.WoodOptions with { PickupEnabled = value });
    }

    private WoodField Field(string name, int minimum, string unit, Func<WoodOptions, int> read,
        Func<WoodOptions, int, WoodOptions> update, int maximum = int.MaxValue) =>
        new(name, minimum, maximum, unit, () => read(session.WoodOptions), value =>
            session.SetWoodOptions(update(session.WoodOptions, value)));
}

internal sealed class WoodField(string name, int minimum, int maximum, string unit, Func<int> read,
    Action<int> write)
{
    public string Name => name;
    public int Minimum => minimum;
    public int Maximum => maximum;
    public string Unit => unit;
    public string ActionKey => "";
    public string AccessibleName => Name;
    public string InputId => "";
    public string SliderId => "";
    public bool ShowSlider => false;
    public string? InputError => null;
    public bool HasInputError => false;
    public int Value { get => read(); set => write(value); }
}
