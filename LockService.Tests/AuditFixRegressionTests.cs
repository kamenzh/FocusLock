using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using FocusLock.Client;
using FocusLock.Security;
using LockService;
using LockService.Policies;
using LockService.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shared;
using Xunit;

namespace LockService.Tests;

public sealed class AuditFixRegressionTests : IDisposable
{
    private const string TargetSid = "S-1-5-21-1-2-3-1001";
    private readonly string tempDir = Path.Combine(
        Path.GetTempPath(),
        "FocusLockAuditFixTests",
        Guid.NewGuid().ToString("N"));

    // --- Finding #3: UsageTracker atomic stage-then-publish ---

    [Fact]
    public async Task UsageTrackerFailedSaveDoesNotMutateLiveStateOrTriggerEnforcement()
    {
        var clock = new MutableClock(new DateTimeOffset(2026, 1, 5, 10, 0, 0, TimeSpan.Zero)); // Monday 10:00 UTC
        var policyStore = new FailablePolicyStore();
        using var tracker = new UsageTracker(policyStore);
        var lockStore = new FailableLockStateStore();
        var accounts = new FakeAccounts();
        var settings = new AccountEnforcementSettings
        {
            Enabled = true,
            DryRun = false,
            TargetUsername = "FocusLockTest"
        };
        using var manager = new LockManager(clock, lockStore, settings, accounts, usage: tracker);
        await manager.InitializeAsync();

        // Seed initial quota so we can verify mutations don't leak on SaveAsync failure.
        await manager.UpdateQuotaAsync(new DailyQuotaConfig(true, 60, 120, "UTC"));
        var originalSchedule = tracker.ScheduleConfig;
        var originalQuota = tracker.QuotaConfig;
        var originalBonus = tracker.GetSummary(clock.UtcNow).BonusMinutesToday;

        policyStore.FailNextSaveWith = new IOException("Simulated disk full");
        var activeSchedule = new SchedulePolicyConfig(true, "UTC", [new ScheduleWindow(DayOfWeek.Monday, "09:00", "17:00")]);
        await Assert.ThrowsAsync<IOException>(() => manager.UpdateScheduleAsync(activeSchedule));

        // Live schedule must remain completely unchanged and enforcement must NOT have fired!
        Assert.Equal(originalSchedule.Enabled, tracker.ScheduleConfig.Enabled);
        Assert.Empty(tracker.ScheduleConfig.RestrictedWindows);
        Assert.True(accounts.Target!.Enabled);
        Assert.Equal(0, accounts.DisableCalls);
        Assert.False((await manager.GetStatusAsync()).Locked);

        // Failed UpdateQuotaAsync must not mutate live quota config.
        policyStore.FailNextSaveWith = new IOException("Simulated disk full");
        await Assert.ThrowsAsync<IOException>(() => manager.UpdateQuotaAsync(new DailyQuotaConfig(true, 5, 5, "UTC")));
        Assert.Equal(originalQuota.WeekdayLimitMinutes, tracker.QuotaConfig.WeekdayLimitMinutes);
        Assert.Equal(originalQuota.WeekendLimitMinutes, tracker.QuotaConfig.WeekendLimitMinutes);

        // Failed GrantBonusAsync must not mutate live bonus minutes.
        policyStore.FailNextSaveWith = new IOException("Simulated disk full");
        await Assert.ThrowsAsync<IOException>(() => manager.GrantBonusAsync(30));
        Assert.Equal(originalBonus, tracker.GetSummary(clock.UtcNow).BonusMinutesToday);

        // Failed UpdateScheduleAsync with OperationCanceledException also leaves live state untouched.
        policyStore.FailNextSaveWith = new OperationCanceledException("Cancelled");
        await Assert.ThrowsAsync<OperationCanceledException>(() => tracker.UpdateScheduleAsync(activeSchedule));
        Assert.False(tracker.ScheduleConfig.Enabled);
    }

