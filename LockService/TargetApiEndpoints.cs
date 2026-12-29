using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using LockService.Security;
using Microsoft.AspNetCore.Http.Features;
using Shared;

namespace LockService;

public static class TargetApiEndpoints
{
    public const string TargetApiRateLimitPolicy = "FocusLockTargetApi";
    public const int MaxSelfLockBodyBytes = 512;

    private static readonly JsonSerializerOptions StrictWebJson = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static void MapFocusLockTargetApi(this WebApplication app, TargetDashboardSettings? targetSettings = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        var resolvedSettings = targetSettings
            ?? app.Services.GetService<TargetDashboardSettings>()
            ?? new TargetDashboardSettings();

        var targetApi = app.MapGroup("/api/target")
            .RequireRateLimiting(TargetApiRateLimitPolicy)
            .AddEndpointFilter(async (invocationContext, next) =>
            {
                var httpContext = invocationContext.HttpContext;
                if (!IsLocalOnlyRequest(httpContext))
                {
                    return Results.Json(
                        new ApiResult(false, "Target dashboard endpoints are only accessible locally."),
                        statusCode: StatusCodes.Status403Forbidden);
                }

                var rawTarget = httpContext.Features.Get<IHttpRequestFeature>()?.RawTarget;
                if (httpContext.Request.QueryString.HasValue ||
                    (rawTarget is not null && rawTarget.Contains('?', StringComparison.Ordinal)))
                {
                    return Results.BadRequest(
                        new ApiResult(false, "Query strings are not permitted on target dashboard endpoints."));
                }

                httpContext.Response.Headers["Cache-Control"] = "no-store";
                return await next(invocationContext);
            });

        targetApi.MapGet("/dashboard", async (LockManager manager, CancellationToken ct) =>
        {
            if (!resolvedSettings.Enabled)
            {
                return Results.Json(
                    new ApiResult(false, "Target dashboard is disabled by administrator policy."),
                    statusCode: StatusCodes.Status403Forbidden);
            }

            var dashboard = await manager.GetTargetDashboardAsync(resolvedSettings, ct);
            return Results.Ok(dashboard);
        });

        targetApi.MapPost("/self-lock", async (
            HttpRequest httpRequest,
            LockManager manager,
            ILogger<LockManager> logger,
            CancellationToken ct) =>
        {
            var (request, error) = await ReadSelfLockRequestAsync(httpRequest, ct);
            if (error is not null)
                return error;

            try
            {
                var response = await manager.SelfLockAsync(
                    request!.DurationMinutes,
                    request.Reason,
                    resolvedSettings,
                    ct);
                return Results.Ok(response);
            }
            catch (ArgumentOutOfRangeException exception)
            {
                return Results.BadRequest(new ApiResult(false, exception.Message));
            }
            catch (EnforcementException exception)
            {
                logger.LogWarning(exception, "Target self-lock request refused");
                return Results.Json(
                    new ApiResult(false, exception.Message),
                    statusCode: StatusCodes.Status409Conflict);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogError(exception, "Unable to persist self-lock state");
                return Results.Json(
                    new ApiResult(false, "Unable to save state. Check service logs and state-directory permissions."),
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });
    }

    internal static bool IsLocalOnlyRequest(HttpContext context)
    {
        // Never allow target endpoints over HTTPS (LAN listener) or mTLS client-certificate connections.
        if (context.Request.IsHttps || context.Connection.ClientCertificate is not null)
            return false;

        var lanSettings = context.RequestServices.GetService<LanSecuritySettings>();
        if (lanSettings is { Enabled: true } &&
            (context.Connection.LocalPort == lanSettings.HttpsPort ||
             (lanSettings.FamilyPortalEnabled && context.Connection.LocalPort == lanSettings.FamilyHttpsPort)))
            return false;

        var remoteIp = context.Connection.RemoteIpAddress;
        var localIp = context.Connection.LocalIpAddress;

        if (remoteIp is null)
        {
            // Named Pipe or TestServer without remote IP: permit only when local IP is also unset or loopback.
            if (localIp is not null && !IsLoopbackAddress(localIp))
                return false;
        }
        else
        {
            if (!IsLoopbackAddress(remoteIp))
                return false;
            if (localIp is not null && !IsLoopbackAddress(localIp))
                return false;
        }

        if (!IsLoopbackHost(context.Request.Host))
            return false;

        return true;
    }

    private static bool IsLoopbackAddress(IPAddress address)
    {
        var normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return IPAddress.IsLoopback(normalized);
    }

    private static bool IsLoopbackHost(HostString host)
    {
        if (!host.HasValue)
            return true;

        var name = host.Host;
        if (string.IsNullOrEmpty(name))
            return true;

        if (string.Equals(name, "localhost", StringComparison.OrdinalIgnoreCase))
            return true;

        if (name.Length >= 2 && name[0] == '[' && name[^1] == ']')
            name = name[1..^1];

        return IPAddress.TryParse(name, out var parsed) && IsLoopbackAddress(parsed);
    }

    private static async Task<(SelfLockRequest? Value, IResult? Error)> ReadSelfLockRequestAsync(
        HttpRequest httpRequest,
        CancellationToken ct)
    {
        if (!httpRequest.HasJsonContentType())
            return (null, Results.BadRequest(new ApiResult(false, "Content-Type must be application/json.")));

        if (httpRequest.ContentLength > MaxSelfLockBodyBytes)
            return (null, Results.BadRequest(new ApiResult(false, $"Request body exceeds maximum allowed size of {MaxSelfLockBodyBytes} bytes.")));

        using var buffer = new MemoryStream();
        var chunk = new byte[MaxSelfLockBodyBytes + 1];
        int count;
        try
        {
            while ((count = await httpRequest.Body.ReadAsync(chunk, ct)) > 0)
            {
                buffer.Write(chunk, 0, count);
                if (buffer.Length > MaxSelfLockBodyBytes)
                {
                    return (null, Results.BadRequest(
                        new ApiResult(false, $"Request body exceeds maximum allowed size of {MaxSelfLockBodyBytes} bytes.")));
                }
            }
        }
        catch (BadHttpRequestException)
        {
            return (null, Results.BadRequest(new ApiResult(false, "Malformed request body.")));
        }

        if (buffer.Length == 0)
            return (null, Results.BadRequest(new ApiResult(false, "Self-lock request body is required.")));

        try
        {
            var value = JsonSerializer.Deserialize<SelfLockRequest>(buffer.ToArray(), StrictWebJson);
            if (value is null)
                return (null, Results.BadRequest(new ApiResult(false, "Self-lock request body is required.")));
            return (value, null);
        }
        catch (JsonException)
        {
            return (null, Results.BadRequest(new ApiResult(false, "Invalid JSON self-lock request.")));
        }
    }
}
