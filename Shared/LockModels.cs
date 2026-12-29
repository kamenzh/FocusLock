using System.Text.Json.Serialization;

namespace Shared;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LockRequest(int DurationMinutes, bool Immediate = false);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExtendLockRequest(int AdditionalMinutes);

public sealed record LockStatus(bool Locked, DateTimeOffset? LockUntilUtc, long RemainingSeconds, string MachineName)
{
    public bool EnforcementEnabled { get; init; }
    public bool DryRun { get; init; } = true;
    public bool TargetAccountConfigured { get; init; }
    public string? TargetUsername { get; init; }
    public bool RecoveryRequired { get; init; }
    public string? EnforcementMessage { get; init; }
    public string? RestrictionSource { get; init; }
    public bool GraceWarningActive { get; init; }
    public int GraceRemainingSeconds { get; init; }
    public int ConfiguredGraceSeconds { get; init; }
    public IReadOnlyList<string> ActiveRestrictions { get; init; } = [];
    public DailyQuotaSummary? DailyQuota { get; init; }
    public bool NamedPipeEnabled { get; init; }
    public bool LanEnabled { get; init; }
    public string? ServiceEnvironment { get; init; }
}

public sealed record ApiResult(bool Success, string Message);
