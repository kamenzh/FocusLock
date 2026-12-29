using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Shared;

namespace LockService.Policies;

public sealed class UsageTracker : IDisposable
{
    public const int MinQuotaLimitMinutes = 5;
    public const int MaxQuotaLimitMinutes = 1440;
    public const int MinBonusMinutes = 1;
    public const int MaxBonusMinutes = 360;
    public const double MaxTickDeltaSeconds = 60.0;
    public const int PersistIntervalSeconds = 30;
    public const int HistoryDays = 14;

    private readonly IPolicyStore store;
    private readonly ILogger<UsageTracker> logger;
    private readonly object gate = new();
    private readonly SemaphoreSlim persistGate = new(1, 1);

    private SchedulePolicyConfig schedule = SchedulePolicyConfig.Default;
    private DailyQuotaConfig quota = DailyQuotaConfig.Default;
    private Dictionary<string, StoredDailyUsage> usageByDate = new(StringComparer.Ordinal);
    private double fractionalSeconds;
    private int secondsSincePersist;
    private string? lastRecordedDateKey;
    private bool dirty;
    private bool initialized;

    public UsageTracker(IPolicyStore? store = null, ILogger<UsageTracker>? logger = null)
    {
        this.store = store ?? new InMemoryPolicyStore();
        this.logger = logger ?? NullLogger<UsageTracker>.Instance;
    }

    public SchedulePolicyConfig ScheduleConfig
    {
        get { lock (gate) return schedule; }
    }

    public DailyQuotaConfig QuotaConfig
    {
        get { lock (gate) return quota; }
    }

    public bool QuotaEnabled
    {
        get { lock (gate) return quota.Enabled; }
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await persistGate.WaitAsync(cancellationToken);
        try
        {
            if (initialized) return;
            var doc = await store.LoadAsync(cancellationToken);
            lock (gate)
            {
                schedule = NormalizeSchedule(doc.Schedule);
                quota = NormalizeQuota(doc.DailyQuota);
                usageByDate = JsonPolicyStore.SanitizeUsage(doc.DailyUsage);
                fractionalSeconds = 0;
                secondsSincePersist = 0;
                dirty = false;
                initialized = true;
            }
        }
        finally { persistGate.Release(); }
    }

    public void RecordActiveTick(DateTimeOffset utcNow, TimeSpan elapsed, bool targetHasActiveSession)
    {
        if (ApplyActiveTick(utcNow, elapsed, targetHasActiveSession))
        {
            TryPersistSync();
        }
    }

