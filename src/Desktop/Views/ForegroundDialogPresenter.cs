using System.Windows;

namespace XXB.Desktop.Views;

internal static class ForegroundDialogPresenter
{
    internal static bool? ShowModal(Window dialog, Window? owner = null)
    {
        if (owner is not null && !ReferenceEquals(owner, dialog))
        {
            if (owner.WindowState == WindowState.Minimized)
                owner.WindowState = WindowState.Normal;
            if (!owner.IsVisible)
                owner.Show();

            owner.Activate();
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        dialog.Topmost = true;
        return dialog.ShowDialog();
    }
}
