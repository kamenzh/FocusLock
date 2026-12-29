using System.Net;
using FocusLock.Client;
using LockController.ViewModels;
using Shared;
using Xunit;

namespace LockController.Tests;

public sealed class SubViewModelsTests
{
    private static (MainViewModel Vm, FakeFocusLockClient Client) CreateMain()
    {
        var client = new FakeFocusLockClient();
        var vm = new MainViewModel(
            new ControllerSettings(),
            new FakeFocusLockClientFactory(_ => client),
            new FakeDialogService(),
            new FakeThemeService(),
            new FakeTimeProvider(new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero)),
            a => a());
        return (vm, client);
    }

    [Fact]
    public async Task ScheduleViewModel_ValidatesAddsPresetAndSaves()
    {
        var (vm, client) = CreateMain();
        await vm.RefreshStatusAsync();

        // Invalid time format rejected
        vm.Schedule.NewWindowDay = DayOfWeek.Monday;
        vm.Schedule.NewWindowStart = "9:00"; // not HH:mm
        vm.Schedule.NewWindowEnd = "17:00";
        Assert.False(vm.Schedule.AddWindow());
        Assert.True(vm.Schedule.IsStatusError);

        // Identical start and end rejected
        vm.Schedule.NewWindowStart = "10:00";
        vm.Schedule.NewWindowEnd = "10:00";
        Assert.False(vm.Schedule.AddWindow());

        // Weeknights preset adds Mon-Fri 21:30-07:00 and enables schedule
        vm.Schedule.ApplyWeeknightsPreset();
        Assert.True(vm.Schedule.Enabled);
        Assert.Equal(5, vm.Schedule.Windows.Count);
        Assert.All(vm.Schedule.Windows, w => Assert.True(w.CrossesMidnight));

        await vm.Schedule.SaveAsync();
        Assert.Single(client.SavedSchedules);
        Assert.Equal(5, client.SavedSchedules[0].RestrictedWindows.Count);
        Assert.False(vm.Schedule.IsStatusError);
        Assert.False(vm.Schedule.HasUnsavedChanges);
    }

    [Fact]
    public async Task ScheduleViewModel_Api400Error_PreservesMainConnection()
    {
        var (vm, client) = CreateMain();
        await vm.RefreshStatusAsync();
        client.OnSaveSchedule = (_, _) => throw new FocusLockApiException(ApiFailureKind.Api, "Invalid timezone.", HttpStatusCode.BadRequest);

        await vm.Schedule.SaveAsync();

        Assert.True(vm.IsConnected);
        Assert.Equal("UNLOCKED", vm.StateText);
        Assert.True(vm.Schedule.IsStatusError);
        Assert.Equal("Invalid timezone.", vm.Schedule.StatusMessage);
        Assert.Equal("Invalid timezone.", vm.BannerMessage);
    }

    [Fact]
    public async Task QuotaViewModel_LoadsChartSavesAndGrantsBonus()
    {
        var (vm, client) = CreateMain();
        client.OnGetQuota = _ => Task.FromResult(new DailyQuotaStatus(
            new DailyQuotaConfig(true, 120, 240, "UTC"),
            new DailyQuotaSummary(true, 5400, 120, 15, 2700, false),
            [
                new DailyUsageDay("2026-12-28", 130, 120, 0),
                new DailyUsageDay("2026-12-29", 90, 120, 15)
            ]));

        await vm.RefreshStatusAsync();
        await vm.Quota.LoadAsync();

        Assert.True(vm.Quota.Enabled);
        Assert.Equal("120", vm.Quota.WeekdayLimitText);
        Assert.Equal("240", vm.Quota.WeekendLimitText);
        Assert.Equal(90, vm.Quota.UsedMinutesToday);
        Assert.Equal(15, vm.Quota.BonusMinutesToday);
        Assert.Equal("90 / 120 min (+15m bonus)", vm.Quota.TodaySummaryText);
        Assert.Equal(2, vm.Quota.UsageHistory.Count);
        Assert.True(vm.Quota.UsageHistory[0].IsOverLimit);
        Assert.False(vm.Quota.UsageHistory[1].IsOverLimit);
        Assert.Contains("+15m bonus", vm.Quota.UsageHistory[1].TooltipText);

        // Invalid weekday limit rejected without calling client
        vm.Quota.WeekdayLimitText = "2000";
        await vm.Quota.SaveAsync();
        Assert.Empty(client.SavedQuotas);
        Assert.True(vm.Quota.IsStatusError);

        // Valid save
        vm.Quota.WeekdayLimitText = "150";
        await vm.Quota.SaveAsync();
        Assert.Single(client.SavedQuotas);
        Assert.Equal(150, client.SavedQuotas[0].WeekdayLimitMinutes);

        // Grant bonus
        await vm.Quota.GrantBonusAsync(30);
        Assert.Single(client.GrantedBonusMinutes);
        Assert.Equal(30, client.GrantedBonusMinutes[0]);
    }

    [Fact]
    public async Task AuditViewModel_DisplaysVerifiedAndBrokenHashChainAndFiltersEvents()
    {
        var (vm, client) = CreateMain();
        var t0 = new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.Zero);
        client.OnGetAudit = _ => Task.FromResult(new AuditLogResponse(
            ChainValid: true,
            VerifiedEntries: 3,
            BrokenAtIndex: null,
            Entries:
            [
                new AuditEntryDto(t0, "LockAccepted", "ManualLock", 1, "0000", "abcdef0123456789"),
                new AuditEntryDto(t0.AddMinutes(1), "AccountDisabled", "Enforcement", 2, "abcdef0123456789", "1234567890abcdef"),
                new AuditEntryDto(t0.AddMinutes(2), "AuthenticationRejected", "BadSignature", 3, "1234567890abcdef", "fedcba9876543210")
            ]));

        await vm.Audit.LoadAsync();

        Assert.True(vm.Audit.ChainValid);
        Assert.Equal("Verified", vm.Audit.ChainBannerState);
        Assert.Contains("verified (3 entries)", vm.Audit.ChainBannerTitle);
        Assert.Equal(3, vm.Audit.FilteredEntries.Count);

        // Filter: Auth Failures
        vm.Audit.SelectedFilter = AuditViewModel.FilterAuthFailures;
        Assert.Single(vm.Audit.FilteredEntries);
        Assert.Equal("AuthenticationRejected", vm.Audit.FilteredEntries[0].Event);

        // Filter: Account
        vm.Audit.SelectedFilter = AuditViewModel.FilterAccount;
        Assert.Single(vm.Audit.FilteredEntries);
        Assert.Equal("AccountDisabled", vm.Audit.FilteredEntries[0].Event);

        // Filter: Commands
        vm.Audit.SelectedFilter = AuditViewModel.FilterCommands;
        Assert.Single(vm.Audit.FilteredEntries);
        Assert.Equal("LockAccepted", vm.Audit.FilteredEntries[0].Event);

        // Broken chain banner
        client.OnGetAudit = _ => Task.FromResult(new AuditLogResponse(
            ChainValid: false,
            VerifiedEntries: 1,
            BrokenAtIndex: 2,
            Entries: []));

        await vm.Audit.LoadAsync();
        Assert.False(vm.Audit.ChainValid);
        Assert.Equal("Broken", vm.Audit.ChainBannerState);
        Assert.Contains("entry #2", vm.Audit.ChainBannerTitle);
    }
}
