using System.Collections.ObjectModel;
using System.Globalization;
using FocusLock.Companion.Services;
using Shared;

namespace FocusLock.Companion.ViewModels;

public enum CompanionBannerSeverity
{
    None,
    Info,
    Success,
    Warning,
    Error
}

public sealed class CompanionUsageBarItem
{
    public string Date { get; init; } = "";
    public string ShortLabel { get; init; } = "";
    public int UsedMinutes { get; init; }
    public int LimitMinutes { get; init; }
    public int BonusMinutes { get; init; }
    public int TotalAllowedMinutes => Math.Max(0, LimitMinutes) + Math.Max(0, BonusMinutes);
    public double BarHeight { get; init; }
    public string BarColorState { get; init; } = "Under"; // Under, Near, Over
    public string ValueLabel => $"{UsedMinutes}m";
    public string TooltipText
    {
        get
        {
            if (LimitMinutes > 0 && BonusMinutes > 0)
                return $"{Date}: Used {UsedMinutes}m / {LimitMinutes}m (+{BonusMinutes}m bonus)";
            if (LimitMinutes > 0)
                return $"{Date}: Used {UsedMinutes}m / {LimitMinutes}m";
            return $"{Date}: Used {UsedMinutes}m (no daily limit)";
        }
    }
}

public sealed class CompanionViewModel : ObservableObject, IAsyncDisposable, IDisposable
{
    private const double MaxChartBarHeight = 136.0;
    private const int LowTimeFirstThresholdSeconds = 15 * 60;
    private const int LowTimeSecondThresholdSeconds = 5 * 60;

    private readonly CompanionSettings settings;
    private readonly ICompanionApiClient apiClient;
    private readonly IDialogService dialogService;
    private readonly IThemeService themeService;
    private readonly ITrayService? trayService;
    private readonly TimeProvider timeProvider;
    private readonly Action<Action> dispatchToUi;

    private readonly CancellationTokenSource lifetime = new();
    private Task? pollingTask;
    private Task? countdownTask;
    private int started;
    private int disposed;

    private DateTimeOffset? targetGraceUntilUtc;
    private DateTimeOffset? targetLockUntilUtc;
    private bool wasGraceWarningActive;
    private DateOnly? lastWarningDate;
    private bool warned15MinutesToday;
    private bool warned5MinutesToday;
    private string? lastPresetReason;

    private bool isConnected;
    private bool isLocked;
    private bool graceWarningActive;
    private int graceRemainingSeconds;
    private long remainingLockSeconds;
    private bool selfLockAllowed;
    private int selfLockMinMinutes = 1;
    private int selfLockMaxMinutes = 480;
    private int selfLockGraceSeconds = 60;
    private bool isSubmitting;
    private bool isDarkTheme;
    private bool minimizeToTrayOnClose;
    private bool lowTimeWarningsEnabled;
    private int selectedTabIndex;

    private string greetingSubtitle = "Connecting to local FocusLock service…";
    private string heroStatusBadgeText = "Connecting";
    private string heroStatusBadgeKey = "Neutral";
    private string heroTitleText = "Checking screen time…";
    private string heroUsageDetailText = "Waiting for local FocusLock service";
    private double heroUsagePercentage;
    private string heroProgressState = "Normal";
    private bool hasNextBedtime;
    private string nextBedtimeLabel = "No scheduled bedtimes set";
    private string graceWarningHeadline = "PC LOCKING SOON — SAVE YOUR WORK!";
    private string graceWarningSubtitle = "Save your open work, homework, or games now before FocusLock locks your session.";

    private string selfLockMinutesText = "30";
    private string selfLockReason = "";

    private string usedTodayStatText = "0 min";
    private string sevenDayAverageStatText = "0 min";
    private string underLimitStreakStatText = "0 days";
    private string selfLocksStatText = "0 locks · 0m";

    private string? bannerMessage;
    private CompanionBannerSeverity bannerSeverity = CompanionBannerSeverity.None;
    private bool hasPollWarningBanner;
    private string trayTooltipText = "FocusLock — Connecting…";
    private string lastUpdatedText = "";

