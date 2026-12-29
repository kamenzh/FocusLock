using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using FocusLock.Security;
using Shared;

namespace FocusLock.Client;

public enum ApiFailureKind { Unreachable, Authentication, Api }

public sealed class FocusLockApiException(ApiFailureKind kind, string message, HttpStatusCode? statusCode = null)
    : Exception(message)
{
    public ApiFailureKind Kind { get; } = kind;
    public HttpStatusCode? StatusCode { get; } = statusCode;
}

public interface IFocusLockClient
{
    Task<LockStatus> GetStatusAsync(CancellationToken ct = default);
    Task<LockStatus> LockAsync(int minutes, CancellationToken ct = default);
    Task<LockStatus> LockAsync(int minutes, bool immediate, CancellationToken ct = default);
    Task<LockStatus> ExtendLockAsync(int additionalMinutes, CancellationToken ct = default);
    Task<LockStatus> UnlockAsync(CancellationToken ct = default);
    Task<SchedulePolicyConfig> GetScheduleAsync(CancellationToken ct = default);
    Task<SchedulePolicyConfig> SaveScheduleAsync(SchedulePolicyConfig config, CancellationToken ct = default);
    Task<DailyQuotaStatus> GetQuotaAsync(CancellationToken ct = default);
    Task<DailyQuotaStatus> SaveQuotaAsync(DailyQuotaConfig config, CancellationToken ct = default);
    Task<DailyQuotaStatus> GrantBonusAsync(int minutes, CancellationToken ct = default);
    Task<AuditLogResponse> GetAuditAsync(CancellationToken ct = default);
    Task<FamilyMemberListResponse> GetFamilyMembersAsync(CancellationToken ct = default) =>
        throw new NotSupportedException("Family management is not supported by this client.");
    Task<FamilyInviteResponse> CreateFamilyMemberAsync(string displayName, string role, CancellationToken ct = default) =>
        throw new NotSupportedException("Family management is not supported by this client.");
    Task<FamilyInviteResponse> ReissueFamilyInviteAsync(string memberId, CancellationToken ct = default) =>
        throw new NotSupportedException("Family management is not supported by this client.");
    Task<ApiResult> RevokeFamilyMemberAsync(string memberId, CancellationToken ct = default) =>
        throw new NotSupportedException("Family management is not supported by this client.");
}

public sealed class FocusLockApiClient(HttpClient http, ISecretStore secrets, Func<DateTimeOffset>? utcNow = null, string? memberId = null) : IFocusLockClient
{
    private const string ResponseAuthFailureMessage =
        "Server response authentication failed. Verify you are connected to the genuine FocusLock service.";

    private readonly Func<DateTimeOffset> now = utcNow ?? (() => DateTimeOffset.UtcNow);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task<LockStatus> GetStatusAsync(CancellationToken ct = default) =>
        SendAsync<LockStatus>(HttpMethod.Get, "/api/status", [], ct);

    public Task<LockStatus> LockAsync(int minutes, CancellationToken ct = default) =>
        SendAsync<LockStatus>(HttpMethod.Post, "/api/lock",
            JsonSerializer.SerializeToUtf8Bytes(new LockRequest(minutes), Json), ct);

    public Task<LockStatus> LockAsync(int minutes, bool immediate, CancellationToken ct = default) =>
        SendAsync<LockStatus>(HttpMethod.Post, "/api/lock",
            JsonSerializer.SerializeToUtf8Bytes(new LockRequest(minutes, immediate), Json), ct);

    public Task<LockStatus> ExtendLockAsync(int additionalMinutes, CancellationToken ct = default) =>
        SendAsync<LockStatus>(HttpMethod.Post, "/api/lock/extend",
            JsonSerializer.SerializeToUtf8Bytes(new ExtendLockRequest(additionalMinutes), Json), ct);

    public Task<LockStatus> UnlockAsync(CancellationToken ct = default) =>
        SendAsync<LockStatus>(HttpMethod.Post, "/api/unlock", [], ct);

