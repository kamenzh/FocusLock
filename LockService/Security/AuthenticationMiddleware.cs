using System.Security.Cryptography;
using FocusLock.Security;
using Microsoft.AspNetCore.Http.Features;
using Shared;

namespace LockService.Security;

public sealed class ProtectedEndpoint { }
public sealed class EmptyBodyEndpoint { }

public sealed class AuthenticationMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, IRequestAuthenticator authenticator,
        ISecretStore secrets, ISecurityAudit audit, ILogger<AuthenticationMiddleware> logger)
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<ProtectedEndpoint>() is null)
        {
            await next(context);
            return;
        }
        var request = context.Request;
        var rawTarget = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        var rawPath = string.IsNullOrEmpty(rawTarget) ? request.Path.Value ?? "" : rawTarget;
        AuthenticationFailure failure;
        byte[] body;
        string? requestNonce = SingleHeader(request, RequestSigning.NonceHeader);
        if (request.QueryString.HasValue ||
            rawPath != request.Path.Value ||
            request.ContentLength > RequestSigning.MaxBodyBytes ||
            !TryGetOptionalSingleHeader(request, RequestSigning.MemberHeader, out var memberId))
        {
            failure = AuthenticationFailure.Malformed;
        }
        else
        {
            // Read a bounded buffer before routing/model binding; sign the wire bytes, not reserialized JSON.
            using var buffer = new MemoryStream();
            var chunk = new byte[1024];
            int count;
            try
            {
                while ((count = await request.Body.ReadAsync(chunk, context.RequestAborted)) > 0)
                {
                    buffer.Write(chunk, 0, count);
                    if (buffer.Length > RequestSigning.MaxBodyBytes) break;
                }
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                logger.LogDebug("Protected request aborted by client while reading body");
                return;
            }
            catch (BadHttpRequestException exception)
            {
                logger.LogWarning(exception, "Malformed HTTP request body on protected endpoint");
                if (!context.Response.HasStarted)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await context.Response.WriteAsJsonAsync(new ApiResult(false, "Malformed request body."));
                }
                return;
            }

            body = buffer.ToArray();
            AuthenticationResult authResult;
            try
            {
                authResult = await authenticator.AuthenticateWithPrincipalAsync(
                    request.Method,
                    rawPath,
                    body,
                    SingleHeader(request, RequestSigning.TimestampHeader),
                    requestNonce,
                    SingleHeader(request, RequestSigning.SignatureHeader),
                    memberId,
                    context.RequestAborted,
                    durable: !HttpMethods.IsGet(request.Method));
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                logger.LogDebug("Protected request aborted by client during authentication");
                return;
            }

            try
            {
                failure = authResult.Failure;
                if (failure == AuthenticationFailure.None)
                {
                    var principal = authResult.Principal ??
                        new FocusLockPrincipal(true, null, "Administrator", FamilyRoles.Admin);
                    context.SetFocusLockPrincipal(principal);

                    var originalRequestBody = request.Body;
                    var originalResponseBody = context.Response.Body;
                    using var authenticatedBody = new MemoryStream(body, writable: false);
                    using var bufferedResponse = new BoundedMemoryStream(RequestSigning.MaxResponseBodyBytes);
                    request.Body = authenticatedBody;
                    context.Response.Body = bufferedResponse;
                    try
                    {
                        var endpoint = context.GetEndpoint();
                        var requiredRoles = endpoint?.Metadata.GetMetadata<RequiredRolesMetadata>();
                        if (requiredRoles is not null && !requiredRoles.IsAllowed(principal))
                        {
                            audit.Record(SecurityEvent.AuthenticationRejected, "Forbidden:" + principal.Role);
                            logger.LogWarning(
                                "Protected request forbidden for principal {DisplayName} (Role={Role}, MemberId={MemberId}) on {Method} {Path}",
                                principal.DisplayName,
                                principal.Role,
                                principal.MemberId ?? "<master>",
                                request.Method,
                                rawPath);
                            context.Response.StatusCode = StatusCodes.Status403Forbidden;
                            await context.Response.WriteAsJsonAsync(
                                new ApiResult(false, $"Role '{principal.Role}' is not permitted to perform this action."),
                                context.RequestAborted);
                        }
                        // POST /unlock and GET /status have no body at all; no account selectors are accepted.
                        else if (endpoint?.Metadata.GetMetadata<EmptyBodyEndpoint>() is not null && body.Length != 0)
                        {
                            context.Response.StatusCode = StatusCodes.Status400BadRequest;
                            await context.Response.WriteAsJsonAsync(
                                new ApiResult(false, "This endpoint requires an empty body."),
                                context.RequestAborted);
                        }
                        else
                        {
                            await next(context);
                        }

                        var responseBytes = bufferedResponse.ToArray();
                        string responseSignature;
                        if (authResult.SigningKey is { Length: 32 } memberOrMasterKey)
                        {
                            responseSignature = Convert.ToBase64String(
                                RequestSigning.SignResponse(memberOrMasterKey, context.Response.StatusCode, requestNonce!, responseBytes));
                        }
                        else
                        {
                            byte[] fallbackKey;
                            try
                            {
                                fallbackKey = await secrets.ReadAsync(context.RequestAborted);
                            }
                            catch (SecretUnavailableException)
                            {
                                context.Response.Body = originalResponseBody;
                                if (!context.Response.HasStarted)
                                {
                                    context.Response.Clear();
                                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                                    await context.Response.WriteAsJsonAsync(new ApiResult(false, "Unable to sign response."), context.RequestAborted);
                                }
                                return;
                            }

                            try
                            {
                                responseSignature = Convert.ToBase64String(
                                    RequestSigning.SignResponse(fallbackKey, context.Response.StatusCode, requestNonce!, responseBytes));
                            }
                            finally { CryptographicOperations.ZeroMemory(fallbackKey); }
                        }

                        context.Response.Body = originalResponseBody;
                        context.Response.Headers[RequestSigning.ResponseSignatureHeader] = responseSignature;
                        context.Response.ContentLength = responseBytes.Length;
                        if (responseBytes.Length > 0)
                        {
                            await originalResponseBody.WriteAsync(responseBytes, context.RequestAborted);
                        }
                    }
                    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
                    {
                        logger.LogDebug("Protected request aborted by client while handling or writing response");
                    }
                    finally
                    {
                        request.Body = originalRequestBody;
                        context.Response.Body = originalResponseBody;
                    }
                    return;
                }
            }
            finally
            {
                if (authResult.SigningKey is not null)
                {
                    CryptographicOperations.ZeroMemory(authResult.SigningKey);
                }
            }
        }
        audit.Record(SecurityEvent.AuthenticationRejected, failure.ToString());
        if (failure == AuthenticationFailure.Replay) audit.Record(SecurityEvent.ReplayRejected);
        logger.LogWarning("Protected request authentication rejected: {ReasonCode}", failure);
        if (!context.Response.HasStarted)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            try { await context.Response.WriteAsJsonAsync(new ApiResult(false, "Authentication failed."), context.RequestAborted); }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
        }
    }

    private static string? SingleHeader(HttpRequest request, string name) =>
        request.Headers.TryGetValue(name, out var values) && values.Count == 1 ? values[0] : null;

    private static bool TryGetOptionalSingleHeader(HttpRequest request, string name, out string? value)
    {
        if (!request.Headers.TryGetValue(name, out var values))
        {
            value = null;
            return true;
        }

        if (values.Count != 1 || string.IsNullOrWhiteSpace(values[0]))
        {
            value = null;
            return false;
        }

        value = values[0];
        return true;
    }

    private sealed class BoundedMemoryStream(int maxBytes) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            EnsureWithinLimit(count);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            EnsureWithinLimit(buffer.Length);
            base.Write(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            EnsureWithinLimit(count);
            return base.WriteAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            EnsureWithinLimit(buffer.Length);
            return base.WriteAsync(buffer, cancellationToken);
        }

        public override void WriteByte(byte value)
        {
            EnsureWithinLimit(1);
            base.WriteByte(value);
        }

        private void EnsureWithinLimit(int additionalBytes)
        {
            if (Position + additionalBytes > maxBytes)
                throw new InvalidOperationException("Response body exceeded maximum allowed size.");
        }
    }
}
