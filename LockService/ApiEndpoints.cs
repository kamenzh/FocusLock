using System.Text.Json;
using LockService.Security;
using Shared;

namespace LockService;

public static class ApiEndpoints
{
    public const string ProtectedApiRateLimitPolicy = "ProtectedApi";
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    public static void MapFocusLockApi(this WebApplication app)
    {
        app.MapGet("/api/health", () => Results.Ok(new { status = "ok" }));
        var protectedApi = app.MapGroup("/api")
            .WithMetadata(new ProtectedEndpoint())
            .RequireRateLimiting(ProtectedApiRateLimitPolicy);

        protectedApi.MapGet("/status", async (LockManager manager, CancellationToken ct) =>
            Results.Ok(await manager.GetStatusAsync(ct)))
            .WithMetadata(new EmptyBodyEndpoint());

        protectedApi.MapPost("/lock", async (HttpRequest httpRequest, LockManager manager, ILogger<LockManager> logger, CancellationToken ct) =>
        {
            var (request, error) = await ReadJsonBodyAsync<LockRequest>(httpRequest, "Invalid JSON lock request.", "Lock request body is required.", ct);
            if (error is not null) return error;
            return await ExecuteLockAsync(
                () => manager.LockAsync(request!.DurationMinutes, request.Immediate, ct),
                "Duration must be between 1 and 720 minutes.",
                logger);
        });

        protectedApi.MapPost("/lock/extend", async (HttpRequest httpRequest, LockManager manager, ILogger<LockManager> logger, CancellationToken ct) =>
        {
            var (request, error) = await ReadJsonBodyAsync<ExtendLockRequest>(httpRequest, "Invalid JSON extend lock request.", "Extend lock request body is required.", ct);
            if (error is not null) return error;
            return await ExecuteLockAsync(
                () => manager.ExtendLockAsync(request!.AdditionalMinutes, ct),
                "Additional duration must be between 1 and 720 minutes.",
                logger);
        });

        protectedApi.MapPost("/unlock", (LockManager manager, ILogger<LockManager> logger, CancellationToken ct) =>
            ExecuteLockAsync(() => manager.UnlockAsync(ct), "Invalid unlock request.", logger))
            .WithMetadata(new EmptyBodyEndpoint());

        protectedApi.MapGet("/policies/schedule", (LockManager manager) =>
            Results.Ok(manager.GetSchedule()))
            .WithMetadata(new EmptyBodyEndpoint());

        protectedApi.MapPut("/policies/schedule", async (HttpRequest httpRequest, LockManager manager, ILogger<LockManager> logger, CancellationToken ct) =>
        {
            var (config, error) = await ReadJsonBodyAsync<SchedulePolicyConfig>(httpRequest, "Invalid JSON schedule policy.", "Schedule policy body is required.", ct);
            if (error is not null) return error;
            return await ExecutePolicyAsync(() => manager.UpdateScheduleAsync(config!, ct), logger);
        });

        protectedApi.MapGet("/policies/quota", (LockManager manager) =>
            Results.Ok(manager.GetQuotaStatus()))
            .WithMetadata(new EmptyBodyEndpoint());

        protectedApi.MapPut("/policies/quota", async (HttpRequest httpRequest, LockManager manager, ILogger<LockManager> logger, CancellationToken ct) =>
        {
            var (config, error) = await ReadJsonBodyAsync<DailyQuotaConfig>(httpRequest, "Invalid JSON daily quota policy.", "Daily quota policy body is required.", ct);
            if (error is not null) return error;
            return await ExecutePolicyAsync(() => manager.UpdateQuotaAsync(config!, ct), logger);
        });

        protectedApi.MapPost("/policies/bonus", async (HttpRequest httpRequest, LockManager manager, ILogger<LockManager> logger, CancellationToken ct) =>
        {
            var (request, error) = await ReadJsonBodyAsync<BonusTimeRequest>(httpRequest, "Invalid JSON bonus time request.", "Bonus time request body is required.", ct);
            if (error is not null) return error;
            return await ExecutePolicyAsync(() => manager.GrantBonusAsync(request!.Minutes, ct), logger);
        });

        protectedApi.MapGet("/audit", (HttpContext httpContext) =>
        {
            var audit = httpContext.RequestServices.GetService<ISecurityAudit>() ?? new NullSecurityAudit();
            return Results.Ok(audit.ReadAndVerify(100));
        }).WithMetadata(new EmptyBodyEndpoint());
    }

    private static async Task<(T? Value, IResult? Error)> ReadJsonBodyAsync<T>(
        HttpRequest httpRequest,
        string invalidJsonMessage,
        string missingBodyMessage,
        CancellationToken ct)
    {
        if (!httpRequest.HasJsonContentType())
            return (default, Results.BadRequest(new ApiResult(false, "Content-Type must be application/json.")));

        T? value;
        try
        {
            value = await JsonSerializer.DeserializeAsync<T>(httpRequest.Body, WebJson, ct);
        }
        catch (JsonException)
        {
            return (default, Results.BadRequest(new ApiResult(false, invalidJsonMessage)));
        }

        if (value is null)
            return (default, Results.BadRequest(new ApiResult(false, missingBodyMessage)));

        return (value, null);
    }

    private static async Task<IResult> ExecuteLockAsync(Func<Task<LockStatus>> command, string outOfRangeMessage, ILogger logger)
    {
        try { return Results.Ok(await command()); }
        catch (ArgumentOutOfRangeException) { return Results.BadRequest(new ApiResult(false, outOfRangeMessage)); }
        catch (EnforcementException exception)
        {
            logger.LogError(exception, "Account enforcement request refused or incomplete");
            return Results.Json(new ApiResult(false, exception.Message), statusCode: 409);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogError(exception, "Unable to persist lock state");
            return Results.Json(new ApiResult(false, "Unable to save state. Check service logs and state-directory permissions."), statusCode: 503);
        }
    }

    private static async Task<IResult> ExecutePolicyAsync<T>(Func<Task<T>> command, ILogger logger)
    {
        try { return Results.Ok(await command()); }
        catch (ArgumentOutOfRangeException exception)
        {
            return Results.BadRequest(new ApiResult(false, exception.Message));
        }
        catch (ArgumentException exception)
        {
            return Results.BadRequest(new ApiResult(false, exception.Message));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogError(exception, "Unable to persist policy state");
            return Results.Json(new ApiResult(false, "Unable to save policy state. Check service logs and state-directory permissions."), statusCode: 503);
        }
    }
}
