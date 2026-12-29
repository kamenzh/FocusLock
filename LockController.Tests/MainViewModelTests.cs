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
}
