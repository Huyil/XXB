using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Threading;
using XXB.Desktop.Session;

namespace XXB.Desktop.ViewModels;

internal sealed partial class WorkbenchViewModel
{
    private readonly ObservableCollection<HouseFamilyTransferEntryRowViewModel> houseFamilyEntryRows = [];
    private UiCommand? addHouseFamilyEntry;
    private UiCommand? deleteHouseFamilyEntry;
    private UiCommand? editHouseFamilyHotkey;
    private UiCommand? startHouseFamilyEntry;

    public IReadOnlyList<string> HouseFamilyChoices => HouseFamilyAutomationCatalog.TransferTargetNames;
    public IReadOnlyList<HouseFamilyTransferEntry> HouseFamilyEntries => session.HouseFamilyEntries;
    public ObservableCollection<HouseFamilyTransferEntryRowViewModel> HouseFamilyEntryRows => houseFamilyEntryRows;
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
    public bool HouseFamilyAutomationRunning => session.HouseFamilyAutomationRunning;
    public string HouseFamilyAutomationStatus => session.HouseFamilyAutomationStatus;

    public event EventHandler<HouseFamilyHotkeyEditEventArgs>? HouseFamilyHotkeyEditRequested;

    public UiCommand AddHouseFamilyEntry =>
        addHouseFamilyEntry ??= new UiCommand(_ => session.AddHouseFamilyEntry(), () => session.CanSelectHouseFamily);

    public UiCommand DeleteHouseFamilyEntry =>
        deleteHouseFamilyEntry ??= new UiCommand(
            parameter =>
            {
                if (parameter is Guid entryId)
                    session.DeleteHouseFamilyEntry(entryId);
            },
            () => session.CanDeleteHouseFamilyEntry);

    public UiCommand EditHouseFamilyHotkey =>
        editHouseFamilyHotkey ??= new UiCommand(
            parameter =>
            {
                if (parameter is Guid entryId)
                    HouseFamilyHotkeyEditRequested?.Invoke(this, new HouseFamilyHotkeyEditEventArgs(entryId));
            },
            () => session.CanSelectHouseFamily);

    public UiCommand StartHouseFamilyAutomationForEntry =>
        startHouseFamilyEntry ??= new UiCommand(QueueHouseFamilyEntryStart,
            () => session.CanStartHouseFamilyAutomation);

    internal void SetHouseFamilyHotkeyError(Guid entryId, string? error)
    {
        houseFamilyEntryRows.FirstOrDefault(entry => entry.Id == entryId)?.SetHotkeyError(error);
    }

    internal void InitializeHouseFamilyEntryRows() => RefreshHouseFamilyEntryRows();

    internal void RefreshHouseFamilyEntryRows()
    {
        var entries = session.HouseFamilyEntries;
        for (var index = houseFamilyEntryRows.Count - 1; index >= 0; index--)
        {
            if (!entries.Any(entry => entry.Id == houseFamilyEntryRows[index].Id))
                houseFamilyEntryRows.RemoveAt(index);
        }

        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            var row = houseFamilyEntryRows.FirstOrDefault(candidate => candidate.Id == entry.Id);
            if (row is null)
            {
                row = new HouseFamilyTransferEntryRowViewModel(
                    entry,
                    SetHouseFamilyEntryFamily,
                    SetHouseFamilyEntryNote);
                houseFamilyEntryRows.Insert(index, row);
            }
            else
            {
                var currentIndex = houseFamilyEntryRows.IndexOf(row);
                if (currentIndex != index)
                    houseFamilyEntryRows.Move(currentIndex, index);
            }

            row.Refresh(entry, session.CanSelectHouseFamily, session.CanDeleteHouseFamilyEntry);
        }
    }

    internal void SetHouseFamilyEntryFamily(Guid entryId, string family) =>
        session.SetHouseFamilyEntryFamily(entryId, family);

    internal void SetHouseFamilyEntryNote(Guid entryId, string note) =>
        session.SetHouseFamilyEntryNote(entryId, note);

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

internal sealed class HouseFamilyHotkeyEditEventArgs(Guid entryId) : EventArgs
{
    public Guid EntryId { get; } = entryId;
}

internal sealed class HouseFamilyTransferEntryRowViewModel(
    HouseFamilyTransferEntry entry,
    Action<Guid, string> setFamily,
    Action<Guid, string> setNote) : INotifyPropertyChanged
{
    private string family = entry.Family;
    private string note = entry.Note;
    private ModuleHotkey? hotkey = entry.Hotkey;
    private bool canEdit;
    private bool canDelete;
    private string? hotkeyError;

    public event PropertyChangedEventHandler? PropertyChanged;
    public Guid Id { get; } = entry.Id;

    public string Family
    {
        get => family;
        set
        {
            if (!canEdit || family == value)
                return;
            family = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Family)));
            setFamily(Id, value);
        }
    }

    public string Note
    {
        get => note;
        set
        {
            if (!canEdit || note == value)
                return;
            note = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Note)));
            setNote(Id, value);
        }
    }

    public ModuleHotkey? Hotkey => hotkey;
    public string HotkeyLabel => hotkey?.ToString() ?? "设置";
    public bool CanEdit => canEdit;
    public bool CanDelete => canDelete;
    public string? HotkeyError => hotkeyError;

    internal void Refresh(HouseFamilyTransferEntry entry, bool allowEdit, bool allowDelete)
    {
        SetValue(ref family, entry.Family, nameof(Family));
        SetValue(ref note, entry.Note, nameof(Note));
        if (hotkey != entry.Hotkey)
        {
            hotkey = entry.Hotkey;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Hotkey)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HotkeyLabel)));
        }
        SetValue(ref canEdit, allowEdit, nameof(CanEdit));
        SetValue(ref canDelete, allowDelete, nameof(CanDelete));
    }

    internal void SetHotkeyError(string? error) =>
        SetValue(ref hotkeyError, error, nameof(HotkeyError));

    private void SetValue<T>(ref T field, T value, string propertyName)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
