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
        if (request.QueryString.HasValue || rawPath != request.Path.Value || request.ContentLength > RequestSigning.MaxBodyBytes)
            failure = AuthenticationFailure.Malformed;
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
            try
            {
                failure = await authenticator.AuthenticateAsync(
                    request.Method,
                    rawPath,
                    body,
                    SingleHeader(request, RequestSigning.TimestampHeader),
                    requestNonce,
                    SingleHeader(request, RequestSigning.SignatureHeader),
                    context.RequestAborted,
                    durable: !HttpMethods.IsGet(request.Method));
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                logger.LogDebug("Protected request aborted by client during authentication");
                return;
            }

            if (failure == AuthenticationFailure.None)
            {
                var originalRequestBody = request.Body;
                var originalResponseBody = context.Response.Body;
                using var authenticatedBody = new MemoryStream(body, writable: false);
                using var bufferedResponse = new BoundedMemoryStream(RequestSigning.MaxResponseBodyBytes);
                request.Body = authenticatedBody;
                context.Response.Body = bufferedResponse;
                try
                {
                    // POST /unlock and GET /status have no body at all; no account selectors are accepted.
                    if (context.GetEndpoint()?.Metadata.GetMetadata<EmptyBodyEndpoint>() is not null && body.Length != 0)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await context.Response.WriteAsJsonAsync(new ApiResult(false, "This endpoint requires an empty body."), context.RequestAborted);
                    }
                    else
                    {
                        await next(context);
                    }

                    var responseBytes = bufferedResponse.ToArray();
                    byte[] key;
                    try
                    {
                        key = await secrets.ReadAsync(context.RequestAborted);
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

                    string responseSignature;
                    try
                    {
                        responseSignature = Convert.ToBase64String(
                            RequestSigning.SignResponse(key, context.Response.StatusCode, requestNonce!, responseBytes));
                    }
                    finally { CryptographicOperations.ZeroMemory(key); }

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