    // --- Finding #15: UsageTracker midnight split + orderly shutdown flush ---

    [Fact]
    public async Task UsageTrackerSplitsTickAcrossLocalMidnightAndFlushPersistsUnflushedSeconds()
    {
        var store = new JsonPolicyStore(new ServiceSettings { StateDirectory = tempDir }, NullLogger<JsonPolicyStore>.Instance);
        using var tracker = new UsageTracker(store);
        await tracker.UpdateQuotaAsync(new DailyQuotaConfig(true, 60, 120, "UTC"));

        // Tick of 50s ending at 2026-01-03 00:00:20 UTC -> 30s on 2026-01-02 (Fri), 20s on 2026-01-03 (Sat).
        var justAfterMidnight = new DateTimeOffset(2026, 1, 3, 0, 0, 20, TimeSpan.Zero);
        tracker.RecordActiveTick(justAfterMidnight, TimeSpan.FromSeconds(50), targetHasActiveSession: true);

        var fridaySummary = tracker.GetSummary(new DateTimeOffset(2026, 1, 2, 23, 59, 0, TimeSpan.Zero));
        var saturdaySummary = tracker.GetSummary(justAfterMidnight);
        Assert.Equal(30, fridaySummary.UsedSecondsToday);
        Assert.Equal(20, saturdaySummary.UsedSecondsToday);

        // Add 7 more seconds (below 30s auto-persist threshold), then FlushAsync must persist them cleanly!
        var later = justAfterMidnight.AddSeconds(7);
        tracker.RecordActiveTick(later, TimeSpan.FromSeconds(7), targetHasActiveSession: true);
        Assert.Equal(27, tracker.GetSummary(later).UsedSecondsToday);

        await tracker.FlushAsync();

        // Reload in a brand-new UsageTracker and verify all 30s (Fri) + 27s (Sat) survived!
        using var reloaded = new UsageTracker(store);
        await reloaded.InitializeAsync();
        Assert.Equal(30, reloaded.GetSummary(new DateTimeOffset(2026, 1, 2, 23, 0, 0, TimeSpan.Zero)).UsedSecondsToday);
        Assert.Equal(27, reloaded.GetSummary(later).UsedSecondsToday);
    }

    [Fact]
    public async Task WorkerGracefulShutdownFlushesUnflushedUsageSeconds()
    {
        var store = new JsonPolicyStore(new ServiceSettings { StateDirectory = tempDir }, NullLogger<JsonPolicyStore>.Instance);
        var clock = new MutableClock(new DateTimeOffset(2026, 1, 5, 12, 0, 0, TimeSpan.Zero));
        using var tracker = new UsageTracker(store);
        var accounts = new FakeAccounts();
        var settings = new AccountEnforcementSettings
        {
            Enabled = true,
            DryRun = false,
            TargetUsername = "FocusLockTest"
        };
        using var manager = new LockManager(clock, new FailableLockStateStore(), settings, accounts, usage: tracker);
        await manager.InitializeAsync();
        await manager.UpdateQuotaAsync(new DailyQuotaConfig(true, 60, 120, "UTC"));

        // Record 12 active seconds (< 30s periodic threshold so still dirty/unflushed).
        clock.UtcNow += TimeSpan.FromSeconds(12);
        await manager.ReconcileAsync();

        // Start Worker and stop it cleanly -> finally block calls manager.FlushAsync(CancellationToken.None).
        using var worker = new Worker(manager, NullLogger<Worker>.Instance);
        await worker.StartAsync(CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);

        using var reloaded = new UsageTracker(store);
        await reloaded.InitializeAsync();
        Assert.Equal(12, reloaded.GetSummary(clock.UtcNow).UsedSecondsToday);
    }

    // --- Finding #4: Expired simulated timer does not suppress real policy enforcement ---

