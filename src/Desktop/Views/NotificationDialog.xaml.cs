using System.Windows;
using XXB.Desktop.Controls;

namespace XXB.Desktop.Views;

internal partial class NotificationDialog : WorkbenchWindow
{
    internal NotificationDialog(string title, string message)
    {
        InitializeComponent();
        Title = title;
        MessageText.Text = message;
    }

    private void Dismiss(object sender, RoutedEventArgs e) => DialogResult = true;
}
