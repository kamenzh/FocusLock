using System.Globalization;
using System.Security.Cryptography;
using FocusLock.Security;
using Shared;

namespace LockService.Security;

public enum AuthenticationFailure { None, Malformed, Timestamp, Signature, Replay, CacheFull, CacheUnavailable, SecretUnavailable }

public sealed record AuthenticationResult(
    AuthenticationFailure Failure,
    FocusLockPrincipal? Principal,
    byte[]? SigningKey);

public interface IRequestAuthenticator
{
    Task<AuthenticationFailure> AuthenticateAsync(string method, string path, byte[] body, string? timestamp, string? nonce, string? signature, CancellationToken ct, bool durable = true);

    async Task<AuthenticationResult> AuthenticateWithPrincipalAsync(
        string method,
        string path,
        byte[] body,
        string? timestamp,
        string? nonce,
        string? signature,
        string? memberId,
        CancellationToken ct,
        bool durable = true)
    {
        var failure = await AuthenticateAsync(method, path, body, timestamp, nonce, signature, ct, durable);
        return failure == AuthenticationFailure.None
            ? new AuthenticationResult(
                AuthenticationFailure.None,
                new FocusLockPrincipal(true, null, "Administrator", FamilyRoles.Admin),
                null)
            : new AuthenticationResult(failure, null, null);
    }
}

public sealed class RequestAuthenticator(
    IClock clock,
    ISecretStore secrets,
    INonceStore nonces,
    IFamilyMemberStore? familyStore = null) : IRequestAuthenticator
{
    private static readonly FocusLockPrincipal MasterAdminPrincipal =
        new(IsMasterAdmin: true, MemberId: null, DisplayName: "Administrator", Role: FamilyRoles.Admin);

    public async Task<AuthenticationFailure> AuthenticateAsync(string method, string path, byte[] body,
        string? timestamp, string? nonce, string? signature, CancellationToken ct, bool durable = true)
    {
        var result = await AuthenticateWithPrincipalAsync(
            method, path, body, timestamp, nonce, signature, memberId: null, ct, durable);
        if (result.SigningKey is not null)
        {
            CryptographicOperations.ZeroMemory(result.SigningKey);
        }

        return result.Failure;
    }

    public async Task<AuthenticationResult> AuthenticateWithPrincipalAsync(
        string method,
        string path,
        byte[] body,
        string? timestamp,
        string? nonce,
        string? signature,
        string? memberId,
        CancellationToken ct,
        bool durable = true)
    {
        if (timestamp is null || timestamp.Length > 19 ||
            !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ||
            timestamp != seconds.ToString(CultureInfo.InvariantCulture) ||
            nonce is null || nonce.Length != 64 || nonce.Any(c => !char.IsAsciiHexDigitLower(c)) ||
            signature is null || signature.Length != 44 || body.Length > RequestSigning.MaxBodyBytes)
            return new AuthenticationResult(AuthenticationFailure.Malformed, null, null);

        var now = clock.UtcNow.ToUnixTimeSeconds();
        if (Math.Abs((decimal)seconds - now) > RequestSigning.ClockSkewSeconds)
            return new AuthenticationResult(AuthenticationFailure.Timestamp, null, null);

        byte[] supplied;
        try { supplied = Convert.FromBase64String(signature); }
        catch (FormatException) { return new AuthenticationResult(AuthenticationFailure.Malformed, null, null); }
        if (supplied.Length != 32)
            return new AuthenticationResult(AuthenticationFailure.Malformed, null, null);

        FocusLockPrincipal principal;
        byte[] verifiedKey;

        if (string.IsNullOrEmpty(memberId))
        {
            var (signatureCheck, key) = await VerifyMasterSignatureAsync(method, path, timestamp, nonce, body, supplied, ct);
            if (signatureCheck == AuthenticationFailure.Signature && secrets is CachingSecretStore caching)
            {
                caching.Invalidate();
                (signatureCheck, key) = await VerifyMasterSignatureAsync(method, path, timestamp, nonce, body, supplied, ct);
            }

            if (signatureCheck != AuthenticationFailure.None || key is null)
            {
                if (key is not null) CryptographicOperations.ZeroMemory(key);
                return new AuthenticationResult(signatureCheck, null, null);
            }

            principal = MasterAdminPrincipal;
            verifiedKey = key;
        }
        else
        {
            if (!IsValidMemberId(memberId))
                return new AuthenticationResult(AuthenticationFailure.Malformed, null, null);

            if (familyStore is null)
                return new AuthenticationResult(AuthenticationFailure.Signature, null, null);

            var resolved = await familyStore.TryResolveActiveMemberKeyAsync(memberId, ct);
            if (resolved is null)
                return new AuthenticationResult(AuthenticationFailure.Signature, null, null);

            var (memberPrincipal, memberKey) = resolved.Value;
            if (memberKey.Length != 32)
            {
                CryptographicOperations.ZeroMemory(memberKey);
                return new AuthenticationResult(AuthenticationFailure.Signature, null, null);
            }

            var expected = RequestSigning.Sign(memberKey, method, path, timestamp, nonce, body);
            if (!CryptographicOperations.FixedTimeEquals(expected, supplied))
            {
                CryptographicOperations.ZeroMemory(memberKey);
                return new AuthenticationResult(AuthenticationFailure.Signature, null, null);
            }

            principal = memberPrincipal;
            verifiedKey = memberKey;
        }

        try
        {
            // A future-dated request can remain valid for nearly 121 seconds. Retain until
            // its last acceptable Unix second has passed, not merely 60 seconds after receipt.
            var nonceFailure = (await nonces.TryAcceptAsync(nonce, seconds + RequestSigning.ClockSkewSeconds + 1, ct, durable)) switch
            {
                NonceResult.Accepted => AuthenticationFailure.None,
                NonceResult.Replay => AuthenticationFailure.Replay,
                NonceResult.Full => AuthenticationFailure.CacheFull,
                _ => AuthenticationFailure.CacheUnavailable
            };

            if (nonceFailure != AuthenticationFailure.None)
            {
                CryptographicOperations.ZeroMemory(verifiedKey);
                return new AuthenticationResult(nonceFailure, null, null);
            }

            if (!principal.IsMasterAdmin && familyStore is not null && principal.MemberId is not null)
            {
                await familyStore.RecordLastSeenAsync(principal.MemberId, ct);
            }

            return new AuthenticationResult(AuthenticationFailure.None, principal, verifiedKey);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(verifiedKey);
            throw;
        }
    }

    internal static bool IsValidMemberId(string memberId)
    {
        if (memberId.Length is < 1 or > 64)
        {
            return false;
        }

        foreach (var ch in memberId)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    private async Task<(AuthenticationFailure Failure, byte[]? Key)> VerifyMasterSignatureAsync(
        string method, string path, string timestamp, string nonce, byte[] body, byte[] supplied, CancellationToken ct)
    {
        byte[] key;
        try { key = await secrets.ReadAsync(ct); }
        catch (SecretUnavailableException) { return (AuthenticationFailure.SecretUnavailable, null); }

        if (key.Length != 32)
        {
            CryptographicOperations.ZeroMemory(key);
            return (AuthenticationFailure.SecretUnavailable, null);
        }

        var expected = RequestSigning.Sign(key, method, path, timestamp, nonce, body);
        if (CryptographicOperations.FixedTimeEquals(expected, supplied))
        {
            return (AuthenticationFailure.None, key);
        }

        CryptographicOperations.ZeroMemory(key);
        return (AuthenticationFailure.Signature, null);
    }
}
