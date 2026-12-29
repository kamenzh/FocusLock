using System.Windows;

namespace FocusLock.Companion.Services;

public interface IDialogService
{
    bool ConfirmSelfLock(int durationMinutes, string? reason, int graceSeconds);
}

public sealed class WpfDialogService(Func<Window?> ownerProvider) : IDialogService
{
    public bool ConfirmSelfLock(int durationMinutes, string? reason, int graceSeconds)
    {
        var owner = ownerProvider();
        var dialog = new SelfLockConfirmationWindow(durationMinutes, reason, graceSeconds);
        if (owner is not null)
            dialog.Owner = owner;
        else
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;

        return dialog.ShowDialog() == true;
    }
}
