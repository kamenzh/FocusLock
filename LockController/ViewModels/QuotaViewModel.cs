using System.Collections.ObjectModel;
using System.Globalization;
using FocusLock.Client;
using Shared;

namespace LockController.ViewModels;

public sealed class UsageBarItem
{
    public string Date { get; init; } = "";
    public string ShortLabel { get; init; } = "";
    public int UsedMinutes { get; init; }
    public int LimitMinutes { get; init; }
    public int BonusMinutes { get; init; }
    public int TotalAllowedMinutes => Math.Max(0, LimitMinutes) + Math.Max(0, BonusMinutes);
    public double BarHeight { get; init; }
    public double LimitHeight { get; init; }
    public bool IsOverLimit => TotalAllowedMinutes > 0 && UsedMinutes >= TotalAllowedMinutes;
    public string ValueLabel => $"{UsedMinutes}m";
    public string TooltipText => BonusMinutes > 0
        ? $"{Date}: {UsedMinutes} / {LimitMinutes} min (+{BonusMinutes}m bonus)"
        : $"{Date}: {UsedMinutes} / {LimitMinutes} min";
}

public sealed class QuotaViewModel : ObservableObject
{
    private const double MaxChartBarHeight = 140.0;

    private readonly Func<IFocusLockClient?> clientProvider;
    private readonly Func<CancellationToken> cancellationTokenProvider;
    private readonly Action<FocusLockApiException> onApiFailure;
    private readonly Func<Task> onQuotaMutated;
    private readonly Action<Action> dispatchToUi;

    private bool enabled;
    private string weekdayLimitText = "120";
    private string weekendLimitText = "240";
    private string timeZoneId = TimeZoneInfo.Local.Id;
    private int usedMinutesToday;
    private int limitMinutesToday;
    private int bonusMinutesToday;
    private int remainingMinutesToday;
    private double usagePercentage;
    private bool quotaExhausted;
    private bool isTodayQuotaEnabled;
    private string todaySummaryText = "Daily quota disabled";
    private string todayRemainingText = "No active daily limit";
    private bool isBusy;
    private bool hasLoaded;
    private string? statusMessage;
    private bool isStatusError;

    public QuotaViewModel(
        Func<IFocusLockClient?> clientProvider,
        Func<CancellationToken> cancellationTokenProvider,
        Action<FocusLockApiException> onApiFailure,
        Func<Task> onQuotaMutated,
        Action<Action> dispatchToUi)
    {
        this.clientProvider = clientProvider;
        this.cancellationTokenProvider = cancellationTokenProvider;
        this.onApiFailure = onApiFailure;
        this.onQuotaMutated = onQuotaMutated;
        this.dispatchToUi = dispatchToUi;

        RefreshCommand = new AsyncRelayCommand(_ => LoadAsync(cancellationTokenProvider()), _ => !IsBusy);
        SaveQuotaCommand = new AsyncRelayCommand(_ => SaveAsync(cancellationTokenProvider()), _ => !IsBusy);
        GrantBonusCommand = new AsyncRelayCommand(p => GrantBonusFromParamAsync(p, cancellationTokenProvider()), _ => !IsBusy);
    }

    public ObservableCollection<UsageBarItem> UsageHistory { get; } = [];

    public bool HasHistory => UsageHistory.Count > 0;

    public bool Enabled
    {
        get => enabled;
        set => SetProperty(ref enabled, value);
    }

    public string WeekdayLimitText
    {
        get => weekdayLimitText;
        set => SetProperty(ref weekdayLimitText, value);
    }

    public string WeekendLimitText
    {
        get => weekendLimitText;
        set => SetProperty(ref weekendLimitText, value);
    }

    public string TimeZoneId
    {
        get => timeZoneId;
        set => SetProperty(ref timeZoneId, value);
    }

    public bool IsTodayQuotaEnabled
    {
        get => isTodayQuotaEnabled;
        private set => SetProperty(ref isTodayQuotaEnabled, value);
    }

    public int UsedMinutesToday
    {
        get => usedMinutesToday;
        private set => SetProperty(ref usedMinutesToday, value);
    }

    public int LimitMinutesToday
    {
        get => limitMinutesToday;
        private set => SetProperty(ref limitMinutesToday, value);
    }

    public int BonusMinutesToday
    {
        get => bonusMinutesToday;
        private set => SetProperty(ref bonusMinutesToday, value);
    }

    public int RemainingMinutesToday
    {
        get => remainingMinutesToday;
        private set => SetProperty(ref remainingMinutesToday, value);
    }

