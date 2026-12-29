using System.Text.Json.Serialization;

namespace Shared;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ScheduleWindow(DayOfWeek Day, string StartTime, string EndTime);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SchedulePolicyConfig(
    bool Enabled,
    string TimeZoneId,
    IReadOnlyList<ScheduleWindow> RestrictedWindows)
{
    public static SchedulePolicyConfig Default => new(false, TimeZoneInfo.Local.Id, []);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DailyQuotaConfig(
    bool Enabled,
    int WeekdayLimitMinutes,
    int WeekendLimitMinutes,
    string TimeZoneId)
{
    public static DailyQuotaConfig Default => new(false, 120, 240, TimeZoneInfo.Local.Id);
}

public sealed record DailyUsageDay(string Date, int UsedMinutes, int LimitMinutes, int BonusMinutes);

public sealed record DailyQuotaSummary(
    bool Enabled,
    int UsedSecondsToday,
    int LimitMinutesToday,
    int BonusMinutesToday,
    int RemainingSecondsToday,
    bool QuotaExhausted);

public sealed record DailyQuotaStatus(
    DailyQuotaConfig Config,
    DailyQuotaSummary Today,
    IReadOnlyList<DailyUsageDay> History);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BonusTimeRequest(int Minutes);

public sealed record AuditEntryDto(
    DateTimeOffset TimestampUtc,
    string Event,
    string? ReasonCode,
    long? Sequence = null,
    string? PreviousHash = null,
    string? EntryHash = null);

public sealed record AuditLogResponse(
    bool ChainValid,
    int VerifiedEntries,
    int? BrokenAtIndex,
    IReadOnlyList<AuditEntryDto> Entries);
