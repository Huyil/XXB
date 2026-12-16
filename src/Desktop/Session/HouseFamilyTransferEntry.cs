using System.Text.Json.Serialization;

namespace XXB.Desktop.Session;

internal sealed record HouseFamilyTransferEntry(
    Guid Id,
    string Family,
    string Note,
    ModuleHotkey? Hotkey = null)
{
    public static Guid LegacyDefaultId { get; } = new("3b9f42ab-34ab-4b31-a6f3-7fa08b3c86f1");

    [JsonIgnore]
    public string DisplayLabel => string.IsNullOrWhiteSpace(Note) ? Family : $"{Family}（{Note}）";

    [JsonIgnore]
    public string TransferLabel =>
        string.IsNullOrWhiteSpace(Note) ? Family : $"{Note}/{Family}";

    [JsonIgnore]
    public string TransferLabelWithHotkey =>
        $"{TransferLabel}（{Hotkey?.ToString() ?? "未设置"}）";

    public static HouseFamilyTransferEntry Create(string family, string note = "") =>
        new(Guid.NewGuid(), family, note);
}