    [Fact]
    public async Task ExpiredSimulatedTimerClearsAndAllowsRealPolicyEnforcementToEngage()
    {
        var clock = new MutableClock(new DateTimeOffset(2026, 1, 5, 9, 0, 0, TimeSpan.Zero)); // Monday 09:00 UTC
        var lockStore = new FailableLockStateStore();
        var policyStore = new InMemoryPolicyStore();
        var accounts = new FakeAccounts();
        var settings = new AccountEnforcementSettings
        {
            Enabled = true,
            DryRun = true,
            TargetUsername = "FocusLockTest"
        };
        using var tracker = new UsageTracker(policyStore);
        using var dryRunManager = new LockManager(clock, lockStore, settings, accounts, usage: tracker);
        await dryRunManager.InitializeAsync();

        // Create a 10-minute simulated (DryRun) lock expiring at 09:10 UTC.
        await dryRunManager.LockAsync(10);
        Assert.True(lockStore.State.SimulatedEnforcement);
        Assert.True(accounts.Target!.Enabled);

        // Configure a real scheduled restriction from 09:00 to 12:00 UTC, then disable DryRun and restart.
        await tracker.UpdateScheduleAsync(new SchedulePolicyConfig(
            true,
            "UTC",
            [new ScheduleWindow(DayOfWeek.Monday, "09:00", "12:00")]));
        settings.DryRun = false;

        using var realManager = new LockManager(clock, lockStore, settings, accounts, usage: tracker);
        await realManager.InitializeAsync();

        // Before 09:10 UTC, simulated timer has not expired yet -> must NOT retroactively enforce.
        Assert.True(accounts.Target.Enabled);
        Assert.Equal(0, accounts.DisableCalls);

        // Advance to 09:10 UTC: simulated timer is now expired while the scheduled policy is still active.
        clock.UtcNow = new DateTimeOffset(2026, 1, 5, 9, 10, 0, TimeSpan.Zero);
        await realManager.ReconcileAsync();

        // Expired simulated state must have cleared (without calling EnableTarget) and real enforcement must engage!
        Assert.Equal(0, accounts.EnableCalls);
        Assert.Equal(1, accounts.DisableCalls);
        Assert.False(accounts.Target.Enabled);
        Assert.True(lockStore.State.AccountDisabledByFocusLock);
        Assert.False(lockStore.State.SimulatedEnforcement);
        var status = await realManager.GetStatusAsync();
        Assert.True(status.Locked);
        Assert.Contains("ScheduledRestriction", status.ActiveRestrictions);
    }

    // --- Findings #10 & #16: Grace-period rollback on SaveAsync failure & no duplicate full countdown ---

    [Fact]
    public async Task GracePeriodSurvivesTransientSaveFailureAndDoesNotReAnnounceFullDuration()
    {
        var clock = new MutableClock(new DateTimeOffset(2026, 1, 5, 12, 0, 0, TimeSpan.Zero));
        var lockStore = new FailableLockStateStore();
        var accounts = new FakeAccounts();
        var notifier = new RecordingNotifier();
        var settings = new AccountEnforcementSettings
        {
            Enabled = true,
            DryRun = false,
            TargetUsername = "FocusLockTest"
        };
        using var manager = new LockManager(
            clock, lockStore, settings, accounts,
            notifier: notifier, gracePeriodSeconds: 60);
        await manager.InitializeAsync();

        // 1. Start grace countdown -> announces 60s once.
        var first = await manager.LockAsync(20, immediate: false);
        Assert.True(first.GraceWarningActive);
        Assert.Equal(60, first.GraceRemainingSeconds);
        Assert.Equal(1, notifier.Calls);
        Assert.Equal(60, notifier.LastGraceSeconds);

        // 2. Advance 25s and call LockAsync again with a new duration -> must NOT reset deadline or re-announce 60s!
        clock.UtcNow += TimeSpan.FromSeconds(25);
        var second = await manager.LockAsync(45, immediate: false);
        Assert.True(second.GraceWarningActive);
        Assert.Equal(35, second.GraceRemainingSeconds);
        Assert.Equal(1, notifier.Calls);

        // 3. Advance to grace expiration, but fail the state store SaveAsync transiently!
        clock.UtcNow += TimeSpan.FromSeconds(35);
        lockStore.FailNextSaveWith = new IOException("Transient disk error");
        await Assert.ThrowsAsync<IOException>(() => manager.ReconcileAsync());

        // Grace must NOT have been lost, and account must NOT be disabled yet.
        Assert.True(accounts.Target!.Enabled);
        Assert.Equal(0, accounts.DisableCalls);
        Assert.True((await manager.GetStatusAsync()).GraceWarningActive);

        // 4. Next ReconcileAsync succeeds -> enforces the updated 45-minute manual lock!
        await manager.ReconcileAsync();
        var enforced = await manager.GetStatusAsync();
        Assert.False(enforced.GraceWarningActive);
        Assert.True(enforced.Locked);
        Assert.False(accounts.Target.Enabled);
        Assert.Equal(1, accounts.DisableCalls);
        Assert.Equal(clock.UtcNow.AddMinutes(45), enforced.LockUntilUtc);
        Assert.Equal(1, notifier.Calls);
    }

