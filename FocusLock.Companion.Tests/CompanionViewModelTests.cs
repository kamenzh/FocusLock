using System.Net;
using FocusLock.Companion.Services;
using FocusLock.Companion.ViewModels;
using Shared;
using Xunit;

namespace FocusLock.Companion.Tests;

public sealed class CompanionViewModelTests
{
    private sealed class FakeTimeProvider(DateTimeOffset initialUtc, TimeZoneInfo? localTimeZone = null) : TimeProvider
    {
        private DateTimeOffset currentUtc = initialUtc;
        private readonly TimeZoneInfo localZone = localTimeZone ?? TimeZoneInfo.Utc;

        public override DateTimeOffset GetUtcNow() => currentUtc;
        public override TimeZoneInfo LocalTimeZone => localZone;

        public void SetUtcNow(DateTimeOffset utcNow) => currentUtc = utcNow;
        public void Advance(TimeSpan delta) => currentUtc = currentUtc.Add(delta);
    }

    private sealed class FakeApiClient : ICompanionApiClient
    {
        public Func<CancellationToken, Task<TargetDashboardDto>>? OnGetDashboard { get; set; }
        public Func<int, string?, CancellationToken, Task<TargetSelfLockResponse>>? OnSelfLock { get; set; }
        public List<(int Minutes, string? Reason)> SelfLockCalls { get; } = [];
        public bool Disposed { get; private set; }

        public Task<TargetDashboardDto> GetDashboardAsync(CancellationToken ct = default) =>
            OnGetDashboard is not null
                ? OnGetDashboard(ct)
                : Task.FromResult(CreateSampleDashboard());

        public Task<TargetSelfLockResponse> SelfLockAsync(int durationMinutes, string? reason = null, CancellationToken ct = default)
        {
            SelfLockCalls.Add((durationMinutes, reason));
            if (OnSelfLock is not null)
                return OnSelfLock(durationMinutes, reason, ct);

            return Task.FromResult(new TargetSelfLockResponse(
                Accepted: true,
                Locked: false,
                GraceWarningActive: true,
                GraceRemainingSeconds: 60,
                LockUntilUtc: DateTimeOffset.UtcNow.AddMinutes(durationMinutes),
                RemainingSeconds: durationMinutes * 60L,
                Message: $"Self-lock accepted for {durationMinutes} minutes."));
        }

        public void Dispose() => Disposed = true;
    }

    private sealed class FakeDialogService : IDialogService
    {
        public bool ConfirmResult { get; set; } = true;
        public List<(int Minutes, string? Reason, int GraceSeconds)> Calls { get; } = [];

        public bool ConfirmSelfLock(int durationMinutes, string? reason, int graceSeconds)
        {
            Calls.Add((durationMinutes, reason, graceSeconds));
            return ConfirmResult;
        }
    }

    private sealed class FakeThemeService : IThemeService
    {
        public CompanionTheme CurrentTheme { get; private set; } = CompanionTheme.Dark;

        public void ApplyTheme(CompanionTheme theme) => CurrentTheme = theme;

        public void ToggleTheme() =>
            CurrentTheme = CurrentTheme == CompanionTheme.Dark ? CompanionTheme.Light : CompanionTheme.Dark;
    }

    private sealed class FakeTrayService : ITrayService
    {
        public string LastTooltip { get; private set; } = "";
        public List<(string Title, string Message, bool IsUrgent)> Notifications { get; } = [];
        public bool Disposed { get; private set; }

        public void UpdateTooltip(string text) => LastTooltip = text;

        public void ShowNotification(string title, string message, bool isUrgent = false) =>
            Notifications.Add((title, message, isUrgent));

        public void Dispose() => Disposed = true;
    }

