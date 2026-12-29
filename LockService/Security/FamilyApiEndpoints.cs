using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Shared;

namespace LockService.Security;

public static class FamilyApiEndpoints
{
    public const string FamilyPairRateLimitPolicy = "FocusLockFamilyPair";
    private const int MaxPairBodyBytes = 512;
    private const long MaxCaCertificateBytes = 65536;
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    public static void MapFocusLockFamilyApi(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var familyAdmin = app.MapGroup("/api/family/members")
            .WithMetadata(new ProtectedEndpoint())
            .WithMetadata(new RequiredRolesMetadata(FamilyRoles.Admin))
            .RequireRateLimiting(ApiEndpoints.ProtectedApiRateLimitPolicy);

        familyAdmin.MapGet("", async (HttpContext httpContext, IFamilyMemberStore store, CancellationToken ct) =>
        {
            try
            {
                var members = await store.ListMembersAsync(ct);
                var lan = httpContext.RequestServices.GetService<LanSecuritySettings>();
                var response = new FamilyMemberListResponse(
                    members,
                    lan?.FamilyPortalEnabled ?? false,
                    lan?.FamilyHttpsPort ?? 42833,
                    ResolveSuggestedHost());
                return Results.Ok(response);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return Results.Json(
                    new ApiResult(false, "Unable to read family member registry. Check service logs and state-directory permissions."),
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        }).WithMetadata(new EmptyBodyEndpoint());

        familyAdmin.MapPost("", async (HttpRequest httpRequest, IFamilyMemberStore store, ILogger<FamilyMemberStore> logger, CancellationToken ct) =>
        {
            var (request, error) = await ReadJsonBodyAsync<CreateFamilyMemberRequest>(
                httpRequest,
                "Invalid JSON family member request.",
                "Family member request body is required.",
                ct);
            if (error is not null)
            {
                return error;
            }

            try
            {
                var invite = await store.CreateMemberAsync(request!.DisplayName, request.Role, ct);
                logger.LogInformation(
                    "Created family member {MemberId} ({DisplayName}, {Role})",
                    invite.Member.Id,
                    invite.Member.DisplayName,
                    invite.Member.Role);
                return Results.Ok(invite);
            }
            catch (ArgumentException exception)
            {
                return Results.BadRequest(new ApiResult(false, exception.Message));
            }
            catch (InvalidOperationException exception)
            {
                return Results.Json(new ApiResult(false, exception.Message), statusCode: StatusCodes.Status409Conflict);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogError(exception, "Unable to persist new family member");
                return Results.Json(
                    new ApiResult(false, "Unable to save family member registry. Check service logs and state-directory permissions."),
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        familyAdmin.MapPost("/{id}/invite", async (string id, IFamilyMemberStore store, ILogger<FamilyMemberStore> logger, CancellationToken ct) =>
        {
            try
            {
                var invite = await store.ReissueInviteAsync(id, ct);
                if (invite is null)
                {
                    return Results.NotFound(new ApiResult(false, "Family member not found or already revoked."));
                }

                logger.LogInformation("Rotated key and reissued invite for family member {MemberId}", invite.Member.Id);
                return Results.Ok(invite);
            }
            catch (InvalidOperationException exception)
            {
                return Results.Json(new ApiResult(false, exception.Message), statusCode: StatusCodes.Status409Conflict);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogError(exception, "Unable to persist reissued family invite for {MemberId}", id);
                return Results.Json(
                    new ApiResult(false, "Unable to save family member registry. Check service logs and state-directory permissions."),
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        }).WithMetadata(new EmptyBodyEndpoint());

        familyAdmin.MapDelete("/{id}", async (string id, IFamilyMemberStore store, ILogger<FamilyMemberStore> logger, CancellationToken ct) =>
        {
            try
            {
                var revoked = await store.RevokeMemberAsync(id, ct);
                if (!revoked)
                {
                    return Results.NotFound(new ApiResult(false, "Family member not found."));
                }

                logger.LogInformation("Revoked family member {MemberId}", id);
                return Results.Ok(new ApiResult(true, "Family member revoked."));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogError(exception, "Unable to persist family member revocation for {MemberId}", id);
                return Results.Json(
                    new ApiResult(false, "Unable to save family member registry. Check service logs and state-directory permissions."),
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        }).WithMetadata(new EmptyBodyEndpoint());

        app.MapPost("/api/family/pair", async (HttpContext httpContext, IFamilyMemberStore store, CancellationToken ct) =>
        {
            var httpRequest = httpContext.Request;
            if (httpRequest.QueryString.HasValue)
            {
                return Results.BadRequest(new ApiResult(false, "Query strings are not allowed."));
            }

            if (!httpRequest.HasJsonContentType())
            {
                return Results.BadRequest(new ApiResult(false, "Content-Type must be application/json."));
            }

            if (httpRequest.ContentLength > MaxPairBodyBytes)
            {
                return Results.Json(
                    new ApiResult(false, "Pairing request body exceeds maximum allowed size."),
                    statusCode: StatusCodes.Status413PayloadTooLarge);
            }

            byte[] bodyBytes;
            try
            {
                using var buffer = new MemoryStream();
                var chunk = new byte[256];
                int read;
                while ((read = await httpRequest.Body.ReadAsync(chunk, ct)) > 0)
                {
                    if (buffer.Length + read > MaxPairBodyBytes)
                    {
                        return Results.Json(
                            new ApiResult(false, "Pairing request body exceeds maximum allowed size."),
                            statusCode: StatusCodes.Status413PayloadTooLarge);
                    }

                    buffer.Write(chunk, 0, read);
                }

                bodyBytes = buffer.ToArray();
            }
            catch (BadHttpRequestException)
            {
                return Results.BadRequest(new ApiResult(false, "Malformed pairing request body."));
            }

            PairFamilyDeviceRequest? request;
            try
            {
                request = JsonSerializer.Deserialize<PairFamilyDeviceRequest>(bodyBytes, WebJson);
            }
            catch (JsonException)
            {
                return Results.BadRequest(new ApiResult(false, "Invalid JSON pairing request."));
            }

            if (request is null || string.IsNullOrWhiteSpace(request.PairingCode))
            {
                return Results.BadRequest(new ApiResult(false, "Pairing code is required."));
            }

            var paired = await store.RedeemPairingCodeAsync(request.PairingCode, ct);
            if (paired is null)
            {
                httpContext.RequestServices.GetService<ISecurityAudit>()?.Record(
                    SecurityEvent.AuthenticationRejected,
                    "InvalidPairingCode");
                return Results.Json(
                    new ApiResult(false, "Invalid or expired pairing code."),
                    statusCode: StatusCodes.Status401Unauthorized);
            }

            httpContext.Response.Headers["Cache-Control"] = "no-store";
            httpContext.Response.Headers["X-Content-Type-Options"] = "nosniff";
            return Results.Ok(paired);
        }).RequireRateLimiting(FamilyPairRateLimitPolicy);

        app.MapGet("/app/ca.cer", (HttpContext httpContext) =>
        {
            var lan = httpContext.RequestServices.GetService<LanSecuritySettings>();
            if (lan is null || !lan.Enabled || !lan.WebAppEnabled || string.IsNullOrWhiteSpace(lan.TrustedClientCaPath))
            {
                return Results.NotFound();
            }

            var caPath = Environment.ExpandEnvironmentVariables(lan.TrustedClientCaPath.Trim());
            if (!Path.IsPathFullyQualified(caPath) || !File.Exists(caPath))
            {
                return Results.NotFound();
            }

            try
            {
                if ((File.GetAttributes(caPath) & FileAttributes.ReparsePoint) != 0)
                {
                    return Results.NotFound();
                }

                var fileInfo = new FileInfo(caPath);
                if (fileInfo.Length is < 1 or > MaxCaCertificateBytes)
                {
                    return Results.NotFound();
                }

                using var cert = X509CertificateLoader.LoadCertificateFromFile(caPath);
                var derBytes = cert.Export(X509ContentType.Cert);

                httpContext.Response.Headers["Content-Disposition"] = "attachment; filename=\"focuslock-ca.cer\"";
                httpContext.Response.Headers["X-Content-Type-Options"] = "nosniff";
                httpContext.Response.Headers["X-Frame-Options"] = "DENY";
                httpContext.Response.Headers["Referrer-Policy"] = "no-referrer";
                httpContext.Response.Headers["Cache-Control"] = "no-cache";
                return Results.Bytes(derBytes, "application/x-x509-ca-cert");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException)
            {
                return Results.NotFound();
            }
        }).RequireRateLimiting(ApiEndpoints.ProtectedApiRateLimitPolicy);
    }

    private static async Task<(T? Value, IResult? Error)> ReadJsonBodyAsync<T>(
        HttpRequest httpRequest,
        string invalidJsonMessage,
        string missingBodyMessage,
        CancellationToken ct)
    {
        if (!httpRequest.HasJsonContentType())
        {
            return (default, Results.BadRequest(new ApiResult(false, "Content-Type must be application/json.")));
        }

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
        {
            return (default, Results.BadRequest(new ApiResult(false, missingBodyMessage)));
        }

        return (value, null);
    }

    private static string ResolveSuggestedHost()
    {
        try
        {
            string? fallbackIpv4 = null;
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    var ip = unicast.Address;
                    if (ip.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ip))
                    {
                        continue;
                    }

                    var bytes = ip.GetAddressBytes();
                    if (bytes[0] == 169 && bytes[1] == 254)
                    {
                        continue;
                    }

                    if (IsPrivateLanIpv4(bytes))
                    {
                        return ip.ToString();
                    }

                    fallbackIpv4 ??= ip.ToString();
                }
            }

            if (fallbackIpv4 is not null)
            {
                return fallbackIpv4;
            }
        }
        catch (NetworkInformationException)
        {
            // Fall back to machine name when interface enumeration is unavailable.
        }

        return Environment.MachineName;
    }

    private static bool IsPrivateLanIpv4(byte[] bytes) =>
        bytes[0] == 10 ||
        (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
        (bytes[0] == 192 && bytes[1] == 168);
}