    public Task<SchedulePolicyConfig> GetScheduleAsync(CancellationToken ct = default) =>
        SendAsync<SchedulePolicyConfig>(HttpMethod.Get, "/api/policies/schedule", [], ct);

    public Task<SchedulePolicyConfig> SaveScheduleAsync(SchedulePolicyConfig config, CancellationToken ct = default) =>
        SendAsync<SchedulePolicyConfig>(HttpMethod.Put, "/api/policies/schedule",
            JsonSerializer.SerializeToUtf8Bytes(config, Json), ct);

    public Task<DailyQuotaStatus> GetQuotaAsync(CancellationToken ct = default) =>
        SendAsync<DailyQuotaStatus>(HttpMethod.Get, "/api/policies/quota", [], ct);

    public Task<DailyQuotaStatus> SaveQuotaAsync(DailyQuotaConfig config, CancellationToken ct = default) =>
        SendAsync<DailyQuotaStatus>(HttpMethod.Put, "/api/policies/quota",
            JsonSerializer.SerializeToUtf8Bytes(config, Json), ct);

    public Task<DailyQuotaStatus> GrantBonusAsync(int minutes, CancellationToken ct = default) =>
        SendAsync<DailyQuotaStatus>(HttpMethod.Post, "/api/policies/bonus",
            JsonSerializer.SerializeToUtf8Bytes(new BonusTimeRequest(minutes), Json), ct);

    public Task<AuditLogResponse> GetAuditAsync(CancellationToken ct = default) =>
        SendAsync<AuditLogResponse>(HttpMethod.Get, "/api/audit", [], ct);

    public Task<FamilyMemberListResponse> GetFamilyMembersAsync(CancellationToken ct = default) =>
        SendAsync<FamilyMemberListResponse>(HttpMethod.Get, "/api/family/members", [], ct);

    public Task<FamilyInviteResponse> CreateFamilyMemberAsync(string displayName, string role, CancellationToken ct = default) =>
        SendAsync<FamilyInviteResponse>(HttpMethod.Post, "/api/family/members",
            JsonSerializer.SerializeToUtf8Bytes(new CreateFamilyMemberRequest(displayName, role), Json), ct);

    public Task<FamilyInviteResponse> ReissueFamilyInviteAsync(string memberId, CancellationToken ct = default) =>
        SendAsync<FamilyInviteResponse>(HttpMethod.Post, $"/api/family/members/{Uri.EscapeDataString(memberId)}/invite", [], ct);

    public Task<ApiResult> RevokeFamilyMemberAsync(string memberId, CancellationToken ct = default) =>
        SendAsync<ApiResult>(HttpMethod.Delete, $"/api/family/members/{Uri.EscapeDataString(memberId)}", [], ct);

