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

public sealed class FocusLockApiClient(HttpClient http, ISecretStore secrets, Func<DateTimeOffset>? utcNow = null)
{
    private const string ResponseAuthFailureMessage =
        "Server response authentication failed. Verify you are connected to the genuine FocusLock service.";

    private readonly Func<DateTimeOffset> now = utcNow ?? (() => DateTimeOffset.UtcNow);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task<LockStatus> GetStatusAsync(CancellationToken ct = default) => SendAsync(HttpMethod.Get, "/api/status", [], ct);
    public Task<LockStatus> LockAsync(int minutes, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, "/api/lock", JsonSerializer.SerializeToUtf8Bytes(new LockRequest(minutes), Json), ct);
    public Task<LockStatus> UnlockAsync(CancellationToken ct = default) => SendAsync(HttpMethod.Post, "/api/unlock", [], ct);

    private async Task<LockStatus> SendAsync(HttpMethod method, string path, byte[] body, CancellationToken ct)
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
                request.Headers.Add(RequestSigning.SignatureHeader, Convert.ToBase64String(RequestSigning.Sign(key, method.Method, path, timestamp, nonce, body)));
                // The exact bytes signed above are the bytes sent; never serialize the object again.
                if (method == HttpMethod.Post)
                {
                    request.Content = new ByteArrayContent(body);
                    if (body.Length > 0) request.Content.Headers.ContentType = new("application/json");
                }
                using var response = await http.SendAsync(request, ct);
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    throw new FocusLockApiException(ApiFailureKind.Authentication, "Authentication failed.", response.StatusCode);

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
                    throw new FocusLockApiException(ApiFailureKind.Api, error?.Message ?? $"Request failed ({(int)response.StatusCode}).", response.StatusCode);
                }

                if (!IsJsonContentType(response.Content.Headers.ContentType?.MediaType))
                    throw new NotSupportedException("Unsupported response content type.");

                return JsonSerializer.Deserialize<LockStatus>(responseBytes, Json)
                    ?? throw new FocusLockApiException(ApiFailureKind.Api, "The service returned an empty status response.");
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
