using System.Windows;
using XXB.Desktop.Controls;

namespace XXB.Desktop.Views;

internal partial class ConfirmationDialog : WorkbenchWindow
{
    private ConfirmationDialog(
        Window? owner,
        string title,
        string message,
        string confirmText,
        bool destructive)
    {
        InitializeComponent();
        Title = title;
        MessageText.Text = message;
        ConfirmButton.Content = confirmText;
        if (destructive)
            ConfirmButton.Style = (Style)FindResource("DangerButton");

        if (owner is not null)
        {
            Owner = owner;
            Icon = owner.Icon;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        Loaded += (_, _) => CancelButton.Focus();
    }

    internal static bool Ask(
        Window? owner,
        string title,
        string message,
        string confirmText,
        bool destructive = false)
    {
        var dialog = new ConfirmationDialog(owner, title, message, confirmText, destructive);
        return dialog.ShowDialog() == true;
    }

    private void Cancel(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Confirm(object sender, RoutedEventArgs e) => DialogResult = true;
}
