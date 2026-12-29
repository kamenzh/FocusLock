using System.Net;
using FocusLock.Client;
using LockController.Services;
using LockController.ViewModels;
using Shared;
using Xunit;

namespace LockController.Tests;

public sealed class MainViewModelTests
{
    private static readonly DateTimeOffset BaseNow = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    private static (MainViewModel Vm, FakeFocusLockClient Client, FakeFocusLockClientFactory Factory, FakeDialogService Dialog, FakeThemeService Theme, FakeTimeProvider Clock)
        CreateSut(ControllerSettings? settings = null, Func<ControllerProfile, IFocusLockClient>? resolver = null)
    {
        var client = new FakeFocusLockClient();
        var factory = new FakeFocusLockClientFactory(resolver ?? (_ => client));
        var dialog = new FakeDialogService();
        var theme = new FakeThemeService();
        var clock = new FakeTimeProvider(BaseNow);
        var cfg = settings ?? new ControllerSettings { Theme = "Dark" };
        var vm = new MainViewModel(cfg, factory, dialog, theme, clock, a => a());
        return (vm, client, factory, dialog, theme, clock);
    }

    [Fact]
    public async Task RefreshStatusAsync_Unlocked_EnablesLockAndDisplaysActualEnvironment()
    {
        var (vm, client, _, _, _, _) = CreateSut();
        client.OnGetStatus = _ => Task.FromResult(new LockStatus(false, null, 0, "HOME-PC")
        {
            EnforcementEnabled = false,
            ServiceEnvironment = "Production"
        });

        await vm.RefreshStatusAsync();

        Assert.True(vm.IsConnected);
        Assert.Equal("Connected", vm.ConnectionBadgeText);
        Assert.Equal("UNLOCKED", vm.StateText);
        Assert.Equal("HOME-PC · Production", vm.EnvironmentSubtitle);
        Assert.DoesNotContain("Development", vm.EnvironmentSubtitle);
        Assert.Equal("Timer Only", vm.EnforcementModeBadge);
        Assert.True(vm.CanLock);
        Assert.False(vm.CanExtend);
        Assert.False(vm.CanUnlock);
        Assert.True(vm.ShowLockPanel);
        Assert.False(vm.ShowExtendPanel);
    }

