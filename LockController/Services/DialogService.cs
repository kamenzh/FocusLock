using System.Windows;
using Shared;

namespace LockController.Services;

public interface IDialogService
{
    bool ConfirmLock(LockStatus status, int minutes, bool immediate);
    bool ConfirmUnlock(string targetDisplay);
    bool ConfirmRevokeFamilyMember(string displayName, string role);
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

    public bool ConfirmRevokeFamilyMember(string displayName, string role)
    {
        var safeName = string.IsNullOrWhiteSpace(displayName) ? "this family member" : displayName.Trim();
        var safeRole = string.IsNullOrWhiteSpace(role) ? "Member" : role.Trim();
        var message =
            $"Revoke access for '{safeName}' ({safeRole})?\n\n" +
            "Revocation is permanent: their paired phone or device will immediately lose access to this PC, and a new family member entry must be created to re-pair.";

        var owner = ownerProvider();
        var result = owner is not null
            ? MessageBox.Show(owner, message, "Confirm Family Member Revocation", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            : MessageBox.Show(message, "Confirm Family Member Revocation", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);

        return result == MessageBoxResult.Yes;
    }
}