    // --- Finding #11: WTSActive vs WTSDisconnected for daily quota ---

    [Fact]
    public async Task DisconnectedSessionDoesNotAccrueQuotaWhileActiveSessionDoes()
    {
        var clock = new MutableClock(new DateTimeOffset(2026, 1, 5, 12, 0, 0, TimeSpan.Zero));
        var lockStore = new FailableLockStateStore();
        var accounts = new FakeAccounts
        {
            Sessions = [new AccountSession(3, TargetSid, IsActive: false)]
        };
        var settings = new AccountEnforcementSettings
        {
            Enabled = true,
            DryRun = false,
            TargetUsername = "FocusLockTest"
        };
        using var tracker = new UsageTracker(new InMemoryPolicyStore());
        using var manager = new LockManager(clock, lockStore, settings, accounts, usage: tracker);
        await manager.InitializeAsync();
        await manager.UpdateQuotaAsync(new DailyQuotaConfig(true, 60, 120, "UTC"));

        // Disconnected session (IsActive: false) must accrue 0 seconds.
        clock.UtcNow += TimeSpan.FromSeconds(45);
        await manager.ReconcileAsync();
        Assert.Equal(0, tracker.GetSummary(clock.UtcNow).UsedSecondsToday);

        // Switching to an active session (IsActive: true) accrues 45 seconds.
        accounts.Sessions = [new AccountSession(3, TargetSid, IsActive: true)];
        clock.UtcNow += TimeSpan.FromSeconds(45);
        await manager.ReconcileAsync();
        Assert.Equal(45, tracker.GetSummary(clock.UtcNow).UsedSecondsToday);

        // Fast User Switching: disconnected sessions must still be logged off when locked!
        accounts.Sessions = [new AccountSession(3, TargetSid, IsActive: false)];
        await manager.LockAsync(10, immediate: true);
        Assert.Equal(1, accounts.LogoffCalls);
    }

    // --- Finding #13: Do not silently clear Windows UF_LOCKOUT ---

    [Fact]
    public void WindowsAccountManagerRefusesToClearExistingUfLockoutFlag()
    {
        if (!OperatingSystem.IsWindows()) return;

        const uint normalAccount = 0x200;
        const uint accountDisable = 0x2;
        const uint lockoutFlag = 0x10;

        // With UF_LOCKOUT set, both disable and enable must refuse and throw EnforcementException!
        var disableEx = Assert.Throws<EnforcementException>(() =>
            WindowsAccountManager.ComputeUpdatedUserFlags(normalAccount | lockoutFlag, enabled: false));
        Assert.Contains("UF_LOCKOUT", disableEx.Message, StringComparison.Ordinal);

        var enableEx = Assert.Throws<EnforcementException>(() =>
            WindowsAccountManager.ComputeUpdatedUserFlags(normalAccount | accountDisable | lockoutFlag, enabled: true));
        Assert.Contains("UF_LOCKOUT", enableEx.Message, StringComparison.Ordinal);

        // Without UF_LOCKOUT, toggling AccountDisable preserves unrelated flags cleanly.
        Assert.Equal(normalAccount | accountDisable, WindowsAccountManager.ComputeUpdatedUserFlags(normalAccount, enabled: false));
        Assert.Equal(normalAccount, WindowsAccountManager.ComputeUpdatedUserFlags(normalAccount | accountDisable, enabled: true));
    }