    [Fact]
    public async Task RefreshStatusAsync_Locked_DisablesLockEnablesExtendAndInterpolatesCountdown()
    {
        var (vm, client, _, _, _, clock) = CreateSut();
        // 25 hours 10 minutes 5 seconds lock -> tests > 24h formatting (dd:hh:mm:ss) and no 12h clamp
        var lockUntil = BaseNow + new TimeSpan(1, 1, 10, 5);
        client.OnGetStatus = _ => Task.FromResult(new LockStatus(true, lockUntil, (long)(lockUntil - BaseNow).TotalSeconds, "STUDY-PC")
        {
            EnforcementEnabled = true,
            DryRun = false,
            TargetAccountConfigured = true,
            TargetUsername = "KidAccount",
            ActiveRestrictions = ["ManualLock", "ScheduledRestriction"]
        });

        await vm.RefreshStatusAsync();

        Assert.True(vm.IsConnected);
        Assert.Equal("LOCKED", vm.StateText);
        Assert.False(vm.CanLock);
        Assert.True(vm.CanExtend);
        Assert.True(vm.CanUnlock);
        Assert.False(vm.ShowLockPanel);
        Assert.True(vm.ShowExtendPanel);
        Assert.Equal("Enforced: KidAccount", vm.EnforcementModeBadge);
        Assert.Equal(["ManualLock", "ScheduledRestriction"], vm.ActiveRestrictions.ToArray());
        Assert.Equal("01:01:10:05", vm.RemainingText);
        Assert.True(vm.ShowCountdown);
        Assert.True(vm.TrayTooltipText.Length <= 63);

        // Advance local clock by 3 seconds without polling -> smooth local countdown interpolation
        clock.Advance(TimeSpan.FromSeconds(3));
        vm.UpdateCountdownTick();
        Assert.Equal("01:01:10:02", vm.RemainingText);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Conflict)]
    public async Task CommandApiError_400Or409_PreservesConnectionAndLockStateWithInlineBanner(HttpStatusCode code)
    {
        var (vm, client, _, _, _, _) = CreateSut();
        var lockUntil = BaseNow.AddMinutes(45);
        client.OnGetStatus = _ => Task.FromResult(new LockStatus(true, lockUntil, 2700, "STUDY-PC")
        {
            EnforcementEnabled = true,
            TargetAccountConfigured = true,
            TargetUsername = "KidAccount"
        });
        client.OnExtendLock = (_, _) => throw new FocusLockApiException(ApiFailureKind.Api, "Cannot exceed maximum lock horizon.", code);

        await vm.RefreshStatusAsync();
        await vm.ExtendLockAsync(60);

        Assert.True(vm.IsConnected);
        Assert.Equal(ConnectionState.Connected, vm.ConnectionState);
        Assert.Equal("Connected", vm.ConnectionBadgeText);
        Assert.Equal("LOCKED", vm.StateText);
        Assert.True(vm.ShowCountdown);
        Assert.Equal("00:45:00", vm.RemainingText);
        Assert.True(vm.HasBanner);
        Assert.Equal(BannerSeverity.Error, vm.BannerSeverity);
        Assert.Equal("Cannot exceed maximum lock horizon.", vm.BannerMessage);
    }

    [Fact]
    public async Task RefreshStatusAsync_GraceWarning_ShowsGraceCountdownAndSkipOption()
    {
        var (vm, client, _, _, _, clock) = CreateSut();
        client.OnGetStatus = _ => Task.FromResult(new LockStatus(false, null, 0, "PC-1")
        {
            GraceWarningActive = true,
            GraceRemainingSeconds = 60,
            ConfiguredGraceSeconds = 60
        });

        await vm.RefreshStatusAsync();

        Assert.Equal("GRACE WARNING", vm.StateText);
        Assert.Equal("Grace warning remaining", vm.CountdownLabel);
        Assert.Equal("00:01:00", vm.RemainingText);
        Assert.True(vm.ShowCountdown);
        Assert.True(vm.ShowSkipGraceOption);
        Assert.False(vm.CanLock);
        Assert.True(vm.CanUnlock);

        clock.Advance(TimeSpan.FromSeconds(15));
        vm.UpdateCountdownTick();
        Assert.Equal("00:00:45", vm.RemainingText);
    }

    [Fact]
    public async Task LockAsync_RespectsValidationConfirmationAndImmediateFlag()
    {
        var (vm, client, _, dialog, _, _) = CreateSut();
        client.OnGetStatus = _ => Task.FromResult(new LockStatus(false, null, 0, "PC-1")
        {
            ConfiguredGraceSeconds = 60
        });
        await vm.RefreshStatusAsync();

        // Out-of-range duration rejected with inline warning (no dialog, no API call)
        vm.CustomMinutesText = "999";
        await vm.LockAsync();
        Assert.Empty(dialog.LockPrompts);
        Assert.Empty(client.LockCalls);
        Assert.Equal(BannerSeverity.Warning, vm.BannerSeverity);

        // User cancels confirmation dialog
        vm.CustomMinutesText = "45";
        vm.SkipGraceWarning = true;
        dialog.LockConfirmationResult = false;
        await vm.LockAsync();
        Assert.Single(dialog.LockPrompts);
        Assert.Empty(client.LockCalls);

        // User confirms -> calls client with immediate: true
        dialog.LockConfirmationResult = true;
        await vm.LockAsync();
        Assert.Single(client.LockCalls);
        Assert.Equal((45, true), client.LockCalls[0]);
        Assert.Equal("LOCKED", vm.StateText);
    }

    [Fact]
    public async Task UnlockAsync_UsesTimerLabelWhenEnforcementDisabledAndUsernameWhenEnabled()
    {
        var (vm, client, _, dialog, _, _) = CreateSut();
        client.OnGetStatus = _ => Task.FromResult(new LockStatus(true, BaseNow.AddMinutes(30), 1800, "PC-1")
        {
            EnforcementEnabled = false,
            TargetUsername = "ShouldNotAppear"
        });
        await vm.RefreshStatusAsync();

        dialog.UnlockConfirmationResult = false;
        await vm.UnlockAsync();
        Assert.Single(dialog.UnlockPrompts);
        Assert.Equal("the active FocusLock timer", dialog.UnlockPrompts[0]);
        Assert.Equal(0, client.UnlockCallCount);

        // Now enable enforcement
        client.OnGetStatus = _ => Task.FromResult(new LockStatus(true, BaseNow.AddMinutes(30), 1800, "PC-1")
        {
            EnforcementEnabled = true,
            TargetAccountConfigured = true,
            TargetUsername = "KidAccount"
        });
        await vm.RefreshStatusAsync();

        dialog.UnlockConfirmationResult = true;
        await vm.UnlockAsync();
        Assert.Equal("KidAccount", dialog.UnlockPrompts[1]);
        Assert.Equal(1, client.UnlockCallCount);
        Assert.Equal("UNLOCKED", vm.StateText);
    }

    [Fact]
    public async Task SwitchProfile_DisposesOldSessionAndUpdatesTransportBadge()
    {
        var settings = new ControllerSettings
        {
            ActiveProfileName = "Local Pipe",
            Profiles =
            [
                new ControllerProfile { Name = "Local Pipe", Transport = ControllerSettings.TransportNamedPipe, PipeName = "FocusLockControl", SecretFile = @"C:\a.dpapi" },
                new ControllerProfile { Name = "Local HTTP", Transport = ControllerSettings.TransportLoopbackHttp, TargetHostname = "127.0.0.1", Port = 42831, SecretFile = @"C:\b.dpapi" }
            ]
        };

        var (vm, _, factory, _, _, _) = CreateSut(settings);

        Assert.Equal("Named Pipe", vm.TransportBadgeText);
        Assert.Single(factory.CreatedSessions);
        var firstSession = factory.CreatedSessions[0];
        Assert.False(firstSession.Disposed);

        vm.SelectedProfile = vm.Profiles[1];

        await firstSession.DisposedTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(firstSession.Disposed);
        Assert.Equal(2, factory.CreatedSessions.Count);
        Assert.Equal("Loopback HTTP", vm.TransportBadgeText);

        await vm.ShutdownAsync();
        Assert.True(factory.CreatedSessions[1].Disposed);
    }

    [Fact]
    public void ToggleTheme_SwitchesBetweenDarkAndLight()
    {
        var (vm, _, _, _, theme, _) = CreateSut();
        Assert.True(vm.IsDarkTheme);
        Assert.Equal(AppTheme.Dark, theme.CurrentTheme);

        vm.ToggleThemeCommand.Execute(null);
        Assert.False(vm.IsDarkTheme);
        Assert.Equal(AppTheme.Light, theme.CurrentTheme);
        Assert.Equal(1, theme.ToggleCount);
    }

    [Fact]
    public async Task PollAuthError_SetsAuthErrorConnectionState()
    {
        var (vm, client, _, _, _, _) = CreateSut();
        client.OnGetStatus = _ => throw new FocusLockApiException(ApiFailureKind.Authentication, "Authentication failed.", HttpStatusCode.Unauthorized);

        await vm.RefreshStatusAsync();

        Assert.False(vm.IsConnected);
        Assert.Equal(ConnectionState.AuthError, vm.ConnectionState);
        Assert.Equal("Auth Error", vm.ConnectionBadgeText);
        Assert.Equal("UNKNOWN", vm.StateText);
    }

    [Fact]
    public async Task RefreshStatusAsync_RecoveryRequired_DisablesAllLockCommands()
    {
        var (vm, client, _, _, _, _) = CreateSut();
        client.OnGetStatus = _ => Task.FromResult(new LockStatus(true, BaseNow.AddMinutes(30), 1800, "PC-1")
        {
            EnforcementEnabled = true,
            RecoveryRequired = true,
            EnforcementMessage = "Run Recover-TargetAccount.ps1 as Administrator."
        });

        await vm.RefreshStatusAsync();

        Assert.True(vm.IsConnected);
        Assert.Equal("RECOVERY REQUIRED", vm.StateText);
        Assert.True(vm.IsRecoveryRequired);
        Assert.False(vm.CanLock);
        Assert.False(vm.CanExtend);
        Assert.False(vm.CanUnlock);
        Assert.False(vm.ShowLockPanel);
        Assert.False(vm.ShowExtendPanel);
    }

    [Fact]
    public async Task ExtendLockAsync_SupportsPresetsAndCustomMinutesWithValidation()
    {
        var (vm, client, _, _, _, _) = CreateSut();
        client.OnGetStatus = _ => Task.FromResult(new LockStatus(true, BaseNow.AddMinutes(30), 1800, "PC-1"));
        await vm.RefreshStatusAsync();

        // Preset +15m
        await vm.ExtendLockAsync("15");
        Assert.Equal([15], client.ExtendCalls);

        // Invalid custom extend rejected without API call
        vm.CustomExtendMinutesText = "0";
        await vm.ExtendLockAsync(null);
        Assert.Single(client.ExtendCalls);
        Assert.Equal(BannerSeverity.Warning, vm.BannerSeverity);

        // Valid custom extend
        vm.CustomExtendMinutesText = "45";
        await vm.ExtendLockAsync(null);
        Assert.Equal([15, 45], client.ExtendCalls);
    }

    [Fact]
    public void FocusLockClientFactory_CreatesAndDisposesLoopbackAndNamedPipeSessions()
    {
        var factory = new FocusLockClientFactory();

        using (var loopback = factory.CreateSession(new ControllerProfile
        {
            Name = "Loopback",
            Transport = ControllerSettings.TransportLoopbackHttp,
            TargetHostname = "127.0.0.1",
            Port = 42831,
            SecretFile = @"C:\Secrets\test.dpapi"
        }))
        {
            Assert.NotNull(loopback.Client);
            Assert.Equal("Loopback", loopback.Profile.Name);
        }

        using (var pipe = factory.CreateSession(new ControllerProfile
        {
            Name = "Pipe",
            Transport = ControllerSettings.TransportNamedPipe,
            PipeName = "FocusLockControl",
            SecretFile = @"C:\Secrets\test.dpapi"
        }))
        {
            Assert.NotNull(pipe.Client);
            Assert.Equal("Pipe", pipe.Profile.Name);
        }
    }

    [Fact]
    public void DefaultLegacySettings_SelectsExactProfileReferenceInProfilesCollection()
    {
        var settings = new ControllerSettings
        {
            TargetHostname = "127.0.0.1",
            Port = 42831,
            SecretFile = @"C:\Secrets\legacy.dpapi"
        };

        var (vm, _, factory, _, _, _) = CreateSut(settings);

        Assert.Single(vm.Profiles);
        Assert.NotNull(vm.SelectedProfile);
        Assert.Contains(vm.SelectedProfile, vm.Profiles);
        Assert.Same(vm.Profiles[0], vm.SelectedProfile);
        Assert.Equal("Local PC", vm.SelectedProfile!.Name);
        Assert.Single(factory.CreatedSessions);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(61)]
    public void Startup_InvalidPollIntervalSeconds_SurfacesConfigurationError(int pollInterval)
    {
        var settings = new ControllerSettings { PollIntervalSeconds = pollInterval };

        var (vm, _, factory, _, _, _) = CreateSut(settings);

        Assert.Equal(ConnectionState.ConfigError, vm.ConnectionState);
        Assert.Equal("Config Error", vm.ConnectionBadgeText);
        Assert.True(vm.HasBanner);
        Assert.Equal(BannerSeverity.Error, vm.BannerSeverity);
        Assert.Contains("PollIntervalSeconds", vm.BannerMessage);
        Assert.Empty(factory.CreatedSessions);
    }

    [Fact]
    public async Task ReconnectAfterConnectionLoss_ClearsErrorBannerAndAutoLoadsActiveTab()
    {
        var (vm, client, _, _, _, _) = CreateSut();
        var scheduleLoadCount = 0;
        client.OnGetSchedule = _ =>
        {
            Interlocked.Increment(ref scheduleLoadCount);
            return Task.FromResult(new SchedulePolicyConfig(true, "UTC", [new ScheduleWindow(DayOfWeek.Monday, "21:30", "07:00")]));
        };

        // Disconnect first -> red connection-error banner appears and stale fields reset
        client.OnGetStatus = _ => throw new FocusLockApiException(ApiFailureKind.Unreachable, "Service unreachable.");
        await vm.RefreshStatusAsync();

        Assert.False(vm.IsConnected);
        Assert.True(vm.HasBanner);
        Assert.Equal(BannerSeverity.Error, vm.BannerSeverity);

        // User switches to Weekly Schedule tab while disconnected -> not loaded yet
        vm.SelectedTabIndex = 1;
        Assert.False(vm.Schedule.HasLoaded);
        Assert.Equal(0, Volatile.Read(ref scheduleLoadCount));

        // Service reconnects -> clears connection error banner and auto-loads active tab
        var scheduleLoadedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnGetSchedule = _ =>
        {
            Interlocked.Increment(ref scheduleLoadCount);
            scheduleLoadedTcs.TrySetResult();
            return Task.FromResult(new SchedulePolicyConfig(true, "UTC", [new ScheduleWindow(DayOfWeek.Monday, "21:30", "07:00")]));
        };
        client.OnGetStatus = _ => Task.FromResult(new LockStatus(false, null, 0, "HOME-PC") { ServiceEnvironment = "Production" });

        await vm.RefreshStatusAsync();
        await scheduleLoadedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(vm.IsConnected);
        Assert.False(vm.HasBanner);
        Assert.True(vm.Schedule.HasLoaded);
        Assert.Equal(1, Volatile.Read(ref scheduleLoadCount));
        Assert.Single(vm.Schedule.Windows);
    }

    [Fact]
    public async Task SwitchProfile_ClearsStaleFieldsAndIgnoresStaleInFlightResponses()
    {
        var clientA = new FakeFocusLockClient();
        var clientB = new FakeFocusLockClient();
        var settings = new ControllerSettings
        {
            ActiveProfileName = "Profile A",
            Profiles =
            [
                new ControllerProfile { Name = "Profile A", Transport = ControllerSettings.TransportNamedPipe, PipeName = "PipeA", SecretFile = @"C:\a.dpapi" },
                new ControllerProfile { Name = "Profile B", Transport = ControllerSettings.TransportLoopbackHttp, TargetHostname = "127.0.0.1", Port = 42831, SecretFile = @"C:\b.dpapi" }
            ]
        };

        var (vm, _, _, _, _, _) = CreateSut(settings, p => p.Name == "Profile A" ? clientA : clientB);

        // Populate rich Profile A status
        var lockUntil = BaseNow.AddMinutes(30);
        clientA.OnGetStatus = _ => Task.FromResult(new LockStatus(true, lockUntil, 1800, "MACHINE-A")
        {
            ServiceEnvironment = "Production",
            EnforcementEnabled = true,
            DryRun = false,
            TargetAccountConfigured = true,
            TargetUsername = "KidA",
            ConfiguredGraceSeconds = 60,
            ActiveRestrictions = ["ManualLock"]
        });
        await vm.RefreshStatusAsync();

        Assert.Equal("MACHINE-A", vm.MachineName);
        Assert.Equal("MACHINE-A · Production", vm.EnvironmentSubtitle);
        Assert.Equal("Enforced: KidA", vm.EnforcementModeBadge);
        Assert.Single(vm.ActiveRestrictions);
        Assert.True(vm.ShowSkipGraceOption);
        Assert.NotEmpty(vm.UnlockTimeText);

        // Start a slow in-flight poll AND slow audit load on Profile A that ignore cancellation
        var pollStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStalePoll = new TaskCompletionSource<LockStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken capturedProfileAToken = default;
        clientA.OnGetStatus = ct =>
        {
            capturedProfileAToken = ct;
            pollStarted.TrySetResult();
            return releaseStalePoll.Task;
        };

        var auditStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStaleAudit = new TaskCompletionSource<AuditLogResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        clientA.OnGetAudit = _ =>
        {
            auditStarted.TrySetResult();
            return releaseStaleAudit.Task;
        };

        var stalePollTask = vm.RefreshStatusAsync();
        var staleAuditTask = vm.Audit.LoadAsync();
        await Task.WhenAll(pollStarted.Task, auditStarted.Task).WaitAsync(TimeSpan.FromSeconds(5));

        // Also start a second stale poll on Profile A that will fail with an unexpected generic Exception
        var genericErrorStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGenericError = new TaskCompletionSource<LockStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        clientA.OnGetStatus = _ =>
        {
            genericErrorStarted.TrySetResult();
            return releaseGenericError.Task;
        };
        var staleGenericErrorTask = vm.RefreshStatusAsync();
        await genericErrorStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Switch to Profile B while Profile A requests are still in-flight
        vm.SelectedProfile = vm.Profiles[1];

        // Profile A's linked token was canceled and stale UI fields were immediately cleared
        Assert.True(capturedProfileAToken.IsCancellationRequested);
        Assert.Equal("", vm.MachineName);
        Assert.Equal("Awaiting service connection", vm.EnvironmentSubtitle);
        Assert.Equal("Unknown", vm.EnforcementModeBadge);
        Assert.Equal("", vm.UnlockTimeText);
        Assert.Empty(vm.ActiveRestrictions);
        Assert.False(vm.ShowSkipGraceOption);

        // Load Profile B's real status
        clientB.OnGetStatus = _ => Task.FromResult(new LockStatus(false, null, 0, "MACHINE-B")
        {
            ServiceEnvironment = "Staging",
            EnforcementEnabled = false
        });
        await vm.RefreshStatusAsync();
        Assert.Equal("MACHINE-B", vm.MachineName);
        Assert.True(vm.IsConnected);

        // Now complete Profile A's stale responses/errors -> must NOT overwrite Profile B or mark disconnected
        releaseStalePoll.SetResult(new LockStatus(true, BaseNow.AddMinutes(90), 5400, "STALE-A")
        {
            ActiveRestrictions = ["StaleRestriction"]
        });
        releaseGenericError.SetException(new InvalidOperationException("Stale Profile A explosion"));
        releaseStaleAudit.SetException(new FocusLockApiException(ApiFailureKind.Unreachable, "Profile A died"));
        await Task.WhenAll(stalePollTask, staleGenericErrorTask, staleAuditTask);

        Assert.True(vm.IsConnected);
        Assert.Equal("MACHINE-B", vm.MachineName);
        Assert.Equal("MACHINE-B · Staging", vm.EnvironmentSubtitle);
        Assert.Equal("UNLOCKED", vm.StateText);
        Assert.Empty(vm.ActiveRestrictions);
        Assert.False(vm.HasBanner);

        await vm.ShutdownAsync();
    }

    [Fact]
    public async Task ApplyConnectionLoss_ResetsStaleMachineAndRestrictionFields()
    {
        var (vm, client, _, _, _, _) = CreateSut();
        client.OnGetStatus = _ => Task.FromResult(new LockStatus(true, BaseNow.AddMinutes(20), 1200, "MACHINE-A")
        {
            ServiceEnvironment = "Production",
            EnforcementEnabled = true,
            TargetAccountConfigured = true,
            TargetUsername = "KidA",
            ConfiguredGraceSeconds = 60,
            ActiveRestrictions = ["ManualLock"]
        });
        await vm.RefreshStatusAsync();

        Assert.Equal("MACHINE-A", vm.MachineName);
        Assert.Single(vm.ActiveRestrictions);

        client.OnGetStatus = _ => throw new FocusLockApiException(ApiFailureKind.Unreachable, "Connection lost.");
        await vm.RefreshStatusAsync();

        Assert.False(vm.IsConnected);
        Assert.Equal("", vm.MachineName);
        Assert.Equal("Awaiting service connection", vm.EnvironmentSubtitle);
        Assert.Equal("Unknown", vm.EnforcementModeBadge);
        Assert.Equal("", vm.UnlockTimeText);
        Assert.Empty(vm.ActiveRestrictions);
        Assert.False(vm.ShowSkipGraceOption);
    }

    [Fact]
    public async Task SwitchProfile_IsBlockedWhileCommandIsSubmitting()
    {
        var clientA = new FakeFocusLockClient();
        var clientB = new FakeFocusLockClient();
        var settings = new ControllerSettings
        {
            ActiveProfileName = "Profile A",
            Profiles =
            [
                new ControllerProfile { Name = "Profile A", Transport = ControllerSettings.TransportNamedPipe, PipeName = "PipeA", SecretFile = @"C:\a.dpapi" },
                new ControllerProfile { Name = "Profile B", Transport = ControllerSettings.TransportLoopbackHttp, TargetHostname = "127.0.0.1", Port = 42831, SecretFile = @"C:\b.dpapi" }
            ]
        };

        var (vm, _, factory, _, _, _) = CreateSut(settings, p => p.Name == "Profile A" ? clientA : clientB);
        await vm.RefreshStatusAsync();

        var lockRelease = new TaskCompletionSource<LockStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        clientA.OnLock = (_, _, _) => lockRelease.Task;

        vm.CustomMinutesText = "15";
        var lockTask = vm.LockAsync();

        Assert.True(vm.IsSubmitting);
        Assert.False(vm.CanSwitchProfile);

        // Attempt to switch profile while submitting -> rejected
        vm.SelectedProfile = vm.Profiles[1];
        Assert.Same(vm.Profiles[0], vm.SelectedProfile);
        Assert.Single(factory.CreatedSessions);

        lockRelease.SetResult(new LockStatus(true, BaseNow.AddMinutes(15), 900, "MACHINE-A"));
        await lockTask;

        Assert.False(vm.IsSubmitting);
        Assert.True(vm.CanSwitchProfile);
        await vm.ShutdownAsync();
    }
}
