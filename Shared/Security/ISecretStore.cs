using System.Security.Cryptography;
using System.Text;

namespace FocusLock.Security;

public interface ISecretStore
{
    // Returns a fresh caller-owned buffer; caller must zero it after use.
    Task<byte[]> ReadAsync(CancellationToken cancellationToken = default);
}

public sealed class SecretUnavailableException() : Exception("The protected FocusLock secret is missing or unreadable. Run the secret setup script under this Windows identity.");

public sealed class DpapiSecretStore(string path, DataProtectionScope scope = DataProtectionScope.CurrentUser) : ISecretStore
{
    public static byte[] Entropy => Encoding.UTF8.GetBytes("FocusLock.SharedSecret.v1");

    public async Task<byte[]> ReadAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (!OperatingSystem.IsWindows()) throw new SecretUnavailableException();
            if (string.IsNullOrWhiteSpace(path)) throw new SecretUnavailableException();
            var expanded = Environment.ExpandEnvironmentVariables(path);
            if (!Path.IsPathFullyQualified(expanded)) throw new SecretUnavailableException();
            await using var stream = File.OpenRead(expanded);
            if (stream.Length is < 1 or > 16384) throw new SecretUnavailableException();
            var protectedBytes = new byte[checked((int)stream.Length)];
            await stream.ReadExactlyAsync(protectedBytes, cancellationToken);
            var key = ProtectedData.Unprotect(protectedBytes, Entropy, scope);
            if (key.Length == 32) return key;
            CryptographicOperations.ZeroMemory(key);
            throw new SecretUnavailableException();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException or NotSupportedException)
        {
            // Never include cryptographic material or provider diagnostics in client-visible errors.
            throw new SecretUnavailableException();
        }
    }
}

public sealed class CachingSecretStore : ISecretStore, IDisposable
{
    private static readonly byte[] CacheEntropy = Encoding.UTF8.GetBytes("FocusLock.SecretCache.v1");

    private readonly ISecretStore inner;
    private readonly string? expandedWatchedPath;
    private readonly TimeSpan ttl;
    private readonly Func<DateTimeOffset> utcNow;
    private readonly SemaphoreSlim gate = new(1, 1);

    private byte[]? cachedBytes;
    private bool cachedProtected;
    private DateTimeOffset cachedAtUtc;
    private FileStamp cachedStamp;
    private long cachedGeneration;
    private long generation;
    private int disposed;

    public CachingSecretStore(ISecretStore inner, string? watchedFilePath = null, TimeSpan? ttl = null, Func<DateTimeOffset>? utcNow = null)
    {
        this.inner = inner ?? throw new ArgumentNullException(nameof(inner));
        this.ttl = ttl ?? TimeSpan.FromSeconds(30);
        if (this.ttl <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(ttl), "Cache TTL must be positive.");
        this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        expandedWatchedPath = string.IsNullOrWhiteSpace(watchedFilePath)
            ? null
            : Environment.ExpandEnvironmentVariables(watchedFilePath);
    }

    public async Task<byte[]> ReadAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        await gate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            var now = utcNow();
            var currentGeneration = Volatile.Read(ref generation);
            var currentStamp = GetFileStamp();

            if (cachedBytes is not null &&
                cachedGeneration == currentGeneration &&
                (now - cachedAtUtc) < ttl &&
                (expandedWatchedPath is null || currentStamp == cachedStamp))
            {
                return UnpackCachedCopy();
            }

            ClearCacheUnlocked();
            var fresh = await inner.ReadAsync(cancellationToken);
            if (Volatile.Read(ref generation) == currentGeneration && Volatile.Read(ref disposed) == 0)
            {
                StoreCacheUnlocked(fresh, now, GetFileStamp(), currentGeneration);
            }
            return fresh;
        }
        finally
        {
            gate.Release();
        }
    }

    public void Invalidate()
    {
        Interlocked.Increment(ref generation);
        if (Volatile.Read(ref disposed) != 0) return;
        try
        {
            if (gate.Wait(0))
            {
                try
                {
                    if (Volatile.Read(ref disposed) == 0) ClearCacheUnlocked();
                }
                finally
                {
                    gate.Release();
                }
            }
        }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        gate.Wait();
        try
        {
            ClearCacheUnlocked();
        }
        finally
        {
            gate.Release();
            gate.Dispose();
        }
    }

    private byte[] UnpackCachedCopy()
    {
        if (cachedBytes is null) throw new SecretUnavailableException();
        if (cachedProtected && OperatingSystem.IsWindows())
        {
            try
            {
                return ProtectedData.Unprotect(cachedBytes, CacheEntropy, DataProtectionScope.CurrentUser);
            }
            catch (CryptographicException)
            {
                ClearCacheUnlocked();
                throw new SecretUnavailableException();
            }
        }
        return cachedBytes.ToArray();
    }

    private void StoreCacheUnlocked(byte[] rawKey, DateTimeOffset now, FileStamp stamp, long gen)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                cachedBytes = ProtectedData.Protect(rawKey, CacheEntropy, DataProtectionScope.CurrentUser);
                cachedProtected = true;
            }
            catch (CryptographicException)
            {
                cachedBytes = rawKey.ToArray();
                cachedProtected = false;
            }
        }
        else
        {
            cachedBytes = rawKey.ToArray();
            cachedProtected = false;
        }

        cachedAtUtc = now;
        cachedStamp = stamp;
        cachedGeneration = gen;
    }

    private void ClearCacheUnlocked()
    {
        if (cachedBytes is not null)
        {
            CryptographicOperations.ZeroMemory(cachedBytes);
            cachedBytes = null;
        }
        cachedProtected = false;
        cachedAtUtc = default;
        cachedStamp = default;
    }

    private FileStamp GetFileStamp()
    {
        if (expandedWatchedPath is null) return default;
        try
        {
            var info = new FileInfo(expandedWatchedPath);
            return info.Exists ? new FileStamp(true, info.LastWriteTimeUtc.Ticks, info.Length) : default;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return default;
        }
    }

    private readonly record struct FileStamp(bool Exists, long LastWriteUtcTicks, long Length);
}
