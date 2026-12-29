using System.ComponentModel;
using System.Security.Principal;
using LockService.Policies;
using LockService.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Shared;

namespace LockService;

// One gate orders persistence, OS changes, HTTP requests, policy reconciliation, and expiration.
public sealed class LockManager : IDisposable
{
    public const int MaxTotalRemainingMinutes = 1440;
    private static readonly IReadOnlyList<string>[] CachedRestrictionLists = BuildRestrictionCache();

    private readonly IClock clock;
    private readonly ILockStateStore store;
    private readonly AccountEnforcementSettings settings;
    private readonly IAccountManager? accounts;
    private readonly ILogger<LockManager> logger;
    private readonly ISecurityAudit audit;
    private readonly IRestrictionPolicy policy;
    private readonly UsageTracker usage;
    private readonly bool ownsUsage;
    private readonly ISessionNotifier notifier;
    private readonly int gracePeriodSeconds;
    private readonly bool namedPipeEnabled;
    private readonly bool lanEnabled;
    private readonly string? serviceEnvironment;
    private readonly SemaphoreSlim gate = new(1, 1);

    private LockState state = LockState.Unlocked;
    private bool recoveryRequired;
    private string? enforcementMessage;
    private DateTimeOffset? graceDeadlineUtc;
    private int? pendingManualLockMinutes;
    private DateTimeOffset? lastReconcileUtc;

    public LockManager(
        IClock clock,
        ILockStateStore store,
        AccountEnforcementSettings? settings = null,
        IAccountManager? accounts = null,
        ILogger<LockManager>? logger = null,
        ISecurityAudit? audit = null,
        IRestrictionPolicy? policy = null,
        UsageTracker? usage = null,
        ISessionNotifier? notifier = null,
        int gracePeriodSeconds = 0,
        bool namedPipeEnabled = false,
        bool lanEnabled = false,
        string? serviceEnvironment = null)
    {
        this.clock = clock;
        this.store = store;
        this.settings = settings ?? new();
        this.accounts = accounts;
        this.logger = logger ?? NullLogger<LockManager>.Instance;
        this.audit = audit ?? new NullSecurityAudit();
        this.ownsUsage = usage is null;
        this.usage = usage ?? new UsageTracker();
        this.policy = policy ?? new CompositeRestrictionPolicy(
            new ManualLockPolicy(),
            () => this.usage.ScheduleConfig,
            this.usage.GetSummary,
            () => this.usage.QuotaConfig.TimeZoneId);
        this.notifier = notifier ?? new NullSessionNotifier();
        this.gracePeriodSeconds = Math.Max(0, gracePeriodSeconds);
        this.namedPipeEnabled = namedPipeEnabled;
        this.lanEnabled = lanEnabled;
        this.serviceEnvironment = serviceEnvironment;
        this.lastReconcileUtc = clock.UtcNow;
    }