    public CompanionViewModel(
        CompanionSettings settings,
        ICompanionApiClient apiClient,
        IDialogService dialogService,
        IThemeService themeService,
        ITrayService? trayService = null,
        TimeProvider? timeProvider = null,
        Action<Action>? dispatchToUi = null)
    {
        this.settings = settings ?? throw new ArgumentNullException(nameof(settings));
        this.apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
        this.dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        this.themeService = themeService ?? throw new ArgumentNullException(nameof(themeService));
        this.trayService = trayService;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.dispatchToUi = dispatchToUi ?? (action => action());

        minimizeToTrayOnClose = settings.MinimizeToTrayOnClose;
        lowTimeWarningsEnabled = settings.LowTimeWarningsEnabled;

        var initialTheme = string.Equals(settings.Theme, "Light", StringComparison.OrdinalIgnoreCase)
            ? CompanionTheme.Light
            : CompanionTheme.Dark;
        this.themeService.ApplyTheme(initialTheme);
        isDarkTheme = initialTheme == CompanionTheme.Dark;

        EndpointLabel = $"{CompanionSettings.LoopbackHost}:{settings.Port}";

        SelectPresetCommand = new RelayCommand(SelectPreset);
        SelfLockCommand = new AsyncRelayCommand(_ => ExecuteSelfLockAsync(lifetime.Token), _ => CanSelfLock, HandleUnexpectedError);
        RefreshCommand = new AsyncRelayCommand(_ => RefreshDashboardAsync(lifetime.Token), _ => !IsSubmitting, HandleUnexpectedError);
        ToggleThemeCommand = new RelayCommand(_ => ToggleTheme());
        DismissBannerCommand = new RelayCommand(_ => ClearBanner());
    }

    public event EventHandler? BringToFrontRequested;

    public ObservableCollection<CompanionUsageBarItem> UsageHistory { get; } = [];
    public ObservableCollection<TargetScheduleWindowDto> WeeklySchedule { get; } = [];

    public bool HasUsageHistory => UsageHistory.Count > 0;
    public bool HasWeeklySchedule => WeeklySchedule.Count > 0;

    public string EndpointLabel { get; }

    public int SelectedTabIndex
    {
        get => selectedTabIndex;
        set => SetProperty(ref selectedTabIndex, value);
    }

