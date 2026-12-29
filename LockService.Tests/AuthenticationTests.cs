using System.Security.Cryptography;
using System.Text;
using FocusLock.Security;
using LockService;
using LockService.Security;
using Xunit;

namespace LockService.Tests;

public sealed class AuthenticationTests
{
    [Fact]
    public async Task ValidRequestSucceedsOnceAndReplayFails()
    {
        var f = new AuthFixture();
        Assert.Equal(AuthenticationFailure.None, await f.Check());
        Assert.Equal(AuthenticationFailure.Replay, await f.Check());
    }

    [Theory]
    [InlineData("secret")]
    [InlineData("invalidKeyLength")]
    [InlineData("signature")]
    [InlineData("missingSignature")]
    [InlineData("missingTimestamp")]
    [InlineData("missingNonce")]
    [InlineData("past")]
    [InlineData("future")]
    [InlineData("body")]
    [InlineData("duration")]
    [InlineData("path")]
    [InlineData("method")]
    [InlineData("malformedSignature")]
    [InlineData("malformedNonce")]
    [InlineData("oversizedBody")]
    public async Task TamperingAndInvalidHeadersAreRejected(string variant)
    {
        var f = new AuthFixture();
        var method = "POST";
        var path = "/api/lock";
        var body = f.Body;
        string? timestamp = f.Timestamp;
        string? nonce = f.Nonce;
        string? signature = f.Signature;
        switch (variant)
        {
            case "secret": f.Secrets.Key = RandomNumberGenerator.GetBytes(32); break;
            case "invalidKeyLength": f.Secrets.Key = new byte[16]; break;
            case "signature": signature = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)); break;
            case "missingSignature": signature = null; break;
            case "missingTimestamp": timestamp = null; break;
            case "missingNonce": nonce = null; break;
            case "past": timestamp = RequestSigning.Timestamp(f.Clock.UtcNow.AddSeconds(-61)); signature = f.Sign(timestamp); break;
            case "future": timestamp = RequestSigning.Timestamp(f.Clock.UtcNow.AddSeconds(61)); signature = f.Sign(timestamp); break;
            case "body": body = Encoding.UTF8.GetBytes("{ \"durationMinutes\":30 }"); break;
            case "duration": body = Encoding.UTF8.GetBytes("{\"durationMinutes\":720}"); break;
            case "path": path = "/api/unlock"; break;
            case "method": method = "GET"; break;
            case "malformedSignature": signature = new string('?',44); break;
            case "malformedNonce": nonce = new string('z',64); break;
            case "oversizedBody": body = new byte[4097]; break;
        }
        Assert.NotEqual(AuthenticationFailure.None,
            await f.Auth.AuthenticateAsync(method, path, body, timestamp, nonce, signature, default));
    }

    [Theory]
    [InlineData(-60)]
    [InlineData(60)]
    public async Task ClockSkewBoundaryIsAccepted(int offset)
    {
        var f = new AuthFixture();
        var timestamp = RequestSigning.Timestamp(f.Clock.UtcNow.AddSeconds(offset));
        Assert.Equal(AuthenticationFailure.None, await f.Auth.AuthenticateAsync("POST", "/api/lock", f.Body, timestamp, f.Nonce, f.Sign(timestamp), default));
    }

    [Fact]
    public async Task FutureTimestampNonceIsRetainedForTheWholeAcceptanceWindow()
    {
        var f = new AuthFixture();
        var timestamp = RequestSigning.Timestamp(f.Clock.UtcNow.AddSeconds(60));
        var signature = f.Sign(timestamp);
        Assert.Equal(AuthenticationFailure.None, await f.Auth.AuthenticateAsync("POST", "/api/lock", f.Body, timestamp, f.Nonce, signature, default));
        f.Clock.UtcNow += TimeSpan.FromSeconds(61);
        await f.Nonces.ExpireAsync(default);
        Assert.Equal(AuthenticationFailure.Replay, await f.Auth.AuthenticateAsync("POST", "/api/lock", f.Body, timestamp, f.Nonce, signature, default));
    }

    [Fact]
    public async Task InvalidSignatureDoesNotConsumeNonce()
    {
        var f = new AuthFixture();
        Assert.Equal(AuthenticationFailure.Signature, await f.Auth.AuthenticateAsync("POST", "/api/lock", f.Body,
            f.Timestamp, f.Nonce, Convert.ToBase64String(new byte[32]), default));
        Assert.Equal(AuthenticationFailure.None, await f.Check());
    }

    [Fact]
    public async Task ConcurrentReplayHasExactlyOneWinner()
    {
        var f = new AuthFixture();
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(f.Check)));
        Assert.Equal(1, results.Count(r => r == AuthenticationFailure.None));
        Assert.Equal(19, results.Count(r => r == AuthenticationFailure.Replay));
    }

    [Fact]
    public async Task CapacityIsBoundedAndExpiredEntriesAreRemoved()
    {
        var clock = new SecurityTestClock();
        var store = new NonceStore(clock, capacity: 2);
        var until = clock.UtcNow.ToUnixTimeSeconds() + 121;
        Assert.Equal(NonceResult.Accepted, await store.TryAcceptAsync("a", until, default));
        Assert.Equal(NonceResult.Accepted, await store.TryAcceptAsync("b", until, default));
        Assert.Equal(NonceResult.Full, await store.TryAcceptAsync("c", until, default));
        // Capacity pressure must not evict a live nonce and permit a replay.
        Assert.Equal(NonceResult.Replay, await store.TryAcceptAsync("a", until, default));
        clock.UtcNow += TimeSpan.FromSeconds(121);
        await store.ExpireAsync(default);
        Assert.Equal(NonceResult.Accepted, await store.TryAcceptAsync("c", until + 121, default));
    }

    [Fact]
    public async Task NonceAcceptanceSurvivesRestartAndCorruptionFailsClosed()
    {
        var path = Path.Combine(Path.GetTempPath(), "FocusLockNonceTests", Guid.NewGuid().ToString("N"), "nonce-cache.json");
        try
        {
            var clock = new SecurityTestClock();
            var nonce = RequestSigning.NewNonce();
            var until = clock.UtcNow.ToUnixTimeSeconds() + 121;
            Assert.Equal(NonceResult.Accepted, await new NonceStore(clock, path).TryAcceptAsync(nonce, until, default));
            Assert.Equal(NonceResult.Replay, await new NonceStore(clock, path).TryAcceptAsync(nonce, until, default));
            Assert.DoesNotContain(nonce, await File.ReadAllTextAsync(path));
            await File.WriteAllTextAsync(path, "corrupt");
            Assert.Equal(NonceResult.Unavailable, await new NonceStore(clock, path).TryAcceptAsync("new", until, default));
        }
        finally { if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }

    [Fact]
    public void CanonicalEncodingUsesUtf8LfAndNoTrailingNewline()
    {
        var canonical = Encoding.UTF8.GetString(RequestSigning.CanonicalBytes("get", "/api/status", "1700000000", new string('a',64), []));
        Assert.Equal("FocusLock-HMAC-SHA256-v1\nGET\n/api/status\n1700000000\n" + new string('a',64) +
            "\ne3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", canonical);
    }

    [Fact]
    public void CanonicalResponseEncodingUsesUtf8LfAndNoTrailingNewline()
    {
        var nonce = new string('b', 64);
        var canonical = Encoding.UTF8.GetString(RequestSigning.CanonicalResponseBytes(200, nonce, []));
        Assert.Equal("FocusLock-HMAC-SHA256-Response-v1\n200\n" + nonce +
            "\ne3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", canonical);
    }

    [Fact]
    public async Task NonceStoreCancelledTokenDoesNotBrickSubsequentRequests()
    {
        var path = Path.Combine(Path.GetTempPath(), "FocusLockNonceTests", Guid.NewGuid().ToString("N"), "nonce-cache.json");
        try
        {
            var clock = new SecurityTestClock();
            var store = new NonceStore(clock, path);
            var until = clock.UtcNow.ToUnixTimeSeconds() + 121;
            var nonce1 = RequestSigning.NewNonce();
            var nonce2 = RequestSigning.NewNonce();

            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.TryAcceptAsync(nonce1, until, cts.Token));

            Assert.Equal(NonceResult.Accepted, await store.TryAcceptAsync(nonce1, until, default));
            Assert.Equal(NonceResult.Replay, await store.TryAcceptAsync(nonce1, until, default));
            Assert.Equal(NonceResult.Accepted, await store.TryAcceptAsync(nonce2, until, default, durable: false));
            Assert.Equal(NonceResult.Replay, await store.TryAcceptAsync(nonce2, until, default, durable: false));

            // ExpireAsync flushes dirty non-durable GET nonces so they survive restart too.
            await store.ExpireAsync(default);
            Assert.Equal(NonceResult.Replay, await new NonceStore(clock, path).TryAcceptAsync(nonce2, until, default));
        }
        finally { if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }

    [Fact]
    public async Task NonceStoreTransientWriteFailureRollsBackAndRecovers()
    {
        var path = Path.Combine(Path.GetTempPath(), "FocusLockNonceTests", Guid.NewGuid().ToString("N"), "nonce-cache.json");
        try
        {
            var clock = new SecurityTestClock();
            var store = new NonceStore(clock, path);
            var until = clock.UtcNow.ToUnixTimeSeconds() + 121;
            var initialNonce = RequestSigning.NewNonce();
            var retryNonce = RequestSigning.NewNonce();

            Assert.Equal(NonceResult.Accepted, await store.TryAcceptAsync(initialNonce, until, default));

            // Hold an exclusive lock on the cache file so File.Move fails transiently on Windows.
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Equal(NonceResult.Unavailable, await store.TryAcceptAsync(retryNonce, until, default));
            }

            // Once the disk is writable again, the store recovers and the rolled-back nonce is accepted.
            Assert.Equal(NonceResult.Accepted, await store.TryAcceptAsync(retryNonce, until, default));
            Assert.Equal(NonceResult.Replay, await store.TryAcceptAsync(retryNonce, until, default));
            Assert.Equal(NonceResult.Replay, await new NonceStore(clock, path).TryAcceptAsync(retryNonce, until, default));
        }
        finally { if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }

    [Fact]
    public async Task RequestAuthenticatorReloadsCachedSecretImmediatelyOnKeyRotation()
    {
        var clock = new SecurityTestClock();
        var inner = new TestSecretStore();
        using var cached = new CachingSecretStore(inner, ttl: TimeSpan.FromMinutes(5), utcNow: () => clock.UtcNow);
        var nonces = new NonceStore(clock);
        var auth = new RequestAuthenticator(clock, cached, nonces);
        var body = Encoding.UTF8.GetBytes("{\"durationMinutes\":15}");

        // First request populates cache with original key.
        var ts1 = RequestSigning.Timestamp(clock.UtcNow);
        var nonce1 = RequestSigning.NewNonce();
        var sig1 = Convert.ToBase64String(RequestSigning.Sign(inner.Key, "POST", "/api/lock", ts1, nonce1, body));
        Assert.Equal(AuthenticationFailure.None, await auth.AuthenticateAsync("POST", "/api/lock", body, ts1, nonce1, sig1, default));

        // Rotate underlying secret without manually invalidating the cache.
        inner.Key = RandomNumberGenerator.GetBytes(32);
        var ts2 = RequestSigning.Timestamp(clock.UtcNow);
        var nonce2 = RequestSigning.NewNonce();
        var sig2 = Convert.ToBase64String(RequestSigning.Sign(inner.Key, "POST", "/api/lock", ts2, nonce2, body));
        Assert.Equal(AuthenticationFailure.None, await auth.AuthenticateAsync("POST", "/api/lock", body, ts2, nonce2, sig2, default));
    }

    [Fact]
    public async Task NonceCleanupWorkerSwallowsUnexpectedExceptions()
    {
        var worker = new NonceCleanupWorker(new ThrowingNonceStore());
        await worker.StartAsync(CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);
    }

    private sealed class ThrowingNonceStore : INonceStore
    {
        public Task<NonceResult> TryAcceptAsync(string nonce, long expiresAtUnixSeconds, CancellationToken ct, bool durable = true) =>
            Task.FromResult(NonceResult.Accepted);
        public Task ExpireAsync(CancellationToken ct) => throw new InvalidOperationException("Simulated cleanup failure");
    }

    private sealed class AuthFixture
    {
        public SecurityTestClock Clock { get; } = new();
        public TestSecretStore Secrets { get; } = new();
        public NonceStore Nonces { get; }
        public RequestAuthenticator Auth { get; }
        public byte[] Body { get; } = Encoding.UTF8.GetBytes("{\"durationMinutes\":30}");
        public string Nonce { get; } = RequestSigning.NewNonce();
        public string Timestamp { get; }
        public string Signature { get; }
        public AuthFixture()
        {
            Nonces = new(Clock);
            Auth = new(Clock, Secrets, Nonces);
            Timestamp = RequestSigning.Timestamp(Clock.UtcNow);
            Signature = Sign(Timestamp);
        }
        public string Sign(string timestamp) => Convert.ToBase64String(RequestSigning.Sign(Secrets.Key, "POST", "/api/lock", timestamp, Nonce, Body));
        public Task<AuthenticationFailure> Check() => Auth.AuthenticateAsync("POST", "/api/lock", Body, Timestamp, Nonce, Signature, default);
    }
}

internal sealed class SecurityTestClock : IClock
{
    public DateTimeOffset UtcNow { get; set; } = new(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);
}
internal sealed class TestSecretStore : ISecretStore
{
    public byte[] Key { get; set; } = RandomNumberGenerator.GetBytes(32);
    public Task<byte[]> ReadAsync(CancellationToken ct = default) => Task.FromResult(Key.ToArray());
}
