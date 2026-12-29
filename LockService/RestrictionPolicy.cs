using System.Globalization;
using Shared;

namespace LockService;

public enum RestrictionKind { ManualLock, DailyAllowance, ScheduledRestriction }
public sealed record RestrictionDecision(bool Restricted, DateTimeOffset? UntilUtc, RestrictionKind? Source);
public interface IRestrictionPolicy
{
    RestrictionDecision Evaluate(LockState manualState, DateTimeOffset utcNow);
}

public sealed class ManualLockPolicy : IRestrictionPolicy
{
    public RestrictionDecision Evaluate(LockState manualState, DateTimeOffset utcNow) =>
        manualState.Locked && manualState.LockUntilUtc > utcNow
            ? new(true, manualState.LockUntilUtc, RestrictionKind.ManualLock)
            : new(false, null, null);
}

public static class SchedulePolicyEvaluator
{
    public const int MaxWindows = 28;

    public static TimeZoneInfo ResolveTimeZone(string? timeZoneId)
    {
        if (string.IsNullOrWhiteSpace(timeZoneId))
            throw new ArgumentException("TimeZoneId is required.");
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
        {
            throw new ArgumentException($"Unknown or invalid time zone '{timeZoneId}'.");
        }
    }

    public static TimeZoneInfo ResolveTimeZoneOrLocal(string? timeZoneId)
    {
        if (string.IsNullOrWhiteSpace(timeZoneId))
            return TimeZoneInfo.Local;
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
        {
            return TimeZoneInfo.Local;
        }
    }

    public static TimeOnly ParseTimeOfDay(string? value, string fieldName)
    {
        if (value is null || value.Length != 5 ||
            !TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            throw new ArgumentException($"{fieldName} must be a valid 24-hour HH:mm time.");
        }
        return parsed;
    }

    public static void Validate(SchedulePolicyConfig config)
    {
        if (config is null)
            throw new ArgumentException("Schedule configuration is required.");
        ResolveTimeZone(config.TimeZoneId);
        if (config.RestrictedWindows is null)
            throw new ArgumentException("RestrictedWindows is required.");
        if (config.RestrictedWindows.Count > MaxWindows)
            throw new ArgumentException($"At most {MaxWindows} schedule windows are allowed.");

        foreach (var window in config.RestrictedWindows)
        {
            if (window is null)
                throw new ArgumentException("Schedule window cannot be null.");
            if (!Enum.IsDefined(window.Day))
                throw new ArgumentException("Schedule window has an invalid day of week.");
            var start = ParseTimeOfDay(window.StartTime, "StartTime");
            var end = ParseTimeOfDay(window.EndTime, "EndTime");
            if (start == end)
                throw new ArgumentException("Schedule window StartTime and EndTime cannot be equal.");
        }
    }

    public static RestrictionDecision Evaluate(SchedulePolicyConfig? config, DateTimeOffset utcNow)
    {
        if (config is null || !config.Enabled || config.RestrictedWindows is null || config.RestrictedWindows.Count == 0)
            return new(false, null, null);

        var tz = ResolveTimeZoneOrLocal(config.TimeZoneId);
        var parsedWindows = new List<(DayOfWeek Day, TimeOnly Start, TimeOnly End)>(config.RestrictedWindows.Count);
        foreach (var window in config.RestrictedWindows)
        {
            if (window is null || !Enum.IsDefined(window.Day)) continue;
            if (window.StartTime is null || window.StartTime.Length != 5 ||
                !TimeOnly.TryParseExact(window.StartTime, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start))
                continue;
            if (window.EndTime is null || window.EndTime.Length != 5 ||
                !TimeOnly.TryParseExact(window.EndTime, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end))
                continue;
            if (start == end) continue;
            parsedWindows.Add((window.Day, start, end));
        }

        if (parsedWindows.Count == 0)
            return new(false, null, null);

        if (IsFullWeekCovered(parsedWindows))
            return new(true, null, RestrictionKind.ScheduledRestriction);

        var localNow = TimeZoneInfo.ConvertTime(utcNow, tz);
        var baseDate = DateOnly.FromDateTime(localNow.DateTime);
        var intervals = new List<(DateTimeOffset StartUtc, DateTimeOffset EndUtc)>();

        // Span yesterday through +15 days (>2 full weeks) so overnight wraps and blocks spanning a
        // DST spring-forward gap always resolve to their exact finite end UTC instant.
        for (var dayOffset = -1; dayOffset <= 15; dayOffset++)
        {
            var date = baseDate.AddDays(dayOffset);
            var dow = date.DayOfWeek;
            foreach (var (day, start, end) in parsedWindows)
            {
                if (day != dow) continue;
                var localStart = date.ToDateTime(start);
                var localEnd = end > start ? date.ToDateTime(end) : date.AddDays(1).ToDateTime(end);
                var startUtc = LocalToUtc(localStart, tz, preferEarlier: true);
                var endUtc = LocalToUtc(localEnd, tz, preferEarlier: false);
                if (endUtc > startUtc)
                    intervals.Add((startUtc, endUtc));
            }
        }

        if (intervals.Count == 0)
            return new(false, null, null);

        intervals.Sort(static (a, b) =>
        {
            var cmp = a.StartUtc.CompareTo(b.StartUtc);
            return cmp != 0 ? cmp : a.EndUtc.CompareTo(b.EndUtc);
        });

        var merged = new List<(DateTimeOffset StartUtc, DateTimeOffset EndUtc)>(intervals.Count);
        var current = intervals[0];
        for (var i = 1; i < intervals.Count; i++)
        {
            var next = intervals[i];
            if (next.StartUtc <= current.EndUtc)
            {
                if (next.EndUtc > current.EndUtc)
                    current = (current.StartUtc, next.EndUtc);
            }
            else
            {
                merged.Add(current);
                current = next;
            }
        }
        merged.Add(current);

        foreach (var (startUtc, endUtc) in merged)
        {
            if (startUtc <= utcNow && utcNow < endUtc)
            {
                return new(true, endUtc, RestrictionKind.ScheduledRestriction);
            }
        }

        return new(false, null, null);
    }

