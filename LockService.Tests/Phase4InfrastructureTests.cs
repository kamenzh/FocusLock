using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using FocusLock.Client;
using FocusLock.Security;
using LockService;
using LockService.Diagnostics;
using LockService.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shared;
using Xunit;

namespace LockService.Tests;

public sealed class Phase4InfrastructureTests : IDisposable
{
    private readonly string tempRoot = Path.Combine(Path.GetTempPath(), "FocusLockPhase4Tests", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("FocusLockControl")]
    [InlineData("FocusLock_Pipe-1")]
    public void ServiceSettingsAcceptsValidNamedPipeNamesAndDefaults(string pipeName)
    {
        var settings = new ServiceSettings
        {
            NamedPipeName = pipeName,
            GracePeriodSeconds = 60,
            StateDirectory = tempRoot
        };
        var address = settings.Validate();
        Assert.Equal(IPAddress.Loopback, address);
        Assert.True(settings.HttpEnabled);
        Assert.True(settings.NamedPipeEnabled);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("bad\\pipe")]
    [InlineData("bad/pipe")]
    [InlineData("bad:pipe")]
    [InlineData(" leading")]
    [InlineData("trailing ")]
    public void ServiceSettingsRejectsInvalidNamedPipeNames(string pipeName)
    {
        var settings = new ServiceSettings
        {
            NamedPipeEnabled = true,
            NamedPipeName = pipeName,
            StateDirectory = tempRoot
        };
        Assert.Throws<InvalidOperationException>(() => settings.Validate());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(60)]
    [InlineData(600)]
    public void ServiceSettingsAcceptsValidGracePeriodBounds(int graceSeconds)
    {
        var settings = new ServiceSettings
        {
            GracePeriodSeconds = graceSeconds,
            StateDirectory = tempRoot
        };
        settings.Validate();
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(601)]
    [InlineData(int.MaxValue)]
    public void ServiceSettingsRejectsOutOfRangeGracePeriod(int graceSeconds)
    {
        var settings = new ServiceSettings
        {
            GracePeriodSeconds = graceSeconds,
            StateDirectory = tempRoot
        };
        Assert.Throws<InvalidOperationException>(() => settings.Validate());
    }

    [Fact]
    public void ServiceSettingsRequiresAtLeastOneLocalTransportUnlessExternalAllowed()
    {
        var neither = new ServiceSettings
        {
            HttpEnabled = false,
            NamedPipeEnabled = false,
            StateDirectory = tempRoot
        };
        Assert.Throws<InvalidOperationException>(() => neither.Validate());
        Assert.Equal(IPAddress.Loopback, neither.Validate(allowExternalTransportOnly: true));

        var pipeOnly = new ServiceSettings
        {
            HttpEnabled = false,
            NamedPipeEnabled = true,
            StateDirectory = tempRoot
        };
        pipeOnly.Validate();

        var httpOnly = new ServiceSettings
        {
            HttpEnabled = true,
            NamedPipeEnabled = false,
            StateDirectory = tempRoot
        };
        httpOnly.Validate();
    }