    private bool RealEnforcement => settings.Enabled && !settings.DryRun;
    private bool HasAccountObligation => state.AccountDisabledByFocusLock || state.DisablePending;
    private bool IsExpiredSimulatedTimer(DateTimeOffset now) =>
        state.Locked &&
        state.SchemaVersion == 2 &&
        state.SimulatedEnforcement &&
        state.LockUntilUtc is { } until &&
        until <= now &&
        (until > DateTimeOffset.UnixEpoch || RealEnforcement);

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            await usage.InitializeAsync(cancellationToken);
            lastReconcileUtc = clock.UtcNow;
            state = await store.LoadAsync(cancellationToken);
            if (state.IsCorrupt || state.RecoveryRequired)
            {
                await RequireRecoveryAsync("State is corrupt or marked for recovery; account operations are blocked.");
                return;
            }
            if (state.SchemaVersion == 2)
            {
                try
                {
                    var target = ValidatePersistedTarget();
                    if (state.DisablePending)
                    {
                        await RequireRecoveryAsync("A disable attempt was interrupted before success was recorded. Ownership is uncertain.");
                        return;
                    }
                    if (HasAccountObligation && !RealEnforcement)
                    {
                        await RequireRecoveryAsync("An enforced lock exists, but enforcement is disabled or DryRun is on. No account changes were made.");
                        return;
                    }
                    if (EvaluatePolicy(state, clock.UtcNow).Effective.Restricted && state.AccountDisabledByFocusLock)
                    {
                        if (target.Enabled)
                        {
                            await SaveAsync(state with { DisablePending = true, AccountDisabledByFocusLock = false });
                            await DisableAndRecordAsync(preserveOnFailure: true);
                        }
                        try { await LogOffTargetSessionsAsync(); }
                        catch (EnforcementException) { /* Keep the expiration recovery path active. */ }
                    }
                    else if (EvaluatePolicy(state, clock.UtcNow).Effective.Restricted && state.SimulatedEnforcement && !IsExpiredSimulatedTimer(clock.UtcNow))
                    {
                        // A dry-run timer can never become a real lock just because configuration changed.
                        enforcementMessage = "Restored a simulated lock; no account changes will be made for this timer.";
                        if (settings.Enabled && settings.DryRun) LogDryRun(target);
                    }
                }
                catch (Exception exception) when (IsAccountFailure(exception))
                {
                    if (!recoveryRequired)
                        await RequireRecoveryAsync("Startup enforcement could not be safely completed.", exception);
                    return;
                }
            }
            await ExpireCoreAsync();
        }
        finally { gate.Release(); }
    }

    public Task<LockStatus> LockAsync(int minutes, CancellationToken cancellationToken = default) =>
        LockAsync(minutes, immediate: false, cancellationToken);

    public async Task<LockStatus> LockAsync(int minutes, bool immediate, CancellationToken cancellationToken = default)
    {
        if (minutes is < 1 or > 720)
            throw new ArgumentOutOfRangeException(nameof(minutes), "Duration must be between 1 and 720 minutes.");
        await gate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (state.Locked && (!EvaluatePolicy(state, clock.UtcNow).Effective.Restricted || IsExpiredSimulatedTimer(clock.UtcNow)) && !(recoveryRequired && state.SchemaVersion == 2))
                await ExpireCoreAsync();
            if (settings.Enabled && recoveryRequired)
                throw new EnforcementException("Administrator recovery is required before another enforced lock.");
            if (HasAccountObligation)
                throw new EnforcementException("An enforced lock already exists. Wait for expiration or use administrator recovery.");
            if (!settings.Enabled)
            {
                // Preserve Phase 1 simulation, including corrupt-file replacement, but retain a durable
                // recovery marker so later enabling enforcement cannot hide a corrupt-state incident.
                await SaveAsync(new LockState(1, true, clock.UtcNow.AddMinutes(minutes))
                    { RecoveryRequired = recoveryRequired });
                ClearGrace();
                audit.Record(SecurityEvent.LockAccepted, "TimerOnly");
                return Status();
            }

            var target = ValidateTarget(requireEnabled: true);
            if (settings.DryRun)
            {
                LogDryRun(target); // Validate session access before accepting the simulation.
                var simulated = new LockState(2, true, clock.UtcNow.AddMinutes(minutes))
                {
                    TargetUsername = target.Username,
                    TargetSid = target.Sid,
                    SimulatedEnforcement = true
                };
                await SaveAsync(simulated);
                ClearGrace();
                audit.Record(SecurityEvent.LockAccepted, "DryRun");
                return Status();
            }

            var effectiveMinutes = pendingManualLockMinutes is int existingPending
                ? Math.Max(existingPending, minutes)
                : minutes;

            if (gracePeriodSeconds > 0 && !immediate && HasActiveTargetSession(target))
            {
                if (graceDeadlineUtc is null)
                {
                    graceDeadlineUtc = clock.UtcNow.AddSeconds(gracePeriodSeconds);
                    pendingManualLockMinutes = effectiveMinutes;
                    NotifyGrace(target, gracePeriodSeconds);
                    return Status();
                }

                var remainingSeconds = (int)Math.Ceiling((graceDeadlineUtc.Value - clock.UtcNow).TotalSeconds);
                if (remainingSeconds > 0)
                {
                    pendingManualLockMinutes = effectiveMinutes;
                    return Status();
                }
            }

            var next = new LockState(2, true, clock.UtcNow.AddMinutes(effectiveMinutes))
            {
                TargetUsername = target.Username,
                TargetSid = target.Sid,
                DisablePending = true
            };
            // Once intent is durable, finish the transaction even if the HTTP client disconnects.
            await SaveAsync(next);
            ClearGrace();
            await DisableAndRecordAsync();
            audit.Record(SecurityEvent.LockAccepted, "Enforced");
            await LogOffTargetSessionsAsync();
            return Status();
        }
        catch (Exception exception) when (IsAccountFailure(exception))
        {
            logger.LogError(exception, "Lock enforcement failed for configured target {Target}", settings.TargetUsername);
            if (exception is EnforcementException) throw;
            throw new EnforcementException("Account validation or enforcement failed. Check the service log.", exception);
        }
        finally { gate.Release(); }
    }

    public async Task<LockStatus> ExtendLockAsync(int additionalMinutes, CancellationToken cancellationToken = default)
    {
        if (additionalMinutes is < 1 or > 720)
            throw new ArgumentOutOfRangeException(nameof(additionalMinutes), "Additional duration must be between 1 and 720 minutes.");
        await gate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (state.Locked && (!EvaluatePolicy(state, clock.UtcNow).Effective.Restricted || IsExpiredSimulatedTimer(clock.UtcNow)) && !(recoveryRequired && state.SchemaVersion == 2))
                await ExpireCoreAsync();
            if (recoveryRequired || state.IsCorrupt || state.RecoveryRequired || state.DisablePending)
                throw new EnforcementException("Administrator recovery is required before extending a lock.");
            if (!state.Locked || state.LockUntilUtc is null)
                throw new EnforcementException("Cannot extend lock because no lock is currently active.");

            var now = clock.UtcNow;
            var currentDeadline = state.LockUntilUtc.Value > now ? state.LockUntilUtc.Value : now;
            var newDeadline = currentDeadline.AddMinutes(additionalMinutes);
            if (newDeadline - now > TimeSpan.FromMinutes(MaxTotalRemainingMinutes))
                throw new EnforcementException($"Extending this lock would exceed the maximum remaining duration of {MaxTotalRemainingMinutes} minutes (24 hours).");

            await SaveAsync(state with { LockUntilUtc = newDeadline });
            audit.Record(SecurityEvent.LockAccepted, "Extended");
            return Status();
        }
        finally { gate.Release(); }
    }

    public async Task ReconcileAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            await ReconcileCoreAsync(trackUsage: true, cancellationToken);
        }
        finally { gate.Release(); }
    }

    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            await usage.FlushAsync(cancellationToken);
        }
        finally { gate.Release(); }
    }

    public SchedulePolicyConfig GetSchedule() => usage.ScheduleConfig;

    public DailyQuotaStatus GetQuotaStatus() => usage.GetStatus(clock.UtcNow);

    public async Task<SchedulePolicyConfig> UpdateScheduleAsync(SchedulePolicyConfig config, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var saved = await usage.UpdateScheduleAsync(config, cancellationToken);
            await ReconcileCoreAsync(trackUsage: false, cancellationToken);
            return saved;
        }
        finally { gate.Release(); }
    }

    public async Task<DailyQuotaStatus> UpdateQuotaAsync(DailyQuotaConfig config, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            await usage.UpdateQuotaAsync(config, cancellationToken);
            await ReconcileCoreAsync(trackUsage: false, cancellationToken);
            return usage.GetStatus(clock.UtcNow);
        }
        finally { gate.Release(); }
    }

    public async Task<DailyQuotaStatus> GrantBonusAsync(int minutes, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            await usage.GrantBonusAsync(minutes, clock.UtcNow, cancellationToken);
            await ReconcileCoreAsync(trackUsage: false, cancellationToken);
            return usage.GetStatus(clock.UtcNow);
        }
        finally { gate.Release(); }
    }

    private async Task ReconcileCoreAsync(bool trackUsage, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;

        if (trackUsage)
        {
            var elapsed = lastReconcileUtc is { } prev ? now - prev : TimeSpan.Zero;
            lastReconcileUtc = now;
            if (usage.QuotaEnabled)
            {
                var hasActiveSession = false;
                if (!state.Locked && !HasAccountObligation && elapsed > TimeSpan.Zero)
                {
                    hasActiveSession = TryDetectActiveTargetSession();
                }
                await usage.RecordActiveTickAsync(now, elapsed, hasActiveSession, cancellationToken);
            }
        }

        if (IsExpiredSimulatedTimer(now) && !(recoveryRequired && state.SchemaVersion == 2))
        {
            await ExpireCoreAsync();
        }

        if (graceDeadlineUtc is { } deadline)
        {
            if (now >= deadline)
            {
                if (pendingManualLockMinutes is int mins)
                {
                    if (!state.Locked && !recoveryRequired && !HasAccountObligation && RealEnforcement)
                    {
                        await EnforceGraceExpiredManualLockAsync(mins);
                    }
                    else
                    {
                        ClearGrace();
                    }
                }
                else if (!state.Locked && !recoveryRequired && !HasAccountObligation &&
                    EvaluatePolicy(state, now).Effective.Restricted)
                {
                    await EngagePolicyLockSafeAsync(skipGrace: true);
                }
                else
                {
                    ClearGrace();
                }
            }
            else if (pendingManualLockMinutes is null && !EvaluatePolicy(LockState.Unlocked, now).Effective.Restricted)
            {
                ClearGrace();
            }
        }

        var (decision, _) = EvaluatePolicy(state, now);

        if (decision.Restricted && !state.Locked && !recoveryRequired && !HasAccountObligation && !graceDeadlineUtc.HasValue)
        {
            await EngagePolicyLockSafeAsync(skipGrace: false);
        }
        else if (!decision.Restricted && state.Locked && !(recoveryRequired && state.SchemaVersion == 2))
        {
            await ExpireCoreAsync();
        }
    }

    private bool TryDetectActiveTargetSession()
    {
        if (accounts is null || !AccountSafety.IsLocalUsername(settings.TargetUsername))
            return false;
        try
        {
            var target = accounts.GetTargetAccount();
            if (target is null || !target.Enabled ||
                !string.Equals(target.Username, settings.TargetUsername, StringComparison.OrdinalIgnoreCase) ||
                !target.IsLocal || target.IsAdministrator || target.IsBuiltIn || target.IsServiceIdentity)
            {
                return false;
            }
            return HasActiveScreenSession(target);
        }
        catch (Exception ex) when (IsAccountFailure(ex))
        {
            logger.LogWarning(ex, "Unable to inspect target sessions for daily quota tracking");
            return false;
        }
    }

    private async Task EnforceGraceExpiredManualLockAsync(int minutes)
    {
        AccountDetails target;
        try
        {
            target = ValidateTarget(requireEnabled: true);
        }
        catch (Exception exception) when (IsAccountFailure(exception))
        {
            ClearGrace();
            logger.LogError(exception, "Grace-expired manual lock enforcement failed for configured target {Target}", settings.TargetUsername);
            return;
        }

        var next = new LockState(2, true, clock.UtcNow.AddMinutes(minutes))
        {
            TargetUsername = target.Username,
            TargetSid = target.Sid,
            DisablePending = true
        };
        // Persist disable intent before clearing grace so transient storage failures retry on the next reconcile.
        await SaveAsync(next);
        ClearGrace();

        try
        {
            await DisableAndRecordAsync();
            audit.Record(SecurityEvent.LockAccepted, "Enforced");
            await LogOffTargetSessionsAsync();
        }
        catch (Exception exception) when (IsAccountFailure(exception))
        {
            logger.LogError(exception, "Grace-expired manual lock enforcement failed for configured target {Target}", settings.TargetUsername);
        }
    }

    private async Task EngagePolicyLockSafeAsync(bool skipGrace)
    {
        if (!settings.Enabled)
        {
            await SaveAsync(new LockState(1, true, DateTimeOffset.UnixEpoch)
                { RecoveryRequired = recoveryRequired });
            ClearGrace();
            audit.Record(SecurityEvent.LockAccepted, "PolicyRestriction");
            return;
        }

        AccountDetails target;
        try
        {
            target = ValidateTarget(requireEnabled: true);
            if (settings.DryRun)
            {
                LogDryRun(target);
            }
        }
        catch (Exception exception) when (IsAccountFailure(exception))
        {
            enforcementMessage = exception.Message;
            logger.LogError(exception, "Policy-driven restriction enforcement failed for configured target {Target}", settings.TargetUsername);
            return;
        }

        if (settings.DryRun)
        {
            var simulated = new LockState(2, true, DateTimeOffset.UnixEpoch)
            {
                TargetUsername = target.Username,
                TargetSid = target.Sid,
                SimulatedEnforcement = true
            };
            await SaveAsync(simulated);
            ClearGrace();
            audit.Record(SecurityEvent.LockAccepted, "PolicyRestriction");
            return;
        }

        if (!skipGrace && gracePeriodSeconds > 0)
        {
            bool hasSession;
            try { hasSession = HasActiveTargetSession(target); }
            catch (Exception exception) when (IsAccountFailure(exception))
            {
                enforcementMessage = exception.Message;
                logger.LogError(exception, "Policy-driven restriction enforcement failed for configured target {Target}", settings.TargetUsername);
                return;
            }

            if (hasSession)
            {
                if (graceDeadlineUtc is null)
                {
                    graceDeadlineUtc = clock.UtcNow.AddSeconds(gracePeriodSeconds);
                    pendingManualLockMinutes = null;
                    NotifyGrace(target, gracePeriodSeconds);
                }
                return;
            }
        }

        var next = new LockState(2, true, DateTimeOffset.UnixEpoch)
        {
            TargetUsername = target.Username,
            TargetSid = target.Sid,
            DisablePending = true
        };
        // Persist disable intent before clearing grace so transient storage failures retry without re-starting grace.
        await SaveAsync(next);
        ClearGrace();

        try
        {
            await DisableAndRecordAsync();
            audit.Record(SecurityEvent.LockAccepted, "PolicyRestriction");
            await LogOffTargetSessionsAsync();
        }
        catch (Exception exception) when (IsAccountFailure(exception))
        {
            enforcementMessage = exception.Message;
            logger.LogError(exception, "Policy-driven restriction enforcement failed for configured target {Target}", settings.TargetUsername);
        }
    }

    private bool HasActiveTargetSession(AccountDetails target) =>
        accounts!.GetInteractiveSessions().Any(s => s.SessionId > 0 && s.AccountSid == target.Sid);

    private bool HasActiveScreenSession(AccountDetails target) =>
        accounts!.GetInteractiveSessions().Any(s => s.SessionId > 0 && s.AccountSid == target.Sid && s.IsActive);

    private void NotifyGrace(AccountDetails target, int remainingSeconds)
    {
        try
        {
            notifier.NotifyTargetSessions(target, accounts!, Math.Max(1, remainingSeconds));
        }
        catch (Exception ex) when (IsAccountFailure(ex))
        {
            logger.LogWarning(ex, "Pre-logoff session notification failed for {Target}; grace countdown remains active", target.Username);
        }
    }

    private void ClearGrace()
    {
        graceDeadlineUtc = null;
        pendingManualLockMinutes = null;
    }

    private async Task DisableAndRecordAsync(bool preserveOnFailure = false)
    {
        try
        {
            var target = ValidatePersistedTarget(requireEnabled: true);
            logger.LogInformation("Disabling configured target {Target}", target.Username);
            accounts!.DisableTarget(target.Sid);
            if (ValidatePersistedTarget().Enabled)
                throw new EnforcementException("Disable verification failed: target is still enabled.");
            logger.LogInformation("Verified target {Target} is disabled", target.Username);
            audit.Record(SecurityEvent.AccountDisabled);
        }
        catch (Exception exception) when (IsAccountFailure(exception))
        {
            if (preserveOnFailure)
            {
                await RequireRecoveryAsync("Startup re-disable failed; active lock retained for administrator recovery.", exception);
                throw new EnforcementException("Startup account re-disable failed. Active lock retained; administrator recovery required.", exception);
            }
            // Never infer ownership merely because the account is disabled after an error.
            // Roll back only when it is positively verified to still be enabled.
            try
            {
                if (ValidatePersistedTarget().Enabled)
                {
                    await SaveAsync(LockState.Unlocked);
                    logger.LogWarning("Failed disable rolled back; target remains enabled. No sessions were logged off");
                }
                else await RequireRecoveryAsync("Disable outcome is uncertain; no sessions were logged off.", exception);
            }
            catch (Exception rollbackError) when (IsAccountFailure(rollbackError) || rollbackError is IOException)
            {
                await RequireRecoveryAsync("Could not safely roll back the disable intent.", rollbackError);
            }
            throw new EnforcementException("Account disable failed. No sessions were logged off. Check status and service logs for recovery instructions.", exception);
        }

        try
        {
            await SaveAsync(state with { AccountDisabledByFocusLock = true, DisablePending = false });
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            await RequireRecoveryAsync("Account was disabled, but success could not be persisted. Intent was retained; administrator recovery is required.", exception);
            throw new EnforcementException("Account disabled but state update failed. Administrator recovery required; no sessions were logged off.", exception);
        }
    }

    private Task LogOffTargetSessionsAsync()
    {
        List<Exception>? failures = null;
        try
        {
            var target = ValidatePersistedTarget();
            if (target.Enabled || !state.AccountDisabledByFocusLock || !RealEnforcement)
                throw new EnforcementException("Refusing session logoff without a verified enforced disable.");
            foreach (var session in accounts!.GetInteractiveSessions().Where(s => s.SessionId > 0 && s.AccountSid == target.Sid))
            {
                try
                {
                    accounts.LogOffTargetSession(session.SessionId, target.Sid);
                    logger.LogInformation("Requested logout of target {Target} interactive session {Session}", target.Username, session.SessionId);
                }
                catch (Exception exception) when (IsAccountFailure(exception))
                {
                    logger.LogError(exception, "Failed to request logout of target {Target} interactive session {Session}", target.Username, session.SessionId);
                    (failures ??= []).Add(exception);
                }
            }
        }
        catch (Exception exception) when (IsAccountFailure(exception))
        {
            (failures ??= []).Add(exception);
        }
        if (failures is { Count: > 0 })
        {
            // Keep the recorded ownership and deadline so expiration can still restore access.
            var inner = failures.Count == 1 ? failures[0] : new AggregateException(failures);
            enforcementMessage = "Target disabled, but session logout was incomplete. The expiration timer remains active.";
            logger.LogError(inner, "{Message}", enforcementMessage);
            throw new EnforcementException(enforcementMessage, inner);
        }
        return Task.CompletedTask;
    }

    private void LogDryRun(AccountDetails target)
    {
        logger.LogInformation("DryRun: WOULD disable {Target}, verify disabled, and enable it at expiration; no account changes will occur", target.Username);
        foreach (var session in accounts!.GetInteractiveSessions().Where(s => s.SessionId > 0 && s.AccountSid == target.Sid))
            logger.LogInformation("DryRun: WOULD log off {Target} interactive session {Session}", target.Username, session.SessionId);
        enforcementMessage = "DryRun: validation passed. No account or session changes are performed.";
    }

    private AccountDetails ValidateTarget(bool requireEnabled, string? expectedSid = null)
    {
        try
        {
            if (accounts is null) throw new EnforcementException("Windows account manager is unavailable.");
            var target = AccountSafety.Validate(settings, accounts.GetTargetAccount(), requireEnabled, expectedSid);
            logger.LogInformation("Target safety validation passed for {Target}", target.Username);
            return target;
        }
        catch (Exception exception) when (IsAccountFailure(exception))
        {
            logger.LogError(exception, "Target safety validation failed for {Target}", settings.TargetUsername);
            throw;
        }
    }

    private AccountDetails ValidatePersistedTarget(bool requireEnabled = false)
    {
        if (!string.Equals(state.TargetUsername, settings.TargetUsername, StringComparison.OrdinalIgnoreCase) || state.TargetSid is null)
            throw new EnforcementException("Persisted target username conflicts with configuration. Administrator recovery required.");
        return ValidateTarget(requireEnabled, state.TargetSid);
    }

    public async Task<LockStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (state.Locked && (!EvaluatePolicy(state, clock.UtcNow).Effective.Restricted || IsExpiredSimulatedTimer(clock.UtcNow)) && !(recoveryRequired && state.SchemaVersion == 2))
            {
                try { await ExpireCoreAsync(); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    logger.LogError(exception, "Unable to persist expiration during status check");
                }
            }
            return Status();
        }
        finally { gate.Release(); }
    }

    public async Task<TargetDashboardDto> GetTargetDashboardAsync(
        TargetDashboardSettings targetSettings,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(targetSettings);
        await gate.WaitAsync(ct);
        try
        {
            if (state.Locked && (!EvaluatePolicy(state, clock.UtcNow).Effective.Restricted || IsExpiredSimulatedTimer(clock.UtcNow)) && !(recoveryRequired && state.SchemaVersion == 2))
            {
                try { await ExpireCoreAsync(); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    logger.LogError(exception, "Unable to persist expiration during target dashboard check");
                }
            }

            return BuildTargetDashboardUnlocked(targetSettings);
        }
        finally { gate.Release(); }
    }

    public async Task<TargetSelfLockResponse> SelfLockAsync(
        int minutes,
        string? reason,
        TargetDashboardSettings targetSettings,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(targetSettings);

        if (!targetSettings.Enabled || !targetSettings.AllowSelfLock)
            throw new EnforcementException("Self-lock is disabled by administrator policy.");

        var minMinutes = Math.Clamp(
            targetSettings.SelfLockMinMinutes,
            TargetDashboardSettings.MinAllowedDurationMinutes,
            TargetDashboardSettings.MaxAllowedDurationMinutes);
        var maxMinutes = Math.Clamp(
            targetSettings.SelfLockMaxMinutes,
            minMinutes,
            TargetDashboardSettings.MaxAllowedDurationMinutes);

        if (minutes < minMinutes || minutes > maxMinutes)
            throw new ArgumentOutOfRangeException(
                nameof(minutes),
                $"Self-lock duration must be between {minMinutes} and {maxMinutes} minutes.");

        await gate.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (state.Locked && (!EvaluatePolicy(state, clock.UtcNow).Effective.Restricted || IsExpiredSimulatedTimer(clock.UtcNow)) && !(recoveryRequired && state.SchemaVersion == 2))
                await ExpireCoreAsync();

            if (settings.Enabled && (recoveryRequired || state.IsCorrupt || state.RecoveryRequired || state.DisablePending))
                throw new EnforcementException("Administrator recovery is required before a self-lock can be applied.");

            const string cannotShortenMessage =
                "An active restriction with a later or open-ended duration is already in place. Self-lock cannot shorten an active lock.";

            var now = clock.UtcNow;
            var requestedUntil = now.AddMinutes(minutes);
            var maxUntil = now.AddMinutes(MaxTotalRemainingMinutes);
            if (requestedUntil > maxUntil)
                requestedUntil = maxUntil;

            var (effective, _) = EvaluatePolicy(state, now);
            var auditReason = BuildSelfLockAuditReason(reason);

            if (state.Locked || HasAccountObligation)
            {
                if (recoveryRequired || state.IsCorrupt || state.RecoveryRequired || state.DisablePending)
                    throw new EnforcementException("Administrator recovery is required before extending a lock.");

                if (effective.Restricted && (effective.UntilUtc is null || requestedUntil <= effective.UntilUtc.Value))
                    throw new EnforcementException(cannotShortenMessage);

                if (state.LockUntilUtc is { } storedUntil && storedUntil > DateTimeOffset.UnixEpoch && requestedUntil <= storedUntil)
                    throw new EnforcementException(cannotShortenMessage);

                await SaveAsync(state with { LockUntilUtc = requestedUntil });
                audit.Record(SecurityEvent.LockAccepted, auditReason);
                await RecordSelfLockBestEffortAsync(minutes);
                return BuildSelfLockResponseUnlocked(accepted: true, message: $"Active lock extended to {minutes} minutes from now.");
            }

            if (effective.Restricted && (effective.UntilUtc is null || requestedUntil <= effective.UntilUtc.Value))
                throw new EnforcementException(cannotShortenMessage);

            if (graceDeadlineUtc is { } existingGrace)
            {
                if (pendingManualLockMinutes is int pending && minutes <= pending)
                    throw new EnforcementException(cannotShortenMessage);

                var remainingGrace = (int)Math.Ceiling((existingGrace - now).TotalSeconds);
                if (remainingGrace > 0)
                {
                    pendingManualLockMinutes = minutes;
                    audit.Record(SecurityEvent.LockAccepted, auditReason);
                    await RecordSelfLockBestEffortAsync(minutes);
                    return BuildSelfLockResponseUnlocked(accepted: true, message: $"Locking in {remainingGrace} seconds. Save your work now.");
                }
            }

            var effectiveMinutes = pendingManualLockMinutes is int pendingExpired && pendingExpired > minutes
                ? pendingExpired
                : minutes;

            if (!settings.Enabled)
            {
                await SaveAsync(new LockState(1, true, clock.UtcNow.AddMinutes(effectiveMinutes))
                    { RecoveryRequired = recoveryRequired });
                ClearGrace();
                audit.Record(SecurityEvent.LockAccepted, auditReason);
                await RecordSelfLockBestEffortAsync(minutes);
                return BuildSelfLockResponseUnlocked(accepted: true, message: $"Self-lock active for {effectiveMinutes} minutes.");
            }

            var target = ValidateTarget(requireEnabled: true);
            if (settings.DryRun)
            {
                LogDryRun(target);
                var simulated = new LockState(2, true, clock.UtcNow.AddMinutes(effectiveMinutes))
                {
                    TargetUsername = target.Username,
                    TargetSid = target.Sid,
                    SimulatedEnforcement = true
                };
                await SaveAsync(simulated);
                ClearGrace();
                audit.Record(SecurityEvent.LockAccepted, auditReason);
                await RecordSelfLockBestEffortAsync(minutes);
                return BuildSelfLockResponseUnlocked(accepted: true, message: $"Self-lock (dry-run) active for {effectiveMinutes} minutes.");
            }

            var configuredSelfLockGrace = Math.Clamp(
                targetSettings.SelfLockGraceSeconds,
                TargetDashboardSettings.MinGraceSeconds,
                TargetDashboardSettings.MaxGraceSeconds);
            var effectiveGraceSeconds = gracePeriodSeconds > 0
                ? Math.Min(gracePeriodSeconds, configuredSelfLockGrace)
                : configuredSelfLockGrace;

            if (effectiveGraceSeconds > 0 && graceDeadlineUtc is null && HasActiveTargetSession(target))
            {
                graceDeadlineUtc = clock.UtcNow.AddSeconds(effectiveGraceSeconds);
                pendingManualLockMinutes = effectiveMinutes;
                NotifyGrace(target, effectiveGraceSeconds);
                audit.Record(SecurityEvent.LockAccepted, auditReason);
                await RecordSelfLockBestEffortAsync(minutes);
                return BuildSelfLockResponseUnlocked(
                    accepted: true,
                    message: $"Locking in {effectiveGraceSeconds} seconds. Save your work now.");
            }

            var next = new LockState(2, true, clock.UtcNow.AddMinutes(effectiveMinutes))
            {
                TargetUsername = target.Username,
                TargetSid = target.Sid,
                DisablePending = true
            };
            await SaveAsync(next);
            ClearGrace();
            await DisableAndRecordAsync();
            audit.Record(SecurityEvent.LockAccepted, auditReason);
            await RecordSelfLockBestEffortAsync(minutes);
            await LogOffTargetSessionsAsync();
            return BuildSelfLockResponseUnlocked(accepted: true, message: $"Self-lock active for {effectiveMinutes} minutes.");
        }
        catch (Exception exception) when (IsAccountFailure(exception))
        {
            logger.LogError(exception, "Target self-lock enforcement failed for configured target {Target}", settings.TargetUsername);
            if (exception is EnforcementException) throw;
            throw new EnforcementException("Account validation or enforcement failed. Check the service log.", exception);
        }
        finally { gate.Release(); }
    }

    public async Task ExpireAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try { await ExpireCoreAsync(); }
        finally { gate.Release(); }
    }

    private async Task ExpireCoreAsync()
    {
        if (!state.Locked || (recoveryRequired && state.SchemaVersion == 2)) return;
        var now = clock.UtcNow;
        if (!IsExpiredSimulatedTimer(now) && EvaluatePolicy(state, now).Effective.Restricted) return;
        if (await ReleaseCoreAsync()) audit.Record(SecurityEvent.TimerExpired);
    }

    public async Task<LockStatus> UnlockAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (recoveryRequired || state.IsCorrupt || state.RecoveryRequired || state.DisablePending)
                throw new EnforcementException("Administrator recovery is required; early unlock cannot establish safe account ownership.");
            // A composite policy may still restrict access after removing the manual lock.
            if (EvaluatePolicy(LockState.Unlocked, clock.UtcNow).Effective.Restricted)
                throw new EnforcementException("Another restriction policy still requires the account to remain restricted.");

            if (graceDeadlineUtc.HasValue && !state.Locked)
            {
                ClearGrace();
                audit.Record(SecurityEvent.UnlockAccepted, "GraceCancelled");
                return Status();
            }

            var wasLocked = state.Locked;
            if (wasLocked && !await ReleaseCoreAsync())
                throw new EnforcementException("Unable to safely unlock the configured target. Administrator recovery required.");
            ClearGrace();
            audit.Record(SecurityEvent.UnlockAccepted, wasLocked ? "EarlyUnlock" : "AlreadyUnlocked");
            return Status();
        }
        finally { gate.Release(); }
    }

    private async Task<bool> ReleaseCoreAsync()
    {
        if (state.SchemaVersion == 2)
        {
            try
            {
                var target = ValidatePersistedTarget();
                if (state.DisablePending) throw new EnforcementException("Interrupted disable requires administrator recovery.");
                if (state.AccountDisabledByFocusLock)
                {
                    if (!RealEnforcement) throw new EnforcementException("Recovery requires real enforcement to be enabled or the administrator recovery script.");
                    if (!target.Enabled)
                    {
                        logger.LogInformation("Enabling configured target {Target} as its restriction ends", target.Username);
                        accounts!.EnableTarget(target.Sid);
                    }
                    if (!ValidatePersistedTarget().Enabled) throw new EnforcementException("Enable verification failed.");
                    logger.LogInformation("Verified target {Target} is enabled", target.Username);
                    audit.Record(SecurityEvent.AccountEnabled);
                }
                else if (state.SimulatedEnforcement)
                    logger.LogInformation("DryRun restriction ended; no enable operation was performed for {Target}", target.Username);
            }
            catch (Exception exception) when (IsAccountFailure(exception))
            {
                await RequireRecoveryAsync("Could not safely restore the target. State retained for administrator recovery.", exception);
                return false;
            }
        }
        await SaveAsync(LockState.Unlocked with { RecoveryRequired = recoveryRequired });
        if (!recoveryRequired) enforcementMessage = null;
        logger.LogInformation("Restriction cleared");
        return true;
    }

    private async Task SaveAsync(LockState next)
    {
        await store.SaveAsync(next, CancellationToken.None);
        state = next;
    }

    private async Task RequireRecoveryAsync(string message, Exception? exception = null)
    {
        recoveryRequired = true;
        enforcementMessage = message + " Stop the service and use scripts/Recover-TargetAccount.ps1 from an administrator session.";
        logger.LogError(exception, "RECOVERY REQUIRED: {Message}", enforcementMessage);
        if (!state.IsCorrupt && !state.RecoveryRequired)
        {
            try { await SaveAsync(state with { RecoveryRequired = true }); }
            catch (Exception saveError) when (saveError is IOException or UnauthorizedAccessException)
            {
                logger.LogError(saveError, "Unable to persist RecoveryRequired marker");
            }
        }
    }

    private (RestrictionDecision Effective, IReadOnlyList<RestrictionKind> ActiveSources) EvaluatePolicy(
        LockState candidate, DateTimeOffset utcNow)
    {
        if (policy is CompositeRestrictionPolicy composite)
            return composite.EvaluateAll(candidate, utcNow);
        var decision = policy.Evaluate(candidate, utcNow);
        return decision.Restricted && decision.Source is { } source
            ? (decision, [source])
            : (decision, []);
    }

    private static bool IsAccountFailure(Exception exception) => exception is EnforcementException or Win32Exception
        or UnauthorizedAccessException or IdentityNotMappedException or PlatformNotSupportedException;

    private LockStatus Status()
    {
        var now = clock.UtcNow;
        var (decision, activeSources) = EvaluatePolicy(state, now);
        var locked = decision.Restricted || HasAccountObligation;
        var remaining = decision.UntilUtc is { } until
            ? Math.Max(0, (long)Math.Ceiling((until - now).TotalSeconds)) : 0;
        var targetConfigured = AccountSafety.IsLocalUsername(settings.TargetUsername);
        var graceActive = graceDeadlineUtc.HasValue;
        var graceRemaining = graceDeadlineUtc is { } deadline
            ? (int)Math.Max(0, Math.Ceiling((deadline - now).TotalSeconds))
            : 0;
        return new(locked, decision.UntilUtc, remaining, Environment.MachineName)
        {
            RestrictionSource = decision.Source?.ToString(),
            EnforcementEnabled = settings.Enabled,
            DryRun = settings.DryRun,
            TargetAccountConfigured = targetConfigured,
            TargetUsername = settings.Enabled && targetConfigured ? settings.TargetUsername : null,
            RecoveryRequired = recoveryRequired,
            EnforcementMessage = enforcementMessage,
            GraceWarningActive = graceActive,
            GraceRemainingSeconds = graceRemaining,
            ConfiguredGraceSeconds = gracePeriodSeconds,
            ActiveRestrictions = GetCachedRestrictions(activeSources),
            DailyQuota = usage.GetSummary(now),
            NamedPipeEnabled = namedPipeEnabled,
            LanEnabled = lanEnabled,
            ServiceEnvironment = serviceEnvironment
        };
    }

    private static IReadOnlyList<string> GetCachedRestrictions(IReadOnlyList<RestrictionKind> sources)
    {
        var mask = 0;
        for (var i = 0; i < sources.Count; i++)
        {
            mask |= sources[i] switch
            {
                RestrictionKind.ManualLock => 1,
                RestrictionKind.ScheduledRestriction => 2,
                RestrictionKind.DailyAllowance => 4,
                _ => 0
            };
        }
        return CachedRestrictionLists[mask];
    }

    private static IReadOnlyList<string>[] BuildRestrictionCache()
    {
        var cache = new IReadOnlyList<string>[8];
        for (var mask = 0; mask < 8; mask++)
        {
            if (mask == 0)
            {
                cache[mask] = [];
                continue;
            }
            var list = new List<string>(3);
            if ((mask & 1) != 0) list.Add(nameof(RestrictionKind.ManualLock));
            if ((mask & 2) != 0) list.Add(nameof(RestrictionKind.ScheduledRestriction));
            if ((mask & 4) != 0) list.Add(nameof(RestrictionKind.DailyAllowance));
            cache[mask] = list.ToArray();
        }
        return cache;
    }

    private TargetDashboardDto BuildTargetDashboardUnlocked(TargetDashboardSettings targetSettings)
    {
        var now = clock.UtcNow;
        var (decision, _) = EvaluatePolicy(state, now);
        var locked = decision.Restricted || HasAccountObligation;
        var remaining = decision.UntilUtc is { } until
            ? Math.Max(0, (long)Math.Ceiling((until - now).TotalSeconds))
            : 0;
        var targetConfigured = AccountSafety.IsLocalUsername(settings.TargetUsername);
        var targetUsername = settings.Enabled && targetConfigured ? settings.TargetUsername : null;
        var graceActive = graceDeadlineUtc.HasValue;
        var graceRemaining = graceDeadlineUtc is { } deadline
            ? (int)Math.Max(0, Math.Ceiling((deadline - now).TotalSeconds))
            : 0;

        var schedule = usage.ScheduleConfig;
        var scheduleDecision = SchedulePolicyEvaluator.Evaluate(schedule, now);
        var (nextStartUtc, nextLabel) = SchedulePolicyEvaluator.GetNextRestrictedWindow(schedule, now);
        IReadOnlyList<TargetScheduleWindowDto> weeklySchedule = schedule.Enabled && schedule.RestrictedWindows is { Count: > 0 }
            ? schedule.RestrictedWindows
                .Select(w => new TargetScheduleWindowDto(w.Day.ToString(), w.StartTime, w.EndTime))
                .ToArray()
            : [];

        var quotaSummary = usage.GetSummary(now);
        var stats = usage.GetTargetStats(now);
        var selfLockAllowed = targetSettings.Enabled && targetSettings.AllowSelfLock && !(settings.Enabled && recoveryRequired);

        string statusMessage;
        if (settings.Enabled && recoveryRequired)
        {
            statusMessage = "Administrator attention is required before locks can be changed.";
        }
        else if (graceActive)
        {
            statusMessage = $"Account will lock in {graceRemaining} seconds. Save your work now.";
        }
        else if (locked)
        {
            statusMessage = decision.Source switch
            {
                RestrictionKind.ScheduledRestriction => "Access is paused by the scheduled focus window.",
                RestrictionKind.DailyAllowance => "Today's daily screen-time limit has been reached.",
                _ => "Focus lock is active."
            };
        }
        else if (quotaSummary.Enabled)
        {
            statusMessage = $"You have {stats.RemainingMinutesToday} minutes of screen time remaining today.";
        }
        else if (nextLabel is not null)
        {
            statusMessage = $"Next scheduled focus window: {nextLabel}.";
        }
        else
        {
            statusMessage = "Unlocked and ready.";
        }

        return new TargetDashboardDto(
            Environment.MachineName,
            targetUsername,
            locked,
            decision.UntilUtc,
            remaining,
            graceActive,
            graceRemaining,
            selfLockAllowed,
            targetSettings.SelfLockMinMinutes,
            targetSettings.SelfLockMaxMinutes,
            targetSettings.SelfLockGraceSeconds,
            schedule.Enabled,
            scheduleDecision.Restricted,
            nextStartUtc,
            nextLabel,
            weeklySchedule,
            quotaSummary,
            stats,
            statusMessage);
    }

    private TargetSelfLockResponse BuildSelfLockResponseUnlocked(bool accepted, string message)
    {
        var now = clock.UtcNow;
        var (decision, _) = EvaluatePolicy(state, now);
        var locked = decision.Restricted || HasAccountObligation;
        var remaining = decision.UntilUtc is { } until
            ? Math.Max(0, (long)Math.Ceiling((until - now).TotalSeconds))
            : 0;
        var graceActive = graceDeadlineUtc.HasValue;
        var graceRemaining = graceDeadlineUtc is { } deadline
            ? (int)Math.Max(0, Math.Ceiling((deadline - now).TotalSeconds))
            : 0;

        return new TargetSelfLockResponse(
            accepted,
            locked,
            graceActive,
            graceRemaining,
            decision.UntilUtc,
            remaining,
            message);
    }

    private async Task RecordSelfLockBestEffortAsync(int minutes)
    {
        try
        {
            await usage.RecordSelfLockAsync(minutes, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Unable to persist self-lock stats; lock remains active");
        }
    }

    private static string BuildSelfLockAuditReason(string? reason)
    {
        var sanitized = SanitizeReason(reason);
        return sanitized.Length == 0 ? "SelfLock" : $"SelfLock:{sanitized}";
    }

    internal static string SanitizeReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
            return string.Empty;

        Span<char> buffer = stackalloc char[32];
        var len = 0;
        var prevWasSpace = true;
        foreach (var ch in reason)
        {
            if (len >= buffer.Length)
                break;

            if (char.IsAsciiLetterOrDigit(ch))
            {
                buffer[len++] = ch;
                prevWasSpace = false;
            }
            else if (ch == ' ' && !prevWasSpace)
            {
                buffer[len++] = ' ';
                prevWasSpace = true;
            }
        }

        while (len > 0 && buffer[len - 1] == ' ')
            len--;

        return len == 0 ? string.Empty : new string(buffer[..len]);
    }

    public void Dispose()
    {
        gate.Dispose();
        if (ownsUsage) usage.Dispose();
    }
}
