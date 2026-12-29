using System.Windows;
using Shared;

namespace LockController.Services;

public interface IDialogService
{
    bool ConfirmLock(LockStatus status, int minutes, bool immediate);
    bool ConfirmUnlock(string targetDisplay);
}

public sealed class WpfDialogService(Func<Window?> ownerProvider) : IDialogService
{
    public bool ConfirmLock(LockStatus status, int minutes, bool immediate)
    {
        var message = LockConfirmation.Create(status, minutes);
        if (immediate && status.ConfiguredGraceSeconds > 0)
            message += "\n\nImmediate lock selected: the grace warning period will be skipped.";

        var owner = ownerProvider();
        var result = owner is not null
            ? MessageBox.Show(owner, message, "Confirm FocusLock", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            : MessageBox.Show(message, "Confirm FocusLock", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);

        return result == MessageBoxResult.Yes;
    }

    public bool ConfirmUnlock(string targetDisplay)
    {
        var owner = ownerProvider();
        var dialog = new UnlockConfirmationWindow(targetDisplay);
        if (owner is not null)
            dialog.Owner = owner;
        return dialog.ShowDialog() == true;
    }
}