    [Theory]
    [InlineData("CurrentUser", DataProtectionScope.CurrentUser)]
    [InlineData("currentuser", DataProtectionScope.CurrentUser)]
    [InlineData("LocalMachine", DataProtectionScope.LocalMachine)]
    [InlineData("localmachine", DataProtectionScope.LocalMachine)]
    [InlineData(" LocalMachine ", DataProtectionScope.LocalMachine)]
    public void AuthenticationSettingsResolvesValidScopes(string scopeText, DataProtectionScope expected)
    {
        var settings = new AuthenticationSettings { Scope = scopeText };
        Assert.Equal(expected, settings.ResolveScope());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Machine")]
    [InlineData("User")]
    [InlineData("Unknown")]
    public void AuthenticationSettingsRejectsInvalidScopes(string scopeText)
    {
        var settings = new AuthenticationSettings { Scope = scopeText };
        Assert.Throws<InvalidOperationException>(() => settings.ResolveScope());
    }

    [Fact]
    public void DirectoryAclGuardRestrictsDirectoryAndDetectsBroadAccess()
    {
        var dir = Path.Combine(tempRoot, "acl-test");
        Assert.False(DirectoryAclGuard.IsRestrictedToAdminsAndOwner(dir));

        var logger = new CaptureLogger();
        DirectoryAclGuard.EnsureRestrictedDirectory(dir, logger);

        Assert.True(Directory.Exists(dir));
        Assert.True(DirectoryAclGuard.IsRestrictedToAdminsAndOwner(dir));

        var security = new DirectoryInfo(dir).GetAccessControl(AccessControlSections.Access);
        Assert.True(security.AreAccessRulesProtected);

        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Where(r => r.AccessControlType == AccessControlType.Allow)
            .ToList();

        var sids = rules.Select(r => (SecurityIdentifier)r.IdentityReference).ToHashSet();
        Assert.Contains(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), sids);
        Assert.Contains(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), sids);
        Assert.DoesNotContain(new SecurityIdentifier(WellKnownSidType.WorldSid, null), sids);
        Assert.DoesNotContain(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), sids);
        Assert.DoesNotContain(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), sids);

        // Temporarily grant BUILTIN\Users read access and confirm detection catches it.
        var usersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        security.AddAccessRule(new FileSystemAccessRule(
            usersSid,
            FileSystemRights.Read,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        new DirectoryInfo(dir).SetAccessControl(security);
        Assert.False(DirectoryAclGuard.IsRestrictedToAdminsAndOwner(dir));

        // Re-applying EnsureRestrictedDirectory restores strict lockdown.
        DirectoryAclGuard.EnsureRestrictedDirectory(dir, logger);
        Assert.True(DirectoryAclGuard.IsRestrictedToAdminsAndOwner(dir));
    }

    [Fact]
    public void NamedPipeAclGrantsOnlySystemAdminsAndCurrentUser()
    {
        var pipeSecurity = NamedPipeAcl.CreateAdminOnlyPipeSecurity();
        Assert.True(pipeSecurity.AreAccessRulesProtected);

        var rules = pipeSecurity.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>()
            .Where(r => r.AccessControlType == AccessControlType.Allow)
            .ToList();

        var sids = rules.Select(r => (SecurityIdentifier)r.IdentityReference).ToHashSet();
        Assert.Contains(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), sids);
        Assert.Contains(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), sids);
        Assert.DoesNotContain(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), sids);
        Assert.DoesNotContain(new SecurityIdentifier(WellKnownSidType.WorldSid, null), sids);
        Assert.DoesNotContain(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), sids);
        Assert.All(rules, rule => Assert.Equal(PipeAccessRights.FullControl, rule.PipeAccessRights));
    }

    [Fact]
    public async Task EndToEndAuthenticatedNamedPipeKestrelServerWorks()
    {
        var pipeName = $"FocusLockTestPipe_{Guid.NewGuid():N}";
        var clock = new SecurityTestClock();
        var secrets = new TestSecretStore();
        var accounts = new FakeAccounts();
        var store = new MemoryStore();
        var audit = new CaptureAudit();
        var settings = new ServiceSettings
        {
            HttpEnabled = false,
            NamedPipeEnabled = true,
            NamedPipeName = pipeName,
            StateDirectory = Path.Combine(tempRoot, "pipe-e2e")
        };

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.Logging.ClearProviders();
        NamedPipeAcl.ConfigureNamedPipeTransport(builder, settings);
        builder.WebHost.ConfigureKestrel(options => NamedPipeAcl.ConfigureNamedPipe(options, settings));
        builder.Services.AddSingleton<IClock>(clock);
        builder.Services.AddSingleton<ISecretStore>(secrets);
        builder.Services.AddSingleton<INonceStore>(new NonceStore(clock));
        builder.Services.AddSingleton<IRequestAuthenticator, RequestAuthenticator>();
        builder.Services.AddSingleton<ISecurityAudit>(audit);
        builder.Services.AddSingleton(new LockManager(
            clock,
            store,
            new AccountEnforcementSettings { Enabled = true, DryRun = false, TargetUsername = "FocusLockTest" },
            accounts,
            audit: audit));

        await using var app = builder.Build();
        app.UseRouting();
        app.UseMiddleware<AuthenticationMiddleware>();
        app.MapFocusLockApi();
        await app.StartAsync();

        try
        {
            using var http = FocusLockTransport.CreateNamedPipeHttpClient(pipeName, TimeSpan.FromSeconds(10));
            var client = new FocusLockApiClient(http, secrets, () => clock.UtcNow);

            var initial = await client.GetStatusAsync();
            Assert.False(initial.Locked);

            var locked = await client.LockAsync(5);
            Assert.True(locked.Locked);
            Assert.Equal(300, locked.RemainingSeconds);
            Assert.False(accounts.Enabled);

            var duringLock = await client.GetStatusAsync();
            Assert.True(duringLock.Locked);

            var unlocked = await client.UnlockAsync();
            Assert.False(unlocked.Locked);
            Assert.True(accounts.Enabled);

            // Confirm unauthenticated call over the named pipe still fails closed with 401.
            using var unauthResponse = await http.GetAsync("/api/status");
            Assert.Equal(HttpStatusCode.Unauthorized, unauthResponse.StatusCode);

            Assert.Contains(SecurityEvent.LockAccepted, audit.Events);
            Assert.Contains(SecurityEvent.UnlockAccepted, audit.Events);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task StartupDiagnosticsLogsCleanlyWithoutThrowingWhenSecretMissingOrTargetUnconfigured()
    {
        var dir = Path.Combine(tempRoot, "diag-warn");
        Directory.CreateDirectory(dir);
        var settings = new ServiceSettings { StateDirectory = dir, GracePeriodSeconds = 30 };
        var enforcement = new AccountEnforcementSettings { Enabled = true, TargetUsername = "" };
        var auth = new AuthenticationSettings { Scope = "CurrentUser", SecretFile = Path.Combine(dir, "missing.secret.dpapi") };
        var logger = new CaptureLogger();

        var report = await StartupDiagnostics.RunStartupChecksAsync(
            settings,
            enforcement,
            auth,
            new MissingSecretStore(),
            new FailingTargetAccountManager(),
            logger);

        Assert.True(report.IsWindows);
        Assert.False(report.SecretAvailable);
        Assert.True(report.EnforcementEnabled);
        Assert.False(report.TargetAccountValid);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("secret", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("target account", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("FocusLock startup summary", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StartupDiagnosticsReportsHealthyStateWhenConfiguredAndRestricted()
    {
        var dir = Path.Combine(tempRoot, "diag-ok");
        DirectoryAclGuard.EnsureRestrictedDirectory(dir);
        var settings = new ServiceSettings { StateDirectory = dir };
        var enforcement = new AccountEnforcementSettings { Enabled = true, DryRun = true, TargetUsername = "FocusLockTest" };
        var auth = new AuthenticationSettings { Scope = "LocalMachine" };
        var logger = new CaptureLogger();

        var report = await StartupDiagnostics.RunStartupChecksAsync(
            settings,
            enforcement,
            auth,
            new TestSecretStore(),
            new FakeAccounts(),
            logger);

        Assert.True(report.StateDirectoryRestricted);
        Assert.True(report.SecretAvailable);
        Assert.Equal("LocalMachine", report.SecretScope);
        Assert.True(report.TargetAccountValid);
        Assert.Equal("ValidEnabled", report.TargetAccountStatus);

        // ConfigureWindowsEventLog should safely no-op outside Windows Service mode.
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        StartupDiagnostics.ConfigureWindowsEventLog(builder.Logging);
    }

    [Fact]
    public void StateDirectoryLeaseWritesDiagnosticJsonAndEnforcesExclusivity()
    {
        var dir = Path.Combine(tempRoot, "lease-diag");
        var settings = new ServiceSettings { StateDirectory = dir };
        var beforeUtc = DateTimeOffset.UtcNow.AddSeconds(-2);
        string lockFilePath;

        using (var lease = new StateDirectoryLease(settings))
        {
            lockFilePath = lease.LockFilePath;
            Assert.True(DirectoryAclGuard.IsRestrictedToAdminsAndOwner(dir));
            Assert.Throws<IOException>(() => new StateDirectoryLease(settings));
        }

        var json = File.ReadAllText(lockFilePath);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal(Environment.ProcessId, root.GetProperty("pid").GetInt32());
        Assert.Equal(Environment.MachineName, root.GetProperty("machineName").GetString());
        var startedUtc = root.GetProperty("startedUtc").GetDateTimeOffset();
        Assert.InRange(startedUtc, beforeUtc, DateTimeOffset.UtcNow.AddSeconds(2));
    }

    [Fact]
    public void SendSessionWarningRefusesWhenEnforcementDisabledOrDryRun()
    {
        var dryRunManager = new WindowsAccountManager(new AccountEnforcementSettings
        {
            Enabled = true,
            DryRun = true,
            TargetUsername = "FocusLockTest"
        });
        Assert.Throws<EnforcementException>(() =>
            dryRunManager.SendSessionWarning(1, "S-1-5-21-1-2-3-1001", "FocusLock", "Saving work", 30));

        var disabledManager = new WindowsAccountManager(new AccountEnforcementSettings
        {
            Enabled = false,
            DryRun = false,
            TargetUsername = "FocusLockTest"
        });
        Assert.Throws<EnforcementException>(() =>
            disabledManager.SendSessionWarning(1, "S-1-5-21-1-2-3-1001", "FocusLock", "Saving work", 30));

        // Existing IAccountManager fakes inherit the default no-op implementation cleanly.
        IAccountManager fake = new FakeAccounts();
        fake.SendSessionWarning(1, "S-1-5-21-1-2-3-1001", "FocusLock", "Warning", 30);
    }

    [Fact]
    public void RecoveryScriptChainedAuditMatchesFileSecurityAuditAcrossRestart()
    {
        var stateDir = Path.Combine(tempRoot, "recovery-audit-chain");
        Directory.CreateDirectory(stateDir);
        var settings = new ServiceSettings { StateDirectory = stateDir };
        var clock = new SecurityTestClock();

        // 1. Service writes initial events before recovery.
        var serviceBeforeRecovery = new FileSecurityAudit(clock, settings, NullLogger<FileSecurityAudit>.Instance);
        serviceBeforeRecovery.Record(SecurityEvent.LockAccepted, "ManualLock");
        clock.UtcNow = clock.UtcNow.AddSeconds(5);
        serviceBeforeRecovery.Record(SecurityEvent.AuthenticationRejected, "InvalidSignature");
        clock.UtcNow = clock.UtcNow.AddSeconds(5);
        serviceBeforeRecovery.Record(SecurityEvent.AccountDisabled, "Enforcement");

        var beforeCheck = serviceBeforeRecovery.ReadAndVerify(100);
        Assert.True(beforeCheck.ChainValid);
        Assert.Equal(3, beforeCheck.VerifiedEntries);

        // 2. Execute the actual PowerShell chained-audit functions from scripts/Recover-TargetAccount.ps1.
        var scriptPath = Path.Combine(FindRepoRoot(), "scripts", "Recover-TargetAccount.ps1");
        var invokeCommand =
            BuildExtractFunctionsPsCommand(scriptPath, ["Add-FocusLockChainedAuditEntry", "Write-FocusLockRecoveryAudit"]) +
            $"Write-FocusLockRecoveryAudit -StateDirectory '{EscapePsSingleQuoted(stateDir)}' -ReasonCode 'AdminRecoveryScript'";
        RunPowerShellOrThrow(invokeCommand);

        // 3. Service restarts with a fresh FileSecurityAudit instance and appends post-recovery events.
        clock.UtcNow = clock.UtcNow.AddSeconds(10);
        var serviceAfterRestart = new FileSecurityAudit(clock, settings, NullLogger<FileSecurityAudit>.Instance);
        serviceAfterRestart.Record(SecurityEvent.AccountEnabled, "PostRecovery");
        clock.UtcNow = clock.UtcNow.AddSeconds(5);
        serviceAfterRestart.Record(SecurityEvent.UnlockAccepted, "ManualUnlock");

        var afterCheck = serviceAfterRestart.ReadAndVerify(100);
        Assert.True(afterCheck.ChainValid, $"Security audit chain broke at index {afterCheck.BrokenAtIndex}.");
        Assert.Null(afterCheck.BrokenAtIndex);
        Assert.Equal(6, afterCheck.VerifiedEntries);

        var recoveryEntry = Assert.Single(afterCheck.Entries, e => e.Event == "RecoveryCompleted");
        Assert.Equal("AdminRecoveryScript", recoveryEntry.ReasonCode);
        Assert.Equal(4L, recoveryEntry.Sequence);
        Assert.NotNull(recoveryEntry.EntryHash);
        Assert.Equal(64, recoveryEntry.EntryHash!.Length);

        // 4. Independently verify audit/state-audit.jsonl hash chain (LockAccepted, AccountDisabled, RecoveryCompleted, AccountEnabled, UnlockAccepted).
        var stateAuditPath = Path.Combine(stateDir, "audit", "state-audit.jsonl");
        Assert.True(File.Exists(stateAuditPath), "Expected state-audit.jsonl to exist.");
        var stateLines = File.ReadAllLines(stateAuditPath);
        Assert.Equal(5, stateLines.Length);

        var expectedPrevHash = FileSecurityAudit.GenesisHash;
        var expectedEvents = new[] { "LockAccepted", "AccountDisabled", "RecoveryCompleted", "AccountEnabled", "UnlockAccepted" };
        for (var i = 0; i < stateLines.Length; i++)
        {
            using var doc = JsonDocument.Parse(stateLines[i]);
            var root = doc.RootElement;
            var seq = root.GetProperty("sequence").GetInt64();
            var ts = root.GetProperty("timestampUtc").GetDateTimeOffset();
            var ev = root.GetProperty("event").GetString()!;
            var reason = root.TryGetProperty("reasonCode", out var rcProp) && rcProp.ValueKind == JsonValueKind.String
                ? rcProp.GetString()
                : null;
            var prev = root.GetProperty("previousHash").GetString()!;
            var hash = root.GetProperty("entryHash").GetString()!;

            Assert.Equal(i + 1, seq);
            Assert.Equal(expectedEvents[i], ev);
            Assert.Equal(expectedPrevHash, prev);
            Assert.Equal(FileSecurityAudit.ComputeEntryHash(seq, ts, ev, reason, prev), hash);
            expectedPrevHash = hash;
        }
    }

    [Fact]
    public void RecoveryScriptChainedAuditRotatesOversizedLogsAndStartsFreshChainAtSequenceOne()
    {
        var stateDir = Path.Combine(tempRoot, "recovery-audit-rotate");
        Directory.CreateDirectory(stateDir);
        var settings = new ServiceSettings { StateDirectory = stateDir };
        var clock = new SecurityTestClock();

        var serviceAudit = new FileSecurityAudit(clock, settings, NullLogger<FileSecurityAudit>.Instance);
        serviceAudit.Record(SecurityEvent.LockAccepted, "Initial");
        clock.UtcNow = clock.UtcNow.AddSeconds(1);
        serviceAudit.Record(SecurityEvent.AccountDisabled, "Enforced");

        var scriptPath = Path.Combine(FindRepoRoot(), "scripts", "Recover-TargetAccount.ps1");
        var invokeCommand =
            BuildExtractFunctionsPsCommand(scriptPath, ["Add-FocusLockChainedAuditEntry", "Write-FocusLockRecoveryAudit"]) +
            $"Write-FocusLockRecoveryAudit -StateDirectory '{EscapePsSingleQuoted(stateDir)}' -ReasonCode 'AdminRecoveryScript' -MaxFileBytes 128";
        RunPowerShellOrThrow(invokeCommand);

        Assert.True(File.Exists(Path.Combine(stateDir, "audit", "security-audit.previous.jsonl")));
        Assert.True(File.Exists(Path.Combine(stateDir, "audit", "state-audit.previous.jsonl")));

        var restartedAudit = new FileSecurityAudit(clock, settings, NullLogger<FileSecurityAudit>.Instance);
        var verify = restartedAudit.ReadAndVerify(100);
        Assert.True(verify.ChainValid);
        Assert.Null(verify.BrokenAtIndex);
        Assert.Equal(1, verify.VerifiedEntries);
        var entry = Assert.Single(verify.Entries);
        Assert.Equal(1L, entry.Sequence);
        Assert.Equal(FileSecurityAudit.GenesisHash, entry.PreviousHash);
        Assert.Equal("RecoveryCompleted", entry.Event);
    }

    [Fact]
    public void RecoveryAndUninstallScriptsFollowProgramCsConfigMergePrecedence()
    {
        var configDir = Path.Combine(tempRoot, "config-merge");
        Directory.CreateDirectory(configDir);

        var baseState = Path.Combine(tempRoot, "state-base");
        var prodState = Path.Combine(tempRoot, "state-prod");
        var localState = Path.Combine(tempRoot, "state-local");
        var envState = Path.Combine(tempRoot, "state-env");
        var explicitState = Path.Combine(tempRoot, "state-explicit");

        File.WriteAllText(Path.Combine(configDir, "appsettings.json"), JsonSerializer.Serialize(new
        {
            AccountEnforcement = new { TargetUsername = "BaseTarget", RecoveryAdminUsername = "BaseAdmin" },
            Service = new { StateDirectory = baseState }
        }));
        File.WriteAllText(Path.Combine(configDir, "appsettings.Production.json"), JsonSerializer.Serialize(new
        {
            AccountEnforcement = new { TargetUsername = "ProdTarget" },
            Service = new { StateDirectory = prodState }
        }));
        File.WriteAllText(Path.Combine(configDir, "appsettings.Local.json"), JsonSerializer.Serialize(new
        {
            AccountEnforcement = new { TargetUsername = "LocalTarget", RecoveryAdminUsername = "LocalAdmin" },
            Service = new { StateDirectory = localState }
        }));

        var repoRoot = FindRepoRoot();
        var recoverScript = Path.Combine(repoRoot, "scripts", "Recover-TargetAccount.ps1");
        var uninstallScript = Path.Combine(repoRoot, "scripts", "Uninstall-FocusLockService.ps1");

        // 1. Recovery script merges appsettings.json -> appsettings.Production.json -> appsettings.Local.json
        var recoverCmd =
            BuildExtractFunctionsPsCommand(recoverScript,
            [
                "Get-JsonSectionValue",
                "Resolve-InstalledServiceConfigDirectory",
                "Resolve-FocusLockRecoveryConfiguration"
            ]) +
            "Remove-Item Env:AccountEnforcement__TargetUsername -ErrorAction SilentlyContinue; " +
            "Remove-Item Env:AccountEnforcement__RecoveryAdminUsername -ErrorAction SilentlyContinue; " +
            "Remove-Item Env:Service__StateDirectory -ErrorAction SilentlyContinue; " +
            $"$r1 = Resolve-FocusLockRecoveryConfiguration -ExplicitConfigurationPath '{EscapePsSingleQuoted(Path.Combine(configDir, "appsettings.json"))}' -EnvironmentName 'Production'; " +
            $"$env:Service__StateDirectory = '{EscapePsSingleQuoted(envState)}'; " +
            $"$r2 = Resolve-FocusLockRecoveryConfiguration -ExplicitConfigurationPath '{EscapePsSingleQuoted(Path.Combine(configDir, "appsettings.json"))}' -EnvironmentName 'Production'; " +
            $"$r3 = Resolve-FocusLockRecoveryConfiguration -ExplicitConfigurationPath '{EscapePsSingleQuoted(Path.Combine(configDir, "appsettings.json"))}' -EnvironmentName 'Production' -ExplicitStateDirectory '{EscapePsSingleQuoted(explicitState)}'; " +
            "@{ r1 = $r1; r2 = $r2; r3 = $r3 } | ConvertTo-Json -Depth 5 -Compress";

        var recoverJson = RunPowerShellOrThrow(recoverCmd);
        using (var doc = JsonDocument.Parse(recoverJson))
        {
            Assert.Equal("LocalTarget", doc.RootElement.GetProperty("r1").GetProperty("TargetUsername").GetString());
            Assert.Equal("LocalAdmin", doc.RootElement.GetProperty("r1").GetProperty("RecoveryAdminUsername").GetString());
            Assert.Equal(Path.GetFullPath(localState), doc.RootElement.GetProperty("r1").GetProperty("StateDirectory").GetString());
            Assert.Equal(Path.GetFullPath(envState), doc.RootElement.GetProperty("r2").GetProperty("StateDirectory").GetString());
            Assert.Equal(Path.GetFullPath(explicitState), doc.RootElement.GetProperty("r3").GetProperty("StateDirectory").GetString());
        }

        // 2. Uninstall script merges appsettings.json -> appsettings.Production.json -> appsettings.Local.json -> Env -> -StateDirectory
        var uninstallCmd =
            BuildExtractFunctionsPsCommand(uninstallScript,
            [
                "Assert-AbsolutePath",
                "Get-JsonSectionValue",
                "Resolve-InstalledServiceBinaryDirectory",
                "Resolve-EffectiveUninstallConfig"
            ]) +
            "Remove-Item Env:Service__StateDirectory -ErrorAction SilentlyContinue; " +
            $"$u1 = Resolve-EffectiveUninstallConfig -ExplicitConfigPath '{EscapePsSingleQuoted(Path.Combine(configDir, "appsettings.json"))}'; " +
            $"$env:Service__StateDirectory = '{EscapePsSingleQuoted(envState)}'; " +
            $"$u2 = Resolve-EffectiveUninstallConfig -ExplicitConfigPath '{EscapePsSingleQuoted(Path.Combine(configDir, "appsettings.json"))}'; " +
            $"$u3 = Resolve-EffectiveUninstallConfig -ExplicitConfigPath '{EscapePsSingleQuoted(Path.Combine(configDir, "appsettings.json"))}' -ExplicitStateDirectory '{EscapePsSingleQuoted(explicitState)}'; " +
            "@{ u1 = $u1; u2 = $u2; u3 = $u3 } | ConvertTo-Json -Depth 5 -Compress";

        var uninstallJson = RunPowerShellOrThrow(uninstallCmd);
        using (var doc = JsonDocument.Parse(uninstallJson))
        {
            Assert.Equal(Path.GetFullPath(localState), doc.RootElement.GetProperty("u1").GetProperty("StateDirectory").GetString());
            Assert.Equal(Path.GetFullPath(envState), doc.RootElement.GetProperty("u2").GetProperty("StateDirectory").GetString());
            Assert.Equal(Path.GetFullPath(explicitState), doc.RootElement.GetProperty("u3").GetProperty("StateDirectory").GetString());
        }
    }

    [Fact]
    public void AllPowerShellScriptsInScriptsDirectoryHaveZeroParseErrors()
    {
        var scriptsDir = Path.Combine(FindRepoRoot(), "scripts");
        var scripts = Directory.GetFiles(scriptsDir, "*.ps1", SearchOption.TopDirectoryOnly);
        Assert.NotEmpty(scripts);

        foreach (var scriptPath in scripts)
        {
            var escapedPath = EscapePsSingleQuoted(scriptPath);
            var command =
                "$tokens = $null; $errors = $null; " +
                $"[void][System.Management.Automation.Language.Parser]::ParseFile('{escapedPath}', [ref]$tokens, [ref]$errors); " +
                "if ($errors -and $errors.Count -gt 0) { $errors | ForEach-Object { [Console]::Error.WriteLine($_.ToString()) }; exit 1 }";
            RunPowerShellOrThrow(command);
        }
    }

    [Theory]
    [InlineData("Install-FocusLockService.ps1")]
    [InlineData("Uninstall-FocusLockService.ps1")]
    [InlineData("Recover-TargetAccount.ps1")]
    public void ProductionServiceScriptsHaveZeroPowerShellParseErrors(string scriptFileName)
    {
        var repoRoot = FindRepoRoot();
        var scriptPath = Path.Combine(repoRoot, "scripts", scriptFileName);
        Assert.True(File.Exists(scriptPath), $"Expected script at {scriptPath}");

        var escapedPath = EscapePsSingleQuoted(scriptPath);
        var command =
            $"$tokens = $null; $errors = $null; " +
            $"[void][System.Management.Automation.Language.Parser]::ParseFile('{escapedPath}', [ref]$tokens, [ref]$errors); " +
            $"if ($errors.Count -gt 0) {{ $errors | ForEach-Object {{ Write-Error $_.ToString() }}; exit 1 }}";
        RunPowerShellOrThrow(command);
    }

    private static string EscapePsSingleQuoted(string value) =>
        value.Replace("'", "''", StringComparison.Ordinal);

    private static string BuildExtractFunctionsPsCommand(string scriptPath, IReadOnlyList<string> functionNames)
    {
        var escapedPath = EscapePsSingleQuoted(scriptPath);
        var namesLiteral = string.Join(", ", functionNames.Select(n => $"'{EscapePsSingleQuoted(n)}'"));
        return
            "$ErrorActionPreference = 'Stop'; Set-StrictMode -Version Latest; " +
            "$tokens = $null; $errors = $null; " +
            $"$ast = [System.Management.Automation.Language.Parser]::ParseFile('{escapedPath}', [ref]$tokens, [ref]$errors); " +
            "if ($errors -and $errors.Count -gt 0) { throw ($errors -join '; ') }; " +
            $"$wanted = @({namesLiteral}); " +
            "$defs = $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and ($wanted -contains $n.Name) }, $true); " +
            "if ($defs.Count -ne $wanted.Count) { throw \"Expected $($wanted.Count) functions, found $($defs.Count).\" }; " +
            "foreach ($d in $defs) { Invoke-Expression $d.Extent.Text }; ";
    }

    private static string RunPowerShellOrThrow(string command)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(command);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start powershell.exe.");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(20000), "PowerShell process timed out.");
        Assert.True(process.ExitCode == 0, $"PowerShell exited with {process.ExitCode}: {stderr} {stdout}");
        return stdout.Trim();
    }

    private static string FindRepoRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "FocusLock.sln")))
            {
                return current.FullName;
            }
            current = current.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate FocusLock.sln from test base directory.");
    }

    public void Dispose()
    {
        if (Directory.Exists(tempRoot))
        {
            try { Directory.Delete(tempRoot, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class MissingSecretStore : ISecretStore
    {
        public Task<byte[]> ReadAsync(CancellationToken cancellationToken = default) => throw new SecretUnavailableException();
    }

    private sealed class FailingTargetAccountManager : IAccountManager
    {
        public AccountDetails? GetTargetAccount() => throw new EnforcementException("Configure a single unqualified local TargetUsername first.");
        public IReadOnlyList<AccountSession> GetInteractiveSessions() => [];
        public void DisableTarget(string expectedSid) => throw new InvalidOperationException("Must not mutate during startup diagnostics.");
        public void EnableTarget(string expectedSid) => throw new InvalidOperationException("Must not mutate during startup diagnostics.");
        public void LogOffTargetSession(int sessionId, string expectedSid) => throw new InvalidOperationException("Must not mutate during startup diagnostics.");
    }

    private sealed class CaptureAudit : ISecurityAudit
    {
        public List<SecurityEvent> Events { get; } = [];
        public void Record(SecurityEvent kind, string? reasonCode = null) => Events.Add(kind);
    }

    private sealed class MemoryStore : ILockStateStore
    {
        public LockState State = LockState.Unlocked;
        public Task<LockState> LoadAsync(CancellationToken ct) => Task.FromResult(State);
        public Task SaveAsync(LockState state, CancellationToken ct) { State = state; return Task.CompletedTask; }
    }

    private sealed class FakeAccounts : IAccountManager
    {
        private const string Sid = "S-1-5-21-1-2-3-1001";
        public bool Enabled = true;
        public AccountDetails GetTargetAccount() => new("FocusLockTest", Sid, true, Enabled, false, false, false);
        public IReadOnlyList<AccountSession> GetInteractiveSessions() => [];
        public void DisableTarget(string expectedSid) { Assert.Equal(Sid, expectedSid); Enabled = false; }
        public void EnableTarget(string expectedSid) { Assert.Equal(Sid, expectedSid); Enabled = true; }
        public void LogOffTargetSession(int sessionId, string expectedSid) => throw new InvalidOperationException("No sessions");
    }

    private sealed class CaptureLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}
