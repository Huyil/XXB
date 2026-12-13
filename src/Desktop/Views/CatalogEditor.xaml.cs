using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using XXB.Core.CreatureOcr;
using XXB.Desktop.Controls;
using XXB.Desktop.Session;

namespace XXB.Desktop.Views;

public partial class CatalogEditor : WorkbenchWindow
{
    private readonly IWorkbenchSession session;
    private readonly ObservableCollection<Row> draft;
    private readonly ListCollectionView catalogView;
    private string? selectedCategory;
    private bool updatingCategories;
    private int categoryCount;

    internal CatalogEditor(IWorkbenchSession session)
    {
        InitializeComponent();
        this.session = session;
        draft = new(session.GetCatalog().Select(entry => new Row(entry.Id, entry.Name, entry.Habitat, entry.Quality)));
        catalogView = new ListCollectionView(draft);
        catalogView.Filter = Matches;
        Entries.ItemsSource = catalogView;
        RefreshCatalog();
        Entries.SelectedItem = draft.FirstOrDefault();
    }

    private void Add(object sender, RoutedEventArgs args)
    {
        if (!CommitEdit())
            return;
        var category = selectedCategory ?? "";
        var existing = draft.Select(row => (row.Name.Trim(), row.Habitat.Trim())).ToArray();
        var categories = existing.Select(entry => entry.Item2).Where(value => value.Length > 0)
            .Distinct(StringComparer.Ordinal).ToArray();
        var qualities = draft.Select(row => row.Quality.Trim()).Where(value => value.Length > 0)
            .Distinct(StringComparer.Ordinal).ToArray();
        var dialog = new CatalogEntryDialog(category, categories, qualities, existing) { Owner = this };
        if (!ShowCatalogDialog(dialog))
            return;

        ErrorText.Text = "";
        var row = new Row(Guid.NewGuid().ToString("N"), dialog.SpeciesName, dialog.Category, dialog.Quality);
        selectedCategory = row.Habitat;
        draft.Insert(0, row);
        SearchInput.Clear();
        RefreshCatalog();
        Entries.SelectedItem = row;
        Entries.ScrollIntoView(row);
        Entries.Focus();
    }

    private void Remove(object sender, RoutedEventArgs args)
    {
        if (!CommitEdit() || Entries.SelectedItem is not Row row || !Matches(row))
            return;

        if (!ShowCatalogDialog(new CatalogDeleteDialog(row.Name.Trim()) { Owner = this }))
            return;

        draft.Remove(row);
        ErrorText.Text = "";
        RefreshCatalog();
    }

    private bool ShowCatalogDialog(Window dialog)
    {
        Tag = "DialogOpen";
        try
        {
            return dialog.ShowDialog() == true;
        }
        finally
        {
            Tag = null;
        }
    }

    private bool Matches(object item)
    {
        if (item is not Row row)
            return false;
        var query = SearchInput.Text.Trim();
        return (selectedCategory is null || row.Habitat.Trim() == selectedCategory) &&
               (query.Length == 0 ||
                $"{row.Name.Trim()} {row.Habitat.Trim()} {row.Quality.Trim()}"
                    .Contains(query, StringComparison.CurrentCultureIgnoreCase));
    }

    private void SearchChanged(object sender, TextChangedEventArgs args)
    {
        if (catalogView is not null && CommitEdit())
            RefreshVisibleRows();
    }

    private void CategoryChanged(object sender, SelectionChangedEventArgs args)
    {
        if (updatingCategories || Categories.SelectedItem is not CategoryOption option || !CommitEdit())
            return;

        selectedCategory = option.IsAll ? null : option.Name;
        RefreshVisibleRows();
    }

    private void EntrySelectionChanged(object sender, SelectionChangedEventArgs args) =>
        DeleteButton.IsEnabled = Entries.SelectedItem is Row;

    private void RowEditEnding(object? sender, DataGridRowEditEndingEventArgs args) =>
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(RefreshCatalog));

    private void RefreshCatalog()
    {
        if (catalogView.IsEditingItem)
            return;

        var totals = draft.Select(row => row.Habitat.Trim()).Where(category => category.Length > 0)
            .GroupBy(category => category, StringComparer.Ordinal)
            .Select(group => new CategoryOption(group.Key, group.Count())).ToArray();
        categoryCount = totals.Length;
        var selectedIndex = Array.FindIndex(totals, item => item.Name == selectedCategory) + 1;
        if (selectedIndex == 0)
            selectedCategory = null;

        CategoryOption[] options = [new("全部", draft.Count, true), .. totals];
        if (!Categories.Items.Cast<CategoryOption>().SequenceEqual(options))
        {
            updatingCategories = true;
            try
            {
                Categories.ItemsSource = options;
                Categories.SelectedIndex = selectedIndex;
            }
            finally
            {
                updatingCategories = false;
            }
        }
        else if (Categories.SelectedIndex != selectedIndex)
        {
            Categories.SelectedIndex = selectedIndex;
        }
        RefreshVisibleRows();
    }

    private void RefreshVisibleRows()
    {
        catalogView.Refresh();
        if (Entries.SelectedItem is Row selected && !catalogView.Contains(selected))
            Entries.SelectedItem = null;
        DeleteButton.IsEnabled = Entries.SelectedItem is Row;
        EmptyText.Visibility = catalogView.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        CountText.Text = selectedCategory is not null || SearchInput.Text.Trim().Length > 0
            ? $"匹配 {catalogView.Count} 条 / 共 {draft.Count} 条"
            : $"{draft.Count} 条 · {categoryCount} 个类别";
    }

    private void Save(object sender, RoutedEventArgs args)
    {
        if (!CommitEdit())
            return;
        try
        {
            session.SaveCatalog(draft.Select(row =>
                new CatalogEntry(row.Id, row.Name, row.Habitat, row.Quality)).ToArray());
            DialogResult = true;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            ErrorText.Text = error.Message;
        }
    }

    private bool CommitEdit() => !catalogView.IsEditingItem ||
        (Entries.CommitEdit(DataGridEditingUnit.Cell, true) && Entries.CommitEdit(DataGridEditingUnit.Row, true));

    private sealed class Row(string id, string name, string habitat, string quality)
    {
        public string Id { get; } = id;
        public string Name { get; set; } = name;
        public string Habitat { get; set; } = habitat;
        public string Quality { get; set; } = quality;
    }

    private sealed record CategoryOption(string Name, int Count, bool IsAll = false);
}
