using System.ComponentModel;
using System.Globalization;
using System.Security.Principal;

namespace LockService.Policies;

public sealed class WtsSessionNotifier(ServiceSettings settings, ILogger<WtsSessionNotifier> logger) : ISessionNotifier
{
    public void NotifyTargetSessions(AccountDetails target, IAccountManager accounts, int graceSeconds)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(accounts);

        var title = string.IsNullOrWhiteSpace(settings.GraceWarningTitle) ? "FocusLock" : settings.GraceWarningTitle;
        var template = string.IsNullOrWhiteSpace(settings.GraceWarningMessage)
            ? "This account will be locked in {0} seconds. Please save your work now."
            : settings.GraceWarningMessage;

        string message;
        try
        {
            message = string.Format(CultureInfo.CurrentCulture, template, graceSeconds);
        }
        catch (FormatException)
        {
            message = $"This account will be locked in {graceSeconds} seconds. Please save your work now.";
        }

        IReadOnlyList<AccountSession> sessions;
        try
        {
            sessions = accounts.GetInteractiveSessions();
        }
        catch (Exception exception) when (exception is EnforcementException or Win32Exception or UnauthorizedAccessException or IdentityNotMappedException or PlatformNotSupportedException)
        {
            logger.LogWarning(exception, "Could not enumerate sessions to send pre-lockout warning for {Target}", target.Username);
            return;
        }

        foreach (var session in sessions.Where(s => s.SessionId > 0 && s.AccountSid == target.Sid))
        {
            try
            {
                accounts.SendSessionWarning(session.SessionId, target.Sid, title, message, Math.Max(1, graceSeconds));
                logger.LogInformation("Sent {GraceSeconds}s pre-lockout warning to target {Target} session {SessionId}",
                    graceSeconds, target.Username, session.SessionId);
            }
            catch (Exception exception) when (exception is EnforcementException or Win32Exception or UnauthorizedAccessException or IdentityNotMappedException or PlatformNotSupportedException)
            {
                logger.LogWarning(exception, "Failed to send pre-lockout warning to target {Target} session {SessionId}",
                    target.Username, session.SessionId);
            }
        }
    }
}