    public bool IsConnected
    {
        get => isConnected;
        private set
        {
            if (SetProperty(ref isConnected, value))
            {
                OnPropertyChanged(nameof(ConnectionBadgeText));
                OnPropertyChanged(nameof(ConnectionStateKey));
                OnPropertyChanged(nameof(CanSelfLock));
                OnPropertyChanged(nameof(ShowSelfLockDisabledNote));
                SelfLockCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string ConnectionBadgeText => IsConnected ? "Connected" : "Offline";
    public string ConnectionStateKey => IsConnected ? "Connected" : "Offline";

    public bool IsLocked
    {
        get => isLocked;
        private set => SetProperty(ref isLocked, value);
    }

    public bool GraceWarningActive
    {
        get => graceWarningActive;
        private set => SetProperty(ref graceWarningActive, value);
    }

    public int GraceRemainingSeconds
    {
        get => graceRemainingSeconds;
        private set => SetProperty(ref graceRemainingSeconds, value);
    }

    public long RemainingLockSeconds
    {
        get => remainingLockSeconds;
        private set => SetProperty(ref remainingLockSeconds, value);
    }

    public string GraceWarningHeadline
    {
        get => graceWarningHeadline;
        private set => SetProperty(ref graceWarningHeadline, value);
    }

    public string GraceWarningSubtitle
    {
        get => graceWarningSubtitle;
        private set => SetProperty(ref graceWarningSubtitle, value);
    }

    public bool SelfLockAllowed
    {
        get => selfLockAllowed;
        private set
        {
            if (SetProperty(ref selfLockAllowed, value))
            {
                OnPropertyChanged(nameof(CanSelfLock));
                OnPropertyChanged(nameof(ShowSelfLockDisabledNote));
                SelfLockCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public int SelfLockMinMinutes
    {
        get => selfLockMinMinutes;
        private set
        {
            if (SetProperty(ref selfLockMinMinutes, value))
                OnPropertyChanged(nameof(SelfLockRangeHint));
        }
    }

    public int SelfLockMaxMinutes
    {
        get => selfLockMaxMinutes;
        private set
        {
            if (SetProperty(ref selfLockMaxMinutes, value))
                OnPropertyChanged(nameof(SelfLockRangeHint));
        }
    }

    public int SelfLockGraceSeconds
    {
        get => selfLockGraceSeconds;
        private set => SetProperty(ref selfLockGraceSeconds, value);
    }

    public string SelfLockRangeHint => $"Custom duration ({SelfLockMinMinutes}–{SelfLockMaxMinutes} min)";

    public bool ShowSelfLockDisabledNote => IsConnected && !SelfLockAllowed;

    public bool IsSubmitting
    {
        get => isSubmitting;
        private set
        {
            if (SetProperty(ref isSubmitting, value))
            {
                OnPropertyChanged(nameof(CanSelfLock));
                OnPropertyChanged(nameof(SelfLockButtonText));
                SelfLockCommand.RaiseCanExecuteChanged();
                RefreshCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool CanSelfLock => IsConnected && SelfLockAllowed && !IsSubmitting;

    public string SelfLockButtonText => IsSubmitting ? "LOCKING…" : "LOCK MY PC";

    public string SelfLockMinutesText
    {
        get => selfLockMinutesText;
        set => SetProperty(ref selfLockMinutesText, value);
    }

    public string SelfLockReason
    {
        get => selfLockReason;
        set => SetProperty(ref selfLockReason, value);
    }

    public string GreetingSubtitle
    {
        get => greetingSubtitle;
        private set => SetProperty(ref greetingSubtitle, value);
    }

    public string HeroStatusBadgeText
    {
        get => heroStatusBadgeText;
        private set => SetProperty(ref heroStatusBadgeText, value);
    }

    public string HeroStatusBadgeKey
    {
        get => heroStatusBadgeKey;
        private set => SetProperty(ref heroStatusBadgeKey, value);
    }

    public string HeroTitleText
    {
        get => heroTitleText;
        private set => SetProperty(ref heroTitleText, value);
    }

    public string HeroUsageDetailText
    {
        get => heroUsageDetailText;
        private set => SetProperty(ref heroUsageDetailText, value);
    }

    public double HeroUsagePercentage
    {
        get => heroUsagePercentage;
        private set => SetProperty(ref heroUsagePercentage, value);
    }

    public string HeroProgressState
    {
        get => heroProgressState;
        private set => SetProperty(ref heroProgressState, value);
    }

    public bool HasNextBedtime
    {
        get => hasNextBedtime;
        private set => SetProperty(ref hasNextBedtime, value);
    }

    public string NextBedtimeLabel
    {
        get => nextBedtimeLabel;
        private set => SetProperty(ref nextBedtimeLabel, value);
    }

    public string UsedTodayStatText
    {
        get => usedTodayStatText;
        private set => SetProperty(ref usedTodayStatText, value);
    }

    public string SevenDayAverageStatText
    {
        get => sevenDayAverageStatText;
        private set => SetProperty(ref sevenDayAverageStatText, value);
    }

    public string UnderLimitStreakStatText
    {
        get => underLimitStreakStatText;
        private set => SetProperty(ref underLimitStreakStatText, value);
    }

    public string SelfLocksStatText
    {
        get => selfLocksStatText;
        private set => SetProperty(ref selfLocksStatText, value);
    }

    public bool IsDarkTheme
    {
        get => isDarkTheme;
        private set
        {
            if (SetProperty(ref isDarkTheme, value))
                OnPropertyChanged(nameof(ThemeToggleLabel));
        }
    }

    public string ThemeToggleLabel => IsDarkTheme ? "☀ Light" : "🌙 Dark";

    public bool MinimizeToTrayOnClose
    {
        get => minimizeToTrayOnClose;
        set => SetProperty(ref minimizeToTrayOnClose, value);
    }

    public bool LowTimeWarningsEnabled
    {
        get => lowTimeWarningsEnabled;
        set => SetProperty(ref lowTimeWarningsEnabled, value);
    }

    public string? BannerMessage
    {
        get => bannerMessage;
        private set
        {
            if (SetProperty(ref bannerMessage, value))
                OnPropertyChanged(nameof(HasBanner));
        }
    }

    public CompanionBannerSeverity BannerSeverity
    {
        get => bannerSeverity;
        private set
        {
            if (SetProperty(ref bannerSeverity, value))
                OnPropertyChanged(nameof(BannerSeverityKey));
        }
    }

    public bool HasBanner => !string.IsNullOrWhiteSpace(BannerMessage);
    public string BannerSeverityKey => BannerSeverity.ToString();

    public string TrayTooltipText
    {
        get => trayTooltipText;
        private set
        {
            var clamped = TrayService.SanitizeTooltip(value);
            if (SetProperty(ref trayTooltipText, clamped))
                trayService?.UpdateTooltip(clamped);
        }
    }

    public string LastUpdatedText
    {
        get => lastUpdatedText;
        private set => SetProperty(ref lastUpdatedText, value);
    }

    public RelayCommand SelectPresetCommand { get; }
    public AsyncRelayCommand SelfLockCommand { get; }
    public AsyncRelayCommand RefreshCommand { get; }
    public RelayCommand ToggleThemeCommand { get; }
    public RelayCommand DismissBannerCommand { get; }

    public void Start()
    {
        if (Volatile.Read(ref disposed) != 0) return;
        if (Interlocked.Exchange(ref started, 1) != 0) return;

        pollingTask = RunPollingLoopAsync(lifetime.Token);
        countdownTask = RunCountdownLoopAsync(lifetime.Token);
    }

    public void ReportConfigurationError(string message)
    {
        dispatchToUi(() =>
        {
            IsConnected = false;
            HeroTitleText = "Configuration error";
            HeroUsageDetailText = "Check appsettings.json or environment overrides.";
            SetBanner($"Configuration error: {message}", CompanionBannerSeverity.Error);
            TrayTooltipText = "FocusLock — Configuration error";
        });
    }

    public async Task RefreshDashboardAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref disposed) != 0) return;

        try
        {
            var dashboard = await apiClient.GetDashboardAsync(ct);
            dispatchToUi(() => ApplyDashboard(dashboard));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || lifetime.IsCancellationRequested)
        {
            // Normal during shutdown.
        }
        catch (CompanionApiException ex)
        {
            dispatchToUi(() => HandlePollFailure(ex));
        }
    }

    public void ApplyDashboard(TargetDashboardDto dashboard)
    {
        ArgumentNullException.ThrowIfNull(dashboard);

        IsConnected = true;
        IsLocked = dashboard.Locked;
        SelfLockAllowed = dashboard.SelfLockAllowed;
        SelfLockMinMinutes = Math.Max(1, dashboard.SelfLockMinMinutes);
        SelfLockMaxMinutes = Math.Max(SelfLockMinMinutes, dashboard.SelfLockMaxMinutes);
        SelfLockGraceSeconds = Math.Max(0, dashboard.SelfLockGraceSeconds);

        // Greeting subtitle
        if (!string.IsNullOrWhiteSpace(dashboard.TargetUsername) && !string.IsNullOrWhiteSpace(dashboard.MachineName))
            GreetingSubtitle = $"{dashboard.TargetUsername} · {dashboard.MachineName}";
        else if (!string.IsNullOrWhiteSpace(dashboard.TargetUsername))
            GreetingSubtitle = dashboard.TargetUsername;
        else if (!string.IsNullOrWhiteSpace(dashboard.MachineName))
            GreetingSubtitle = dashboard.MachineName;
        else
            GreetingSubtitle = "Local PC";

        // Lock & grace timing
        var nowUtc = timeProvider.GetUtcNow();
        RemainingLockSeconds = Math.Max(0, dashboard.RemainingSeconds);
        targetLockUntilUtc = dashboard.LockUntilUtc ?? (dashboard.Locked && dashboard.RemainingSeconds > 0
            ? nowUtc.AddSeconds(dashboard.RemainingSeconds)
            : null);

        var graceNow = dashboard.GraceWarningActive;
        GraceRemainingSeconds = Math.Max(0, dashboard.GraceRemainingSeconds);
        targetGraceUntilUtc = graceNow && dashboard.GraceRemainingSeconds > 0
            ? nowUtc.AddSeconds(dashboard.GraceRemainingSeconds)
            : null;
        UpdateGraceState(graceNow, GraceRemainingSeconds);

        // Hero remaining time today card
        var quota = dashboard.DailyQuota;
        var stats = dashboard.Stats;

        if (graceNow)
        {
            HeroStatusBadgeText = "Locking Soon";
            HeroStatusBadgeKey = "Danger";
        }
        else if (dashboard.Locked)
        {
            HeroStatusBadgeText = "PC Locked";
            HeroStatusBadgeKey = "Danger";
        }
        else if (!quota.Enabled)
        {
            HeroStatusBadgeText = "No Daily Limit";
            HeroStatusBadgeKey = "Info";
        }
        else if (quota.QuotaExhausted || (quota.RemainingSecondsToday <= 0 && stats.RemainingMinutesToday <= 0))
        {
            HeroStatusBadgeText = "Limit Reached";
            HeroStatusBadgeKey = "Danger";
        }
        else if (stats.UsagePercentageToday >= 80.0)
        {
            HeroStatusBadgeText = "Running Low";
            HeroStatusBadgeKey = "Warning";
        }
        else
        {
            HeroStatusBadgeText = "On Track";
            HeroStatusBadgeKey = "Success";
        }

        if (dashboard.Locked && !graceNow)
        {
            HeroTitleText = RemainingLockSeconds > 0
                ? $"PC Locked — {FormatCountdownHhMmSs(RemainingLockSeconds)} left"
                : "PC Currently Locked";
        }
        else if (!quota.Enabled)
        {
            HeroTitleText = "Unlimited (Daily Quota Off)";
        }
        else if (quota.QuotaExhausted || (quota.RemainingSecondsToday <= 0 && stats.RemainingMinutesToday <= 0))
        {
            HeroTitleText = "Daily limit reached";
        }
        else if (quota.RemainingSecondsToday is > 0 and < 60 && stats.RemainingMinutesToday <= 0)
        {
            HeroTitleText = "< 1m remaining today";
        }
        else
        {
            var remMinutes = stats.RemainingMinutesToday > 0
                ? stats.RemainingMinutesToday
                : (int)Math.Ceiling(Math.Max(0, quota.RemainingSecondsToday) / 60.0);
            HeroTitleText = $"{FormatDurationCompact(remMinutes)} remaining today";
        }

        var usedMin = stats.UsedMinutesToday > 0 ? stats.UsedMinutesToday : quota.UsedSecondsToday / 60;
        var limitMin = stats.DailyLimitMinutesToday > 0 ? stats.DailyLimitMinutesToday : quota.LimitMinutesToday;
        var bonusMin = stats.BonusMinutesToday > 0 ? stats.BonusMinutesToday : quota.BonusMinutesToday;

        if (!quota.Enabled)
        {
            HeroUsageDetailText = $"Used {FormatDurationCompact(usedMin)} today (no daily limit)";
            HeroUsagePercentage = 0;
        }
        else
        {
            HeroUsageDetailText = bonusMin > 0
                ? $"Used {usedMin}m of {limitMin}m (+{bonusMin}m bonus)"
                : $"Used {usedMin}m of {limitMin}m";

            var computedPct = stats.UsagePercentageToday;
            if (computedPct <= 0 && usedMin > 0 && (limitMin + bonusMin) > 0)
                computedPct = (double)usedMin / (limitMin + bonusMin) * 100.0;
            HeroUsagePercentage = Math.Clamp(computedPct, 0.0, 100.0);
        }

        if (dashboard.Locked || graceNow || (quota.Enabled && (quota.QuotaExhausted || HeroUsagePercentage >= 100.0)))
            HeroProgressState = "Danger";
        else if (quota.Enabled && HeroUsagePercentage >= 80.0)
            HeroProgressState = "Warning";
        else
            HeroProgressState = "Normal";

        // Next bedtime / schedule pill
        if (dashboard.ScheduleEnabled && dashboard.CurrentlyRestrictedBySchedule)
        {
            HasNextBedtime = true;
            NextBedtimeLabel = !string.IsNullOrWhiteSpace(dashboard.NextRestrictedWindowLabel)
                ? $"Scheduled lock active: {dashboard.NextRestrictedWindowLabel}"
                : "Scheduled lock currently active";
        }
        else if (dashboard.ScheduleEnabled && !string.IsNullOrWhiteSpace(dashboard.NextRestrictedWindowLabel))
        {
            HasNextBedtime = true;
            if (dashboard.NextRestrictedWindowStartUtc is { } nextStart)
            {
                var until = nextStart - nowUtc;
                if (until > TimeSpan.Zero)
                {
                    var minsUntil = Math.Max(1, (int)Math.Round(until.TotalMinutes));
                    NextBedtimeLabel = $"Next scheduled lock: {dashboard.NextRestrictedWindowLabel} (in {FormatDurationCompact(minsUntil)})";
                }
                else
                {
                    NextBedtimeLabel = $"Next scheduled lock: {dashboard.NextRestrictedWindowLabel}";
                }
            }
            else
            {
                NextBedtimeLabel = $"Next scheduled lock: {dashboard.NextRestrictedWindowLabel}";
            }
        }
        else
        {
            HasNextBedtime = false;
            NextBedtimeLabel = "No scheduled bedtimes set";
        }

        // 4 Stat cards
        UsedTodayStatText = FormatStatDuration(usedMin);
        SevenDayAverageStatText = FormatStatDuration(stats.SevenDayAverageMinutes);
        UnderLimitStreakStatText = stats.UnderLimitStreakDays == 1
            ? "1 day"
            : $"{stats.UnderLimitStreakDays} days";
        SelfLocksStatText = $"{stats.SelfLockCount} {(stats.SelfLockCount == 1 ? "lock" : "locks")} · {FormatDurationCompact(stats.TotalSelfLockMinutes)}";

        // 14-Day Usage Bar Chart
        RebuildUsageHistory(stats.History);

        // Weekly Schedule
        RebuildWeeklySchedule(dashboard.WeeklySchedule);

        // Tray tooltip
        UpdateTrayTooltipFromDashboard(dashboard);

        // Low-time balloon alerts (once per local day per threshold)
        EvaluateLowTimeWarnings(dashboard);

        LastUpdatedText = $"Updated {timeProvider.GetLocalNow():HH:mm:ss}";

        // Clear any stale poll/offline warning banner once reconnected
        if (hasPollWarningBanner)
        {
            ClearBanner();
        }
    }

    public async Task ExecuteSelfLockAsync(CancellationToken ct = default)
    {
        if (!CanSelfLock) return;

        if (!int.TryParse(SelfLockMinutesText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes) ||
            minutes < SelfLockMinMinutes || minutes > SelfLockMaxMinutes)
        {
            SetBanner(
                $"Enter a lock duration between {SelfLockMinMinutes} and {SelfLockMaxMinutes} minutes.",
                CompanionBannerSeverity.Error);
            return;
        }

        var trimmedReason = string.IsNullOrWhiteSpace(SelfLockReason) ? null : SelfLockReason.Trim();
        if (trimmedReason is { Length: > 120 })
            trimmedReason = trimmedReason[..120];

        if (!dialogService.ConfirmSelfLock(minutes, trimmedReason, SelfLockGraceSeconds))
            return;

        IsSubmitting = true;
        try
        {
            var response = await apiClient.SelfLockAsync(minutes, trimmedReason, ct);
            dispatchToUi(() => ApplySelfLockResponse(response));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || lifetime.IsCancellationRequested)
        {
            // Expected during shutdown.
        }
        catch (CompanionApiException ex)
        {
            dispatchToUi(() =>
            {
                if (ex.Kind == CompanionApiFailureKind.Unreachable)
                {
                    MarkOffline(ex.Message);
                }
                else
                {
                    // Keep dashboard connected & visible on API errors (e.g. 409 Conflict).
                    SetBanner(ex.Message, CompanionBannerSeverity.Error);
                }
            });
        }
        finally
        {
            dispatchToUi(() => IsSubmitting = false);
        }
    }

    public void ToggleTheme()
    {
        themeService.ToggleTheme();
        IsDarkTheme = themeService.CurrentTheme == CompanionTheme.Dark;
    }

    public void ClearBanner()
    {
        hasPollWarningBanner = false;
        BannerMessage = null;
        BannerSeverity = CompanionBannerSeverity.None;
    }

    public async Task ShutdownAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;

        try { lifetime.Cancel(); } catch (ObjectDisposedException) { }

        var tasks = new List<Task>();
        if (pollingTask is not null) tasks.Add(pollingTask);
        if (countdownTask is not null) tasks.Add(countdownTask);
        if (tasks.Count > 0)
        {
            try
            {
                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // Shutdown must never throw.
            }
        }

        apiClient.Dispose();
        lifetime.Dispose();
    }

    public async ValueTask DisposeAsync() => await ShutdownAsync();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { lifetime.Cancel(); } catch (ObjectDisposedException) { }
        apiClient.Dispose();
        lifetime.Dispose();
    }

    private void ApplySelfLockResponse(TargetSelfLockResponse response)
    {
        var nowUtc = timeProvider.GetUtcNow();
        IsLocked = response.Locked;
        RemainingLockSeconds = Math.Max(0, response.RemainingSeconds);
        targetLockUntilUtc = response.LockUntilUtc ?? (response.Locked && response.RemainingSeconds > 0
            ? nowUtc.AddSeconds(response.RemainingSeconds)
            : null);

        GraceRemainingSeconds = Math.Max(0, response.GraceRemainingSeconds);
        targetGraceUntilUtc = response.GraceWarningActive && response.GraceRemainingSeconds > 0
            ? nowUtc.AddSeconds(response.GraceRemainingSeconds)
            : null;
        UpdateGraceState(response.GraceWarningActive, GraceRemainingSeconds);

        if (response.GraceWarningActive)
        {
            HeroStatusBadgeText = "Locking Soon";
            HeroStatusBadgeKey = "Danger";
            HeroProgressState = "Danger";
            TrayTooltipText = $"FocusLock — LOCKING IN {GraceRemainingSeconds}s!";
        }
        else if (response.Locked)
        {
            HeroStatusBadgeText = "PC Locked";
            HeroStatusBadgeKey = "Danger";
            HeroProgressState = "Danger";
            HeroTitleText = RemainingLockSeconds > 0
                ? $"PC Locked — {FormatCountdownHhMmSs(RemainingLockSeconds)} left"
                : "PC Currently Locked";
            TrayTooltipText = $"FocusLock — Locked ({FormatCountdownMmSs((int)Math.Min(int.MaxValue, RemainingLockSeconds))})";
        }

        var message = !string.IsNullOrWhiteSpace(response.Message)
            ? response.Message
            : "Self-lock started!";
        SetBanner(message, CompanionBannerSeverity.Success);
    }

    private void UpdateGraceState(bool active, int seconds)
    {
        GraceWarningActive = active;
        if (active)
        {
            GraceWarningHeadline = $"PC LOCKING IN {FormatCountdownMmSs(seconds)} — SAVE YOUR WORK!";
            GraceWarningSubtitle = "FocusLock is about to lock your session. Save any open work, homework, or games right now.";
            if (!wasGraceWarningActive)
            {
                wasGraceWarningActive = true;
                SelectedTabIndex = 0;
                BringToFrontRequested?.Invoke(this, EventArgs.Empty);
            }
        }
        else
        {
            wasGraceWarningActive = false;
        }
    }

    private void EvaluateLowTimeWarnings(TargetDashboardDto dashboard)
    {
        var localToday = DateOnly.FromDateTime(timeProvider.GetLocalNow().Date);
        if (lastWarningDate != localToday)
        {
            lastWarningDate = localToday;
            warned15MinutesToday = false;
            warned5MinutesToday = false;
        }

        if (!LowTimeWarningsEnabled || !dashboard.DailyQuota.Enabled || dashboard.Locked || dashboard.GraceWarningActive)
            return;

        var remainingSeconds = dashboard.DailyQuota.RemainingSecondsToday > 0
            ? dashboard.DailyQuota.RemainingSecondsToday
            : dashboard.Stats.RemainingMinutesToday * 60;

        if (remainingSeconds <= 0)
            return;

        var remMinutes = Math.Max(1, (int)Math.Ceiling(remainingSeconds / 60.0));

        if (remainingSeconds <= LowTimeSecondThresholdSeconds)
        {
            if (!warned5MinutesToday)
            {
                warned5MinutesToday = true;
                warned15MinutesToday = true;
                trayService?.ShowNotification(
                    "FocusLock — 5 Minutes Left",
                    $"Only {FormatDurationCompact(remMinutes)} of screen time remaining today. Save your work soon!",
                    isUrgent: true);
            }
        }
        else if (remainingSeconds <= LowTimeFirstThresholdSeconds)
        {
            if (!warned15MinutesToday)
            {
                warned15MinutesToday = true;
                trayService?.ShowNotification(
                    "FocusLock — 15 Minutes Left",
                    $"You have {FormatDurationCompact(remMinutes)} of screen time remaining today.",
                    isUrgent: false);
            }
        }
    }

    private void UpdateTrayTooltipFromDashboard(TargetDashboardDto dashboard)
    {
        if (dashboard.GraceWarningActive)
        {
            TrayTooltipText = $"FocusLock — LOCKING IN {Math.Max(0, dashboard.GraceRemainingSeconds)}s!";
        }
        else if (dashboard.Locked)
        {
            TrayTooltipText = dashboard.RemainingSeconds > 0
                ? $"FocusLock — Locked ({FormatCountdownHhMmSs(dashboard.RemainingSeconds)})"
                : "FocusLock — PC Locked";
        }
        else if (!dashboard.DailyQuota.Enabled)
        {
            TrayTooltipText = "FocusLock — Unlimited today";
        }
        else if (dashboard.DailyQuota.QuotaExhausted || (dashboard.DailyQuota.RemainingSecondsToday <= 0 && dashboard.Stats.RemainingMinutesToday <= 0))
        {
            TrayTooltipText = "FocusLock — Daily limit reached";
        }
        else
        {
            var remMinutes = dashboard.Stats.RemainingMinutesToday > 0
                ? dashboard.Stats.RemainingMinutesToday
                : (int)Math.Ceiling(Math.Max(0, dashboard.DailyQuota.RemainingSecondsToday) / 60.0);
            TrayTooltipText = $"FocusLock — {FormatDurationCompact(remMinutes)} left today";
        }
    }

    private void RebuildUsageHistory(IReadOnlyList<DailyUsageDay>? history)
    {
        UsageHistory.Clear();
        if (history is { Count: > 0 })
        {
            var recent = history.TakeLast(14).ToList();
            var maxVal = Math.Max(
                30,
                recent.Max(d => Math.Max(d.UsedMinutes, d.LimitMinutes + d.BonusMinutes)));

            foreach (var day in recent)
            {
                var allowed = Math.Max(0, day.LimitMinutes) + Math.Max(0, day.BonusMinutes);
                var barHeight = day.UsedMinutes <= 0
                    ? 4.0
                    : Math.Clamp((double)day.UsedMinutes / maxVal * MaxChartBarHeight, 6.0, MaxChartBarHeight);

                string colorState;
                if (allowed > 0 && day.UsedMinutes >= allowed)
                    colorState = "Over";
                else if (allowed > 0 && day.UsedMinutes >= allowed * 0.8)
                    colorState = "Near";
                else
                    colorState = "Under";

                var shortLabel = DateOnly.TryParse(day.Date, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                    ? parsed.ToString("MM/dd", CultureInfo.InvariantCulture)
                    : day.Date;

                UsageHistory.Add(new CompanionUsageBarItem
                {
                    Date = day.Date,
                    ShortLabel = shortLabel,
                    UsedMinutes = day.UsedMinutes,
                    LimitMinutes = day.LimitMinutes,
                    BonusMinutes = day.BonusMinutes,
                    BarHeight = barHeight,
                    BarColorState = colorState
                });
            }
        }
        OnPropertyChanged(nameof(HasUsageHistory));
    }

    private void RebuildWeeklySchedule(IReadOnlyList<TargetScheduleWindowDto>? windows)
    {
        WeeklySchedule.Clear();
        if (windows is { Count: > 0 })
        {
            foreach (var window in windows)
                WeeklySchedule.Add(window);
        }
        OnPropertyChanged(nameof(HasWeeklySchedule));
    }

    private void SelectPreset(object? parameter)
    {
        if (parameter is null) return;
        var raw = parameter.ToString();
        if (string.IsNullOrWhiteSpace(raw)) return;

        var parts = raw.Split('|', 2, StringSplitOptions.TrimEntries);
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes))
            return;

        SelfLockMinutesText = minutes.ToString(CultureInfo.InvariantCulture);

        if (parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[1]))
        {
            if (string.IsNullOrWhiteSpace(SelfLockReason) ||
                string.Equals(SelfLockReason.Trim(), lastPresetReason, StringComparison.OrdinalIgnoreCase))
            {
                SelfLockReason = parts[1];
                lastPresetReason = parts[1];
            }
        }
    }

    private void HandlePollFailure(CompanionApiException ex)
    {
        if (ex.Kind == CompanionApiFailureKind.Unreachable)
        {
            MarkOffline(ex.Message);
        }
        else
        {
            SetBanner(ex.Message, CompanionBannerSeverity.Warning, isPollWarning: true);
        }
    }

    private void MarkOffline(string message)
    {
        IsConnected = false;
        HeroStatusBadgeText = "Offline";
        HeroStatusBadgeKey = "Danger";
        if (string.IsNullOrWhiteSpace(LastUpdatedText))
        {
            HeroTitleText = "FocusLock service offline";
            HeroUsageDetailText = "Waiting for the local FocusLock service to start…";
        }
        SetBanner(message, CompanionBannerSeverity.Warning, isPollWarning: true);
        TrayTooltipText = "FocusLock — Offline";
    }

    private void SetBanner(string message, CompanionBannerSeverity severity, bool isPollWarning = false)
    {
        hasPollWarningBanner = isPollWarning;
        BannerMessage = message;
        BannerSeverity = severity;
    }

    private void HandleUnexpectedError(Exception ex)
    {
        dispatchToUi(() => SetBanner($"Something went wrong: {ex.Message}", CompanionBannerSeverity.Error));
    }

    private async Task RunPollingLoopAsync(CancellationToken ct)
    {
        await RefreshDashboardAsync(ct);

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(settings.PollIntervalSeconds), timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                await RefreshDashboardAsync(ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private async Task RunCountdownLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                dispatchToUi(TickLocalCountdowns);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private void TickLocalCountdowns()
    {
        var nowUtc = timeProvider.GetUtcNow();

        if (GraceWarningActive && targetGraceUntilUtc is { } graceUntil)
        {
            var secs = Math.Max(0, (int)Math.Ceiling((graceUntil - nowUtc).TotalSeconds));
            GraceRemainingSeconds = secs;
            GraceWarningHeadline = $"PC LOCKING IN {FormatCountdownMmSs(secs)} — SAVE YOUR WORK!";
            TrayTooltipText = $"FocusLock — LOCKING IN {secs}s!";
        }

        if (IsLocked && !GraceWarningActive && targetLockUntilUtc is { } lockUntil)
        {
            var secs = Math.Max(0, (long)Math.Ceiling((lockUntil - nowUtc).TotalSeconds));
            RemainingLockSeconds = secs;
            HeroTitleText = secs > 0
                ? $"PC Locked — {FormatCountdownHhMmSs(secs)} left"
                : "PC Currently Locked";
            TrayTooltipText = secs > 0
                ? $"FocusLock — Locked ({FormatCountdownHhMmSs(secs)})"
                : "FocusLock — PC Locked";
        }
    }

    public static string FormatDurationCompact(int minutes)
    {
        if (minutes <= 0) return "0m";
        var hours = minutes / 60;
        var mins = minutes % 60;
        if (hours > 0 && mins > 0) return $"{hours}h {mins}m";
        if (hours > 0) return $"{hours}h";
        return $"{mins}m";
    }

    public static string FormatStatDuration(int minutes)
    {
        if (minutes <= 0) return "0 min";
        if (minutes < 60) return $"{minutes} min";
        var hours = minutes / 60;
        var mins = minutes % 60;
        return mins > 0 ? $"{hours}h {mins}m" : $"{hours}h";
    }

    public static string FormatCountdownMmSs(int totalSeconds)
    {
        var clamped = Math.Max(0, totalSeconds);
        var ts = TimeSpan.FromSeconds(clamped);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}"
            : $"{ts.Minutes:00}:{ts.Seconds:00}";
    }

    public static string FormatCountdownHhMmSs(long totalSeconds)
    {
        var clamped = Math.Max(0, totalSeconds);
        var ts = TimeSpan.FromSeconds(clamped);
        return ts.Days >= 1
            ? $"{ts.Days}d {ts.Hours:00}:{ts.Minutes:00}:{ts.Seconds:00}"
            : $"{ts.Hours:00}:{ts.Minutes:00}:{ts.Seconds:00}";
    }
}