    private static TargetDashboardDto CreateSampleDashboard(
        bool locked = false,
        bool graceWarningActive = false,
        int graceRemainingSeconds = 0,
        bool selfLockAllowed = true,
        bool quotaEnabled = true,
        int usedMinutesToday = 36,
        int remainingMinutesToday = 84,
        int dailyLimitMinutesToday = 120,
        int bonusMinutesToday = 30,
        int? remainingSecondsOverride = null,
        bool quotaExhausted = false,
        bool scheduleEnabled = true,
        DateTimeOffset? nextRestrictedStartUtc = null,
        string? nextRestrictedLabel = "Today 21:30–07:00")
    {
        var totalAllowed = dailyLimitMinutesToday + bonusMinutesToday;
        var pct = quotaEnabled && totalAllowed > 0
            ? Math.Clamp((double)usedMinutesToday / totalAllowed * 100.0, 0, 100)
            : 0.0;
        var remSeconds = remainingSecondsOverride ?? (remainingMinutesToday * 60);

        var history = new List<DailyUsageDay>
        {
            new("2026-12-27", 75, 120, 0),
            new("2026-12-28", 102, 120, 0),
            new("2026-12-29", 150, 120, 30)
        };

        var schedule = scheduleEnabled
            ? new List<TargetScheduleWindowDto>
            {
                new("Monday", "21:30", "07:00"),
                new("Tuesday", "21:30", "07:00")
            }
            : new List<TargetScheduleWindowDto>();

        return new TargetDashboardDto(
            MachineName: "GAMING-PC",
            TargetUsername: "Alex",
            Locked: locked,
            LockUntilUtc: locked ? DateTimeOffset.UtcNow.AddMinutes(30) : null,
            RemainingSeconds: locked ? 1800 : 0,
            GraceWarningActive: graceWarningActive,
            GraceRemainingSeconds: graceRemainingSeconds,
            SelfLockAllowed: selfLockAllowed,
            SelfLockMinMinutes: 5,
            SelfLockMaxMinutes: 480,
            SelfLockGraceSeconds: 60,
            ScheduleEnabled: scheduleEnabled,
            CurrentlyRestrictedBySchedule: false,
            NextRestrictedWindowStartUtc: nextRestrictedStartUtc,
            NextRestrictedWindowLabel: nextRestrictedLabel,
            WeeklySchedule: schedule,
            DailyQuota: new DailyQuotaSummary(
                Enabled: quotaEnabled,
                UsedSecondsToday: usedMinutesToday * 60,
                LimitMinutesToday: dailyLimitMinutesToday,
                BonusMinutesToday: bonusMinutesToday,
                RemainingSecondsToday: remSeconds,
                QuotaExhausted: quotaExhausted),
            Stats: new TargetStatsDto(
                UsedMinutesToday: usedMinutesToday,
                RemainingMinutesToday: remainingMinutesToday,
                DailyLimitMinutesToday: dailyLimitMinutesToday,
                BonusMinutesToday: bonusMinutesToday,
                UsagePercentageToday: pct,
                SevenDayTotalMinutes: 546,
                SevenDayAverageMinutes: 78,
                UnderLimitStreakDays: 5,
                SelfLockCount: 4,
                TotalSelfLockMinutes: 150,
                History: history),
            StatusMessage: "All good");
    }