    public double UsagePercentage
    {
        get => usagePercentage;
        private set => SetProperty(ref usagePercentage, value);
    }

    public bool QuotaExhausted
    {
        get => quotaExhausted;
        private set => SetProperty(ref quotaExhausted, value);
    }

    public string TodaySummaryText
    {
        get => todaySummaryText;
        private set => SetProperty(ref todaySummaryText, value);
    }

    public string TodayRemainingText
    {
        get => todayRemainingText;
        private set => SetProperty(ref todayRemainingText, value);
    }

    public bool IsBusy
    {
        get => isBusy;
        private set
        {
            if (SetProperty(ref isBusy, value))
            {
                RefreshCommand.RaiseCanExecuteChanged();
                SaveQuotaCommand.RaiseCanExecuteChanged();
                GrantBonusCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasLoaded
    {
        get => hasLoaded;
        private set => SetProperty(ref hasLoaded, value);
    }

    public string? StatusMessage
    {
        get => statusMessage;
        private set => SetProperty(ref statusMessage, value);
    }

    public bool IsStatusError
    {
        get => isStatusError;
        private set => SetProperty(ref isStatusError, value);
    }

    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand SaveQuotaCommand { get; }
    public AsyncRelayCommand GrantBonusCommand { get; }

    public void Reset()
    {
        dispatchToUi(() =>
        {
            HasLoaded = false;
            StatusMessage = null;
            IsStatusError = false;
            UsageHistory.Clear();
            OnPropertyChanged(nameof(HasHistory));
            ApplyTodaySummary(null);
        });
    }

    public void ApplyTodaySummary(DailyQuotaSummary? summary)
    {
        if (summary is null || !summary.Enabled)
        {
            IsTodayQuotaEnabled = false;
            UsedMinutesToday = 0;
            LimitMinutesToday = 0;
            BonusMinutesToday = 0;
            RemainingMinutesToday = 0;
            UsagePercentage = 0;
            QuotaExhausted = false;
            TodaySummaryText = "Daily quota disabled";
            TodayRemainingText = "Enable in Daily Quota tab to track usage";
            return;
        }

        IsTodayQuotaEnabled = true;
        UsedMinutesToday = summary.UsedSecondsToday / 60;
        LimitMinutesToday = summary.LimitMinutesToday;
        BonusMinutesToday = summary.BonusMinutesToday;
        RemainingMinutesToday = (int)Math.Ceiling(Math.Max(0, summary.RemainingSecondsToday) / 60.0);
        QuotaExhausted = summary.QuotaExhausted;

        var totalAllowedSeconds = Math.Max(1, (summary.LimitMinutesToday + summary.BonusMinutesToday) * 60);
        UsagePercentage = Math.Clamp((double)summary.UsedSecondsToday / totalAllowedSeconds * 100.0, 0, 100);

        TodaySummaryText = summary.BonusMinutesToday > 0
            ? $"{UsedMinutesToday} / {summary.LimitMinutesToday} min (+{summary.BonusMinutesToday}m bonus)"
            : $"{UsedMinutesToday} / {summary.LimitMinutesToday} min";

        TodayRemainingText = summary.QuotaExhausted
            ? "Daily allowance exhausted — grant bonus time to unlock"
            : $"{TimeFormatting.FormatMinutesCompact(RemainingMinutesToday)} remaining today";
    }

    public async Task LoadAsync(CancellationToken ct = default)
    {
        var client = clientProvider();
        if (client is null) return;

        IsBusy = true;
        try
        {
            var status = await client.GetQuotaAsync(ct);
            dispatchToUi(() =>
            {
                ApplyStatus(status);
                HasLoaded = true;
                SetFeedback("Daily quota loaded from service.", isError: false);
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (FocusLockApiException ex)
        {
            dispatchToUi(() => SetFeedback(ex.Message, isError: true));
            onApiFailure(ex);
        }
        finally
        {
            dispatchToUi(() => IsBusy = false);
        }
    }

    public async Task SaveAsync(CancellationToken ct = default)
    {
        var client = clientProvider();
        if (client is null)
        {
            SetFeedback("Not connected to service.", isError: true);
            return;
        }

        if (!int.TryParse(WeekdayLimitText?.Trim(), out var weekday) || weekday is < 1 or > 1440)
        {
            SetFeedback("Weekday limit must be a whole number between 1 and 1440 minutes.", isError: true);
            return;
        }
        if (!int.TryParse(WeekendLimitText?.Trim(), out var weekend) || weekend is < 1 or > 1440)
        {
            SetFeedback("Weekend limit must be a whole number between 1 and 1440 minutes.", isError: true);
            return;
        }

        var tz = string.IsNullOrWhiteSpace(TimeZoneId) ? TimeZoneInfo.Local.Id : TimeZoneId.Trim();
        var config = new DailyQuotaConfig(Enabled, weekday, weekend, tz);

        IsBusy = true;
        try
        {
            var saved = await client.SaveQuotaAsync(config, ct);
            dispatchToUi(() =>
            {
                ApplyStatus(saved);
                HasLoaded = true;
                SetFeedback("Daily quota settings saved.", isError: false);
            });
            await onQuotaMutated();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (FocusLockApiException ex)
        {
            dispatchToUi(() => SetFeedback(ex.Message, isError: true));
            onApiFailure(ex);
        }
        finally
        {
            dispatchToUi(() => IsBusy = false);
        }
    }

    public Task GrantBonusAsync(int minutes, CancellationToken ct = default) =>
        GrantBonusCoreAsync(minutes, ct);

    private Task GrantBonusFromParamAsync(object? parameter, CancellationToken ct)
    {
        int minutes;
        if (parameter is int i) minutes = i;
        else if (parameter is string s && int.TryParse(s, out var parsed)) minutes = parsed;
        else
        {
            SetFeedback("Invalid bonus duration.", isError: true);
            return Task.CompletedTask;
        }
        return GrantBonusCoreAsync(minutes, ct);
    }

    private async Task GrantBonusCoreAsync(int minutes, CancellationToken ct)
    {
        var client = clientProvider();
        if (client is null)
        {
            SetFeedback("Not connected to service.", isError: true);
            return;
        }

        if (minutes is < 1 or > 720)
        {
            SetFeedback("Bonus time must be between 1 and 720 minutes.", isError: true);
            return;
        }

        IsBusy = true;
        try
        {
            var updated = await client.GrantBonusAsync(minutes, ct);
            dispatchToUi(() =>
            {
                ApplyStatus(updated);
                HasLoaded = true;
                SetFeedback($"Granted +{minutes} min bonus time for today.", isError: false);
            });
            await onQuotaMutated();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (FocusLockApiException ex)
        {
            dispatchToUi(() => SetFeedback(ex.Message, isError: true));
            onApiFailure(ex);
        }
        finally
        {
            dispatchToUi(() => IsBusy = false);
        }
    }

    private void ApplyStatus(DailyQuotaStatus status)
    {
        Enabled = status.Config.Enabled;
        WeekdayLimitText = status.Config.WeekdayLimitMinutes.ToString(CultureInfo.InvariantCulture);
        WeekendLimitText = status.Config.WeekendLimitMinutes.ToString(CultureInfo.InvariantCulture);
        TimeZoneId = string.IsNullOrWhiteSpace(status.Config.TimeZoneId) ? TimeZoneInfo.Local.Id : status.Config.TimeZoneId;

        ApplyTodaySummary(status.Today);

        UsageHistory.Clear();
        var recent = status.History.TakeLast(14).ToList();
        if (recent.Count > 0)
        {
            var maxVal = Math.Max(
                30,
                recent.Max(d => Math.Max(d.UsedMinutes, d.LimitMinutes + d.BonusMinutes)));

            foreach (var day in recent)
            {
                var barHeight = Math.Max(4.0, (double)day.UsedMinutes / maxVal * MaxChartBarHeight);
                var limitHeight = Math.Clamp((double)(day.LimitMinutes + day.BonusMinutes) / maxVal * MaxChartBarHeight, 0, MaxChartBarHeight);
                var shortLabel = DateOnly.TryParse(day.Date, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate)
                    ? parsedDate.ToString("MM/dd", CultureInfo.InvariantCulture)
                    : day.Date;

                UsageHistory.Add(new UsageBarItem
                {
                    Date = day.Date,
                    ShortLabel = shortLabel,
                    UsedMinutes = day.UsedMinutes,
                    LimitMinutes = day.LimitMinutes,
                    BonusMinutes = day.BonusMinutes,
                    BarHeight = barHeight,
                    LimitHeight = limitHeight
                });
            }
        }
        OnPropertyChanged(nameof(HasHistory));
    }

    private void SetFeedback(string message, bool isError)
    {
        StatusMessage = message;
        IsStatusError = isError;
    }
}
