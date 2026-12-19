using System.IO;
using System.Threading;
using System.Windows.Input;
using NUnit.Framework;
using XXB.Desktop.Session;
using XXB.Windows.Storage;

[TestFixture]
[Apartment(ApartmentState.STA)]
public sealed class HouseFamilyTransferDefaultsTests
{
    private string root = null!;
    private PortableStore store = null!;

    [SetUp]
    public void SetUp()
    {
        root = Path.Combine(AppContext.BaseDirectory, $"transfer-defaults-{Guid.NewGuid():N}");
        store = new PortableStore(root);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }

    [Test]
    public void New_configuration_and_preview_select_pier_as_the_only_entry()
    {
        using var session = new WorkingSession(store);
        var preview = new PreviewSession();
        var expected = new HouseFamilyTransferEntry(HouseFamilyTransferEntry.LegacyDefaultId,
            HouseFamilyAutomationCatalog.PierDestination, string.Empty);

        Assert.That(session.HouseFamilyEntries, Is.EqualTo(new[] { expected }));
        Assert.That(session.SelectedHouseFamilyEntry, Is.EqualTo(expected));
        Assert.That(preview.HouseFamilyEntries, Is.EqualTo(new[] { expected }));
        Assert.That(preview.SelectedHouseFamilyEntry, Is.EqualTo(expected));
    }

    [Test]
    public void Saved_entries_keep_their_order_details_and_selection()
    {
        var first = HouseFamilyTransferEntry.Create(HouseFamilyAutomationCatalog.FamilyNames[0], "First");
        var second = HouseFamilyTransferEntry.Create(HouseFamilyAutomationCatalog.FamilyNames[1], "Second")
            with { Hotkey = new ModuleHotkey(Key.F6, ModifierKeys.None) };
        var entries = new[] { first, second };
        store.Write("config/settings.json", new
        {
            HouseFamilyEntries = entries,
            SelectedHouseFamilyEntryId = second.Id
        });

        using var session = new WorkingSession(store);
        Assert.That(session.HouseFamilyEntries, Is.EqualTo(entries));
        Assert.That(session.SelectedHouseFamilyEntry, Is.EqualTo(second));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Legacy_hotkey_keeps_its_original_target(bool hasSavedTarget)
    {
        var family = hasSavedTarget ? HouseFamilyAutomationCatalog.FamilyNames[1] : null;
        var hotkey = new ModuleHotkey(Key.F5, ModifierKeys.None);
        store.Write("config/settings.json", new { SelectedHouseFamily = family, HouseFamilyHotkey = hotkey });

        using var session = new WorkingSession(store);
        Assert.That(session.SelectedHouseFamilyEntry, Is.EqualTo(new HouseFamilyTransferEntry(
            HouseFamilyTransferEntry.LegacyDefaultId, family ?? HouseFamilyAutomationCatalog.DefaultFamily,
            string.Empty, hotkey)));
    }
}