    public static (DateTimeOffset? StartUtc, string? Label) GetNextRestrictedWindow(
        SchedulePolicyConfig? config,
        DateTimeOffset utcNow)
    {
        if (config is null || !config.Enabled || config.RestrictedWindows is null || config.RestrictedWindows.Count == 0)
            return (null, null);

        var parsedWindows = new List<(DayOfWeek Day, TimeOnly Start, TimeOnly End)>(config.RestrictedWindows.Count);
        foreach (var window in config.RestrictedWindows)
        {
            if (window is null || !Enum.IsDefined(window.Day)) continue;
            if (window.StartTime is null || window.StartTime.Length != 5 ||
                !TimeOnly.TryParseExact(window.StartTime, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start))
                continue;
            if (window.EndTime is null || window.EndTime.Length != 5 ||
                !TimeOnly.TryParseExact(window.EndTime, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end))
                continue;
            if (start == end) continue;
            parsedWindows.Add((window.Day, start, end));
        }

        if (parsedWindows.Count == 0)
            return (null, null);

        if (Evaluate(config, utcNow).Restricted)
            return (null, null);

        var tz = ResolveTimeZoneOrLocal(config.TimeZoneId);
        var localNow = TimeZoneInfo.ConvertTime(utcNow, tz);
        var today = DateOnly.FromDateTime(localNow.DateTime);

        DateTimeOffset? bestStartUtc = null;
        DateTimeOffset bestEndUtc = default;
        DateOnly bestDate = default;
        TimeOnly bestStart = default;
        TimeOnly bestEnd = default;

        for (var dayOffset = 0; dayOffset <= 7; dayOffset++)
        {
            var date = today.AddDays(dayOffset);
            var dow = date.DayOfWeek;
            foreach (var (day, start, end) in parsedWindows)
            {
                if (day != dow) continue;
                var localStart = date.ToDateTime(start);
                var localEnd = end > start ? date.ToDateTime(end) : date.AddDays(1).ToDateTime(end);
                var startUtc = LocalToUtc(localStart, tz, preferEarlier: true);
                var endUtc = LocalToUtc(localEnd, tz, preferEarlier: false);
                if (endUtc <= startUtc || startUtc <= utcNow)
                    continue;

                if (bestStartUtc is null ||
                    startUtc < bestStartUtc.Value ||
                    (startUtc == bestStartUtc.Value && endUtc > bestEndUtc))
                {
                    bestStartUtc = startUtc;
                    bestEndUtc = endUtc;
                    bestDate = date;
                    bestStart = start;
                    bestEnd = end;
                }
            }
        }

        if (bestStartUtc is null)
            return (null, null);

        var dayPrefix = bestDate == today
            ? "Today"
            : bestDate.ToString("ddd", CultureInfo.InvariantCulture);
        var label = $"{dayPrefix} {bestStart.ToString("HH:mm", CultureInfo.InvariantCulture)}\u2013{bestEnd.ToString("HH:mm", CultureInfo.InvariantCulture)}";
        return (bestStartUtc, label);
    }

    private static bool IsFullWeekCovered(List<(DayOfWeek Day, TimeOnly Start, TimeOnly End)> parsedWindows)
    {
        const int minutesPerDay = 1440;
        const int minutesPerWeek = 7 * minutesPerDay;
        Span<int> diff = stackalloc int[minutesPerWeek + 1];

        foreach (var (day, start, end) in parsedWindows)
        {
            var dayIndex = (int)day;
            var dayOffset = dayIndex * minutesPerDay;
            var startMin = start.Hour * 60 + start.Minute;
            var endMin = end.Hour * 60 + end.Minute;

            if (end > start)
            {
                diff[dayOffset + startMin]++;
                diff[dayOffset + endMin]--;
            }
            else
            {
                diff[dayOffset + startMin]++;
                diff[dayOffset + minutesPerDay]--;
                if (endMin > 0)
                {
                    var nextDayOffset = ((dayIndex + 1) % 7) * minutesPerDay;
                    diff[nextDayOffset]++;
                    diff[nextDayOffset + endMin]--;
                }
            }
        }

        var active = 0;
        for (var minute = 0; minute < minutesPerWeek; minute++)
        {
            active += diff[minute];
            if (active <= 0)
                return false;
        }

        return true;
    }