    private async Task<T> SendAsync<T>(HttpMethod method, string path, byte[] body, CancellationToken ct)
    {
        try
        {
            var key = await secrets.ReadAsync(ct);
            try
            {
                using var request = new HttpRequestMessage(method, path);
                var timestamp = RequestSigning.Timestamp(now());
                var nonce = RequestSigning.NewNonce();
                request.Headers.Add(RequestSigning.TimestampHeader, timestamp);
                request.Headers.Add(RequestSigning.NonceHeader, nonce);
                if (!string.IsNullOrWhiteSpace(memberId))
                    request.Headers.Add(RequestSigning.MemberHeader, memberId);
                request.Headers.Add(RequestSigning.SignatureHeader, Convert.ToBase64String(RequestSigning.Sign(key, method.Method, path, timestamp, nonce, body)));
                // The exact bytes signed above are the bytes sent; never serialize the object again.
                if (method == HttpMethod.Post || method == HttpMethod.Put)
                {
                    request.Content = new ByteArrayContent(body);
                    if (body.Length > 0) request.Content.Headers.ContentType = new("application/json");
                }
                using var response = await http.SendAsync(request, ct);
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                    throw new FocusLockApiException(ApiFailureKind.Authentication, "Authentication failed.", response.StatusCode);

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    throw new FocusLockApiException(ApiFailureKind.Api, "Rate limited by the FocusLock service. Slowing down requests…", HttpStatusCode.TooManyRequests);

                var suppliedSignature = ExtractResponseSignature(response);
                var responseBytes = await ReadBoundedResponseAsync(response, ct);
                var expectedSignature = RequestSigning.SignResponse(key, (int)response.StatusCode, nonce, responseBytes);
                if (!CryptographicOperations.FixedTimeEquals(expectedSignature, suppliedSignature))
                    throw new FocusLockApiException(ApiFailureKind.Authentication, ResponseAuthFailureMessage, response.StatusCode);

                if (!response.IsSuccessStatusCode)
                {
                    ApiResult? error = null;
                    if (IsJsonContentType(response.Content.Headers.ContentType?.MediaType))
                    {
                        try { error = JsonSerializer.Deserialize<ApiResult>(responseBytes, Json); }
                        catch (JsonException) { }
                    }
                    if (response.StatusCode == HttpStatusCode.Forbidden)
                        throw new FocusLockApiException(
                            ApiFailureKind.Api,
                            string.IsNullOrWhiteSpace(error?.Message) ? "Permission denied." : error.Message,
                            HttpStatusCode.Forbidden);

                    throw new FocusLockApiException(ApiFailureKind.Api, error?.Message ?? $"Request failed ({(int)response.StatusCode}).", response.StatusCode);
                }

                if (!IsJsonContentType(response.Content.Headers.ContentType?.MediaType))
                    throw new NotSupportedException("Unsupported response content type.");

                return JsonSerializer.Deserialize<T>(responseBytes, Json)
                    ?? throw new FocusLockApiException(ApiFailureKind.Api, "The service returned an empty response.");
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        catch (SecretUnavailableException exception) { throw new FocusLockApiException(ApiFailureKind.Authentication, exception.Message); }
        catch (HttpRequestException) { throw new FocusLockApiException(ApiFailureKind.Unreachable, "Cannot reach the service. Retrying automatically…"); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new FocusLockApiException(ApiFailureKind.Unreachable, "The service timed out. Reconnecting to verify current state."); }
        catch (NotSupportedException) { throw new FocusLockApiException(ApiFailureKind.Api, "The service returned an unsupported response format."); }
        catch (JsonException) { throw new FocusLockApiException(ApiFailureKind.Api, "The service returned an invalid response."); }
    }

    private static byte[] ExtractResponseSignature(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues(RequestSigning.ResponseSignatureHeader, out var values))
            throw new FocusLockApiException(ApiFailureKind.Authentication, ResponseAuthFailureMessage, response.StatusCode);

        string? headerValue = null;
        foreach (var value in values)
        {
            if (headerValue is not null)
                throw new FocusLockApiException(ApiFailureKind.Authentication, ResponseAuthFailureMessage, response.StatusCode);
            headerValue = value;
        }

        if (headerValue is null || headerValue.Length != 44)
            throw new FocusLockApiException(ApiFailureKind.Authentication, ResponseAuthFailureMessage, response.StatusCode);

        byte[] supplied;
        try { supplied = Convert.FromBase64String(headerValue); }
        catch (FormatException)
        {
            throw new FocusLockApiException(ApiFailureKind.Authentication, ResponseAuthFailureMessage, response.StatusCode);
        }

        if (supplied.Length != 32)
            throw new FocusLockApiException(ApiFailureKind.Authentication, ResponseAuthFailureMessage, response.StatusCode);

        return supplied;
    }

    private static async Task<byte[]> ReadBoundedResponseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > RequestSigning.MaxResponseBodyBytes)
            throw new FocusLockApiException(ApiFailureKind.Api, "The service returned a response that was too large.", response.StatusCode);

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        int count;
        while ((count = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + count > RequestSigning.MaxResponseBodyBytes)
                throw new FocusLockApiException(ApiFailureKind.Api, "The service returned a response that was too large.", response.StatusCode);
            buffer.Write(chunk, 0, count);
        }
        return buffer.ToArray();
    }

    private static bool IsJsonContentType(string? mediaType) =>
        mediaType is not null &&
        (mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
         mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase));
}
