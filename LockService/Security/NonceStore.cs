using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace LockService.Security;

public enum NonceResult { Accepted, Replay, Full, Unavailable }
public interface INonceStore
{
    Task<NonceResult> TryAcceptAsync(string nonce, long expiresAtUnixSeconds, CancellationToken ct, bool durable = true);
    Task ExpireAsync(CancellationToken ct);
}

// Persist accepted nonce digests before dispatching a command, including across service restarts.
public sealed class NonceStore(IClock clock, string? cachePath = null, int capacity = 4096, ILogger<NonceStore>? logger = null) : INonceStore
{
    private readonly ILogger<NonceStore> logger = logger ?? NullLogger<NonceStore>.Instance;
    private readonly SemaphoreSlim gate = new(1, 1);
    private Dictionary<string, long> entries = new(StringComparer.Ordinal);
    private bool loaded;
    private bool corruptOnLoad;
    private bool dirty;

    public async Task<NonceResult> TryAcceptAsync(string nonce, long expiresAtUnixSeconds, CancellationToken ct, bool durable = true)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (!await EnsureLoadedAsync()) return NonceResult.Unavailable;
            var pruned = Prune();
            var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(nonce)));
            if (entries.ContainsKey(digest)) return NonceResult.Replay;
            if (entries.Count >= capacity) return NonceResult.Full;
            entries.Add(digest, expiresAtUnixSeconds);
            if (durable)
            {
                if (!await PersistAsync())
                {
                    entries.Remove(digest);
                    if (pruned) dirty = true;
                    return NonceResult.Unavailable;
                }
                dirty = false;
            }
            else
            {
                dirty = true;
            }
            return NonceResult.Accepted;
        }
        finally { gate.Release(); }
    }

    public async Task ExpireAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (!await EnsureLoadedAsync()) return;
            var pruned = Prune();
            if ((pruned || dirty) && await PersistAsync())
                dirty = false;
        }
        finally { gate.Release(); }
    }

    private bool Prune()
    {
        var now = clock.UtcNow.ToUnixTimeSeconds();
        var expired = entries.Where(p => p.Value <= now).Select(p => p.Key).ToArray();
        foreach (var key in expired) entries.Remove(key);
        return expired.Length > 0;
    }

    private async Task<bool> EnsureLoadedAsync()
    {
        if (loaded) return !corruptOnLoad;
        if (cachePath is null)
        {
            loaded = true;
            return true;
        }
        try
        {
            await using var file = File.OpenRead(cachePath);
            if (file.Length > 1024 * 1024) throw new JsonException("Nonce cache file exceeds maximum allowed size.");
            var saved = await JsonSerializer.DeserializeAsync<Dictionary<string, long>>(file, cancellationToken: CancellationToken.None);
            if (saved is null || saved.Count > capacity || saved.Any(p => p.Key.Length != 64 ||
                p.Key.Any(c => !char.IsAsciiHexDigitLower(c)) || p.Value < 0)) throw new JsonException("Nonce cache contains invalid entries.");
            entries = saved;
            loaded = true;
            return true;
        }
        catch (FileNotFoundException)
        {
            loaded = true;
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            loaded = true;
            return true;
        }
        catch (JsonException exception)
        {
            loaded = true;
            corruptOnLoad = true;
            logger.LogError(exception, "Nonce cache at {Path} is corrupt; failing closed", cachePath);
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogError(exception, "Transient error loading nonce cache at {Path}", cachePath);
            return false;
        }
    }

    private async Task<bool> PersistAsync()
    {
        if (cachePath is null) return true;
        var temp = $"{cachePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            var directory = Path.GetDirectoryName(cachePath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(file, entries, cancellationToken: CancellationToken.None);
                await file.FlushAsync(CancellationToken.None);
                file.Flush(true);
            }

            int[] retryDelaysMs = [25, 50, 100];
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temp, cachePath, overwrite: true);
                    return true;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && attempt < retryDelaysMs.Length)
                {
                    logger.LogWarning(exception, "Transient error replacing nonce cache at {Path} (attempt {Attempt}/{MaxAttempts})",
                        cachePath, attempt + 1, retryDelaysMs.Length + 1);
                    await Task.Delay(retryDelaysMs[attempt], CancellationToken.None);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogError(exception, "Failed to persist nonce cache at {Path}", cachePath);
            return false;
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "Failed to remove temporary nonce cache file {TempPath}", temp);
            }
        }
    }
}

public sealed class NonceCleanupWorker(INonceStore nonces, ILogger<NonceCleanupWorker>? logger = null) : BackgroundService
{
    private readonly ILogger<NonceCleanupWorker> logger = logger ?? NullLogger<NonceCleanupWorker>.Instance;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await nonces.ExpireAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    logger.LogError(exception, "Unexpected error during nonce cleanup tick");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            try
            {
                await nonces.ExpireAsync(CancellationToken.None);
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Failed to flush nonce cache during shutdown");
            }
        }
    }
}
