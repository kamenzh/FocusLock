using System.Net;
using System.Text;
using FocusLock.Client;
using FocusLock.Security;
using LockService;
using LockService.Policies;
using LockService.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shared;
using Xunit;

namespace LockService.Tests;

public sealed class PolicyEngineTests : IDisposable
{
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), "FocusLockPolicyTests", Guid.NewGuid().ToString("N"));

    // --- 1. Weekly Schedule Evaluation ---

    [Fact]
    public void ScheduleEvaluatorHandlesSameDayWindowBoundaries()
    {
        var config = new SchedulePolicyConfig(true, "UTC", [new ScheduleWindow(DayOfWeek.Monday, "09:00", "17:00")]);

        // Monday 2026-01-05
        var before = new DateTimeOffset(2026, 1, 5, 8, 59, 59, TimeSpan.Zero);
        var exactStart = new DateTimeOffset(2026, 1, 5, 9, 0, 0, TimeSpan.Zero);
        var middle = new DateTimeOffset(2026, 1, 5, 13, 30, 0, TimeSpan.Zero);
        var exactEnd = new DateTimeOffset(2026, 1, 5, 17, 0, 0, TimeSpan.Zero);

        Assert.False(SchedulePolicyEvaluator.Evaluate(config, before).Restricted);

        var atStart = SchedulePolicyEvaluator.Evaluate(config, exactStart);
        Assert.True(atStart.Restricted);
        Assert.Equal(exactEnd, atStart.UntilUtc);
        Assert.Equal(RestrictionKind.ScheduledRestriction, atStart.Source);

        var inMiddle = SchedulePolicyEvaluator.Evaluate(config, middle);
        Assert.True(inMiddle.Restricted);
        Assert.Equal(exactEnd, inMiddle.UntilUtc);

        Assert.False(SchedulePolicyEvaluator.Evaluate(config, exactEnd).Restricted);
    }

    [Fact]
    public void ScheduleEvaluatorHandlesOvernightWrapAcrossDays()
    {
        var config = new SchedulePolicyConfig(true, "UTC", [new ScheduleWindow(DayOfWeek.Friday, "22:00", "07:00")]);

        // Friday 2026-01-02 -> Saturday 2026-01-03
        var friNight = new DateTimeOffset(2026, 1, 2, 23, 15, 0, TimeSpan.Zero);
        var satEarly = new DateTimeOffset(2026, 1, 3, 6, 45, 0, TimeSpan.Zero);
        var satEnd = new DateTimeOffset(2026, 1, 3, 7, 0, 0, TimeSpan.Zero);

        var d1 = SchedulePolicyEvaluator.Evaluate(config, friNight);
        Assert.True(d1.Restricted);
        Assert.Equal(satEnd, d1.UntilUtc);

        var d2 = SchedulePolicyEvaluator.Evaluate(config, satEarly);
        Assert.True(d2.Restricted);
        Assert.Equal(satEnd, d2.UntilUtc);

        Assert.False(SchedulePolicyEvaluator.Evaluate(config, satEnd).Restricted);
    }

    [Fact]
    public void ScheduleEvaluatorMergesAdjacentWindows()
    {
        var config = new SchedulePolicyConfig(true, "UTC",
        [
            new ScheduleWindow(DayOfWeek.Friday, "22:00", "07:00"),
            new ScheduleWindow(DayOfWeek.Saturday, "07:00", "12:00")
        ]);

        var friLate = new DateTimeOffset(2026, 1, 2, 23, 0, 0, TimeSpan.Zero);
        var satNoon = new DateTimeOffset(2026, 1, 3, 12, 0, 0, TimeSpan.Zero);

        var decision = SchedulePolicyEvaluator.Evaluate(config, friLate);
        Assert.True(decision.Restricted);
        Assert.Equal(satNoon, decision.UntilUtc);
    }

    [Fact]
    public void ScheduleEvaluatorHandlesDstSpringForwardAndFallBack()
    {
        var eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        var config = new SchedulePolicyConfig(true, eastern.Id,
        [
            new ScheduleWindow(DayOfWeek.Sunday, "01:00", "04:00")
        ]);

        // Spring forward 2026-03-08 (clocks jump 02:00 EST -> 03:00 EDT).
        // 01:00 EST = 06:00 UTC, 04:00 EDT = 08:00 UTC (2 real hours).
        var springInside = new DateTimeOffset(2026, 3, 8, 7, 15, 0, TimeSpan.Zero); // 03:15 EDT
        var springEnd = new DateTimeOffset(2026, 3, 8, 8, 0, 0, TimeSpan.Zero);     // 04:00 EDT
        var springDecision = SchedulePolicyEvaluator.Evaluate(config, springInside);
        Assert.True(springDecision.Restricted);
        Assert.Equal(springEnd, springDecision.UntilUtc);

        // Fall back 2026-11-01 (clocks fall back 02:00 EDT -> 01:00 EST).
        // 01:00 EDT = 05:00 UTC, 04:00 EST = 09:00 UTC (4 real hours covering both 01:xx hours).
        var fallFirstHour = new DateTimeOffset(2026, 11, 1, 5, 30, 0, TimeSpan.Zero);  // 01:30 EDT
        var fallSecondHour = new DateTimeOffset(2026, 11, 1, 6, 30, 0, TimeSpan.Zero); // 01:30 EST
        var fallEnd = new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.Zero);         // 04:00 EST
        Assert.Equal(fallEnd, SchedulePolicyEvaluator.Evaluate(config, fallFirstHour).UntilUtc);
        Assert.Equal(fallEnd, SchedulePolicyEvaluator.Evaluate(config, fallSecondHour).UntilUtc);
        Assert.False(SchedulePolicyEvaluator.Evaluate(config, fallEnd).Restricted);
    }

    [Fact]
    public void DisabledScheduleIsNeverRestricted()
    {
        var config = new SchedulePolicyConfig(false, "UTC", [new ScheduleWindow(DayOfWeek.Monday, "00:00", "23:59")]);
        var decision = SchedulePolicyEvaluator.Evaluate(config, new DateTimeOffset(2026, 1, 5, 12, 0, 0, TimeSpan.Zero));
        Assert.False(decision.Restricted);
        Assert.Null(decision.UntilUtc);
        Assert.Null(decision.Source);
    }

    [Theory]
    [InlineData("Invalid/Zone", "09:00", "17:00")]
    [InlineData("", "09:00", "17:00")]
    [InlineData("UTC", "25:00", "17:00")]
    [InlineData("UTC", "9:00", "17:00")]
    [InlineData("UTC", "09:00", "17:60")]
    [InlineData("UTC", "12:00", "12:00")]
    public void ScheduleValidatorRejectsInvalidTimezoneAndTimes(string tz, string start, string end)
    {
        var config = new SchedulePolicyConfig(true, tz, [new ScheduleWindow(DayOfWeek.Monday, start, end)]);
        Assert.Throws<ArgumentException>(() => SchedulePolicyEvaluator.Validate(config));
    }

    [Fact]
    public void ScheduleValidatorRejectsMoreThan28Windows()
    {
        var windows = Enumerable.Range(0, 29)
            .Select(i => new ScheduleWindow((DayOfWeek)(i % 7), "01:00", "02:00"))
            .ToArray();
        var config = new SchedulePolicyConfig(true, "UTC", windows);
        Assert.Throws<ArgumentException>(() => SchedulePolicyEvaluator.Validate(config));
    }

    [Fact]
    public void CompositePolicySelectsLatestDeadlineAcrossActiveRestrictions()
    {
        var now = new DateTimeOffset(2026, 1, 5, 10, 0, 0, TimeSpan.Zero); // Monday
        var manualState = new LockState(1, true, now.AddMinutes(30)); // 10:30
        var schedule = new SchedulePolicyConfig(true, "UTC", [new ScheduleWindow(DayOfWeek.Monday, "09:00", "12:00")]); // 12:00
        var quota = new DailyQuotaSummary(true, 3600, 60, 0, 0, true); // until midnight 2026-01-06 00:00

        var composite = new CompositeRestrictionPolicy(
            new ManualLockPolicy(),
            () => schedule,
            _ => quota,
            () => "UTC");

        var (effective, activeSources) = composite.EvaluateAll(manualState, now);
        Assert.True(effective.Restricted);
        Assert.Equal(new DateTimeOffset(2026, 1, 6, 0, 0, 0, TimeSpan.Zero), effective.UntilUtc);
        Assert.Equal(RestrictionKind.DailyAllowance, effective.Source);
        Assert.Equal(
            [RestrictionKind.ManualLock, RestrictionKind.ScheduledRestriction, RestrictionKind.DailyAllowance],
            activeSources);
    }

    // --- 2. Daily Quota & Persistence ---

    [Fact]
    public async Task UsageTrackerHandlesWeekdayWeekendLimitsSleepClampingAndRollover()
    {
        var store = new JsonPolicyStore(new ServiceSettings { StateDirectory = tempDir }, NullLogger<JsonPolicyStore>.Instance);
        using var tracker = new UsageTracker(store);
        await tracker.UpdateQuotaAsync(new DailyQuotaConfig(true, 60, 120, "UTC"));

        // Friday 2026-01-02 (weekday -> 60m)
        var friday = new DateTimeOffset(2026, 1, 2, 23, 50, 0, TimeSpan.Zero);
        tracker.RecordActiveTick(friday, TimeSpan.FromSeconds(45), targetHasActiveSession: true);
        // Simulate 4-hour PC sleep/hibernation: clamped to <= 60s!
        tracker.RecordActiveTick(friday.AddSeconds(1), TimeSpan.FromHours(4), targetHasActiveSession: true);
        // Inactive session adds 0s.
        tracker.RecordActiveTick(friday.AddSeconds(2), TimeSpan.FromSeconds(30), targetHasActiveSession: false);

        var fridaySummary = tracker.GetSummary(friday);
        Assert.True(fridaySummary.Enabled);
        Assert.Equal(60, fridaySummary.LimitMinutesToday);
        Assert.Equal(105, fridaySummary.UsedSecondsToday); // 45 + 60
        Assert.Equal(60 * 60 - 105, fridaySummary.RemainingSecondsToday);
        Assert.False(fridaySummary.QuotaExhausted);

        // Roll over to Saturday 2026-01-03 (weekend -> 120m)
        var saturday = new DateTimeOffset(2026, 1, 3, 0, 1, 0, TimeSpan.Zero);
        tracker.RecordActiveTick(saturday, TimeSpan.FromSeconds(10), targetHasActiveSession: true);
        var satSummary = tracker.GetSummary(saturday);
        Assert.Equal(120, satSummary.LimitMinutesToday);
        Assert.Equal(10, satSummary.UsedSecondsToday);
        Assert.False(satSummary.QuotaExhausted);

        var status = tracker.GetStatus(saturday);
        Assert.Equal(14, status.History.Count);
        Assert.Equal(status.History.Select(h => h.Date), status.History.Select(h => h.Date).OrderBy(d => d, StringComparer.Ordinal));
        Assert.Contains(status.History, d => d.Date == "2026-01-02" && d.UsedMinutes == 1 && d.LimitMinutes == 60);
    }

    [Fact]
    public async Task JsonPolicyStorePersistsRoundTripAndPrunesTo30Days()
    {
        var store = new JsonPolicyStore(new ServiceSettings { StateDirectory = tempDir }, NullLogger<JsonPolicyStore>.Instance);
        var usage = new Dictionary<string, StoredDailyUsage>(StringComparer.Ordinal);
        var start = new DateOnly(2026, 1, 1);
        for (var i = 0; i < 35; i++)
        {
            usage[start.AddDays(i).ToString("yyyy-MM-dd")] = new StoredDailyUsage((i + 1) * 60, i % 3);
        }

        var schedule = new SchedulePolicyConfig(true, "UTC", [new ScheduleWindow(DayOfWeek.Wednesday, "21:00", "06:00")]);
        var quota = new DailyQuotaConfig(true, 90, 180, "UTC");
        await store.SaveAsync(new PolicyDocument(1, schedule, quota, usage));

        Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));

        var loaded = await store.LoadAsync();
        Assert.True(loaded.Schedule.Enabled);
        Assert.Single(loaded.Schedule.RestrictedWindows);
        Assert.Equal(90, loaded.DailyQuota.WeekdayLimitMinutes);
        Assert.Equal(180, loaded.DailyQuota.WeekendLimitMinutes);
        Assert.Equal(30, loaded.DailyUsage.Count);
        Assert.DoesNotContain("2026-01-01", loaded.DailyUsage.Keys);
        Assert.DoesNotContain("2026-01-05", loaded.DailyUsage.Keys);
        Assert.Contains("2026-01-06", loaded.DailyUsage.Keys);
        Assert.Contains("2026-02-04", loaded.DailyUsage.Keys);
    }

    [Fact]
    public async Task QuotaExhaustionAutoLocksAndBonusTimeAutoUnlocksFakeAccount()
    {
        var f = new PolicyFixture();
        await f.Manager.InitializeAsync();
        await f.Manager.UpdateQuotaAsync(new DailyQuotaConfig(true, 5, 5, "UTC")); // 5 minutes = 300s

        // Advance 5 minutes in 60s chunks while target has an active interactive session.
        for (var i = 0; i < 5; i++)
        {
            f.Clock.Now += TimeSpan.FromSeconds(60);
            await f.Manager.ReconcileAsync();
        }

        var lockedStatus = await f.Manager.GetStatusAsync();
        Assert.True(lockedStatus.Locked);
        Assert.False(f.Accounts.Target!.Enabled);
        Assert.True(f.Store.State.AccountDisabledByFocusLock);
        Assert.Contains("DailyAllowance", lockedStatus.ActiveRestrictions);
        Assert.True(lockedStatus.DailyQuota!.QuotaExhausted);
        Assert.Contains((SecurityEvent.LockAccepted, "PolicyRestriction"), f.Audit.Entries);

        // Early manual unlock is refused while quota is exhausted.
        await Assert.ThrowsAsync<EnforcementException>(() => f.Manager.UnlockAsync());
        Assert.False(f.Accounts.Target.Enabled);

        // Granting bonus time immediately reconciles and re-enables the owned account!
        var quotaAfterBonus = await f.Manager.GrantBonusAsync(15);
        Assert.Equal(15, quotaAfterBonus.Today.BonusMinutesToday);
        Assert.False(quotaAfterBonus.Today.QuotaExhausted);

        var unlockedStatus = await f.Manager.GetStatusAsync();
        Assert.False(unlockedStatus.Locked);
        Assert.True(f.Accounts.Target.Enabled);
        Assert.Equal(LockState.Unlocked, f.Store.State);
    }

    [Fact]
    public async Task ScheduleWindowAutoLocksAndAutoUnlocksOnTransition()
    {
        var f = new PolicyFixture();
        f.Clock.Now = new DateTimeOffset(2026, 1, 5, 8, 59, 0, TimeSpan.Zero); // Mon 08:59 UTC
        await f.Manager.InitializeAsync();
        await f.Manager.UpdateScheduleAsync(new SchedulePolicyConfig(true, "UTC",
            [new ScheduleWindow(DayOfWeek.Monday, "09:00", "10:00")]));

        Assert.False((await f.Manager.GetStatusAsync()).Locked);
        Assert.True(f.Accounts.Target!.Enabled);

        // Enter scheduled window at 09:00 -> auto-lock.
        f.Clock.Now = new DateTimeOffset(2026, 1, 5, 9, 0, 0, TimeSpan.Zero);
        await f.Manager.ReconcileAsync();
        var locked = await f.Manager.GetStatusAsync();
        Assert.True(locked.Locked);
        Assert.False(f.Accounts.Target.Enabled);
        Assert.Contains("ScheduledRestriction", locked.ActiveRestrictions);
        Assert.Equal(new DateTimeOffset(2026, 1, 5, 10, 0, 0, TimeSpan.Zero), locked.LockUntilUtc);

        // Exit scheduled window at 10:00 -> auto-unlock.
        f.Clock.Now = new DateTimeOffset(2026, 1, 5, 10, 0, 0, TimeSpan.Zero);
        await f.Manager.ReconcileAsync();
        var unlocked = await f.Manager.GetStatusAsync();
        Assert.False(unlocked.Locked);
        Assert.True(f.Accounts.Target.Enabled);
        Assert.Equal(LockState.Unlocked, f.Store.State);
    }

    // --- 3. Lock Extension ---

    [Fact]
    public async Task ExtendLockExtendsActiveEnforcedLockPreservingOwnershipAndEnforces24HourCap()
    {
        var f = new PolicyFixture();
        await f.Manager.InitializeAsync();

        // Reject when unlocked.
        await Assert.ThrowsAsync<EnforcementException>(() => f.Manager.ExtendLockAsync(30));

        var initial = await f.Manager.LockAsync(720); // 12 hours
        Assert.True(initial.Locked);
        Assert.Equal(1, f.Accounts.DisableCalls);

        var extended = await f.Manager.ExtendLockAsync(600); // +10 hours = 22 hours total
        Assert.True(extended.Locked);
        Assert.Equal(initial.LockUntilUtc!.Value.AddMinutes(600), extended.LockUntilUtc);
        Assert.True(f.Store.State.AccountDisabledByFocusLock);
        Assert.Equal(1, f.Accounts.DisableCalls);
        Assert.Equal(0, f.Accounts.EnableCalls);
        Assert.Contains((SecurityEvent.LockAccepted, "Extended"), f.Audit.Entries);

        // Exceeding 24h (1440m) cap is rejected without altering deadline.
        await Assert.ThrowsAsync<EnforcementException>(() => f.Manager.ExtendLockAsync(180)); // 22h + 3h = 25h > 24h
        Assert.Equal(extended.LockUntilUtc, f.Store.State.LockUntilUtc);

        // Invalid extension durations rejected with ArgumentOutOfRangeException.
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => f.Manager.ExtendLockAsync(0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => f.Manager.ExtendLockAsync(721));
    }

    // --- 4. Grace Period ---

    [Fact]
    public async Task GracePeriodWarnsThenEnforcesOnExpiryAndCancelsCleanlyOnUnlock()
    {
        var f = new PolicyFixture(gracePeriodSeconds: 60);
        await f.Manager.InitializeAsync();

        // Active session present -> starts grace countdown instead of disabling immediately.
        var warning = await f.Manager.LockAsync(30);
        Assert.False(warning.Locked);
        Assert.True(warning.GraceWarningActive);
        Assert.Equal(60, warning.GraceRemainingSeconds);
        Assert.Equal(60, warning.ConfiguredGraceSeconds);
        Assert.True(f.Accounts.Target!.Enabled);
        Assert.Equal(0, f.Accounts.DisableCalls);
        Assert.Equal(1, f.Notifier.Calls);
        Assert.Equal(60, f.Notifier.LastGraceSeconds);

        // Unlock during grace cancels warning cleanly without disabling account.
        var cancelled = await f.Manager.UnlockAsync();
        Assert.False(cancelled.GraceWarningActive);
        Assert.Equal(0, cancelled.GraceRemainingSeconds);
        Assert.False(cancelled.Locked);
        Assert.True(f.Accounts.Target.Enabled);
        Assert.Equal(0, f.Accounts.DisableCalls);
        Assert.Equal(0, f.Accounts.EnableCalls);

        // Start grace again, advance past 60s, ReconcileAsync executes disable + logoff.
        await f.Manager.LockAsync(30);
        f.Clock.Now += TimeSpan.FromSeconds(30);
        await f.Manager.ReconcileAsync();
        var midGrace = await f.Manager.GetStatusAsync();
        Assert.True(midGrace.GraceWarningActive);
        Assert.Equal(30, midGrace.GraceRemainingSeconds);
        Assert.True(f.Accounts.Target.Enabled);

        f.Clock.Now += TimeSpan.FromSeconds(30);
        await f.Manager.ReconcileAsync();
        var enforced = await f.Manager.GetStatusAsync();
        Assert.False(enforced.GraceWarningActive);
        Assert.True(enforced.Locked);
        Assert.False(f.Accounts.Target.Enabled);
        Assert.Equal(1, f.Accounts.DisableCalls);
        Assert.Equal(1, f.Accounts.LogoffCalls);
    }

    [Fact]
    public async Task GracePeriodIsSkippedWhenImmediateOrNoActiveTargetSession()
    {
        var f = new PolicyFixture(gracePeriodSeconds: 60);
        await f.Manager.InitializeAsync();

        // immediate: true skips grace even with active session.
        var immediateStatus = await f.Manager.LockAsync(15, immediate: true);
        Assert.True(immediateStatus.Locked);
        Assert.False(immediateStatus.GraceWarningActive);
        Assert.False(f.Accounts.Target!.Enabled);
        Assert.Equal(0, f.Notifier.Calls);

        await f.Manager.UnlockAsync();

        // No active target interactive session skips grace even when immediate: false.
        f.Accounts.Sessions = [new(0, PolicyFixture.TargetSid), new(9, PolicyFixture.OtherSid)];
        var noSessionStatus = await f.Manager.LockAsync(15, immediate: false);
        Assert.True(noSessionStatus.Locked);
        Assert.False(noSessionStatus.GraceWarningActive);
        Assert.False(f.Accounts.Target.Enabled);
        Assert.Equal(0, f.Notifier.Calls);
    }

    [Fact]
    public async Task PolicyDrivenGraceCancelsOnBonusTimeAndEnforcesWhenExpired()
    {
        var f = new PolicyFixture(gracePeriodSeconds: 45);
        await f.Manager.InitializeAsync();
        await f.Manager.UpdateQuotaAsync(new DailyQuotaConfig(true, 5, 5, "UTC"));

        for (var i = 0; i < 5; i++)
        {
            f.Clock.Now += TimeSpan.FromSeconds(60);
            await f.Manager.ReconcileAsync();
        }

        // Quota exhausted with active session -> enters grace warning instead of immediate disable.
        var graceStatus = await f.Manager.GetStatusAsync();
        Assert.True(graceStatus.GraceWarningActive);
        Assert.Equal(45, graceStatus.GraceRemainingSeconds);
        Assert.True(f.Accounts.Target!.Enabled);
        Assert.Equal(1, f.Notifier.Calls);

        // Granting bonus time before grace expires cancels grace without disabling account.
        await f.Manager.GrantBonusAsync(1);
        var cleared = await f.Manager.GetStatusAsync();
        Assert.False(cleared.GraceWarningActive);
        Assert.False(cleared.Locked);
        Assert.True(f.Accounts.Target.Enabled);
        Assert.Equal(0, f.Accounts.DisableCalls);

        // Exhaust the 1 bonus minute -> enters grace again -> let grace expire -> disables + logs off.
        f.Clock.Now += TimeSpan.FromSeconds(60);
        await f.Manager.ReconcileAsync();
        Assert.True((await f.Manager.GetStatusAsync()).GraceWarningActive);
        Assert.True(f.Accounts.Target.Enabled);

        f.Clock.Now += TimeSpan.FromSeconds(45);
        await f.Manager.ReconcileAsync();
        var enforced = await f.Manager.GetStatusAsync();
        Assert.False(enforced.GraceWarningActive);
        Assert.True(enforced.Locked);
        Assert.False(f.Accounts.Target.Enabled);
        Assert.Equal(1, f.Accounts.DisableCalls);
        Assert.Equal(1, f.Accounts.LogoffCalls);
    }

    [Fact]
    public async Task UsageTrackerPersistsPeriodicallyAndRestoresAcrossRestart()
    {
        var store = new JsonPolicyStore(new ServiceSettings { StateDirectory = tempDir }, NullLogger<JsonPolicyStore>.Instance);
        using var first = new UsageTracker(store);
        await first.UpdateQuotaAsync(new DailyQuotaConfig(true, 60, 120, "UTC"));

        var start = new DateTimeOffset(2026, 1, 5, 10, 0, 0, TimeSpan.Zero);
        for (var i = 1; i <= 35; i++)
        {
            first.RecordActiveTick(start.AddSeconds(i), TimeSpan.FromSeconds(1), targetHasActiveSession: true);
        }

        // At 30s threshold, UsageTracker persisted automatically; a fresh instance loads >= 30s.
        using var restarted = new UsageTracker(store);
        await restarted.InitializeAsync();
        var summary = restarted.GetSummary(start.AddSeconds(35));
        Assert.True(summary.Enabled);
        Assert.True(summary.UsedSecondsToday >= 30);
    }

    [Fact]
    public async Task Continuous24x7ScheduleIsOpenEndedAndStatusExposesServiceMetadata()
    {
        var allDayWindows = Enum.GetValues<DayOfWeek>()
            .SelectMany(d => new[] { new ScheduleWindow(d, "00:00", "12:00"), new ScheduleWindow(d, "12:00", "00:00") })
            .ToArray();
        var schedule = new SchedulePolicyConfig(true, "UTC", allDayWindows);
        var now = new DateTimeOffset(2026, 1, 5, 15, 0, 0, TimeSpan.Zero);
        var scheduleDecision = SchedulePolicyEvaluator.Evaluate(schedule, now);
        Assert.True(scheduleDecision.Restricted);
        Assert.Null(scheduleDecision.UntilUtc);

        var composite = new CompositeRestrictionPolicy(
            new ManualLockPolicy(),
            () => schedule,
            _ => new DailyQuotaSummary(false, 0, 60, 0, 3600, false),
            () => "UTC");
        var (effective, sources) = composite.EvaluateAll(new LockState(1, true, now.AddMinutes(30)), now);
        Assert.True(effective.Restricted);
        Assert.Null(effective.UntilUtc);
        Assert.Equal([RestrictionKind.ManualLock, RestrictionKind.ScheduledRestriction], sources);

        var clock = new MutableClock { Now = now };
        using var manager = new LockManager(
            clock, new MemoryLockStore(),
            namedPipeEnabled: true, lanEnabled: true, serviceEnvironment: "Production");
        var status = await manager.GetStatusAsync();
        Assert.True(status.NamedPipeEnabled);
        Assert.True(status.LanEnabled);
        Assert.Equal("Production", status.ServiceEnvironment);
    }

    // --- 5. End-to-End TestServer + FocusLockApiClient Integration ---

    [Fact]
    public async Task EndToEndPolicyExtensionBonusAndAuditEndpointsWorkViaAuthenticatedClient()
    {
        await using var api = await PolicyApiFixture.StartAsync(tempDir);

        // 1. Lock immediate + Extend + Cap rejection
        var locked = await api.Client.LockAsync(60, immediate: true);
        Assert.True(locked.Locked);
        Assert.Contains("ManualLock", locked.ActiveRestrictions);

        var extended = await api.Client.ExtendLockAsync(30);
        Assert.Equal(locked.LockUntilUtc!.Value.AddMinutes(30), extended.LockUntilUtc);

        await api.Client.UnlockAsync();
        var extendUnlockedError = await Assert.ThrowsAsync<FocusLockApiException>(() => api.Client.ExtendLockAsync(10));
        Assert.Equal(HttpStatusCode.Conflict, extendUnlockedError.StatusCode);

        // 2. Schedule GET / PUT + validation error
        var defaultSchedule = await api.Client.GetScheduleAsync();
        Assert.False(defaultSchedule.Enabled);

        var savedSchedule = await api.Client.SaveScheduleAsync(new SchedulePolicyConfig(
            true, "UTC", [new ScheduleWindow(DayOfWeek.Sunday, "22:00", "06:00")]));
        Assert.True(savedSchedule.Enabled);
        Assert.Single(savedSchedule.RestrictedWindows);
        Assert.Equal(savedSchedule.RestrictedWindows[0], (await api.Client.GetScheduleAsync()).RestrictedWindows[0]);

        var badScheduleError = await Assert.ThrowsAsync<FocusLockApiException>(() =>
            api.Client.SaveScheduleAsync(new SchedulePolicyConfig(true, "Not/A_Real_Zone", [])));
        Assert.Equal(HttpStatusCode.BadRequest, badScheduleError.StatusCode);

        // 3. Quota GET / PUT -> exhaust -> auto-lock -> GrantBonus -> auto-unlock
        var quotaStatus = await api.Client.SaveQuotaAsync(new DailyQuotaConfig(true, 5, 5, "UTC"));
        Assert.True(quotaStatus.Config.Enabled);
        Assert.Equal(5, quotaStatus.Today.LimitMinutesToday);
        Assert.Equal(14, quotaStatus.History.Count);

        var manager = api.App.Services.GetRequiredService<LockManager>();
        for (var i = 0; i < 5; i++)
        {
            api.Clock.UtcNow += TimeSpan.FromSeconds(60);
            await manager.ReconcileAsync();
        }
        var exhaustedStatus = await api.Client.GetStatusAsync();
        Assert.True(exhaustedStatus.Locked);
        Assert.False(api.Accounts.Target!.Enabled);
        Assert.Contains("DailyAllowance", exhaustedStatus.ActiveRestrictions);

        var afterBonus = await api.Client.GrantBonusAsync(20);
        Assert.Equal(20, afterBonus.Today.BonusMinutesToday);
        Assert.False(afterBonus.Today.QuotaExhausted);

        var unlockedAfterBonus = await api.Client.GetStatusAsync();
        Assert.False(unlockedAfterBonus.Locked);
        Assert.True(api.Accounts.Target.Enabled);

        var badQuotaError = await Assert.ThrowsAsync<FocusLockApiException>(() =>
            api.Client.SaveQuotaAsync(new DailyQuotaConfig(true, 2, 10, "UTC")));
        Assert.Equal(HttpStatusCode.BadRequest, badQuotaError.StatusCode);

        // 4. Hash-chained Audit GET
        var audit = await api.Client.GetAuditAsync();
        Assert.True(audit.ChainValid);
        Assert.True(audit.VerifiedEntries >= 4);
        Assert.Null(audit.BrokenAtIndex);
        Assert.Equal(audit.VerifiedEntries, audit.Entries.Count);
        Assert.True(audit.Entries[0].Sequence > audit.Entries[^1].Sequence);

        // 5. Unauthenticated requests fail closed on all new endpoints
        foreach (var (method, path) in new[]
        {
            ("POST", "/api/lock/extend"),
            ("GET", "/api/policies/schedule"),
            ("PUT", "/api/policies/schedule"),
            ("GET", "/api/policies/quota"),
            ("PUT", "/api/policies/quota"),
            ("POST", "/api/policies/bonus"),
            ("GET", "/api/audit")
        })
        {
            using var unauthReq = new HttpRequestMessage(new HttpMethod(method), path);
            using var unauthResp = await api.Http.SendAsync(unauthReq);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(tempDir))
            Directory.Delete(tempDir, recursive: true);
    }

    private sealed class PolicyFixture
    {
        public const string TargetSid = "S-1-5-21-1-2-3-1001";
        public const string OtherSid = "S-1-5-21-1-2-3-1002";
        public MutableClock Clock { get; } = new();
        public MemoryLockStore Store { get; } = new();
        public FakePolicyAccounts Accounts { get; } = new();
        public RecordingAudit Audit { get; } = new();
        public RecordingNotifier Notifier { get; } = new();
        public UsageTracker Usage { get; } = new(new InMemoryPolicyStore());
        public LockManager Manager { get; }

        public PolicyFixture(int gracePeriodSeconds = 0)
        {
            var settings = new AccountEnforcementSettings
            {
                Enabled = true,
                DryRun = false,
                TargetUsername = "FocusLockTest",
                RecoveryAdminUsername = "RecoveryAdmin"
            };
            Manager = new LockManager(
                Clock, Store, settings, Accounts,
                NullLogger<LockManager>.Instance, Audit,
                usage: Usage, notifier: Notifier, gracePeriodSeconds: gracePeriodSeconds);
        }
    }

    private sealed class PolicyApiFixture : IAsyncDisposable
    {
        public MutableClock Clock { get; } = new();
        public TestSecretStore Secrets { get; } = new();
        public FakePolicyAccounts Accounts { get; } = new();
        public MemoryLockStore Store { get; } = new();
        public WebApplication App { get; private set; } = null!;
        public HttpClient Http { get; private set; } = null!;
        public FocusLockApiClient Client { get; private set; } = null!;

        public static async Task<PolicyApiFixture> StartAsync(string stateDirectory)
        {
            var f = new PolicyApiFixture();
            var serviceSettings = new ServiceSettings { StateDirectory = stateDirectory };
            var policyStore = new JsonPolicyStore(serviceSettings, NullLogger<JsonPolicyStore>.Instance);
            var usage = new UsageTracker(policyStore);
            var audit = new FileSecurityAudit(f.Clock, serviceSettings, NullLogger<FileSecurityAudit>.Instance);
            var manager = new LockManager(
                f.Clock, f.Store,
                new AccountEnforcementSettings { Enabled = true, DryRun = false, TargetUsername = "FocusLockTest" },
                f.Accounts, NullLogger<LockManager>.Instance, audit, usage: usage);
            await manager.InitializeAsync();

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
            builder.Logging.ClearProviders();
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton<IClock>(f.Clock);
            builder.Services.AddSingleton<ISecretStore>(f.Secrets);
            builder.Services.AddSingleton<INonceStore>(new NonceStore(f.Clock));
            builder.Services.AddSingleton<IRequestAuthenticator, RequestAuthenticator>();
            builder.Services.AddSingleton<ISecurityAudit>(audit);
            builder.Services.AddSingleton(manager);

            f.App = builder.Build();
            f.App.UseRouting();
            f.App.UseMiddleware<AuthenticationMiddleware>();
            f.App.MapFocusLockApi();
            await f.App.StartAsync();
            f.Http = f.App.GetTestClient();
            f.Client = new FocusLockApiClient(f.Http, f.Secrets, () => f.Clock.UtcNow);
            return f;
        }

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await App.DisposeAsync();
        }
    }

    private sealed class MutableClock : IClock
    {
        public DateTimeOffset Now = new(2026, 1, 5, 12, 0, 0, TimeSpan.Zero); // Monday
        public DateTimeOffset UtcNow { get => Now; set => Now = value; }
    }

    private sealed class MemoryLockStore : ILockStateStore
    {
        public LockState State = LockState.Unlocked;
        public Task<LockState> LoadAsync(CancellationToken ct) => Task.FromResult(State);
        public Task SaveAsync(LockState state, CancellationToken ct) { State = state; return Task.CompletedTask; }
    }

    private sealed class RecordingAudit : ISecurityAudit
    {
        public List<(SecurityEvent Event, string? ReasonCode)> Entries { get; } = [];
        public void Record(SecurityEvent kind, string? reasonCode = null) => Entries.Add((kind, reasonCode));
    }

    private sealed class RecordingNotifier : ISessionNotifier
    {
        public int Calls { get; private set; }
        public int LastGraceSeconds { get; private set; }
        public void NotifyTargetSessions(AccountDetails target, IAccountManager accounts, int graceSeconds)
        {
            Calls++;
            LastGraceSeconds = graceSeconds;
        }
    }

    private sealed class FakePolicyAccounts : IAccountManager
    {
        public AccountDetails? Target = new("FocusLockTest", PolicyFixture.TargetSid, true, true, false, false, false);
        public List<AccountSession> Sessions = [new(0, PolicyFixture.TargetSid), new(3, PolicyFixture.TargetSid), new(9, PolicyFixture.OtherSid)];
        public int DisableCalls, EnableCalls, LogoffCalls;

        public AccountDetails? GetTargetAccount() => Target;
        public IReadOnlyList<AccountSession> GetInteractiveSessions() => Sessions;
        public void DisableTarget(string expectedSid) { Assert.Equal(PolicyFixture.TargetSid, expectedSid); Target = Target! with { Enabled = false }; DisableCalls++; }
        public void EnableTarget(string expectedSid) { Assert.Equal(PolicyFixture.TargetSid, expectedSid); Target = Target! with { Enabled = true }; EnableCalls++; }
        public void LogOffTargetSession(int sessionId, string expectedSid) { Assert.Equal(PolicyFixture.TargetSid, expectedSid); LogoffCalls++; }
    }
}
