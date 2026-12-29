using System.Security.Cryptography;
using System.Text.Json;
using FocusLock.Security;
using LockService;
using LockService.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LockService.Tests;

public sealed class SecretAndAuditTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "FocusLockSecurityTests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task MissingSecretFailsClosed()
    {
        await Assert.ThrowsAsync<SecretUnavailableException>(() => new DpapiSecretStore(Path.Combine(directory, "missing.secret.dpapi")).ReadAsync());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("relative/path.secret.dpapi")]
    [InlineData("C:\\bad\0path\\secret.dpapi")]
    [InlineData("C:\\invalid:colon:path\\secret.dpapi")]
    public async Task InvalidOrEmptySecretPathThrowsSecretUnavailable(string path)
    {
        await Assert.ThrowsAsync<SecretUnavailableException>(() => new DpapiSecretStore(path).ReadAsync());
    }

    [Fact]
    public async Task CachingSecretStoreCachesReloadsOnFileChangeInvalidateTtlAndZeroesOnDispose()
    {
        Directory.CreateDirectory(directory);
        var watchedFile = Path.Combine(directory, "watched.secret.dpapi");
        await File.WriteAllBytesAsync(watchedFile, [1, 2, 3, 4]);

        var clock = new SecurityTestClock();
        var inner = new CountingSecretStore(RandomNumberGenerator.GetBytes(32));
        var store = new CachingSecretStore(inner, watchedFilePath: watchedFile, ttl: TimeSpan.FromSeconds(30), utcNow: () => clock.UtcNow);

        var first = await store.ReadAsync();
        Assert.Equal(1, inner.ReadCount);
        Assert.Equal(inner.CurrentKey, first);

        // Zeroing the caller's copy must not corrupt the cached secret.
        CryptographicOperations.ZeroMemory(first);
        var second = await store.ReadAsync();
        Assert.Equal(1, inner.ReadCount);
        Assert.Equal(inner.CurrentKey, second);
        CryptographicOperations.ZeroMemory(second);

        // Changing the watched file invalidates the cache on next read.
        var key2 = RandomNumberGenerator.GetBytes(32);
        inner.CurrentKey = key2;
        await File.WriteAllBytesAsync(watchedFile, [5, 6, 7, 8, 9]);
        File.SetLastWriteTimeUtc(watchedFile, DateTime.UtcNow.AddSeconds(5));
        var third = await store.ReadAsync();
        Assert.Equal(2, inner.ReadCount);
        Assert.Equal(key2, third);
        CryptographicOperations.ZeroMemory(third);

        // Explicit Invalidate() forces reload even without file change.
        var key3 = RandomNumberGenerator.GetBytes(32);
        inner.CurrentKey = key3;
        store.Invalidate();
        var fourth = await store.ReadAsync();
        Assert.Equal(3, inner.ReadCount);
        Assert.Equal(key3, fourth);
        CryptographicOperations.ZeroMemory(fourth);

        // TTL expiry forces reload.
        var key4 = RandomNumberGenerator.GetBytes(32);
        inner.CurrentKey = key4;
        clock.UtcNow += TimeSpan.FromSeconds(31);
        var fifth = await store.ReadAsync();
        Assert.Equal(4, inner.ReadCount);
        Assert.Equal(key4, fifth);
        CryptographicOperations.ZeroMemory(fifth);

        // Dispose zeroes internal cache and rejects further reads.
        store.Dispose();
        store.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => store.ReadAsync());
    }

    [Fact]
    public void AuditFloodThrottlingLimitsAuthRejectionsAndPreservesStateEvents()
    {
        var clock = new SecurityTestClock();
        var log = new FileSecurityAudit(clock, new ServiceSettings { StateDirectory = directory }, NullLogger<FileSecurityAudit>.Instance);

        for (var i = 0; i < 500; i++)
        {
            log.Record(SecurityEvent.AuthenticationRejected, "Signature");
        }
        log.Record(SecurityEvent.LockAccepted);
        log.Record(SecurityEvent.AccountDisabled);

        var auditPath = Path.Combine(directory, "audit", "security-audit.jsonl");
        var stateAuditPath = Path.Combine(directory, "audit", "state-audit.jsonl");

        var securityLines = File.ReadAllLines(auditPath);
        Assert.True(securityLines.Length < 50, $"Expected throttled audit log (<50 lines), got {securityLines.Length}.");
        Assert.Contains(securityLines, line => line.Contains("Throttled:480", StringComparison.Ordinal));
        Assert.Contains(securityLines, line => line.Contains("\"LockAccepted\"", StringComparison.Ordinal));
        Assert.Contains(securityLines, line => line.Contains("\"AccountDisabled\"", StringComparison.Ordinal));

        var stateLines = File.ReadAllLines(stateAuditPath);
        Assert.Equal(2, stateLines.Length);
        Assert.Contains("\"LockAccepted\"", stateLines[0]);
        Assert.Contains("\"AccountDisabled\"", stateLines[1]);
    }

    private sealed class CountingSecretStore(byte[] initialKey) : ISecretStore
    {
        public byte[] CurrentKey { get; set; } = initialKey;
        public int ReadCount { get; private set; }
        public Task<byte[]> ReadAsync(CancellationToken cancellationToken = default)
        {
            ReadCount++;
            return Task.FromResult(CurrentKey.ToArray());
        }
    }

    [Fact]
    public async Task DpapiRoundTripAndCorruptBlobHandling()
    {
        if (!OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "test.secret.dpapi");
        var key = RandomNumberGenerator.GetBytes(32);
        var protectedBytes = ProtectedData.Protect(key, DpapiSecretStore.Entropy, DataProtectionScope.CurrentUser);
        await File.WriteAllBytesAsync(path, protectedBytes);
        var loaded = await new DpapiSecretStore(path).ReadAsync();
        Assert.Equal(key, loaded);
        Assert.NotEqual(key, protectedBytes);
        CryptographicOperations.ZeroMemory(key);
        CryptographicOperations.ZeroMemory(loaded);
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        await Assert.ThrowsAsync<SecretUnavailableException>(() => new DpapiSecretStore(path).ReadAsync());
    }

    [Fact]
    public void AuditIsStructuredUsesInjectedClockAndContainsOnlyApprovedFields()
    {
        var clock = new SecurityTestClock();
        var log = new FileSecurityAudit(clock, new ServiceSettings { StateDirectory = directory }, NullLogger<FileSecurityAudit>.Instance);
        log.Record(SecurityEvent.AuthenticationRejected, "Signature");
        log.Record(SecurityEvent.ReplayRejected);
        var lines = File.ReadAllLines(Path.Combine(directory, "audit", "security-audit.jsonl"));
        Assert.Equal(2, lines.Length);
        using var entry = JsonDocument.Parse(lines[0]);
        Assert.Equal(clock.UtcNow, entry.RootElement.GetProperty("timestampUtc").GetDateTimeOffset());
        Assert.Equal("AuthenticationRejected", entry.RootElement.GetProperty("event").GetString());
        Assert.Equal(new[] { "timestampUtc", "event", "reasonCode" }, entry.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.DoesNotContain("X-FocusLock", string.Join("", lines));
    }

    [Fact]
    public void AuditRotatesAndKeepsOnePreviousFile()
    {
        var folder = Path.Combine(directory, "audit");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "security-audit.jsonl");
        File.WriteAllBytes(path, new byte[5 * 1024 * 1024]);
        var log = new FileSecurityAudit(new SecurityTestClock(), new ServiceSettings { StateDirectory = directory }, NullLogger<FileSecurityAudit>.Instance);
        log.Record(SecurityEvent.UnlockAccepted);
        Assert.True(File.Exists(Path.Combine(folder, "security-audit.previous.jsonl")));
        Assert.Single(File.ReadAllLines(path));
    }

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }
}
