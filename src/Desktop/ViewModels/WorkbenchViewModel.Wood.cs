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
            Field("每行树木数量", 0, "", o => o.Columns, (o, v) => o with { Columns = v }),
            Field("伐木间隔", 1, "ms", o => o.ChopInterval, (o, v) => o with { ChopInterval = v }),
            Field("拾取等待", 0, "ms", o => o.PickupDelay, (o, v) => o with { PickupDelay = v }),
            Field("拾取按住时长", 0, "ms", o => o.PickupHold, (o, v) => o with { PickupHold = v }),
            Field("转向等待", 0, "ms", o => o.TurnDelay, (o, v) => o with { TurnDelay = v }),
            Field("同行移动", 1, "ms", o => o.Horizontal, (o, v) => o with { Horizontal = v }),
            Field("换行移动", 1, "ms", o => o.Vertical, (o, v) => o with { Vertical = v }),
            Field("行末移动", 1, "ms", o => o.AfterBoundary, (o, v) => o with { AfterBoundary = v })
        ];
    }

    private WoodField Field(string name, int minimum, string unit, Func<WoodOptions, int> read,
        Func<WoodOptions, int, WoodOptions> update) =>
        new(name, minimum, unit, () => read(session.WoodOptions), value =>
            session.SetWoodOptions(update(session.WoodOptions, value)));
}

internal sealed class WoodField(string name, int minimum, string unit, Func<int> read, Action<int> write)
{
    public string Name => name;
    public int Minimum => minimum;
    public int Maximum => 2_147_483_647;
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
