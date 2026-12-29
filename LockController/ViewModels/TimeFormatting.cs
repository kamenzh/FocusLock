using Shared;

namespace LockController.ViewModels;

public static class TimeFormatting
{
    public static string FormatCountdown(TimeSpan remaining)
    {
        if (remaining < TimeSpan.Zero)
            remaining = TimeSpan.Zero;

        var totalSeconds = (long)Math.Floor(remaining.TotalSeconds);
        var normalized = TimeSpan.FromSeconds(totalSeconds);

        return normalized.Days >= 1
            ? $"{normalized.Days:00}:{normalized.Hours:00}:{normalized.Minutes:00}:{normalized.Seconds:00}"
            : $"{normalized.Hours:00}:{normalized.Minutes:00}:{normalized.Seconds:00}";
    }

    public static string FormatCountdownCompact(TimeSpan remaining)
    {
        if (remaining < TimeSpan.Zero)
            remaining = TimeSpan.Zero;

        var totalSeconds = (long)Math.Floor(remaining.TotalSeconds);
        var normalized = TimeSpan.FromSeconds(totalSeconds);

        if (normalized.Days >= 1)
            return $"{normalized.Days}d {normalized.Hours:00}:{normalized.Minutes:00}";
        if (normalized.Hours >= 1)
            return $"{normalized.Hours:00}:{normalized.Minutes:00}:{normalized.Seconds:00}";
        return $"{normalized.Minutes:00}:{normalized.Seconds:00}";
    }

    public static string FormatMinutesCompact(int minutes)
    {
        if (minutes <= 0) return "0m";
        var hours = minutes / 60;
        var mins = minutes % 60;
        if (hours > 0 && mins > 0) return $"{hours}h {mins}m";
        if (hours > 0) return $"{hours}h";
        return $"{mins}m";
    }

    public static string FormatUnlockTarget(LockStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        return status.EnforcementEnabled && !string.IsNullOrWhiteSpace(status.TargetUsername)
            ? status.TargetUsername
            : "the active FocusLock timer";
    }
}