    // --- Finding #7: Malformed audit timestamps & non-fatal audit isolation ---

    [Fact]
    public void MalformedAuditTimestampReturnsBrokenChainWithoutThrowingAndNeverInterruptsRecord()
    {
        var auditDir = Path.Combine(tempDir, "audit");
        Directory.CreateDirectory(auditDir);
        var auditFile = Path.Combine(auditDir, "security-audit.jsonl");

        // Write malformed lines with timestampUtc: null and numeric timestampUtc.
        File.WriteAllLines(auditFile,
        [
            """{"timestampUtc":null,"event":"LockAccepted","reasonCode":null,"sequence":1,"previousHash":"0000000000000000000000000000000000000000000000000000000000000000","entryHash":"abcd"}""",
            """{"timestampUtc":12345,"event":"AccountDisabled","reasonCode":null,"sequence":2,"previousHash":"abcd","entryHash":"efgh"}"""
        ]);

        var clock = new MutableClock(new DateTimeOffset(2026, 1, 5, 12, 0, 0, TimeSpan.Zero));
        var audit = new FileSecurityAudit(clock, new ServiceSettings { StateDirectory = tempDir }, NullLogger<FileSecurityAudit>.Instance);

        // ReadAndVerify must NOT throw InvalidOperationException; it must cleanly report ChainValid = false at index 0.
        var verification = audit.ReadAndVerify(100);
        Assert.False(verification.ChainValid);
        Assert.Equal(0, verification.VerifiedEntries);
        Assert.Equal(0, verification.BrokenAtIndex);

        // Record(...) resuming over the malformed file must NOT throw and must append cleanly.
        var recordException = Record.Exception(() => audit.Record(SecurityEvent.AccountEnabled, "Recovery"));
        Assert.Null(recordException);
        Assert.Equal(3, File.ReadAllLines(auditFile).Length);
    }

    // --- Finding #8: Client Authentication EKU in mTLS validation ---

    [Fact]
    public void ValidateClientCertificateRejectsServerAuthOnlyEkuAndAcceptsClientAuthEku()
    {
        var now = DateTimeOffset.UtcNow;
        using var caKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var caReq = new CertificateRequest("CN=FocusLock Test CA", caKey, HashAlgorithmName.SHA256);
        caReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        caReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        using var caCert = caReq.CreateSelfSigned(now.AddDays(-5), now.AddYears(1));

        // CA-signed certificate with ONLY Server Authentication EKU (1.3.6.1.5.5.7.3.1).
        using var serverOnlyKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var serverOnlyReq = new CertificateRequest("CN=FocusLock-Server-Only", serverOnlyKey, HashAlgorithmName.SHA256);
        serverOnlyReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        serverOnlyReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        serverOnlyReq.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var serverOnlyCert = serverOnlyReq.Create(caCert, now.AddDays(-1), now.AddDays(30), RandomNumberGenerator.GetBytes(16));

        // CA-signed certificate with Client Authentication EKU (1.3.6.1.5.5.7.3.2).
        using var clientKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var clientReq = new CertificateRequest("CN=FocusLock-Client", clientKey, HashAlgorithmName.SHA256);
        clientReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        clientReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        clientReq.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.2")], false));
        using var clientCert = clientReq.Create(caCert, now.AddDays(-1), now.AddDays(30), RandomNumberGenerator.GetBytes(16));

        var caSettings = new LanSecuritySettings { Enabled = true, RequireClientCertificate = true };

        Assert.False(LanKestrelConfigurator.ValidateClientCertificate(serverOnlyCert, caSettings, caCert));
        Assert.True(LanKestrelConfigurator.ValidateClientCertificate(clientCert, caSettings, caCert));

        // Even with an explicit thumbprint pin, a Server-Auth-only EKU cert must be rejected!
        var pinnedServerSettings = new LanSecuritySettings
        {
            Enabled = true,
            RequireClientCertificate = true,
            AllowedClientThumbprints = [serverOnlyCert.GetCertHashString(HashAlgorithmName.SHA256)]
        };
        Assert.False(LanKestrelConfigurator.ValidateClientCertificate(serverOnlyCert, pinnedServerSettings, caCert: null));
    }

