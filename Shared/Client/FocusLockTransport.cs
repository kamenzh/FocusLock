using System.IO.Pipes;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace FocusLock.Client;

public static class FocusLockTransport
{
    public const string DefaultPipeName = "FocusLockControl";

    public static HttpClient CreateLoopbackHttpClient(string host = "127.0.0.1", int port = 42831, TimeSpan? timeout = null)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
        return new HttpClient(handler)
        {
            BaseAddress = new UriBuilder(Uri.UriSchemeHttp, host, port).Uri,
            Timeout = timeout ?? TimeSpan.FromSeconds(5)
        };
    }

    public static HttpClient CreateNamedPipeHttpClient(string pipeName = DefaultPipeName, TimeSpan? timeout = null)
    {
        if (string.IsNullOrWhiteSpace(pipeName) || pipeName.Any(c => c is '\\' or '/' or ':'))
            throw new ArgumentException("Pipe name must be a simple local pipe identifier.", nameof(pipeName));

        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectCallback = async (_, ct) =>
            {
                var stream = new NamedPipeClientStream(
                    serverName: ".",
                    pipeName: pipeName,
                    direction: PipeDirection.InOut,
                    options: PipeOptions.Asynchronous);
                try
                {
                    await stream.ConnectAsync(ct);
                    return stream;
                }
                catch
                {
                    await stream.DisposeAsync();
                    throw;
                }
            }
        };

        return new HttpClient(handler)
        {
            BaseAddress = new Uri("http://localhost"),
            Timeout = timeout ?? TimeSpan.FromSeconds(5)
        };
    }

    public static HttpClient CreateMtlsHttpClient(
        Uri baseAddress,
        X509Certificate2 clientCertificate,
        string? expectedServerThumbprint = null,
        X509Certificate2? caCertificate = null,
        TimeSpan? timeout = null)
    {
        if (!string.Equals(baseAddress.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("LAN mTLS transport requires an HTTPS base address.", nameof(baseAddress));
        if (string.IsNullOrWhiteSpace(expectedServerThumbprint) && caCertificate is null)
            throw new ArgumentException("Provide either an expected server thumbprint or a trusted CA certificate.");

        var normalizedThumbprint = NormalizeThumbprint(expectedServerThumbprint);
        if (!string.IsNullOrWhiteSpace(normalizedThumbprint) &&
            ((normalizedThumbprint.Length != 40 && normalizedThumbprint.Length != 64) || !normalizedThumbprint.All(Uri.IsHexDigit)))
        {
            throw new ArgumentException(
                "Expected server thumbprint must be a 40-character SHA-1 or 64-character SHA-256 hex string.",
                nameof(expectedServerThumbprint));
        }

        var ssl = new SslClientAuthenticationOptions
        {
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            ClientCertificates = new X509CertificateCollection { clientCertificate },
            RemoteCertificateValidationCallback = (_, certificate, _, sslPolicyErrors) =>
                ValidateServerCertificateCore(certificate, normalizedThumbprint, caCertificate, sslPolicyErrors)
        };

        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            SslOptions = ssl,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };

        return new HttpClient(handler)
        {
            BaseAddress = baseAddress,
            Timeout = timeout ?? TimeSpan.FromSeconds(8)
        };
    }

    public static bool ValidateServerCertificate(
        X509Certificate? certificate,
        string? expectedServerThumbprint = null,
        X509Certificate2? caCertificate = null,
        SslPolicyErrors sslPolicyErrors = SslPolicyErrors.None)
    {
        var normalizedThumbprint = NormalizeThumbprint(expectedServerThumbprint);
        return ValidateServerCertificateCore(certificate, normalizedThumbprint, caCertificate, sslPolicyErrors);
    }

    private static string? NormalizeThumbprint(string? thumbprint) =>
        thumbprint?
            .Replace(":", "", StringComparison.Ordinal)
            .Replace(" ", "", StringComparison.Ordinal)
            .Trim();

    private static bool ValidateServerCertificateCore(
        X509Certificate? certificate,
        string? normalizedThumbprint,
        X509Certificate2? caCertificate,
        SslPolicyErrors sslPolicyErrors)
    {
        if (certificate is null) return false;
        using var serverCert = new X509Certificate2(certificate);

        if (!string.IsNullOrWhiteSpace(normalizedThumbprint))
        {
            var thumbMatches = normalizedThumbprint.Length switch
            {
                40 => string.Equals(serverCert.GetCertHashString(HashAlgorithmName.SHA1), normalizedThumbprint, StringComparison.OrdinalIgnoreCase),
                64 => string.Equals(serverCert.GetCertHashString(HashAlgorithmName.SHA256), normalizedThumbprint, StringComparison.OrdinalIgnoreCase),
                _ => false
            };
            if (!thumbMatches) return false;
            if (caCertificate is null) return true;
        }

        if (caCertificate is not null)
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(caCertificate);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            return chain.Build(serverCert);
        }

        return sslPolicyErrors == SslPolicyErrors.None;
    }
}
