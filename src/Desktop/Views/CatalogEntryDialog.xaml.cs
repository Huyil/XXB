using System.Windows;
using System.Windows.Controls;
using XXB.Desktop.Controls;

namespace XXB.Desktop.Views;

public partial class CatalogEntryDialog : WorkbenchWindow
{
    private readonly (string Name, string Category)[] existingEntries;

    internal CatalogEntryDialog(
        string category,
        string[] categories,
        string[] qualities,
        (string Name, string Category)[] existingEntries)
    {
        InitializeComponent();
        CategoryInput.ItemsSource = categories;
        CategoryInput.Text = category;
        QualityInput.ItemsSource = qualities;
        QualityInput.Text = "未标注";
        this.existingEntries = existingEntries;
        Loaded += (_, _) =>
        {
            if (CategoryInput.Template.FindName("PART_EditableTextBox", CategoryInput) is TextBox editor)
                editor.Focus();
        };
    }

    internal string Category => CategoryInput.Text.Trim();
    internal string SpeciesName => NameInput.Text.Trim();
    internal string Quality => string.IsNullOrWhiteSpace(QualityInput.Text) ? "未标注" : QualityInput.Text.Trim();

    private void Confirm(object sender, RoutedEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(CategoryInput.Text))
        {
            ErrorText.Text = "请输入类别。";
            CategoryInput.Focus();
            return;
        }

        if (Category.Equals("未收录", StringComparison.Ordinal))
        {
            ErrorText.Text = "“未收录”是保留类别。";
            CategoryInput.Focus();
            return;
        }

        if (string.IsNullOrWhiteSpace(NameInput.Text))
        {
            ErrorText.Text = "请输入名称。";
            NameInput.Focus();
            return;
        }

        if (existingEntries.Any(entry => entry.Name == SpeciesName && entry.Category == Category))
        {
            ErrorText.Text = "该类别下已有同名条目。";
            NameInput.Focus();
            NameInput.SelectAll();
            return;
        }

        DialogResult = true;
    }
}
