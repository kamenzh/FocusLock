using FocusLock.Client;
using LockController.Services;
using Shared;

namespace LockController.Tests;

internal sealed class FakeTimeProvider(DateTimeOffset initialUtcNow) : TimeProvider
{
    private DateTimeOffset utcNow = initialUtcNow;

    public override DateTimeOffset GetUtcNow() => utcNow;

    public void Advance(TimeSpan delta) => utcNow = utcNow.Add(delta);

    public void SetUtcNow(DateTimeOffset value) => utcNow = value;
}

internal sealed class FakeFocusLockClient : IFocusLockClient
{
    public Func<CancellationToken, Task<LockStatus>> OnGetStatus { get; set; } = _ =>
        Task.FromResult(new LockStatus(false, null, 0, "WORKSTATION-1") { ServiceEnvironment = "Production" });

    public Func<int, bool, CancellationToken, Task<LockStatus>>? OnLock { get; set; }
    public Func<int, CancellationToken, Task<LockStatus>>? OnExtendLock { get; set; }
    public Func<CancellationToken, Task<LockStatus>>? OnUnlock { get; set; }
    public Func<CancellationToken, Task<SchedulePolicyConfig>>? OnGetSchedule { get; set; }
    public Func<SchedulePolicyConfig, CancellationToken, Task<SchedulePolicyConfig>>? OnSaveSchedule { get; set; }
    public Func<CancellationToken, Task<DailyQuotaStatus>>? OnGetQuota { get; set; }
    public Func<DailyQuotaConfig, CancellationToken, Task<DailyQuotaStatus>>? OnSaveQuota { get; set; }
    public Func<int, CancellationToken, Task<DailyQuotaStatus>>? OnGrantBonus { get; set; }
    public Func<CancellationToken, Task<AuditLogResponse>>? OnGetAudit { get; set; }
    public Func<CancellationToken, Task<FamilyMemberListResponse>>? OnGetFamilyMembers { get; set; }
    public Func<string, string, CancellationToken, Task<FamilyInviteResponse>>? OnCreateFamilyMember { get; set; }
    public Func<string, CancellationToken, Task<FamilyInviteResponse>>? OnReissueFamilyInvite { get; set; }
    public Func<string, CancellationToken, Task<ApiResult>>? OnRevokeFamilyMember { get; set; }

    public List<(int Minutes, bool Immediate)> LockCalls { get; } = [];
    public List<int> ExtendCalls { get; } = [];
    public int UnlockCallCount { get; private set; }
    public List<SchedulePolicyConfig> SavedSchedules { get; } = [];
    public List<DailyQuotaConfig> SavedQuotas { get; } = [];
    public List<int> GrantedBonusMinutes { get; } = [];
    public List<(string DisplayName, string Role)> CreatedFamilyMembers { get; } = [];
    public List<string> ReissuedFamilyMemberIds { get; } = [];
    public List<string> RevokedFamilyMemberIds { get; } = [];

    public Task<LockStatus> GetStatusAsync(CancellationToken ct = default) => OnGetStatus(ct);

    public Task<LockStatus> LockAsync(int minutes, CancellationToken ct = default) =>
        LockAsync(minutes, immediate: false, ct);

    public Task<LockStatus> LockAsync(int minutes, bool immediate, CancellationToken ct = default)
    {
        LockCalls.Add((minutes, immediate));
        return OnLock is not null
            ? OnLock(minutes, immediate, ct)
            : Task.FromResult(new LockStatus(true, DateTimeOffset.UtcNow.AddMinutes(minutes), minutes * 60L, "WORKSTATION-1"));
    }

    public Task<LockStatus> ExtendLockAsync(int additionalMinutes, CancellationToken ct = default)
    {
        ExtendCalls.Add(additionalMinutes);
        return OnExtendLock is not null
            ? OnExtendLock(additionalMinutes, ct)
            : Task.FromResult(new LockStatus(true, DateTimeOffset.UtcNow.AddMinutes(additionalMinutes + 30), (additionalMinutes + 30) * 60L, "WORKSTATION-1"));
    }

    public Task<LockStatus> UnlockAsync(CancellationToken ct = default)
    {
        UnlockCallCount++;
        return OnUnlock is not null
            ? OnUnlock(ct)
            : Task.FromResult(new LockStatus(false, null, 0, "WORKSTATION-1"));
    }

    public Task<SchedulePolicyConfig> GetScheduleAsync(CancellationToken ct = default) =>
        OnGetSchedule is not null
            ? OnGetSchedule(ct)
            : Task.FromResult(SchedulePolicyConfig.Default);

    public Task<SchedulePolicyConfig> SaveScheduleAsync(SchedulePolicyConfig config, CancellationToken ct = default)
    {
        SavedSchedules.Add(config);
        return OnSaveSchedule is not null
            ? OnSaveSchedule(config, ct)
            : Task.FromResult(config);
    }

    public Task<DailyQuotaStatus> GetQuotaAsync(CancellationToken ct = default) =>
        OnGetQuota is not null
            ? OnGetQuota(ct)
            : Task.FromResult(new DailyQuotaStatus(
                DailyQuotaConfig.Default,
                new DailyQuotaSummary(false, 0, 120, 0, 7200, false),
                []));

    public Task<DailyQuotaStatus> SaveQuotaAsync(DailyQuotaConfig config, CancellationToken ct = default)
    {
        SavedQuotas.Add(config);
        return OnSaveQuota is not null
            ? OnSaveQuota(config, ct)
            : Task.FromResult(new DailyQuotaStatus(
                config,
                new DailyQuotaSummary(config.Enabled, 0, config.WeekdayLimitMinutes, 0, config.WeekdayLimitMinutes * 60, false),
                []));
    }

