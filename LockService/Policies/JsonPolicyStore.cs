using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Shared;

namespace LockService.Policies;

public sealed record StoredDailyUsage(int UsedSeconds, int BonusMinutes);

public sealed record PolicyDocument(
    int SchemaVersion,
    SchedulePolicyConfig Schedule,
    DailyQuotaConfig DailyQuota,
    Dictionary<string, StoredDailyUsage> DailyUsage)
{
    public int SelfLockCount { get; set; }
    public int TotalSelfLockMinutes { get; set; }

    public static PolicyDocument Default => new(
        1,
        SchedulePolicyConfig.Default,
        DailyQuotaConfig.Default,
        new Dictionary<string, StoredDailyUsage>(StringComparer.Ordinal));
}

public interface IPolicyStore
{
    Task<PolicyDocument> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(PolicyDocument document, CancellationToken cancellationToken = default);
}

public sealed class InMemoryPolicyStore : IPolicyStore
{
    private readonly object gate = new();
    private PolicyDocument current = PolicyDocument.Default;

    public Task<PolicyDocument> LoadAsync(CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            return Task.FromResult(Clone(current));
        }
    }

    public Task SaveAsync(PolicyDocument document, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            current = Clone(document);
            return Task.CompletedTask;
        }
    }

    private static PolicyDocument Clone(PolicyDocument doc) => new(
        doc.SchemaVersion,
        doc.Schedule with { RestrictedWindows = [.. doc.Schedule.RestrictedWindows] },
        doc.DailyQuota,
        new Dictionary<string, StoredDailyUsage>(doc.DailyUsage, StringComparer.Ordinal))
    {
        SelfLockCount = Math.Max(0, doc.SelfLockCount),
        TotalSelfLockMinutes = Math.Max(0, doc.TotalSelfLockMinutes)
    };
}

public sealed class JsonPolicyStore(ServiceSettings settings, ILogger<JsonPolicyStore>? logger = null) : IPolicyStore
{
    public const long MaxPolicyFileBytes = 65536;
    public const int MaxRetainedDays = 30;
    private static readonly int[] MoveRetryDelaysMs = [25, 50, 100];
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly ILogger<JsonPolicyStore> logger = logger ?? NullLogger<JsonPolicyStore>.Instance;
    private readonly string path = Path.Combine(settings.StateDirectory, "policies.json");

    public async Task<PolicyDocument> LoadAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await using var stream = File.OpenRead(path);
            if (stream.Length > MaxPolicyFileBytes)
                throw new JsonException($"Policy file exceeds maximum allowed size of {MaxPolicyFileBytes} bytes.");
            var loaded = await JsonSerializer.DeserializeAsync<PolicyDocument>(stream, JsonOptions, cancellationToken);
            if (loaded is null)
                throw new JsonException("Policy document is null.");

            var schedule = loaded.Schedule ?? SchedulePolicyConfig.Default;
            if (schedule.RestrictedWindows is null)
                schedule = schedule with { RestrictedWindows = [] };
            var quota = loaded.DailyQuota ?? DailyQuotaConfig.Default;
            var usage = SanitizeUsage(loaded.DailyUsage);

            return new PolicyDocument(1, schedule, quota, usage)
            {
                SelfLockCount = Math.Max(0, loaded.SelfLockCount),
                TotalSelfLockMinutes = Math.Max(0, loaded.TotalSelfLockMinutes)
            };
        }
        catch (FileNotFoundException) { return PolicyDocument.Default; }
        catch (DirectoryNotFoundException) { return PolicyDocument.Default; }
        catch (JsonException exception)
        {
            logger.LogError(exception, "Corrupt policy file at {Path}; falling back to default disabled policies", path);
            return PolicyDocument.Default;
        }
    }

    public async Task SaveAsync(PolicyDocument document, CancellationToken cancellationToken = default)
    {
        var pruned = new PolicyDocument(
            1,
            document.Schedule ?? SchedulePolicyConfig.Default,
            document.DailyQuota ?? DailyQuotaConfig.Default,
            SanitizeUsage(document.DailyUsage))
        {
            SelfLockCount = Math.Max(0, document.SelfLockCount),
            TotalSelfLockMinutes = Math.Max(0, document.TotalSelfLockMinutes)
        };

        var bytes = JsonSerializer.SerializeToUtf8Bytes(pruned, JsonOptions);
        if (bytes.Length > MaxPolicyFileBytes)
            throw new IOException($"Policy document exceeds maximum allowed size of {MaxPolicyFileBytes} bytes.");

        Directory.CreateDirectory(settings.StateDirectory);
        var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(bytes, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temporaryPath, path, overwrite: true);
                    break;
                }
                catch (Exception exception) when (attempt < MoveRetryDelaysMs.Length &&
                    exception is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(exception, "Transient error replacing {Path} (attempt {Attempt}/{Max}); retrying",
                        path, attempt + 1, MoveRetryDelaysMs.Length + 1);
                    await Task.Delay(MoveRetryDelaysMs[attempt], cancellationToken);
                }
            }
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                try { File.Delete(temporaryPath); }
                catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(cleanupError, "Unable to delete temporary policy file {Path}", temporaryPath);
                }
            }
        }
    }

    internal static Dictionary<string, StoredDailyUsage> SanitizeUsage(Dictionary<string, StoredDailyUsage>? source)
    {
        var result = new Dictionary<string, StoredDailyUsage>(StringComparer.Ordinal);
        if (source is null || source.Count == 0)
            return result;

        var valid = new List<(DateOnly Date, string Key, StoredDailyUsage Value)>(source.Count);
        foreach (var (key, value) in source)
        {
            if (value is null) continue;
            if (!DateOnly.TryParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                continue;
            var normalizedKey = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            valid.Add((date, normalizedKey, new StoredDailyUsage(Math.Max(0, value.UsedSeconds), Math.Max(0, value.BonusMinutes))));
        }

        valid.Sort(static (a, b) => b.Date.CompareTo(a.Date));
        foreach (var (_, key, value) in valid.Take(MaxRetainedDays))
            result[key] = value;

        return result;
    }
}
