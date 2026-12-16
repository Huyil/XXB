using System.Windows.Threading;
using XXB.Desktop.Session;

namespace XXB.Desktop.ViewModels;

internal sealed partial class WorkbenchViewModel
{
    private UiCommand? addHouseFamilyEntry;
    private UiCommand? deleteHouseFamilyEntry;
    private UiCommand? editHouseFamilyHotkey;
    private UiCommand? startHouseFamilyEntry;
    private readonly Dictionary<Guid, string> houseFamilyHotkeyErrors = [];

    public IReadOnlyList<string> HouseFamilyChoices => HouseFamilyAutomationCatalog.FamilyNames;
    public IReadOnlyList<HouseFamilyTransferEntry> HouseFamilyEntries => session.HouseFamilyEntries;
    public HouseFamilyTransferEntry? SelectedHouseFamilyEntry
    {
        get => session.SelectedHouseFamilyEntry;
        set => session.SelectHouseFamilyEntry(value?.Id);
    }
    public string SelectedHouseFamily
    {
        get => session.SelectedHouseFamily;
        set => session.SetSelectedHouseFamily(value);
    }
    public string HouseFamilyEntryNote
    {
        get => session.SelectedHouseFamilyEntry?.Note ?? string.Empty;
        set => session.SetSelectedHouseFamilyNote(value ?? string.Empty);
    }
    public bool CanSelectHouseFamily => session.CanSelectHouseFamily;
    public bool CanDeleteHouseFamilyEntry => session.CanDeleteHouseFamilyEntry;
    public bool CanStartHouseFamilyAutomation => session.CanStartHouseFamilyAutomation;
    public bool HouseFamilyOverlayEnabled
    {
        get => session.HouseFamilyOverlayEnabled;
        set => session.SetHouseFamilyOverlayEnabled(value);
    }
    public ModuleHotkey? HouseFamilyHotkey => session.HouseFamilyHotkey;
    public string HouseFamilyHotkeyLabel => session.HouseFamilyHotkey?.ToString() ?? "未设置";
    public string? HouseFamilyHotkeyError =>
        session.SelectedHouseFamilyEntry is { } entry &&
        houseFamilyHotkeyErrors.TryGetValue(entry.Id, out var error)
            ? error
            : null;
    public bool HouseFamilyAutomationRunning => session.HouseFamilyAutomationRunning;
    public string HouseFamilyAutomationStatus => session.HouseFamilyAutomationStatus;

    public event EventHandler? HouseFamilyHotkeyEditRequested;

    public UiCommand AddHouseFamilyEntry =>
        addHouseFamilyEntry ??= new UiCommand(_ => session.AddHouseFamilyEntry(), () => session.CanSelectHouseFamily);

    public UiCommand DeleteHouseFamilyEntry =>
        deleteHouseFamilyEntry ??= new UiCommand(
            _ => session.DeleteSelectedHouseFamilyEntry(),
            () => session.CanDeleteHouseFamilyEntry);

    public UiCommand EditHouseFamilyHotkey =>
        editHouseFamilyHotkey ??= new UiCommand(_ => HouseFamilyHotkeyEditRequested?.Invoke(this, EventArgs.Empty));

    public UiCommand StartHouseFamilyAutomationForEntry =>
        startHouseFamilyEntry ??= new UiCommand(QueueHouseFamilyEntryStart,
            () => session.CanStartHouseFamilyAutomation);

    internal void SetHouseFamilyHotkeyError(Guid entryId, string? error)
    {
        if (error is null)
        {
            if (!houseFamilyHotkeyErrors.Remove(entryId))
                return;
        }
        else
        {
            if (houseFamilyHotkeyErrors.TryGetValue(entryId, out var current) && current == error)
                return;
            houseFamilyHotkeyErrors[entryId] = error;
        }

        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(HouseFamilyHotkeyError)));
    }

    internal void SaveHouseFamilyHotkey(Guid entryId, ModuleHotkey hotkey)
    {
        session.SetHouseFamilyEntryHotkey(entryId, hotkey);
        SetHouseFamilyHotkeyError(entryId, null);
    }

    internal void ToggleHouseFamilyAutomation(Guid? entryId = null)
    {
        if (session.HouseFamilyAutomationRunning)
            session.StopHouseFamilyAutomation();
        else
            session.StartHouseFamilyAutomation(entryId ?? session.SelectedHouseFamilyEntry?.Id);
    }

    private void QueueHouseFamilyEntryStart(object? parameter)
    {
        if (parameter is not Guid entryId)
            return;

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (session.HouseFamilyEntries.Any(entry => entry.Id == entryId) &&
                session.CanStartHouseFamilyAutomation)
                session.StartHouseFamilyAutomation(entryId);
        };
        timer.Start();
    }

    private void RefreshHouseFamilyAutomationCommands()
    {
        addHouseFamilyEntry?.Requery();
        deleteHouseFamilyEntry?.Requery();
        startHouseFamilyEntry?.Requery();
    }
}
