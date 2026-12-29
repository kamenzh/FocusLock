using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using Shared;

namespace FocusLock.Companion.Services;

public enum CompanionApiFailureKind
{
    Unreachable,
    Api
}

public sealed class CompanionApiException(
    CompanionApiFailureKind kind,
    string message,
    HttpStatusCode? statusCode = null) : Exception(message)
{
    public CompanionApiFailureKind Kind { get; } = kind;
    public HttpStatusCode? StatusCode { get; } = statusCode;
}

public interface ICompanionApiClient : IDisposable
{
    Task<TargetDashboardDto> GetDashboardAsync(CancellationToken ct = default);
    Task<TargetSelfLockResponse> SelfLockAsync(int durationMinutes, string? reason = null, CancellationToken ct = default);
}

public sealed class CompanionApiClient : ICompanionApiClient
{
    private const int MaxResponseBytes = 1024 * 1024; // 1 MiB safety cap
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient http;
    private readonly bool ownsHttpClient;
    private int disposed;

    public CompanionApiClient(CompanionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var baseAddress = settings.GetBaseAddress();

        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };

        http = new HttpClient(handler, disposeHandler: true)
        {
            BaseAddress = baseAddress,
            Timeout = TimeSpan.FromSeconds(10)
        };
        ownsHttpClient = true;
    }

    public CompanionApiClient(HttpClient httpClient, bool ownsHttpClient = false)
    {
        http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        this.ownsHttpClient = ownsHttpClient;
    }

    public Task<TargetDashboardDto> GetDashboardAsync(CancellationToken ct = default) =>
        SendAsync<TargetDashboardDto>(HttpMethod.Get, "/api/target/dashboard", body: null, ct);

    public Task<TargetSelfLockResponse> SelfLockAsync(int durationMinutes, string? reason = null, CancellationToken ct = default)
    {
        var normalizedReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        var payload = JsonSerializer.SerializeToUtf8Bytes(new SelfLockRequest(durationMinutes, normalizedReason), Json);
        return SendAsync<TargetSelfLockResponse>(HttpMethod.Post, "/api/target/self-lock", payload, ct);
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, byte[]? body, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);

        try
        {
            using var request = new HttpRequestMessage(method, path);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            if (body is not null)
            {
                request.Content = new ByteArrayContent(body);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            }

            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            var responseBytes = await ReadBoundedResponseAsync(response, ct);

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                throw new CompanionApiException(
                    CompanionApiFailureKind.Api,
                    "Too many requests. Please wait a moment and try again.",
                    response.StatusCode);
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorMessage = TryExtractErrorMessage(response, responseBytes)
                    ?? $"The FocusLock service returned an error ({(int)response.StatusCode}).";
                throw new CompanionApiException(CompanionApiFailureKind.Api, errorMessage, response.StatusCode);
            }

            if (!IsJsonContentType(response.Content.Headers.ContentType?.MediaType))
            {
                throw new CompanionApiException(
                    CompanionApiFailureKind.Api,
                    "The FocusLock service returned an unexpected response format.",
                    response.StatusCode);
            }

            return JsonSerializer.Deserialize<T>(responseBytes, Json)
                ?? throw new CompanionApiException(
                    CompanionApiFailureKind.Api,
                    "The FocusLock service returned an empty response.",
                    response.StatusCode);
        }
        catch (CompanionApiException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new CompanionApiException(
                CompanionApiFailureKind.Unreachable,
                "Timed out waiting for the local FocusLock service.");
        }
        catch (HttpRequestException)
        {
            throw new CompanionApiException(
                CompanionApiFailureKind.Unreachable,
                "FocusLock service is offline or not running on this PC.");
        }
        catch (JsonException)
        {
            throw new CompanionApiException(
                CompanionApiFailureKind.Api,
                "Could not read the response from the FocusLock service.");
        }
    }

    private static async Task<byte[]> ReadBoundedResponseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength is > MaxResponseBytes)
        {
            throw new CompanionApiException(
                CompanionApiFailureKind.Api,
                "The FocusLock service response was too large.",
                response.StatusCode);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes)
            {
                throw new CompanionApiException(
                    CompanionApiFailureKind.Api,
                    "The FocusLock service response exceeded the maximum allowed size.",
                    response.StatusCode);
            }
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static string? TryExtractErrorMessage(HttpResponseMessage response, byte[] responseBytes)
    {
        if (responseBytes.Length == 0 || !IsJsonContentType(response.Content.Headers.ContentType?.MediaType))
            return null;

        try
        {
            var apiResult = JsonSerializer.Deserialize<ApiResult>(responseBytes, Json);
            if (!string.IsNullOrWhiteSpace(apiResult?.Message))
                return apiResult.Message;
        }
        catch (JsonException)
        {
            // Try fallback shape below.
        }

        try
        {
            using var doc = JsonDocument.Parse(responseBytes);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var propName in new[] { "message", "Message", "detail", "title", "error" })
                {
                    if (doc.RootElement.TryGetProperty(propName, out var prop) &&
                        prop.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(prop.GetString()))
                    {
                        return prop.GetString();
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Ignore malformed error body.
        }

        return null;
    }

    private static bool IsJsonContentType(string? mediaType) =>
        string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(mediaType, "application/problem+json", StringComparison.OrdinalIgnoreCase) ||
        (mediaType is not null && mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        if (ownsHttpClient)
            http.Dispose();
    }
}