    public static DateTimeOffset GetNextLocalMidnightUtc(DateTimeOffset utcNow, TimeZoneInfo tz)
    {
        var localNow = TimeZoneInfo.ConvertTime(utcNow, tz);
        var nextMidnight = DateOnly.FromDateTime(localNow.DateTime).AddDays(1).ToDateTime(TimeOnly.MinValue);
        return LocalToUtc(nextMidnight, tz, preferEarlier: false);
    }

    public static DateTimeOffset LocalToUtc(DateTime localUnspecified, TimeZoneInfo tz, bool preferEarlier)
    {
        var local = DateTime.SpecifyKind(localUnspecified, DateTimeKind.Unspecified);
        if (tz.IsInvalidTime(local))
        {
            // Snap spring-forward gap times to the exact transition instant.
            var steps = 0;
            while (tz.IsInvalidTime(local) && steps < 180)
            {
                local = local.AddMinutes(1);
                steps++;
            }
            return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, tz), TimeSpan.Zero);
        }

        if (tz.IsAmbiguousTime(local))
        {
            var offsets = tz.GetAmbiguousTimeOffsets(local);
            // Larger UTC offset maps to the earlier UTC instant (e.g. -04:00 before -05:00).
            var chosen = preferEarlier ? offsets.Max() : offsets.Min();
            return new DateTimeOffset(local, chosen).ToUniversalTime();
        }

        var offset = tz.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }
}

public sealed class CompositeRestrictionPolicy : IRestrictionPolicy
{
    private readonly IRestrictionPolicy manualPolicy;
    private readonly Func<SchedulePolicyConfig> getSchedule;
    private readonly Func<DateTimeOffset, DailyQuotaSummary> getQuota;
    private readonly Func<string>? getQuotaTimeZoneId;

    public CompositeRestrictionPolicy(
        IRestrictionPolicy manualPolicy,
        Func<SchedulePolicyConfig> getSchedule,
        Func<DateTimeOffset, DailyQuotaSummary> getQuota,
        Func<string>? getQuotaTimeZoneId = null)
    {
        this.manualPolicy = manualPolicy ?? throw new ArgumentNullException(nameof(manualPolicy));
        this.getSchedule = getSchedule ?? throw new ArgumentNullException(nameof(getSchedule));
        this.getQuota = getQuota ?? throw new ArgumentNullException(nameof(getQuota));
        this.getQuotaTimeZoneId = getQuotaTimeZoneId;
    }

    public RestrictionDecision Evaluate(LockState manualState, DateTimeOffset utcNow) =>
        EvaluateAll(manualState, utcNow).Effective;

    public (RestrictionDecision Effective, IReadOnlyList<RestrictionKind> ActiveSources) EvaluateAll(
        LockState manualState, DateTimeOffset utcNow)
    {
        var active = new List<(RestrictionKind Kind, DateTimeOffset? UntilUtc)>(3);

        var manual = manualPolicy.Evaluate(manualState, utcNow);
        if (manual.Restricted)
            active.Add((manual.Source ?? RestrictionKind.ManualLock, manual.UntilUtc));

        var schedule = SchedulePolicyEvaluator.Evaluate(getSchedule(), utcNow);
        if (schedule.Restricted)
            active.Add((RestrictionKind.ScheduledRestriction, schedule.UntilUtc));

        var quota = getQuota(utcNow);
        if (quota.Enabled && quota.QuotaExhausted)
        {
            var quotaTz = SchedulePolicyEvaluator.ResolveTimeZoneOrLocal(getQuotaTimeZoneId?.Invoke());
            var nextMidnightUtc = SchedulePolicyEvaluator.GetNextLocalMidnightUtc(utcNow, quotaTz);
            active.Add((RestrictionKind.DailyAllowance, nextMidnightUtc));
        }

        if (active.Count == 0)
            return (new RestrictionDecision(false, null, null), []);

        var sources = new RestrictionKind[active.Count];
        for (var i = 0; i < active.Count; i++)
            sources[i] = active[i].Kind;

        foreach (var item in active)
        {
            if (item.UntilUtc is null)
                return (new RestrictionDecision(true, null, item.Kind), sources);
        }

        var governing = active[0];
        for (var i = 1; i < active.Count; i++)
        {
            if (active[i].UntilUtc > governing.UntilUtc)
                governing = active[i];
        }

        return (new RestrictionDecision(true, governing.UntilUtc, governing.Kind), sources);
    }
}