    public async Task RecordActiveTickAsync(
        DateTimeOffset utcNow,
        TimeSpan elapsed,
        bool targetHasActiveSession,
        CancellationToken cancellationToken = default)
    {
        if (ApplyActiveTick(utcNow, elapsed, targetHasActiveSession))
        {
            await TryPersistAsync(cancellationToken);
        }
    }

    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        bool needsSave;
        lock (gate) needsSave = dirty;
        if (needsSave)
            await SaveLatestAsync(cancellationToken);
    }

    public DailyQuotaSummary GetSummary(DateTimeOffset utcNow)
    {
        lock (gate)
        {
            var tz = SchedulePolicyEvaluator.ResolveTimeZoneOrLocal(quota.TimeZoneId);
            var localDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utcNow, tz).DateTime);
            return BuildSummaryUnlocked(localDate);
        }
    }

    public DailyQuotaStatus GetStatus(DateTimeOffset utcNow)
    {
        lock (gate)
        {
            var tz = SchedulePolicyEvaluator.ResolveTimeZoneOrLocal(quota.TimeZoneId);
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utcNow, tz).DateTime);
            var summary = BuildSummaryUnlocked(today);
            var history = new List<DailyUsageDay>(HistoryDays);
            var startDate = today.AddDays(-(HistoryDays - 1));
            for (var i = 0; i < HistoryDays; i++)
            {
                var date = startDate.AddDays(i);
                var key = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var limit = GetLimitMinutesForDate(date, quota);
                if (usageByDate.TryGetValue(key, out var stored))
                {
                    history.Add(new DailyUsageDay(key, stored.UsedSeconds / 60, limit, stored.BonusMinutes));
                }
                else
                {
                    history.Add(new DailyUsageDay(key, 0, limit, 0));
                }
            }
            return new DailyQuotaStatus(quota, summary, history);
        }
    }

    public async Task<SchedulePolicyConfig> UpdateScheduleAsync(SchedulePolicyConfig config, CancellationToken cancellationToken = default)
    {
        SchedulePolicyEvaluator.Validate(config);
        var normalized = config with { RestrictedWindows = [.. config.RestrictedWindows] };
        lock (gate)
        {
            schedule = normalized;
            dirty = true;
            initialized = true;
        }
        await SaveLatestAsync(cancellationToken);
        return normalized;
    }

    public async Task<DailyQuotaConfig> UpdateQuotaAsync(DailyQuotaConfig config, CancellationToken cancellationToken = default)
    {
        ValidateQuota(config);
        lock (gate)
        {
            quota = config;
            dirty = true;
            initialized = true;
        }
        await SaveLatestAsync(cancellationToken);
        return config;
    }

    public async Task<DailyQuotaStatus> GrantBonusAsync(int minutes, DateTimeOffset utcNow, CancellationToken cancellationToken = default)
    {
        if (minutes is < MinBonusMinutes or > MaxBonusMinutes)
            throw new ArgumentOutOfRangeException(nameof(minutes), $"Bonus duration must be between {MinBonusMinutes} and {MaxBonusMinutes} minutes.");

        lock (gate)
        {
            var tz = SchedulePolicyEvaluator.ResolveTimeZoneOrLocal(quota.TimeZoneId);
            var localDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utcNow, tz).DateTime);
            var key = localDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var current = usageByDate.TryGetValue(key, out var existing) ? existing : new StoredDailyUsage(0, 0);
            var nextBonus = Math.Min(10080, current.BonusMinutes + minutes);
            usageByDate[key] = current with { BonusMinutes = nextBonus };
            usageByDate = JsonPolicyStore.SanitizeUsage(usageByDate);
            dirty = true;
            initialized = true;
        }

        await SaveLatestAsync(cancellationToken);
        return GetStatus(utcNow);
    }

    public static void ValidateQuota(DailyQuotaConfig config)
    {
        if (config is null)
            throw new ArgumentException("Daily quota configuration is required.");
        if (config.WeekdayLimitMinutes is < MinQuotaLimitMinutes or > MaxQuotaLimitMinutes)
            throw new ArgumentException($"WeekdayLimitMinutes must be between {MinQuotaLimitMinutes} and {MaxQuotaLimitMinutes}.");
        if (config.WeekendLimitMinutes is < MinQuotaLimitMinutes or > MaxQuotaLimitMinutes)
            throw new ArgumentException($"WeekendLimitMinutes must be between {MinQuotaLimitMinutes} and {MaxQuotaLimitMinutes}.");
        SchedulePolicyEvaluator.ResolveTimeZone(config.TimeZoneId);
    }

    private bool ApplyActiveTick(DateTimeOffset utcNow, TimeSpan elapsed, bool targetHasActiveSession)
    {
        lock (gate)
        {
            var tz = SchedulePolicyEvaluator.ResolveTimeZoneOrLocal(quota.TimeZoneId);
            var localDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utcNow, tz).DateTime);
            var dateKey = localDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            var rolledOver = lastRecordedDateKey is not null && !string.Equals(lastRecordedDateKey, dateKey, StringComparison.Ordinal);
            if (rolledOver)
            {
                lastRecordedDateKey = dateKey;
                fractionalSeconds = 0;
                usageByDate = JsonPolicyStore.SanitizeUsage(usageByDate);
            }

            if (!quota.Enabled || !targetHasActiveSession || elapsed <= TimeSpan.Zero)
            {
                return rolledOver && dirty;
            }

            lastRecordedDateKey ??= dateKey;
            var clampedSeconds = Math.Min(MaxTickDeltaSeconds, elapsed.TotalSeconds);
            fractionalSeconds += clampedSeconds;
            var wholeSeconds = (int)Math.Floor(fractionalSeconds);
            if (wholeSeconds <= 0)
                return rolledOver && dirty;

            fractionalSeconds -= wholeSeconds;
            var current = usageByDate.TryGetValue(dateKey, out var existing) ? existing : new StoredDailyUsage(0, 0);
            usageByDate[dateKey] = current with { UsedSeconds = current.UsedSeconds + wholeSeconds };
            if (usageByDate.Count > JsonPolicyStore.MaxRetainedDays)
                usageByDate = JsonPolicyStore.SanitizeUsage(usageByDate);

            secondsSincePersist += wholeSeconds;
            dirty = true;

            if (rolledOver || secondsSincePersist >= PersistIntervalSeconds)
            {
                secondsSincePersist = 0;
                return true;
            }

            return false;
        }
    }

    private DailyQuotaSummary BuildSummaryUnlocked(DateOnly localDate)
    {
        var key = localDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var limitMinutes = GetLimitMinutesForDate(localDate, quota);
        var stored = usageByDate.TryGetValue(key, out var existing) ? existing : new StoredDailyUsage(0, 0);
        var totalAllowedSeconds = (long)(limitMinutes + stored.BonusMinutes) * 60L;
        var remainingSeconds = (int)Math.Max(0, Math.Min(int.MaxValue, totalAllowedSeconds - stored.UsedSeconds));
        var exhausted = quota.Enabled && stored.UsedSeconds >= totalAllowedSeconds;
        return new DailyQuotaSummary(
            quota.Enabled,
            stored.UsedSeconds,
            limitMinutes,
            stored.BonusMinutes,
            remainingSeconds,
            exhausted);
    }

    private static int GetLimitMinutesForDate(DateOnly date, DailyQuotaConfig config) =>
        date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday
            ? config.WeekendLimitMinutes
            : config.WeekdayLimitMinutes;

    private async Task SaveLatestAsync(CancellationToken cancellationToken)
    {
        await persistGate.WaitAsync(cancellationToken);
        try
        {
            PolicyDocument snapshot;
            lock (gate)
            {
                snapshot = new PolicyDocument(
                    1,
                    schedule with { RestrictedWindows = [.. schedule.RestrictedWindows] },
                    quota,
                    new Dictionary<string, StoredDailyUsage>(usageByDate, StringComparer.Ordinal));
                dirty = false;
                secondsSincePersist = 0;
            }
            try
            {
                await store.SaveAsync(snapshot, cancellationToken);
            }
            catch
            {
                lock (gate) dirty = true;
                throw;
            }
        }
        finally { persistGate.Release(); }
    }

    private async Task TryPersistAsync(CancellationToken cancellationToken)
    {
        try
        {
            await SaveLatestAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "Unable to persist policy usage snapshot; will retry on next interval");
        }
    }

    private void TryPersistSync()
    {
        try
        {
            Task.Run(() => SaveLatestAsync(CancellationToken.None)).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "Unable to persist policy usage snapshot; will retry on next interval");
        }
    }

    private static SchedulePolicyConfig NormalizeSchedule(SchedulePolicyConfig config)
    {
        var tz = SchedulePolicyEvaluator.ResolveTimeZoneOrLocal(config.TimeZoneId);
        var windows = config.RestrictedWindows is null ? [] : config.RestrictedWindows.ToArray();
        return config with { TimeZoneId = tz.Id, RestrictedWindows = windows };
    }

    private static DailyQuotaConfig NormalizeQuota(DailyQuotaConfig config)
    {
        var tz = SchedulePolicyEvaluator.ResolveTimeZoneOrLocal(config.TimeZoneId);
        var weekday = Math.Clamp(config.WeekdayLimitMinutes, MinQuotaLimitMinutes, MaxQuotaLimitMinutes);
        var weekend = Math.Clamp(config.WeekendLimitMinutes, MinQuotaLimitMinutes, MaxQuotaLimitMinutes);
        return config with { WeekdayLimitMinutes = weekday, WeekendLimitMinutes = weekend, TimeZoneId = tz.Id };
    }

    public void Dispose() => persistGate.Dispose();
}
