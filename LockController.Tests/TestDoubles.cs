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

    public List<(int Minutes, bool Immediate)> LockCalls { get; } = [];
    public List<int> ExtendCalls { get; } = [];
    public int UnlockCallCount { get; private set; }
    public List<SchedulePolicyConfig> SavedSchedules { get; } = [];
    public List<DailyQuotaConfig> SavedQuotas { get; } = [];
    public List<int> GrantedBonusMinutes { get; } = [];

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
    public List<(LockStatus Status, int Minutes, bool Immediate)> LockPrompts { get; } = [];
    public List<string> UnlockPrompts { get; } = [];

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