    // --- Finding #9: State directory owner validation & lease logger ---

    [Fact]
    public void DirectoryAclGuardValidatesTrustedOwnerAndStateDirectoryLeaseAcceptsLogger()
    {
        if (!OperatingSystem.IsWindows()) return;

        Assert.True(DirectoryAclGuard.IsTrustedOwner(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null)));
        Assert.True(DirectoryAclGuard.IsTrustedOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)));
        Assert.False(DirectoryAclGuard.IsTrustedOwner(new SecurityIdentifier("S-1-5-21-999999-888888-777777-1001")));
        Assert.False(DirectoryAclGuard.IsTrustedOwner(new SecurityIdentifier(WellKnownSidType.WorldSid, null)));
        Assert.False(DirectoryAclGuard.IsTrustedOwner(null));

        var leaseDir = Path.Combine(tempDir, "lease");
        using var lease = new StateDirectoryLease(new ServiceSettings { StateDirectory = leaseDir }, NullLogger.Instance);
        Assert.True(File.Exists(lease.LockFilePath));
        Assert.True(DirectoryAclGuard.IsRestrictedToAdminsAndOwner(leaseDir));
    }

    // --- Finding #17: DST spring-forward weekly schedule horizon ---

    [Fact]
    public void SchedulePolicyEvaluatorReturnsFiniteEndAcrossUsEasternDstSpringForward()
    {
        var eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");

        // Cover every minute of the week EXCEPT Sunday 02:15–02:30.
        // On spring-forward Sunday 2026-03-08, 02:00–03:00 does not exist, so the block merges across
        // the spring-forward Sunday and ends on the NEXT Sunday 2026-03-15 at 02:15 EDT (06:15 UTC).
        var windows = new List<ScheduleWindow>
        {
            new(DayOfWeek.Sunday, "00:00", "02:15"),
            new(DayOfWeek.Sunday, "02:30", "00:00")
        };
        foreach (var day in new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday })
        {
            windows.Add(new ScheduleWindow(day, "00:00", "12:00"));
            windows.Add(new ScheduleWindow(day, "12:00", "00:00"));
        }

        var config = new SchedulePolicyConfig(true, eastern.Id, windows);

        // Saturday 2026-03-07 12:00 EST (17:00 UTC) — day before spring-forward.
        var beforeSpringForward = new DateTimeOffset(2026, 3, 7, 17, 0, 0, TimeSpan.Zero);
        var decision = SchedulePolicyEvaluator.Evaluate(config, beforeSpringForward);

        Assert.True(decision.Restricted);
        Assert.NotNull(decision.UntilUtc);
        Assert.Equal(new DateTimeOffset(2026, 3, 15, 6, 15, 0, TimeSpan.Zero), decision.UntilUtc);
        Assert.Equal(RestrictionKind.ScheduledRestriction, decision.Source);

        // By contrast, a true 24/7 schedule (all 10080 weekly minutes covered) must still return UntilUtc = null.
        var fullWeekWindows = Enum.GetValues<DayOfWeek>()
            .SelectMany(d => new[] { new ScheduleWindow(d, "00:00", "12:00"), new ScheduleWindow(d, "12:00", "00:00") })
            .ToArray();
        var fullWeekDecision = SchedulePolicyEvaluator.Evaluate(new SchedulePolicyConfig(true, eastern.Id, fullWeekWindows), beforeSpringForward);
        Assert.True(fullWeekDecision.Restricted);
        Assert.Null(fullWeekDecision.UntilUtc);
    }

    // --- Finding #18: Unsigned HTTP 429 handled cleanly in FocusLockApiClient ---

    [Fact]
    public async Task FocusLockApiClientHandlesUnsignedHttp429AsApiFailureNotAuthentication()
    {
        using var handler = new StaticResponseHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("""{"ok":false,"message":"Untrusted spoofed 429 body"}""", Encoding.UTF8, "application/json")
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:42831") };
        var client = new FocusLockApiClient(http, new TestSecretStore(), () => new DateTimeOffset(2026, 1, 5, 12, 0, 0, TimeSpan.Zero));

        var ex = await Assert.ThrowsAsync<FocusLockApiException>(() => client.GetStatusAsync());
        Assert.Equal(ApiFailureKind.Api, ex.Kind);
        Assert.Equal(HttpStatusCode.TooManyRequests, ex.StatusCode);
        Assert.DoesNotContain("Untrusted spoofed", ex.Message, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        if (Directory.Exists(tempDir))
            Directory.Delete(tempDir, recursive: true);
    }

    private sealed class MutableClock(DateTimeOffset initial) : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = initial;
    }

    private sealed class FailablePolicyStore : IPolicyStore
    {
        private PolicyDocument current = PolicyDocument.Default;
        public Exception? FailNextSaveWith { get; set; }

        public Task<PolicyDocument> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Clone(current));

        public Task SaveAsync(PolicyDocument document, CancellationToken cancellationToken = default)
        {
            if (FailNextSaveWith is { } ex)
            {
                FailNextSaveWith = null;
                return Task.FromException(ex);
            }
            current = Clone(document);
            return Task.CompletedTask;
        }

        private static PolicyDocument Clone(PolicyDocument doc) => new(
            doc.SchemaVersion,
            doc.Schedule with { RestrictedWindows = [.. doc.Schedule.RestrictedWindows] },
            doc.DailyQuota,
            new Dictionary<string, StoredDailyUsage>(doc.DailyUsage, StringComparer.Ordinal));
    }

    private sealed class FailableLockStateStore : ILockStateStore
    {
        public LockState State { get; set; } = LockState.Unlocked;
        public Exception? FailNextSaveWith { get; set; }

        public Task<LockState> LoadAsync(CancellationToken cancellationToken) => Task.FromResult(State);

        public Task SaveAsync(LockState state, CancellationToken cancellationToken)
        {
            if (FailNextSaveWith is { } ex)
            {
                FailNextSaveWith = null;
                return Task.FromException(ex);
            }
            State = state;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeAccounts : IAccountManager
    {
        public AccountDetails? Target { get; set; } = new("FocusLockTest", TargetSid, true, true, false, false, false);
        public List<AccountSession> Sessions { get; set; } = [new AccountSession(3, TargetSid, IsActive: true)];
        public int DisableCalls { get; private set; }
        public int EnableCalls { get; private set; }
        public int LogoffCalls { get; private set; }

        public AccountDetails? GetTargetAccount() => Target;
        public IReadOnlyList<AccountSession> GetInteractiveSessions() => Sessions;
        public void DisableTarget(string expectedSid) { Assert.Equal(TargetSid, expectedSid); Target = Target! with { Enabled = false }; DisableCalls++; }
        public void EnableTarget(string expectedSid) { Assert.Equal(TargetSid, expectedSid); Target = Target! with { Enabled = true }; EnableCalls++; }
        public void LogOffTargetSession(int sessionId, string expectedSid) { Assert.Equal(TargetSid, expectedSid); LogoffCalls++; }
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

    private sealed class StaticResponseHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
