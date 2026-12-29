using System.Text.Json.Serialization;

namespace Shared;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SelfLockRequest(int DurationMinutes, string? Reason = null);

public sealed record TargetScheduleWindowDto(string Day, string StartTime, string EndTime);

public sealed record TargetStatsDto(
    int UsedMinutesToday,
    int RemainingMinutesToday,
    int DailyLimitMinutesToday,
    int BonusMinutesToday,
    double UsagePercentageToday,
    int SevenDayTotalMinutes,
    int SevenDayAverageMinutes,
    int UnderLimitStreakDays,
    int SelfLockCount,
    int TotalSelfLockMinutes,
    IReadOnlyList<DailyUsageDay> History);

public sealed record TargetDashboardDto(
    string MachineName,
    string? TargetUsername,
    bool Locked,
    DateTimeOffset? LockUntilUtc,
    long RemainingSeconds,
    bool GraceWarningActive,
    int GraceRemainingSeconds,
    bool SelfLockAllowed,
    int SelfLockMinMinutes,
    int SelfLockMaxMinutes,
    int SelfLockGraceSeconds,
    bool ScheduleEnabled,
    bool CurrentlyRestrictedBySchedule,
    DateTimeOffset? NextRestrictedWindowStartUtc,
    string? NextRestrictedWindowLabel,
    IReadOnlyList<TargetScheduleWindowDto> WeeklySchedule,
    DailyQuotaSummary DailyQuota,
    TargetStatsDto Stats,
    string? StatusMessage);

public sealed record TargetSelfLockResponse(
    bool Accepted,
    bool Locked,
    bool GraceWarningActive,
    int GraceRemainingSeconds,
    DateTimeOffset? LockUntilUtc,
    long RemainingSeconds,
    string Message);
