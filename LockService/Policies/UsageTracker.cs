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
    private int selfLockCount;
    private int totalSelfLockMinutes;
    private double fractionalSeconds;
    private int secondsSincePersist;
    private string? lastRecordedDateKey;
    private long usageVersion;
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
                selfLockCount = Math.Max(0, doc.SelfLockCount);
                totalSelfLockMinutes = Math.Max(0, doc.TotalSelfLockMinutes);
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
            var history = BuildHistoryUnlocked(today);
            return new DailyQuotaStatus(quota, summary, history);
        }
    }

    public async Task RecordSelfLockAsync(int durationMinutes, CancellationToken ct = default)
    {
        if (durationMinutes < 1)
            throw new ArgumentOutOfRangeException(nameof(durationMinutes), "Self-lock duration must be at least 1 minute.");

        await persistGate.WaitAsync(ct);
        try
        {
            PolicyDocument candidate;
            int nextCount;
            int nextTotalMinutes;
            long capturedVersion;
            lock (gate)
            {
                nextCount = selfLockCount < int.MaxValue ? selfLockCount + 1 : int.MaxValue;
                nextTotalMinutes = (int)Math.Min(int.MaxValue, (long)totalSelfLockMinutes + durationMinutes);
                capturedVersion = usageVersion;
                candidate = new PolicyDocument(
                    1,
                    schedule with { RestrictedWindows = [.. schedule.RestrictedWindows] },
                    quota,
                    new Dictionary<string, StoredDailyUsage>(usageByDate, StringComparer.Ordinal))
                {
                    SelfLockCount = nextCount,
                    TotalSelfLockMinutes = nextTotalMinutes
                };
            }

            await store.SaveAsync(candidate, ct);

            lock (gate)
            {
                selfLockCount = nextCount;
                totalSelfLockMinutes = nextTotalMinutes;
                initialized = true;
                if (usageVersion == capturedVersion)
                {
                    dirty = false;
                    secondsSincePersist = 0;
                }
                else
                {
                    dirty = true;
                }
            }
        }
        finally { persistGate.Release(); }
    }

    public TargetStatsDto GetTargetStats(DateTimeOffset utcNow)
    {
        lock (gate)
        {
            var tz = SchedulePolicyEvaluator.ResolveTimeZoneOrLocal(quota.TimeZoneId);
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utcNow, tz).DateTime);
            var summary = BuildSummaryUnlocked(today);
            var history = BuildHistoryUnlocked(today);

            var usedMinutesToday = summary.UsedSecondsToday / 60;
            var remainingMinutesToday = (int)Math.Ceiling(summary.RemainingSecondsToday / 60.0);
            var totalAllowedSeconds = (long)(summary.LimitMinutesToday + summary.BonusMinutesToday) * 60L;
            var usagePercentageToday = totalAllowedSeconds > 0
                ? Math.Round(Math.Clamp((double)summary.UsedSecondsToday / totalAllowedSeconds * 100.0, 0.0, 100.0), 1)
                : (summary.UsedSecondsToday > 0 ? 100.0 : 0.0);

            var sevenDayCount = Math.Min(7, history.Count);
            var sevenDayTotalMinutes = 0;
            for (var i = history.Count - sevenDayCount; i < history.Count; i++)
            {
                sevenDayTotalMinutes += history[i].UsedMinutes;
            }
            var sevenDayAverageMinutes = sevenDayCount > 0
                ? (int)Math.Round(sevenDayTotalMinutes / (double)sevenDayCount, MidpointRounding.AwayFromZero)
                : 0;

            var streak = 0;
            if (quota.Enabled && history.Count > 0)
            {
                for (var i = history.Count - 1; i >= 0; i--)
                {
                    var day = history[i];
                    if (day.UsedMinutes <= day.LimitMinutes + day.BonusMinutes)
                        streak++;
                    else
                        break;
                }
            }

            return new TargetStatsDto(
                usedMinutesToday,
                remainingMinutesToday,
                summary.LimitMinutesToday,
                summary.BonusMinutesToday,
                usagePercentageToday,
                sevenDayTotalMinutes,
                sevenDayAverageMinutes,
                streak,
                selfLockCount,
                totalSelfLockMinutes,
                history);
        }
    }

    private List<DailyUsageDay> BuildHistoryUnlocked(DateOnly today)
    {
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
        return history;
    }

    public async Task<SchedulePolicyConfig> UpdateScheduleAsync(SchedulePolicyConfig config, CancellationToken cancellationToken = default)
    {
        SchedulePolicyEvaluator.Validate(config);
        var normalized = config with { RestrictedWindows = [.. config.RestrictedWindows] };
        await persistGate.WaitAsync(cancellationToken);
        try
        {
            PolicyDocument candidate;
            long capturedVersion;
            lock (gate)
            {
                capturedVersion = usageVersion;
                candidate = new PolicyDocument(
                    1,
                    normalized with { RestrictedWindows = [.. normalized.RestrictedWindows] },
                    quota,
                    new Dictionary<string, StoredDailyUsage>(usageByDate, StringComparer.Ordinal))
                {
                    SelfLockCount = selfLockCount,
                    TotalSelfLockMinutes = totalSelfLockMinutes
                };
            }

            await store.SaveAsync(candidate, cancellationToken);

            lock (gate)
            {
                schedule = normalized;
                initialized = true;
                if (usageVersion == capturedVersion)
                {
                    dirty = false;
                    secondsSincePersist = 0;
                }
            }
            return normalized;
        }
        finally { persistGate.Release(); }
    }

    public async Task<DailyQuotaConfig> UpdateQuotaAsync(DailyQuotaConfig config, CancellationToken cancellationToken = default)
    {
        ValidateQuota(config);
        await persistGate.WaitAsync(cancellationToken);
        try
        {
            PolicyDocument candidate;
            long capturedVersion;
            lock (gate)
            {
                capturedVersion = usageVersion;
                candidate = new PolicyDocument(
                    1,
                    schedule with { RestrictedWindows = [.. schedule.RestrictedWindows] },
                    config,
                    new Dictionary<string, StoredDailyUsage>(usageByDate, StringComparer.Ordinal))
                {
                    SelfLockCount = selfLockCount,
                    TotalSelfLockMinutes = totalSelfLockMinutes
                };
            }

            await store.SaveAsync(candidate, cancellationToken);

            lock (gate)
            {
                quota = config;
                initialized = true;
                if (usageVersion == capturedVersion)
                {
                    dirty = false;
                    secondsSincePersist = 0;
                }
            }
            return config;
        }
        finally { persistGate.Release(); }
    }

    public async Task<DailyQuotaStatus> GrantBonusAsync(int minutes, DateTimeOffset utcNow, CancellationToken cancellationToken = default)
    {
        if (minutes is < MinBonusMinutes or > MaxBonusMinutes)
            throw new ArgumentOutOfRangeException(nameof(minutes), $"Bonus duration must be between {MinBonusMinutes} and {MaxBonusMinutes} minutes.");

        await persistGate.WaitAsync(cancellationToken);
        try
        {
            PolicyDocument candidate;
            string key;
            long capturedVersion;
            lock (gate)
            {
                var tz = SchedulePolicyEvaluator.ResolveTimeZoneOrLocal(quota.TimeZoneId);
                var localDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utcNow, tz).DateTime);
                key = localDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var candidateUsage = new Dictionary<string, StoredDailyUsage>(usageByDate, StringComparer.Ordinal);
                var current = candidateUsage.TryGetValue(key, out var existing) ? existing : new StoredDailyUsage(0, 0);
                var nextBonus = Math.Min(10080, current.BonusMinutes + minutes);
                candidateUsage[key] = current with { BonusMinutes = nextBonus };
                candidateUsage = JsonPolicyStore.SanitizeUsage(candidateUsage);
                capturedVersion = usageVersion;
                candidate = new PolicyDocument(
                    1,
                    schedule with { RestrictedWindows = [.. schedule.RestrictedWindows] },
                    quota,
                    candidateUsage)
                {
                    SelfLockCount = selfLockCount,
                    TotalSelfLockMinutes = totalSelfLockMinutes
                };
            }

            await store.SaveAsync(candidate, cancellationToken);

            lock (gate)
            {
                var current = usageByDate.TryGetValue(key, out var existing) ? existing : new StoredDailyUsage(0, 0);
                var nextBonus = Math.Min(10080, current.BonusMinutes + minutes);
                usageByDate[key] = current with { BonusMinutes = nextBonus };
                usageByDate = JsonPolicyStore.SanitizeUsage(usageByDate);
                initialized = true;
                if (usageVersion == capturedVersion)
                {
                    dirty = false;
                    secondsSincePersist = 0;
                }
                else
                {
                    dirty = true;
                }
            }

            return GetStatus(utcNow);
        }
        finally { persistGate.Release(); }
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
            var localEndDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utcNow, tz).DateTime);
            var endDateKey = localEndDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            if (!quota.Enabled || !targetHasActiveSession || elapsed <= TimeSpan.Zero)
            {
                var rolledOverIdle = lastRecordedDateKey is not null && !string.Equals(lastRecordedDateKey, endDateKey, StringComparison.Ordinal);
                if (rolledOverIdle)
                {
                    lastRecordedDateKey = endDateKey;
                    fractionalSeconds = 0;
                    usageByDate = JsonPolicyStore.SanitizeUsage(usageByDate);
                }
                return rolledOverIdle && dirty;
            }

            var clampedSeconds = Math.Min(MaxTickDeltaSeconds, elapsed.TotalSeconds);
            var tickStartUtc = utcNow - TimeSpan.FromSeconds(clampedSeconds);
            var localStartDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(tickStartUtc, tz).DateTime);
            var startDateKey = localStartDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            var crossedMidnightInTick = localStartDate < localEndDate;
            var rolledOver = crossedMidnightInTick ||
                (lastRecordedDateKey is not null && !string.Equals(lastRecordedDateKey, endDateKey, StringComparison.Ordinal));

            if (crossedMidnightInTick)
            {
                if (lastRecordedDateKey is not null && !string.Equals(lastRecordedDateKey, startDateKey, StringComparison.Ordinal))
                {
                    fractionalSeconds = 0;
                }

                var midnightUtc = SchedulePolicyEvaluator.LocalToUtc(
                    localEndDate.ToDateTime(TimeOnly.MinValue),
                    tz,
                    preferEarlier: true);
                var beforeMidnightSeconds = Math.Clamp((midnightUtc - tickStartUtc).TotalSeconds, 0.0, clampedSeconds);
                var afterMidnightSeconds = Math.Max(0.0, clampedSeconds - beforeMidnightSeconds);

                var totalWholeAdded = 0;
                fractionalSeconds += beforeMidnightSeconds;
                var prevWhole = (int)Math.Floor(fractionalSeconds);
                if (prevWhole > 0)
                {
                    AddUsageSecondsUnlocked(startDateKey, prevWhole);
                    totalWholeAdded += prevWhole;
                }

                // Reset sub-second remainder across the midnight boundary and apply post-midnight seconds to the new day.
                fractionalSeconds = afterMidnightSeconds;
                var nextWhole = (int)Math.Floor(fractionalSeconds);
                if (nextWhole > 0)
                {
                    fractionalSeconds -= nextWhole;
                    AddUsageSecondsUnlocked(endDateKey, nextWhole);
                    totalWholeAdded += nextWhole;
                }

                lastRecordedDateKey = endDateKey;
                usageByDate = JsonPolicyStore.SanitizeUsage(usageByDate);

                if (totalWholeAdded > 0)
                {
                    usageVersion++;
                    secondsSincePersist = 0;
                    dirty = true;
                    return true;
                }

                return dirty;
            }

            if (rolledOver)
            {
                lastRecordedDateKey = endDateKey;
                fractionalSeconds = 0;
                usageByDate = JsonPolicyStore.SanitizeUsage(usageByDate);
            }
            else
            {
                lastRecordedDateKey ??= endDateKey;
            }

            fractionalSeconds += clampedSeconds;
            var wholeSeconds = (int)Math.Floor(fractionalSeconds);
            if (wholeSeconds <= 0)
                return rolledOver && dirty;

            fractionalSeconds -= wholeSeconds;
            AddUsageSecondsUnlocked(endDateKey, wholeSeconds);
            if (usageByDate.Count > JsonPolicyStore.MaxRetainedDays)
                usageByDate = JsonPolicyStore.SanitizeUsage(usageByDate);

            usageVersion++;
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

    private void AddUsageSecondsUnlocked(string dateKey, int wholeSeconds)
    {
        var current = usageByDate.TryGetValue(dateKey, out var existing) ? existing : new StoredDailyUsage(0, 0);
        usageByDate[dateKey] = current with { UsedSeconds = current.UsedSeconds + wholeSeconds };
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
            long capturedVersion;
            lock (gate)
            {
                capturedVersion = usageVersion;
                snapshot = new PolicyDocument(
                    1,
                    schedule with { RestrictedWindows = [.. schedule.RestrictedWindows] },
                    quota,
                    new Dictionary<string, StoredDailyUsage>(usageByDate, StringComparer.Ordinal))
                {
                    SelfLockCount = selfLockCount,
                    TotalSelfLockMinutes = totalSelfLockMinutes
                };
            }
            await store.SaveAsync(snapshot, cancellationToken);
            lock (gate)
            {
                if (usageVersion == capturedVersion)
                {
                    dirty = false;
                    secondsSincePersist = 0;
                }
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