    public Task<DailyQuotaStatus> GrantBonusAsync(int minutes, CancellationToken ct = default)
    {
        GrantedBonusMinutes.Add(minutes);
        return OnGrantBonus is not null
            ? OnGrantBonus(minutes, ct)
            : Task.FromResult(new DailyQuotaStatus(
                new DailyQuotaConfig(true, 120, 240, "UTC"),
                new DailyQuotaSummary(true, 3600, 120, minutes, (60 + minutes) * 60, false),
                []));
    }

    public Task<AuditLogResponse> GetAuditAsync(CancellationToken ct = default) =>
        OnGetAudit is not null
            ? OnGetAudit(ct)
            : Task.FromResult(new AuditLogResponse(true, 0, null, []));

    public Task<FamilyMemberListResponse> GetFamilyMembersAsync(CancellationToken ct = default) =>
        OnGetFamilyMembers is not null
            ? OnGetFamilyMembers(ct)
            : Task.FromResult(new FamilyMemberListResponse([], FamilyPortalEnabled: true, FamilyHttpsPort: 42833, SuggestedHost: "192.168.1.50"));

    public Task<FamilyInviteResponse> CreateFamilyMemberAsync(string displayName, string role, CancellationToken ct = default)
    {
        CreatedFamilyMembers.Add((displayName, role));
        if (OnCreateFamilyMember is not null)
            return OnCreateFamilyMember(displayName, role, ct);

        var now = DateTimeOffset.UtcNow;
        var member = new FamilyMemberDto(
            Id: $"mem-{CreatedFamilyMembers.Count}",
            DisplayName: displayName,
            Role: role,
            CreatedUtc: now,
            LastSeenUtc: null,
            Revoked: false,
            RevokedUtc: null);
        return Task.FromResult(new FamilyInviteResponse(
            member,
            PairingCode: "FL-ABCD-EFGH",
            ExpiresUtc: now.AddMinutes(5),
            PairPath: "/app?pair=FL-ABCD-EFGH"));
    }

    public Task<FamilyInviteResponse> ReissueFamilyInviteAsync(string memberId, CancellationToken ct = default)
    {
        ReissuedFamilyMemberIds.Add(memberId);
        if (OnReissueFamilyInvite is not null)
            return OnReissueFamilyInvite(memberId, ct);

        var now = DateTimeOffset.UtcNow;
        var member = new FamilyMemberDto(
            Id: memberId,
            DisplayName: "Member",
            Role: FamilyRoles.Parent,
            CreatedUtc: now.AddDays(-1),
            LastSeenUtc: now.AddMinutes(-10),
            Revoked: false,
            RevokedUtc: null);
        return Task.FromResult(new FamilyInviteResponse(
            member,
            PairingCode: "FL-9999-8888",
            ExpiresUtc: now.AddMinutes(5),
            PairPath: "/app?pair=FL-9999-8888"));
    }

    public Task<ApiResult> RevokeFamilyMemberAsync(string memberId, CancellationToken ct = default)
    {
        RevokedFamilyMemberIds.Add(memberId);
        return OnRevokeFamilyMember is not null
            ? OnRevokeFamilyMember(memberId, ct)
            : Task.FromResult(new ApiResult(true, "Member revoked."));
    }
}

internal sealed class FakeFocusLockClientSession(ControllerProfile profile, IFocusLockClient client) : IFocusLockClientSession
{
    private readonly TaskCompletionSource disposedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int disposed;

    public ControllerProfile Profile { get; } = profile;
    public IFocusLockClient Client { get; } = client;
    public bool Disposed => Volatile.Read(ref disposed) != 0;
    public Task DisposedTask => disposedTcs.Task;

    public void Dispose()
    {
        Interlocked.Exchange(ref disposed, 1);
        disposedTcs.TrySetResult();
    }
}

internal sealed class FakeFocusLockClientFactory(Func<ControllerProfile, IFocusLockClient> clientResolver) : IFocusLockClientFactory
{
    public List<FakeFocusLockClientSession> CreatedSessions { get; } = [];

    public IFocusLockClientSession CreateSession(ControllerProfile profile)
    {
        profile.Validate();
        var session = new FakeFocusLockClientSession(profile, clientResolver(profile));
        CreatedSessions.Add(session);
        return session;
    }
}

internal sealed class FakeDialogService : IDialogService
{
    public bool LockConfirmationResult { get; set; } = true;
    public bool UnlockConfirmationResult { get; set; } = true;
    public bool RevokeConfirmationResult { get; set; } = true;
    public List<(LockStatus Status, int Minutes, bool Immediate)> LockPrompts { get; } = [];
    public List<string> UnlockPrompts { get; } = [];
    public List<(string DisplayName, string Role)> RevokePrompts { get; } = [];

    public bool ConfirmLock(LockStatus status, int minutes, bool immediate)
    {
        LockPrompts.Add((status, minutes, immediate));
        return LockConfirmationResult;
    }

    public bool ConfirmUnlock(string targetDisplay)
    {
        UnlockPrompts.Add(targetDisplay);
        return UnlockConfirmationResult;
    }

    public bool ConfirmRevokeFamilyMember(string displayName, string role)
    {
        RevokePrompts.Add((displayName, role));
        return RevokeConfirmationResult;
    }
}

internal sealed class FakeThemeService : IThemeService
{
    public AppTheme CurrentTheme { get; private set; } = AppTheme.Dark;
    public int ApplyCount { get; private set; }
    public int ToggleCount { get; private set; }

    public void ApplyTheme(AppTheme theme)
    {
        CurrentTheme = theme;
        ApplyCount++;
    }

    public void ToggleTheme()
    {
        ToggleCount++;
        ApplyTheme(CurrentTheme == AppTheme.Dark ? AppTheme.Light : AppTheme.Dark);
    }
}
