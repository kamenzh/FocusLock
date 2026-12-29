using System.Windows;
using FocusLock.Companion.ViewModels;

namespace FocusLock.Companion;

public partial class SelfLockConfirmationWindow : Window
{
    public SelfLockConfirmationWindow(int durationMinutes, string? reason, int graceSeconds)
    {
        InitializeComponent();

        var durationFriendly = CompanionViewModel.FormatDurationCompact(durationMinutes);
        DurationSubtitleText.Text = $"{durationMinutes} minutes ({durationFriendly})";
        HeadlineText.Text = $"Lock your PC for {durationMinutes} minutes?";
        WarningBodyText.Text =
            "Once locked, you cannot unlock it yourself — wait for the timer to end or ask a family member to unlock it.";

        if (!string.IsNullOrWhiteSpace(reason))
        {
            ReasonBadge.Visibility = Visibility.Visible;
            ReasonText.Text = $"Reason: {reason.Trim()}";
        }

        if (graceSeconds > 0)
        {
            GraceHintBanner.Visibility = Visibility.Visible;
            GraceHintText.Text = $"You'll have {graceSeconds} seconds to save your open work before the lock begins.";
        }
    }

    private void Confirm_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
