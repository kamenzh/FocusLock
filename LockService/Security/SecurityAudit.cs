using System.Text.Json;

namespace LockService.Security;

public enum SecurityEvent { LockAccepted, UnlockAccepted, AuthenticationRejected, ReplayRejected, AccountDisabled, AccountEnabled, TimerExpired }
public interface ISecurityAudit { void Record(SecurityEvent kind, string? reasonCode = null); }
public sealed class NullSecurityAudit : ISecurityAudit { public void Record(SecurityEvent kind, string? reasonCode = null) { } }

public sealed class FileSecurityAudit(IClock clock, ServiceSettings settings, ILogger<FileSecurityAudit> logger) : ISecurityAudit
{
    private const long MaxFileBytes = 5 * 1024 * 1024;
    private const int AuthFailureBurstLimitPerSecond = 20;

    private readonly object gate = new();
    private readonly string directory = Path.Combine(settings.StateDirectory, "audit");
    private long currentWindowSecond = long.MinValue;
    private int authFailureWritesInWindow;
    private int suppressedAuthFailures;

    public void Record(SecurityEvent kind, string? reasonCode = null)
    {
        lock (gate)
        {
            try
            {
                var now = clock.UtcNow;
                var nowSecond = now.ToUnixTimeSeconds();
                var isAuthFailure = kind is SecurityEvent.AuthenticationRejected or SecurityEvent.ReplayRejected;

                if (nowSecond != currentWindowSecond)
                {
                    FlushSuppressedSummaryUnlocked(now);
                    currentWindowSecond = nowSecond;
                    authFailureWritesInWindow = 0;
                }

                if (isAuthFailure)
                {
                    if (authFailureWritesInWindow >= AuthFailureBurstLimitPerSecond)
                    {
                        suppressedAuthFailures++;
                        return;
                    }
                    authFailureWritesInWindow++;
                }
                else
                {
                    FlushSuppressedSummaryUnlocked(now);
                }

                var serialized = FormatEntry(now, kind, reasonCode);
                AppendWithRotation("security-audit.jsonl", "security-audit.previous.jsonl", serialized);

                if (IsStateChangingEvent(kind))
                {
                    AppendWithRotation("state-audit.jsonl", "state-audit.previous.jsonl", serialized);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Audit failure must never prevent an already-disabled account from being restored.
                logger.LogError("Security audit write failed ({ErrorType}); event {Event}. Check audit directory permissions", exception.GetType().Name, kind);
            }
        }
    }

    private void FlushSuppressedSummaryUnlocked(DateTimeOffset timestamp)
    {
        if (suppressedAuthFailures <= 0) return;
        var count = suppressedAuthFailures;
        suppressedAuthFailures = 0;
        var summary = FormatEntry(timestamp, SecurityEvent.AuthenticationRejected, $"Throttled:{count}");
        AppendWithRotation("security-audit.jsonl", "security-audit.previous.jsonl", summary);
    }

    private void AppendWithRotation(string fileName, string previousFileName, string line)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, fileName);
        if (File.Exists(path) && new FileInfo(path).Length >= MaxFileBytes)
            File.Move(path, Path.Combine(directory, previousFileName), overwrite: true);
        File.AppendAllText(path, line);
    }

    private static string FormatEntry(DateTimeOffset timestampUtc, SecurityEvent kind, string? reasonCode) =>
        JsonSerializer.Serialize(new { timestampUtc, @event = kind.ToString(), reasonCode }) + "\n";

    private static bool IsStateChangingEvent(SecurityEvent kind) =>
        kind is SecurityEvent.LockAccepted
            or SecurityEvent.UnlockAccepted
            or SecurityEvent.AccountDisabled
            or SecurityEvent.AccountEnabled
            or SecurityEvent.TimerExpired;
}