    [Fact]
    public async Task RefreshDashboardAsync_FormatsHeroStatsBedtimeAndUsageHistory()
    {
        var now = new DateTimeOffset(2026, 12, 29, 19, 16, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var api = new FakeApiClient
        {
            OnGetDashboard = _ => Task.FromResult(CreateSampleDashboard(
                nextRestrictedStartUtc: now.AddMinutes(134),
                nextRestrictedLabel: "Today 21:30–07:00"))
        };
        var tray = new FakeTrayService();

        using var vm = new CompanionViewModel(
            new CompanionSettings(),
            api,
            new FakeDialogService(),
            new FakeThemeService(),
            tray,
            clock);

        await vm.RefreshDashboardAsync();

        Assert.True(vm.IsConnected);
        Assert.Equal("Connected", vm.ConnectionBadgeText);
        Assert.Equal("Alex · GAMING-PC", vm.GreetingSubtitle);
        Assert.Equal("1h 24m remaining today", vm.HeroTitleText);
        Assert.Equal("Used 36m of 120m (+30m bonus)", vm.HeroUsageDetailText);
        Assert.Equal("Normal", vm.HeroProgressState);
        Assert.Equal("Next scheduled lock: Today 21:30–07:00 (in 2h 14m)", vm.NextBedtimeLabel);

        Assert.Equal("36 min", vm.UsedTodayStatText);
        Assert.Equal("1h 18m", vm.SevenDayAverageStatText);
        Assert.Equal("5 days", vm.UnderLimitStreakStatText);
        Assert.Equal("4 locks · 2h 30m", vm.SelfLocksStatText);

        Assert.Equal(3, vm.UsageHistory.Count);
        Assert.Equal("Under", vm.UsageHistory[0].BarColorState);
        Assert.Equal("Near", vm.UsageHistory[1].BarColorState);
        Assert.Equal("Over", vm.UsageHistory[2].BarColorState);
        Assert.Contains("+30m bonus", vm.UsageHistory[2].TooltipText);

        Assert.Equal(2, vm.WeeklySchedule.Count);
        Assert.Equal("FocusLock — 1h 24m left today", vm.TrayTooltipText);
        Assert.True(vm.TrayTooltipText.Length <= TrayService.MaxTooltipLength);
    }

    [Fact]
    public void RefreshDashboardAsync_HandlesUnlimitedAndExhaustedQuotaStates()
    {
        var api = new FakeApiClient();
        using var vm = new CompanionViewModel(
            new CompanionSettings(),
            api,
            new FakeDialogService(),
            new FakeThemeService());

        vm.ApplyDashboard(CreateSampleDashboard(quotaEnabled: false, scheduleEnabled: false, nextRestrictedLabel: null));
        Assert.Equal("Unlimited (Daily Quota Off)", vm.HeroTitleText);
        Assert.Equal("No scheduled bedtimes set", vm.NextBedtimeLabel);
        Assert.False(vm.HasWeeklySchedule);

        vm.ApplyDashboard(CreateSampleDashboard(
            quotaEnabled: true,
            usedMinutesToday: 120,
            remainingMinutesToday: 0,
            bonusMinutesToday: 0,
            remainingSecondsOverride: 0,
            quotaExhausted: true));
        Assert.Equal("Daily limit reached", vm.HeroTitleText);
        Assert.Equal("Danger", vm.HeroProgressState);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("4")]     // Below SelfLockMinMinutes (5)
    [InlineData("481")]   // Above SelfLockMaxMinutes (480)
    [InlineData("abc")]
    [InlineData("")]
    public async Task ExecuteSelfLockAsync_RejectsOutOfRangeDuration_WithoutDialogOrApiCall(string input)
    {
        var api = new FakeApiClient();
        var dialog = new FakeDialogService { ConfirmResult = true };
        using var vm = new CompanionViewModel(
            new CompanionSettings(),
            api,
            dialog,
            new FakeThemeService());

        await vm.RefreshDashboardAsync();
        vm.SelfLockMinutesText = input;

        await vm.ExecuteSelfLockAsync();

        Assert.Empty(dialog.Calls);
        Assert.Empty(api.SelfLockCalls);
        Assert.Equal(CompanionBannerSeverity.Error, vm.BannerSeverity);
        Assert.Contains("5", vm.BannerMessage);
        Assert.Contains("480", vm.BannerMessage);
    }

    [Fact]
    public async Task ExecuteSelfLockAsync_HonorsConfirmationCancel_DoesNotCallApi()
    {
        var api = new FakeApiClient();
        var dialog = new FakeDialogService { ConfirmResult = false };
        using var vm = new CompanionViewModel(
            new CompanionSettings(),
            api,
            dialog,
            new FakeThemeService());

        await vm.RefreshDashboardAsync();
        vm.SelfLockMinutesText = "30";
        vm.SelfLockReason = "Homework";

        await vm.ExecuteSelfLockAsync();

        Assert.Single(dialog.Calls);
        Assert.Equal((30, "Homework", 60), dialog.Calls[0]);
        Assert.Empty(api.SelfLockCalls);
    }

    [Fact]
    public async Task ExecuteSelfLockAsync_OnConfirm_CallsApiAndUpdatesState()
    {
        var api = new FakeApiClient
        {
            OnSelfLock = (mins, reason, _) => Task.FromResult(new TargetSelfLockResponse(
                Accepted: true,
                Locked: false,
                GraceWarningActive: true,
                GraceRemainingSeconds: 45,
                LockUntilUtc: DateTimeOffset.UtcNow.AddMinutes(mins),
                RemainingSeconds: mins * 60L,
                Message: "Self-lock started for 45 minutes."))
        };
        var dialog = new FakeDialogService { ConfirmResult = true };
        var bringToFrontCount = 0;

        using var vm = new CompanionViewModel(
            new CompanionSettings(),
            api,
            dialog,
            new FakeThemeService());
        vm.BringToFrontRequested += (_, _) => bringToFrontCount++;

        await vm.RefreshDashboardAsync();
        vm.SelfLockMinutesText = "45";
        vm.SelfLockReason = "  Study session  ";

        await vm.ExecuteSelfLockAsync();

        Assert.Single(api.SelfLockCalls);
        Assert.Equal((45, "Study session"), api.SelfLockCalls[0]);
        Assert.True(vm.GraceWarningActive);
        Assert.Equal(45, vm.GraceRemainingSeconds);
        Assert.Equal("PC LOCKING IN 00:45 — SAVE YOUR WORK!", vm.GraceWarningHeadline);
        Assert.Equal(CompanionBannerSeverity.Success, vm.BannerSeverity);
        Assert.Equal("Self-lock started for 45 minutes.", vm.BannerMessage);
        Assert.Equal(1, bringToFrontCount);
    }

    [Fact]
    public async Task ExecuteSelfLockAsync_On409Conflict_ShowsErrorBannerAndKeepsDashboardVisible()
    {
        var api = new FakeApiClient
        {
            OnSelfLock = (_, _, _) => throw new CompanionApiException(
                CompanionApiFailureKind.Api,
                "PC is already locked.",
                HttpStatusCode.Conflict)
        };
        var dialog = new FakeDialogService { ConfirmResult = true };

        using var vm = new CompanionViewModel(
            new CompanionSettings(),
            api,
            dialog,
            new FakeThemeService());

        await vm.RefreshDashboardAsync();
        vm.SelfLockMinutesText = "30";

        await vm.ExecuteSelfLockAsync();

        Assert.True(vm.IsConnected);
        Assert.Equal("1h 24m remaining today", vm.HeroTitleText);
        Assert.Equal(CompanionBannerSeverity.Error, vm.BannerSeverity);
        Assert.Equal("PC is already locked.", vm.BannerMessage);
    }

    [Fact]
    public void GraceWarningTransition_ActivatesTakeoverAndRaisesBringToFrontOnce()
    {
        var tray = new FakeTrayService();
        using var vm = new CompanionViewModel(
            new CompanionSettings(),
            new FakeApiClient(),
            new FakeDialogService(),
            new FakeThemeService(),
            tray);

        var bringToFrontCount = 0;
        vm.BringToFrontRequested += (_, _) => bringToFrontCount++;

        vm.ApplyDashboard(CreateSampleDashboard(graceWarningActive: false, graceRemainingSeconds: 0));
        Assert.False(vm.GraceWarningActive);
        Assert.Equal(0, bringToFrontCount);

        vm.ApplyDashboard(CreateSampleDashboard(graceWarningActive: true, graceRemainingSeconds: 47));
        Assert.True(vm.GraceWarningActive);
        Assert.Equal("PC LOCKING IN 00:47 — SAVE YOUR WORK!", vm.GraceWarningHeadline);
        Assert.Equal("FocusLock — LOCKING IN 47s!", vm.TrayTooltipText);
        Assert.Equal(1, bringToFrontCount);

        // Subsequent poll ticks while still in grace warning must NOT spam BringToFrontRequested.
        vm.ApplyDashboard(CreateSampleDashboard(graceWarningActive: true, graceRemainingSeconds: 45));
        Assert.Equal(1, bringToFrontCount);

        // After grace clears and triggers again, it should fire once more.
        vm.ApplyDashboard(CreateSampleDashboard(graceWarningActive: false, graceRemainingSeconds: 0));
        vm.ApplyDashboard(CreateSampleDashboard(graceWarningActive: true, graceRemainingSeconds: 30));
        Assert.Equal(2, bringToFrontCount);
    }

    [Fact]
    public void LowTimeWarnings_FireOnceAt15mAndOnceAt5mPerDay_AndResetAtMidnight()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 29, 20, 0, 0, TimeSpan.Zero));
        var tray = new FakeTrayService();

        using var vm = new CompanionViewModel(
            new CompanionSettings { LowTimeWarningsEnabled = true },
            new FakeApiClient(),
            new FakeDialogService(),
            new FakeThemeService(),
            tray,
            clock);

        // Above 15m -> no warning
        vm.ApplyDashboard(CreateSampleDashboard(remainingMinutesToday: 20, remainingSecondsOverride: 20 * 60));
        Assert.Empty(tray.Notifications);

        // Drops to 15m -> fires 15m warning ONCE
        vm.ApplyDashboard(CreateSampleDashboard(remainingMinutesToday: 15, remainingSecondsOverride: 15 * 60));
        Assert.Single(tray.Notifications);
        Assert.Contains("15 Minutes", tray.Notifications[0].Title);
        Assert.False(tray.Notifications[0].IsUrgent);

        // Subsequent polls between 15m and 6m -> no duplicate spam
        vm.ApplyDashboard(CreateSampleDashboard(remainingMinutesToday: 12, remainingSecondsOverride: 12 * 60));
        vm.ApplyDashboard(CreateSampleDashboard(remainingMinutesToday: 6, remainingSecondsOverride: 6 * 60));
        Assert.Single(tray.Notifications);

        // Drops to 5m -> fires 5m urgent warning ONCE
        vm.ApplyDashboard(CreateSampleDashboard(remainingMinutesToday: 5, remainingSecondsOverride: 5 * 60));
        Assert.Equal(2, tray.Notifications.Count);
        Assert.Contains("5 Minutes", tray.Notifications[1].Title);
        Assert.True(tray.Notifications[1].IsUrgent);

        // Subsequent polls below 5m -> no duplicate spam
        vm.ApplyDashboard(CreateSampleDashboard(remainingMinutesToday: 3, remainingSecondsOverride: 3 * 60));
        vm.ApplyDashboard(CreateSampleDashboard(remainingMinutesToday: 1, remainingSecondsOverride: 45));
        Assert.Equal(2, tray.Notifications.Count);

        // Next day after midnight -> alerts reset and can fire again
        clock.SetUtcNow(new DateTimeOffset(2026, 12, 30, 10, 0, 0, TimeSpan.Zero));
        vm.ApplyDashboard(CreateSampleDashboard(remainingMinutesToday: 14, remainingSecondsOverride: 14 * 60));
        Assert.Equal(3, tray.Notifications.Count);
        Assert.Contains("15 Minutes", tray.Notifications[2].Title);
    }

    [Fact]
    public void LowTimeWarnings_WhenDisabled_DoNotFire()
    {
        var tray = new FakeTrayService();
        using var vm = new CompanionViewModel(
            new CompanionSettings { LowTimeWarningsEnabled = false },
            new FakeApiClient(),
            new FakeDialogService(),
            new FakeThemeService(),
            tray);

        vm.ApplyDashboard(CreateSampleDashboard(remainingMinutesToday: 10, remainingSecondsOverride: 600));
        vm.ApplyDashboard(CreateSampleDashboard(remainingMinutesToday: 3, remainingSecondsOverride: 180));

        Assert.Empty(tray.Notifications);
    }

    [Fact]
    public void TrayService_SanitizeTooltip_ClampsTo63Characters()
    {
        var longText = new string('A', 120);
        var sanitized = TrayService.SanitizeTooltip(longText);

        Assert.Equal(TrayService.MaxTooltipLength, sanitized.Length);
        Assert.EndsWith("…", sanitized);
    }

    [Fact]
    public void GraceWarningTransition_SwitchesSelectedTabFromOneToZeroBeforeBringToFront()
    {
        using var vm = new CompanionViewModel(
            new CompanionSettings(),
            new FakeApiClient(),
            new FakeDialogService(),
            new FakeThemeService());

        vm.SelectedTabIndex = 1;
        int? tabIndexWhenBroughtToFront = null;
        vm.BringToFrontRequested += (_, _) => tabIndexWhenBroughtToFront = vm.SelectedTabIndex;

        vm.ApplyDashboard(CreateSampleDashboard(graceWarningActive: true, graceRemainingSeconds: 45));

        Assert.True(vm.GraceWarningActive);
        Assert.Equal(0, vm.SelectedTabIndex);
        Assert.Equal(0, tabIndexWhenBroughtToFront);
    }

    [Fact]
    public async Task ApplyDashboard_ClearsTimeoutAndTransientPollWarningBannerOnReconnect()
    {
        var api = new FakeApiClient
        {
            OnGetDashboard = _ => throw new CompanionApiException(
                CompanionApiFailureKind.Unreachable,
                "Request timed out waiting for local service.")
        };

        using var vm = new CompanionViewModel(
            new CompanionSettings(),
            api,
            new FakeDialogService(),
            new FakeThemeService());

        await vm.RefreshDashboardAsync();

        Assert.False(vm.IsConnected);
        Assert.True(vm.HasBanner);
        Assert.Equal(CompanionBannerSeverity.Warning, vm.BannerSeverity);
        Assert.Equal("Request timed out waiting for local service.", vm.BannerMessage);

        // Subsequent successful dashboard refresh clears the timeout poll warning banner
        vm.ApplyDashboard(CreateSampleDashboard());

        Assert.True(vm.IsConnected);
        Assert.False(vm.HasBanner);
        Assert.Null(vm.BannerMessage);
        Assert.Equal(CompanionBannerSeverity.None, vm.BannerSeverity);

        // Transient API poll warning (non-offline) is also cleared on next successful ApplyDashboard
        api.OnGetDashboard = _ => throw new CompanionApiException(
            CompanionApiFailureKind.Api,
            "Service temporarily busy (503).",
            HttpStatusCode.ServiceUnavailable);

        await vm.RefreshDashboardAsync();

        Assert.True(vm.HasBanner);
        Assert.Equal(CompanionBannerSeverity.Warning, vm.BannerSeverity);
        Assert.Equal("Service temporarily busy (503).", vm.BannerMessage);

        vm.ApplyDashboard(CreateSampleDashboard());

        Assert.False(vm.HasBanner);
        Assert.Null(vm.BannerMessage);
        Assert.Equal(CompanionBannerSeverity.None, vm.BannerSeverity);
    }
}
