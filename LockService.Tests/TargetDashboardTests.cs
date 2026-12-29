using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using LockService.Policies;
using LockService.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shared;
using Xunit;

namespace LockService.Tests;

public sealed class TargetDashboardTests : IDisposable
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), "FocusLockTargetDashboardTests", Guid.NewGuid().ToString("N"));

    // --- 1. TargetDashboardSettings Validation ---

    [Fact]
    public void TargetDashboardSettingsDefaultsAndValidBoundsPassValidation()
    {
        var defaults = new TargetDashboardSettings();
        Assert.True(defaults.Enabled);
        Assert.True(defaults.AllowSelfLock);
        Assert.Equal(1, defaults.SelfLockMinMinutes);
        Assert.Equal(480, defaults.SelfLockMaxMinutes);
        Assert.Equal(10, defaults.SelfLockGraceSeconds);
        defaults.Validate();

        new TargetDashboardSettings
        {
            SelfLockMinMinutes = 1,
            SelfLockMaxMinutes = 720,
            SelfLockGraceSeconds = 0
        }.Validate();

        new TargetDashboardSettings
        {
            SelfLockMinMinutes = 60,
            SelfLockMaxMinutes = 60,
            SelfLockGraceSeconds = 600
        }.Validate();
    }

    [Theory]
    [InlineData(0, 60, 10)]
    [InlineData(-1, 60, 10)]
    [InlineData(721, 721, 10)]
    [InlineData(30, 15, 10)]
    [InlineData(1, 721, 10)]
    [InlineData(1, 60, -1)]
    [InlineData(1, 60, 601)]
    public void TargetDashboardSettingsRejectsOutOfRangeValues(int min, int max, int grace)
    {
        var settings = new TargetDashboardSettings
        {
            SelfLockMinMinutes = min,
            SelfLockMaxMinutes = max,
            SelfLockGraceSeconds = grace
        };

        Assert.Throws<InvalidOperationException>(() => settings.Validate());
    }

    // --- 2. SchedulePolicyEvaluator.GetNextRestrictedWindow ---

    [Fact]
    public void GetNextRestrictedWindowComputesTodayUpcomingWindow()
    {
        // Monday 2026-01-05 18:00 UTC
        var now = new DateTimeOffset(2026, 1, 5, 18, 0, 0, TimeSpan.Zero);
        var config = new SchedulePolicyConfig(true, "UTC",
        [
            new ScheduleWindow(DayOfWeek.Monday, "21:30", "07:00"),
            new ScheduleWindow(DayOfWeek.Friday, "22:00", "07:00")
        ]);

        var (startUtc, label) = SchedulePolicyEvaluator.GetNextRestrictedWindow(config, now);
        Assert.Equal(new DateTimeOffset(2026, 1, 5, 21, 30, 0, TimeSpan.Zero), startUtc);
        Assert.Equal("Today 21:30\u201307:00", label);
    }

    [Fact]
    public void GetNextRestrictedWindowWrapsToFutureDayAndNextWeek()
    {
        // Tuesday 2026-01-06 10:00 UTC -> next window is Friday 2026-01-09 22:00
        var tuesday = new DateTimeOffset(2026, 1, 6, 10, 0, 0, TimeSpan.Zero);
        var config = new SchedulePolicyConfig(true, "UTC",
        [
            new ScheduleWindow(DayOfWeek.Friday, "22:00", "07:00")
        ]);

        var (friStart, friLabel) = SchedulePolicyEvaluator.GetNextRestrictedWindow(config, tuesday);
        Assert.Equal(new DateTimeOffset(2026, 1, 9, 22, 0, 0, TimeSpan.Zero), friStart);
        Assert.Equal("Fri 22:00\u201307:00", friLabel);

        // Monday 2026-01-05 18:00 UTC with only Monday 09:00-17:00 -> wraps to next Monday 2026-01-12 09:00
        var mondayOnly = new SchedulePolicyConfig(true, "UTC",
        [
            new ScheduleWindow(DayOfWeek.Monday, "09:00", "17:00")
        ]);
        var (nextMonStart, nextMonLabel) = SchedulePolicyEvaluator.GetNextRestrictedWindow(
            mondayOnly,
            new DateTimeOffset(2026, 1, 5, 18, 0, 0, TimeSpan.Zero));
        Assert.Equal(new DateTimeOffset(2026, 1, 12, 9, 0, 0, TimeSpan.Zero), nextMonStart);
        Assert.Equal("Mon 09:00\u201317:00", nextMonLabel);
    }

    [Fact]
    public void GetNextRestrictedWindowReturnsNullWhenDisabledEmptyOrCurrentlyRestricted()
    {
        var now = new DateTimeOffset(2026, 1, 5, 22, 0, 0, TimeSpan.Zero); // Monday 22:00

        var disabled = new SchedulePolicyConfig(false, "UTC", [new ScheduleWindow(DayOfWeek.Monday, "23:00", "07:00")]);
        Assert.Equal((null, null), SchedulePolicyEvaluator.GetNextRestrictedWindow(disabled, now));

        var empty = new SchedulePolicyConfig(true, "UTC", []);
        Assert.Equal((null, null), SchedulePolicyEvaluator.GetNextRestrictedWindow(empty, now));

        // Currently restricted by Monday 21:30-07:00
        var activeNow = new SchedulePolicyConfig(true, "UTC",
        [
            new ScheduleWindow(DayOfWeek.Monday, "21:30", "07:00"),
            new ScheduleWindow(DayOfWeek.Tuesday, "21:30", "07:00")
        ]);
        Assert.Equal((null, null), SchedulePolicyEvaluator.GetNextRestrictedWindow(activeNow, now));

        // Also currently restricted during overnight wrap on Tuesday 06:30
        var tuesdayEarly = new DateTimeOffset(2026, 1, 6, 6, 30, 0, TimeSpan.Zero);
        Assert.Equal((null, null), SchedulePolicyEvaluator.GetNextRestrictedWindow(activeNow, tuesdayEarly));
    }

    [Fact]
    public void GetNextRestrictedWindowIsDstSafeAcrossSpringForwardAndFallBack()
    {
        var eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        var config = new SchedulePolicyConfig(true, eastern.Id,
        [
            new ScheduleWindow(DayOfWeek.Sunday, "01:30", "04:00")
        ]);

        // Fall-back Sunday 2026-11-01: 01:00 EDT = 05:00 UTC; 01:30 EDT = 05:30 UTC (earlier offset)
        var beforeFallBack = new DateTimeOffset(2026, 11, 1, 5, 0, 0, TimeSpan.Zero);
        var (fallStart, fallLabel) = SchedulePolicyEvaluator.GetNextRestrictedWindow(config, beforeFallBack);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 5, 30, 0, TimeSpan.Zero), fallStart);
        Assert.Equal("Today 01:30\u201304:00", fallLabel);

        // Spring-forward Sunday 2026-03-08: 02:30 doesn't exist -> snaps to 03:00 EDT = 07:00 UTC
        var springConfig = new SchedulePolicyConfig(true, eastern.Id,
        [
            new ScheduleWindow(DayOfWeek.Sunday, "02:30", "04:00")
        ]);
        var beforeSpring = new DateTimeOffset(2026, 3, 8, 6, 0, 0, TimeSpan.Zero); // 01:00 EST
        var (springStart, springLabel) = SchedulePolicyEvaluator.GetNextRestrictedWindow(springConfig, beforeSpring);
        Assert.Equal(new DateTimeOffset(2026, 3, 8, 7, 0, 0, TimeSpan.Zero), springStart);
        Assert.Equal("Today 02:30\u201304:00", springLabel);
    }

    // --- 3. PolicyStore Backward Compatibility & UsageTracker Stats ---

    [Fact]
    public async Task JsonPolicyStoreLoadsLegacyDocumentWithoutSelfLockFieldsAndPreservesNewCounts()
    {
        Directory.CreateDirectory(tempDir);
        var policyPath = Path.Combine(tempDir, "policies.json");
        await File.WriteAllTextAsync(policyPath, """
            {
              "schemaVersion": 1,
              "schedule": { "enabled": false, "timeZoneId": "UTC", "restrictedWindows": [] },
              "dailyQuota": { "enabled": true, "weekdayLimitMinutes": 60, "weekendLimitMinutes": 120, "timeZoneId": "UTC" },
              "dailyUsage": { "2026-01-05": { "usedSeconds": 1200, "bonusMinutes": 10 } }
            }
            """);

        var store = new JsonPolicyStore(new ServiceSettings { StateDirectory = tempDir }, NullLogger<JsonPolicyStore>.Instance);
        var loaded = await store.LoadAsync();
        Assert.Equal(0, loaded.SelfLockCount);
        Assert.Equal(0, loaded.TotalSelfLockMinutes);
        Assert.Equal(1200, loaded.DailyUsage["2026-01-05"].UsedSeconds);

        using var tracker = new UsageTracker(store);
        await tracker.InitializeAsync();
        await tracker.RecordSelfLockAsync(25);
        await tracker.RecordSelfLockAsync(45);
        // Updating schedule/quota/bonus must preserve SelfLockCount and TotalSelfLockMinutes.
        await tracker.UpdateScheduleAsync(new SchedulePolicyConfig(true, "UTC", [new ScheduleWindow(DayOfWeek.Monday, "22:00", "07:00")]));
        await tracker.GrantBonusAsync(15, new DateTimeOffset(2026, 1, 5, 12, 0, 0, TimeSpan.Zero));

        using var reloadedTracker = new UsageTracker(store);
        await reloadedTracker.InitializeAsync();
        var stats = reloadedTracker.GetTargetStats(new DateTimeOffset(2026, 1, 5, 12, 0, 0, TimeSpan.Zero));
        Assert.Equal(2, stats.SelfLockCount);
        Assert.Equal(70, stats.TotalSelfLockMinutes);
        Assert.Equal(25, stats.BonusMinutesToday);
    }

    [Fact]
    public async Task UsageTrackerComputesAccurateTargetStatsSevenDayAverageAndUnderLimitStreak()
    {
        var store = new InMemoryPolicyStore();
        // Today is Monday 2026-01-12; weekday limit = 60m, weekend limit = 120m
        var usage = new Dictionary<string, StoredDailyUsage>(StringComparer.Ordinal)
        {
            ["2026-01-06"] = new(40 * 60, 0),  // Tue (6 days ago): 40m <= 60m
            ["2026-01-07"] = new(50 * 60, 0),  // Wed (5 days ago): 50m <= 60m
            ["2026-01-08"] = new(90 * 60, 0),  // Thu (4 days ago): 90m > 60m (BREAKS STREAK!)
            ["2026-01-09"] = new(55 * 60, 0),  // Fri (3 days ago): 55m <= 60m (streak day 4)
            ["2026-01-10"] = new(130 * 60, 15),// Sat (2 days ago): 130m <= 120+15=135m (bonus keeps streak!)
            ["2026-01-11"] = new(100 * 60, 0), // Sun (yesterday): 100m <= 120m
            ["2026-01-12"] = new(30 * 60, 10), // Mon (today): 30m used, limit 60m + 10m bonus = 70m
        };
        await store.SaveAsync(new PolicyDocument(
            1,
            SchedulePolicyConfig.Default,
            new DailyQuotaConfig(true, 60, 120, "UTC"),
            usage)
        {
            SelfLockCount = 3,
            TotalSelfLockMinutes = 125
        });

        using var tracker = new UsageTracker(store);
        await tracker.InitializeAsync();
        var now = new DateTimeOffset(2026, 1, 12, 15, 0, 0, TimeSpan.Zero);
        var stats = tracker.GetTargetStats(now);

        Assert.Equal(30, stats.UsedMinutesToday);
        Assert.Equal(40, stats.RemainingMinutesToday);
        Assert.Equal(60, stats.DailyLimitMinutesToday);
        Assert.Equal(10, stats.BonusMinutesToday);
        Assert.Equal(42.9, stats.UsagePercentageToday); // 30/70 * 100 = 42.857... -> 42.9
        Assert.Equal(40 + 50 + 90 + 55 + 130 + 100 + 30, stats.SevenDayTotalMinutes); // 495
        Assert.Equal(71, stats.SevenDayAverageMinutes); // Round(495 / 7.0) = 71
        Assert.Equal(4, stats.UnderLimitStreakDays); // Fri, Sat (with bonus), Sun, Mon
        Assert.Equal(3, stats.SelfLockCount);
        Assert.Equal(125, stats.TotalSelfLockMinutes);
        Assert.Equal(14, stats.History.Count);

        // Disabling daily quota sets UnderLimitStreakDays to 0.
        await tracker.UpdateQuotaAsync(new DailyQuotaConfig(false, 60, 120, "UTC"));
        var disabledStats = tracker.GetTargetStats(now);
        Assert.Equal(0, disabledStats.UnderLimitStreakDays);
    }

    // --- 4. Loopback Dashboard Endpoint & Least-Privilege Data ---

    [Fact]
    public async Task LoopbackDashboardReturnsAccurateDataAndLeaksNoAdminInternals()
    {
        await using var f = await TargetApiFixture.StartAsync(tempDir);
        f.Clock.Now = new DateTimeOffset(2026, 1, 12, 18, 0, 0, TimeSpan.Zero); // Monday 18:00 UTC

        await f.Manager.UpdateQuotaAsync(new DailyQuotaConfig(true, 90, 150, "UTC"));
        await f.Manager.UpdateScheduleAsync(new SchedulePolicyConfig(true, "UTC",
        [
            new ScheduleWindow(DayOfWeek.Monday, "21:30", "07:00"),
            new ScheduleWindow(DayOfWeek.Friday, "22:00", "07:00")
        ]));
        await f.Usage.RecordActiveTickAsync(f.Clock.Now, TimeSpan.FromSeconds(60), targetHasActiveSession: true);
        await f.Usage.RecordSelfLockAsync(20);

        using var response = await f.Http.GetAsync("/api/target/dashboard");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var rawJson = await response.Content.ReadAsStringAsync();
        // Verify ZERO admin internals leak into the target dashboard response.
        Assert.DoesNotContain("SecretRecoveryAdmin", rawJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Recover-TargetAccount", rawJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("audit", rawJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret", rawJson, StringComparison.OrdinalIgnoreCase);

        var dto = JsonSerializer.Deserialize<TargetDashboardDto>(rawJson, WebJson);
        Assert.NotNull(dto);
        Assert.Equal(Environment.MachineName, dto.MachineName);
        Assert.Equal("FocusLockTarget", dto.TargetUsername);
        Assert.False(dto.Locked);
        Assert.True(dto.SelfLockAllowed);
        Assert.Equal(1, dto.SelfLockMinMinutes);
        Assert.Equal(480, dto.SelfLockMaxMinutes);
        Assert.Equal(10, dto.SelfLockGraceSeconds);
        Assert.True(dto.ScheduleEnabled);
        Assert.False(dto.CurrentlyRestrictedBySchedule);
        Assert.Equal(new DateTimeOffset(2026, 1, 12, 21, 30, 0, TimeSpan.Zero), dto.NextRestrictedWindowStartUtc);
        Assert.Equal("Today 21:30\u201307:00", dto.NextRestrictedWindowLabel);
        Assert.Equal(2, dto.WeeklySchedule.Count);
        Assert.True(dto.DailyQuota.Enabled);
        Assert.Equal(1, dto.Stats.UsedMinutesToday);
        Assert.Equal(89, dto.Stats.RemainingMinutesToday);
        Assert.Equal(14, dto.Stats.UnderLimitStreakDays);
        Assert.Equal(1, dto.Stats.SelfLockCount);
        Assert.Equal(20, dto.Stats.TotalSelfLockMinutes);
        Assert.Equal(14, dto.Stats.History.Count);
    }

    // --- 5. Strict Local-Only Access Enforcement ---

    [Theory]
    [InlineData("192.168.1.50")]
    [InlineData("10.0.0.5")]
    [InlineData("::ffff:192.168.1.50")]
    public async Task NonLoopbackRemoteIpIsRejectedWith403OnBothTargetEndpoints(string remoteIpText)
    {
        await using var f = await TargetApiFixture.StartAsync(
            tempDir,
            simulatedRemoteIp: IPAddress.Parse(remoteIpText));

        using var getResp = await f.Http.GetAsync("/api/target/dashboard");
        Assert.Equal(HttpStatusCode.Forbidden, getResp.StatusCode);
        var getError = await getResp.Content.ReadFromJsonAsync<ApiResult>(WebJson);
        Assert.Equal(new ApiResult(false, "Target dashboard endpoints are only accessible locally."), getError);

        using var postContent = new StringContent("{\"durationMinutes\":15}", Encoding.UTF8, "application/json");
        using var postResp = await f.Http.PostAsync("/api/target/self-lock", postContent);
        Assert.Equal(HttpStatusCode.Forbidden, postResp.StatusCode);
        var postError = await postResp.Content.ReadFromJsonAsync<ApiResult>(WebJson);
        Assert.Equal(new ApiResult(false, "Target dashboard endpoints are only accessible locally."), postError);

        Assert.Equal(0, f.Accounts.DisableCalls);
        Assert.False(f.Store.State.Locked);
    }

    [Fact]
    public async Task HttpsLanRequestAndNonLoopbackHostHeaderAreRejectedWith403WhileLoopbackIpsSucceed()
    {
        // Simulated HTTPS request (LAN port) -> 403
        await using (var httpsFixture = await TargetApiFixture.StartAsync(
            Path.Combine(tempDir, "https"),
            simulatedRemoteIp: IPAddress.Loopback,
            simulateHttps: true))
        {
            using var resp = await httpsFixture.Http.GetAsync("/api/target/dashboard");
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }

        // Loopback IPv4 with non-loopback Host header -> 403; loopback Host -> 200
        await using (var ipv4Fixture = await TargetApiFixture.StartAsync(
            Path.Combine(tempDir, "ipv4"),
            simulatedRemoteIp: IPAddress.Loopback))
        {
            using var badHostReq = new HttpRequestMessage(HttpMethod.Get, "/api/target/dashboard");
            badHostReq.Headers.Host = "192.168.1.50:42831";
            using var badHostResp = await ipv4Fixture.Http.SendAsync(badHostReq);
            Assert.Equal(HttpStatusCode.Forbidden, badHostResp.StatusCode);

            using var okResp = await ipv4Fixture.Http.GetAsync("/api/target/dashboard");
            Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
        }

        // Loopback IPv6 ::1 -> 200
        await using (var ipv6Fixture = await TargetApiFixture.StartAsync(
            Path.Combine(tempDir, "ipv6"),
            simulatedRemoteIp: IPAddress.IPv6Loopback))
        {
            using var okResp = await ipv6Fixture.Http.GetAsync("/api/target/dashboard");
            Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
        }

        // Defense-in-depth: requests arriving on Lan.FamilyHttpsPort or Lan.HttpsPort are rejected even on loopback HTTP!
        var lanSettings = new LanSecuritySettings
        {
            Enabled = true,
            HttpsPort = 42832,
            FamilyPortalEnabled = true,
            FamilyHttpsPort = 42833
        };
        await using (var familyPortFixture = await TargetApiFixture.StartAsync(
            Path.Combine(tempDir, "family-port"),
            simulatedRemoteIp: IPAddress.Loopback,
            simulatedLocalPort: 42833,
            lanSettings: lanSettings))
        {
            using var dashResp = await familyPortFixture.Http.GetAsync("/api/target/dashboard");
            Assert.Equal(HttpStatusCode.Forbidden, dashResp.StatusCode);

            using var lockResp = await familyPortFixture.Http.PostAsync(
                "/api/target/self-lock",
                new StringContent("{\"durationMinutes\":15}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Forbidden, lockResp.StatusCode);
        }

        await using (var lanPortFixture = await TargetApiFixture.StartAsync(
            Path.Combine(tempDir, "lan-port"),
            simulatedRemoteIp: IPAddress.Loopback,
            simulatedLocalPort: 42832,
            lanSettings: lanSettings))
        {
            using var dashResp = await lanPortFixture.Http.GetAsync("/api/target/dashboard");
            Assert.Equal(HttpStatusCode.Forbidden, dashResp.StatusCode);
        }

        await using (var localHttpPortFixture = await TargetApiFixture.StartAsync(
            Path.Combine(tempDir, "local-http-port"),
            simulatedRemoteIp: IPAddress.Loopback,
            simulatedLocalPort: 42831,
            lanSettings: lanSettings))
        {
            using var dashResp = await localHttpPortFixture.Http.GetAsync("/api/target/dashboard");
            Assert.Equal(HttpStatusCode.OK, dashResp.StatusCode);
        }
    }

    // --- 6. Self-Lock Execution, Grace Period, DryRun, Audit & Persistence ---

    [Fact]
    public async Task SelfLockImmediateLocksFakeAccountAuditsSanitizedReasonAndPersistsStatsAcrossReload()
    {
        var targetSettings = new TargetDashboardSettings { SelfLockGraceSeconds = 0 };
        await using var f = await TargetApiFixture.StartAsync(tempDir, targetSettings: targetSettings);

        var body = JsonSerializer.Serialize(new { durationMinutes = 30, reason = "Deep work\r\n|INJECT" });
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await f.Http.PostAsync("/api/target/self-lock", content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<TargetSelfLockResponse>(WebJson);
        Assert.NotNull(result);
        Assert.True(result.Accepted);
        Assert.True(result.Locked);
        Assert.False(result.GraceWarningActive);
        Assert.Equal(0, result.GraceRemainingSeconds);
        Assert.Equal(f.Clock.Now.AddMinutes(30), result.LockUntilUtc);
        Assert.Equal(1800, result.RemainingSeconds);

        Assert.Equal(1, f.Accounts.DisableCalls);
        Assert.Equal(1, f.Accounts.LogoffCalls);
        Assert.False(f.Accounts.Target!.Enabled);

        Assert.Contains(f.Audit.Entries, e => e.Event == SecurityEvent.LockAccepted && e.ReasonCode == "SelfLock:Deep workINJECT");

        // Reload JsonPolicyStore from disk and verify SelfLockCount & TotalSelfLockMinutes survived!
        var reloadedStore = new JsonPolicyStore(new ServiceSettings { StateDirectory = tempDir }, NullLogger<JsonPolicyStore>.Instance);
        using var reloadedUsage = new UsageTracker(reloadedStore);
        await reloadedUsage.InitializeAsync();
        var reloadedStats = reloadedUsage.GetTargetStats(f.Clock.Now);
        Assert.Equal(1, reloadedStats.SelfLockCount);
        Assert.Equal(30, reloadedStats.TotalSelfLockMinutes);
    }

    [Fact]
    public async Task SelfLockWithGracePeriodWarnsTargetAndEnforcesAfterGraceExpires()
    {
        var targetSettings = new TargetDashboardSettings { SelfLockGraceSeconds = 10 };
        await using var f = await TargetApiFixture.StartAsync(tempDir, targetSettings: targetSettings);

        using var content = new StringContent("{\"durationMinutes\":20}", Encoding.UTF8, "application/json");
        using var response = await f.Http.PostAsync("/api/target/self-lock", content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<TargetSelfLockResponse>(WebJson);
        Assert.NotNull(result);
        Assert.True(result.Accepted);
        Assert.False(result.Locked);
        Assert.True(result.GraceWarningActive);
        Assert.Equal(10, result.GraceRemainingSeconds);
        Assert.Equal(1, f.Notifier.Calls);
        Assert.Equal(10, f.Notifier.LastGraceSeconds);
        Assert.True(f.Accounts.Target!.Enabled);
        Assert.Contains(f.Audit.Entries, e => e.Event == SecurityEvent.LockAccepted && e.ReasonCode == "SelfLock");

        // Advance past 10s grace window and reconcile -> target account is disabled and logged off!
        f.Clock.Now += TimeSpan.FromSeconds(10);
        await f.Manager.ReconcileAsync();

        Assert.False(f.Accounts.Target.Enabled);
        Assert.Equal(1, f.Accounts.DisableCalls);
        Assert.Equal(1, f.Accounts.LogoffCalls);
    }

    [Fact]
    public async Task SelfLockRespectsDryRunWithoutDisablingAccount()
    {
        var targetSettings = new TargetDashboardSettings { SelfLockGraceSeconds = 0 };
        await using var f = await TargetApiFixture.StartAsync(tempDir, dryRun: true, targetSettings: targetSettings);

        using var content = new StringContent("{\"durationMinutes\":15}", Encoding.UTF8, "application/json");
        using var response = await f.Http.PostAsync("/api/target/self-lock", content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<TargetSelfLockResponse>(WebJson);
        Assert.NotNull(result);
        Assert.True(result.Accepted);
        Assert.True(result.Locked);
        Assert.Equal(0, f.Accounts.DisableCalls);
        Assert.Equal(0, f.Accounts.LogoffCalls);
        Assert.True(f.Accounts.Target!.Enabled);
        Assert.True(f.Store.State.SimulatedEnforcement);
        Assert.Equal(1, f.Usage.GetTargetStats(f.Clock.Now).SelfLockCount);
        Assert.Equal(15, f.Usage.GetTargetStats(f.Clock.Now).TotalSelfLockMinutes);
    }

    // --- 7. Never Shorten Active Lock, Allow Extending Shorter Lock ---

    [Fact]
    public async Task SelfLockCannotShortenExistingLongerLockAndCanExtendExistingShorterLock()
    {
        var targetSettings = new TargetDashboardSettings { SelfLockGraceSeconds = 0 };
        await using var f = await TargetApiFixture.StartAsync(tempDir, targetSettings: targetSettings);

        // Admin locks for 60 minutes.
        var initialStatus = await f.Manager.LockAsync(60, immediate: true);
        var originalDeadline = initialStatus.LockUntilUtc!.Value;
        Assert.False(f.Accounts.Target!.Enabled);

        // Self-lock for 30 minutes (shorter) -> 409 Conflict, deadline preserved!
        using (var shorterContent = new StringContent("{\"durationMinutes\":30}", Encoding.UTF8, "application/json"))
        using (var shorterResp = await f.Http.PostAsync("/api/target/self-lock", shorterContent))
        {
            Assert.Equal(HttpStatusCode.Conflict, shorterResp.StatusCode);
            var err = await shorterResp.Content.ReadFromJsonAsync<ApiResult>(WebJson);
            Assert.NotNull(err);
            Assert.False(err.Success);
            Assert.Contains("cannot shorten", err.Message, StringComparison.OrdinalIgnoreCase);
        }

        // Self-lock for 60 minutes (equal, not later) -> 409 Conflict, deadline preserved!
        using (var equalContent = new StringContent("{\"durationMinutes\":60}", Encoding.UTF8, "application/json"))
        using (var equalResp = await f.Http.PostAsync("/api/target/self-lock", equalContent))
        {
            Assert.Equal(HttpStatusCode.Conflict, equalResp.StatusCode);
        }

        Assert.Equal(originalDeadline, f.Store.State.LockUntilUtc);
        Assert.Equal(0, f.Usage.GetTargetStats(f.Clock.Now).SelfLockCount);
        Assert.False(f.Accounts.Target.Enabled);

        // Self-lock for 90 minutes (longer) -> 200 OK, extends deadline to now + 90m!
        using (var longerContent = new StringContent("{\"durationMinutes\":90,\"reason\":\"Finish exam\"}", Encoding.UTF8, "application/json"))
        using (var longerResp = await f.Http.PostAsync("/api/target/self-lock", longerContent))
        {
            Assert.Equal(HttpStatusCode.OK, longerResp.StatusCode);
            var extended = await longerResp.Content.ReadFromJsonAsync<TargetSelfLockResponse>(WebJson);
            Assert.NotNull(extended);
            Assert.True(extended.Accepted);
            Assert.True(extended.Locked);
            Assert.Equal(f.Clock.Now.AddMinutes(90), extended.LockUntilUtc);
        }

        Assert.Equal(f.Clock.Now.AddMinutes(90), f.Store.State.LockUntilUtc);
        Assert.Equal(1, f.Usage.GetTargetStats(f.Clock.Now).SelfLockCount);
        Assert.Equal(90, f.Usage.GetTargetStats(f.Clock.Now).TotalSelfLockMinutes);
        Assert.Contains(f.Audit.Entries, e => e.Event == SecurityEvent.LockAccepted && e.ReasonCode == "SelfLock:Finish exam");
    }

    [Fact]
    public async Task SelfLockCannotShortenCompositeScheduleOrPendingGraceOrPolicyDrivenGrace()
    {
        // 1. Active short manual lock (10m) + longer active schedule window (120m: Monday 12:00-14:00 UTC)
        //    -> SelfLock(30) MUST be refused (409), while SelfLock(180) succeeds!
        var targetSettings = new TargetDashboardSettings { SelfLockGraceSeconds = 0 };
        await using (var f = await TargetApiFixture.StartAsync(Path.Combine(tempDir, "composite"), targetSettings: targetSettings))
        {
            f.Clock.Now = new DateTimeOffset(2026, 1, 12, 12, 0, 0, TimeSpan.Zero); // Monday 12:00 UTC
            await f.Manager.LockAsync(10, immediate: true);
            await f.Manager.UpdateScheduleAsync(new SchedulePolicyConfig(true, "UTC",
            [
                new ScheduleWindow(DayOfWeek.Monday, "12:00", "14:00")
            ]));

            using (var shortResp = await f.Http.PostAsync(
                "/api/target/self-lock",
                new StringContent("{\"durationMinutes\":30}", Encoding.UTF8, "application/json")))
            {
                Assert.Equal(HttpStatusCode.Conflict, shortResp.StatusCode);
                var err = await shortResp.Content.ReadFromJsonAsync<ApiResult>(WebJson);
                Assert.NotNull(err);
                Assert.Contains("cannot shorten", err.Message, StringComparison.OrdinalIgnoreCase);
            }
            Assert.Equal(0, f.Usage.GetTargetStats(f.Clock.Now).SelfLockCount);

            using (var longResp = await f.Http.PostAsync(
                "/api/target/self-lock",
                new StringContent("{\"durationMinutes\":180}", Encoding.UTF8, "application/json")))
            {
                Assert.Equal(HttpStatusCode.OK, longResp.StatusCode);
            }
            Assert.Equal(f.Clock.Now.AddMinutes(180), f.Store.State.LockUntilUtc);
        }

        // 2. Active grace countdown from manual lock (60m):
        //    Even after grace expires awaiting next reconcile tick (remainingGrace <= 0), SelfLock(15) MUST be refused (409)!
        await using (var f = await TargetApiFixture.StartAsync(
            Path.Combine(tempDir, "grace-expired"),
            targetSettings: new TargetDashboardSettings { SelfLockGraceSeconds = 10 },
            gracePeriodSeconds: 60))
        {
            var graceStatus = await f.Manager.LockAsync(60, immediate: false);
            Assert.True(graceStatus.GraceWarningActive);

            // Advance past grace deadline without calling ReconcileAsync yet (remainingGrace <= 0).
            f.Clock.Now += TimeSpan.FromSeconds(65);
            using var resp = await f.Http.PostAsync(
                "/api/target/self-lock",
                new StringContent("{\"durationMinutes\":15}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
            Assert.Equal(0, f.Usage.GetTargetStats(f.Clock.Now).SelfLockCount);

            // Reconcile enforces the original 60m pending manual lock.
            await f.Manager.ReconcileAsync();
            var finalStatus = await f.Manager.GetStatusAsync();
            Assert.True(finalStatus.Locked);
            Assert.Equal(f.Clock.Now.AddMinutes(60), finalStatus.LockUntilUtc);
        }

        // 3. Policy-driven grace (pendingManualLockMinutes is null) from active 120m schedule window:
        //    SelfLock(30) MUST be refused (409) instead of converting policy grace into a shorter 30m SelfLock!
        await using (var f = await TargetApiFixture.StartAsync(
            Path.Combine(tempDir, "policy-grace"),
            targetSettings: new TargetDashboardSettings { SelfLockGraceSeconds = 10 },
            gracePeriodSeconds: 60))
        {
            f.Clock.Now = new DateTimeOffset(2026, 1, 12, 12, 0, 0, TimeSpan.Zero); // Monday 12:00 UTC
            await f.Manager.UpdateScheduleAsync(new SchedulePolicyConfig(true, "UTC",
            [
                new ScheduleWindow(DayOfWeek.Monday, "12:00", "14:00")
            ]));

            var policyGrace = await f.Manager.GetStatusAsync();
            Assert.True(policyGrace.GraceWarningActive);

            using var resp = await f.Http.PostAsync(
                "/api/target/self-lock",
                new StringContent("{\"durationMinutes\":30}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
            Assert.Equal(0, f.Usage.GetTargetStats(f.Clock.Now).SelfLockCount);

            // Even after grace expires awaiting reconcile, SelfLock(30) is still refused.
            f.Clock.Now += TimeSpan.FromSeconds(65);
            using var respAfterExpiry = await f.Http.PostAsync(
                "/api/target/self-lock",
                new StringContent("{\"durationMinutes\":30}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Conflict, respAfterExpiry.StatusCode);
            Assert.Equal(0, f.Usage.GetTargetStats(f.Clock.Now).SelfLockCount);
        }
    }

    // --- 8. Strict Input Validation, Disabled Policies & Rate Limiting ---

    [Theory]
    [InlineData("{\"durationMinutes\":15,\"username\":\"Other\"}")]
    [InlineData("{\"durationMinutes\":15,\"unlock\":true}")]
    [InlineData("{\"durationMinutes\":0}")]
    [InlineData("{\"durationMinutes\":-10}")]
    [InlineData("{\"durationMinutes\":481}")]
    [InlineData("{not-json}")]
    [InlineData("")]
    public async Task SelfLockRejectsUnknownFieldsInvalidDurationsAndMalformedJsonWith400(string payload)
    {
        var targetSettings = new TargetDashboardSettings { SelfLockMinMinutes = 1, SelfLockMaxMinutes = 480, SelfLockGraceSeconds = 0 };
        await using var f = await TargetApiFixture.StartAsync(tempDir, targetSettings: targetSettings);

        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await f.Http.PostAsync("/api/target/self-lock", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, f.Accounts.DisableCalls);
        Assert.False(f.Store.State.Locked);
    }

    [Fact]
    public async Task SelfLockRejectsOversizedBodyNonJsonContentTypeAndQueryStringsWith400()
    {
        await using var f = await TargetApiFixture.StartAsync(tempDir);

        // Oversized body (> 512 bytes)
        var oversized = "{\"durationMinutes\":15,\"reason\":\"" + new string('a', 600) + "\"}";
        using (var resp = await f.Http.PostAsync("/api/target/self-lock", new StringContent(oversized, Encoding.UTF8, "application/json")))
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);

        // Non-JSON content type
        using (var resp = await f.Http.PostAsync("/api/target/self-lock", new StringContent("durationMinutes=15", Encoding.UTF8, "text/plain")))
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);

        // Query string on GET and POST
        using (var resp = await f.Http.GetAsync("/api/target/dashboard?user=Other"))
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);

        using (var resp = await f.Http.PostAsync("/api/target/self-lock?immediate=true", new StringContent("{\"durationMinutes\":15}", Encoding.UTF8, "application/json")))
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task DisabledSelfLockAndDisabledDashboardAndRecoveryRequiredAreRefused()
    {
        // AllowSelfLock = false -> 409 Conflict on self-lock, 200 OK on dashboard with SelfLockAllowed = false
        await using (var noSelfLock = await TargetApiFixture.StartAsync(
            Path.Combine(tempDir, "no-self-lock"),
            targetSettings: new TargetDashboardSettings { Enabled = true, AllowSelfLock = false }))
        {
            using var dashResp = await noSelfLock.Http.GetAsync("/api/target/dashboard");
            Assert.Equal(HttpStatusCode.OK, dashResp.StatusCode);
            var dash = await dashResp.Content.ReadFromJsonAsync<TargetDashboardDto>(WebJson);
            Assert.NotNull(dash);
            Assert.False(dash.SelfLockAllowed);

            using var lockResp = await noSelfLock.Http.PostAsync(
                "/api/target/self-lock",
                new StringContent("{\"durationMinutes\":15}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Conflict, lockResp.StatusCode);
            Assert.Equal(0, noSelfLock.Accounts.DisableCalls);
        }

        // Enabled = false -> 403 on dashboard, 409 on self-lock
        await using (var disabled = await TargetApiFixture.StartAsync(
            Path.Combine(tempDir, "disabled"),
            targetSettings: new TargetDashboardSettings { Enabled = false }))
        {
            using var dashResp = await disabled.Http.GetAsync("/api/target/dashboard");
            Assert.Equal(HttpStatusCode.Forbidden, dashResp.StatusCode);

            using var lockResp = await disabled.Http.PostAsync(
                "/api/target/self-lock",
                new StringContent("{\"durationMinutes\":15}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Conflict, lockResp.StatusCode);
        }

        // RecoveryRequired -> 409 on self-lock
        await using (var recovery = await TargetApiFixture.StartAsync(
            Path.Combine(tempDir, "recovery"),
            initialState: LockState.Unlocked with { RecoveryRequired = true }))
        {
            using var lockResp = await recovery.Http.PostAsync(
                "/api/target/self-lock",
                new StringContent("{\"durationMinutes\":15}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Conflict, lockResp.StatusCode);
        }
    }

    [Fact]
    public async Task TargetApiRateLimitPolicyEnforces429WhenConfigured()
    {
        await using var f = await TargetApiFixture.StartAsync(tempDir, rateLimitPermitLimit: 2);

        using var r1 = await f.Http.GetAsync("/api/target/dashboard");
        using var r2 = await f.Http.GetAsync("/api/target/dashboard");
        using var r3 = await f.Http.GetAsync("/api/target/dashboard");

        Assert.Equal(HttpStatusCode.OK, r1.StatusCode);
        Assert.Equal(HttpStatusCode.OK, r2.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, r3.StatusCode);
    }

    public void Dispose()
    {
        if (Directory.Exists(tempDir))
            Directory.Delete(tempDir, recursive: true);
    }

    private sealed class TargetApiFixture : IAsyncDisposable
    {
        public const string TargetSid = "S-1-5-21-1-2-3-2001";
        public const string OtherSid = "S-1-5-21-1-2-3-2002";

        public MutableClock Clock { get; } = new();
        public MemoryLockStore Store { get; } = new();
        public FakeAccounts Accounts { get; } = new();
        public RecordingAudit Audit { get; } = new();
        public RecordingNotifier Notifier { get; } = new();
        public UsageTracker Usage { get; private set; } = null!;
        public LockManager Manager { get; private set; } = null!;
        public WebApplication App { get; private set; } = null!;
        public HttpClient Http { get; private set; } = null!;

        public static async Task<TargetApiFixture> StartAsync(
            string stateDirectory,
            bool dryRun = false,
            TargetDashboardSettings? targetSettings = null,
            IPAddress? simulatedRemoteIp = null,
            bool simulateHttps = false,
            LockState? initialState = null,
            int? rateLimitPermitLimit = null,
            int? simulatedLocalPort = null,
            LanSecuritySettings? lanSettings = null,
            int gracePeriodSeconds = 0)
        {
            var f = new TargetApiFixture();
            if (initialState is not null)
                f.Store.State = initialState;

            var serviceSettings = new ServiceSettings { StateDirectory = stateDirectory };
            var policyStore = new JsonPolicyStore(serviceSettings, NullLogger<JsonPolicyStore>.Instance);
            f.Usage = new UsageTracker(policyStore);

            var enforcement = new AccountEnforcementSettings
            {
                Enabled = true,
                DryRun = dryRun,
                TargetUsername = "FocusLockTarget",
                RecoveryAdminUsername = "SecretRecoveryAdmin"
            };
            f.Manager = new LockManager(
                f.Clock,
                f.Store,
                enforcement,
                f.Accounts,
                NullLogger<LockManager>.Instance,
                f.Audit,
                usage: f.Usage,
                notifier: f.Notifier,
                gracePeriodSeconds: gracePeriodSeconds);
            await f.Manager.InitializeAsync();

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
            builder.Logging.ClearProviders();
            builder.WebHost.UseTestServer();
            if (rateLimitPermitLimit is int limit)
            {
                builder.Services.AddRateLimiter(options =>
                {
                    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                    options.AddPolicy(TargetApiEndpoints.TargetApiRateLimitPolicy, _ =>
                        RateLimitPartition.GetFixedWindowLimiter("target-test", _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = limit,
                            Window = TimeSpan.FromMinutes(1),
                            QueueLimit = 0
                        }));
                });
            }

            builder.Services.AddSingleton<IClock>(f.Clock);
            builder.Services.AddSingleton<ISecurityAudit>(f.Audit);
            builder.Services.AddSingleton(f.Manager);
            if (lanSettings is not null)
                builder.Services.AddSingleton(lanSettings);

            f.App = builder.Build();
            if (simulatedRemoteIp is not null || simulateHttps || simulatedLocalPort is not null)
            {
                f.App.Use(async (ctx, next) =>
                {
                    if (simulatedRemoteIp is not null)
                        ctx.Connection.RemoteIpAddress = simulatedRemoteIp;
                    if (simulatedLocalPort is int localPort)
                        ctx.Connection.LocalPort = localPort;
                    if (simulateHttps)
                        ctx.Request.Scheme = "https";
                    await next();
                });
            }

            f.App.UseRouting();
            if (rateLimitPermitLimit is not null)
                f.App.UseRateLimiter();
            f.App.MapFocusLockTargetApi(targetSettings ?? new TargetDashboardSettings());
            await f.App.StartAsync();
            f.Http = f.App.GetTestClient();
            return f;
        }

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await App.DisposeAsync();
            Manager.Dispose();
            Usage.Dispose();
        }
    }

    private sealed class MutableClock : IClock
    {
        public DateTimeOffset Now = new(2026, 1, 12, 12, 0, 0, TimeSpan.Zero); // Monday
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

    private sealed class FakeAccounts : IAccountManager
    {
        public AccountDetails? Target = new("FocusLockTarget", TargetApiFixture.TargetSid, true, true, false, false, false);
        public List<AccountSession> Sessions = [new(0, TargetApiFixture.TargetSid), new(4, TargetApiFixture.TargetSid), new(8, TargetApiFixture.OtherSid)];
        public int DisableCalls, EnableCalls, LogoffCalls;

        public AccountDetails? GetTargetAccount() => Target;
        public IReadOnlyList<AccountSession> GetInteractiveSessions() => Sessions;
        public void DisableTarget(string expectedSid) { Assert.Equal(TargetApiFixture.TargetSid, expectedSid); Target = Target! with { Enabled = false }; DisableCalls++; }
        public void EnableTarget(string expectedSid) { Assert.Equal(TargetApiFixture.TargetSid, expectedSid); Target = Target! with { Enabled = true }; EnableCalls++; }
        public void LogOffTargetSession(int sessionId, string expectedSid) { Assert.Equal(TargetApiFixture.TargetSid, expectedSid); LogoffCalls++; }
    }
}
