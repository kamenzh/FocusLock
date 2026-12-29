using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace LockService.Security;

public static class LanKestrelConfigurator
{
    public const string ServerCertPasswordEnvVar = "Lan__ServerCertificatePassword";
    private static readonly Oid ClientAuthenticationEku = new("1.3.6.1.5.5.7.3.2");

    public static bool ValidateClientCertificate(
        X509Certificate2? clientCert,
        LanSecuritySettings settings,
        X509Certificate2? caCert) =>
        ValidateClientCertificate(clientCert, settings, caCert, utcNow: null);

    public static bool ValidateClientCertificate(
        X509Certificate2? clientCert,
        LanSecuritySettings settings,
        X509Certificate2? caCert,
        DateTimeOffset? utcNow)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (clientCert is null)
        {
            return false;
        }

        var nowUtc = (utcNow ?? DateTimeOffset.UtcNow).UtcDateTime;
        if (nowUtc < clientCert.NotBefore.ToUniversalTime() || nowUtc > clientCert.NotAfter.ToUniversalTime())
        {
            return false;
        }

        if (!HasValidClientAuthenticationEku(clientCert))
        {
            return false;
        }

        var configuredThumbprints = GetNormalizedThumbprints(settings);
        if (settings.RequireClientCertificate && caCert is null && configuredThumbprints.Count == 0)
        {
            return false;
        }

        if (configuredThumbprints.Count > 0)
        {
            var sha1 = clientCert.GetCertHashString(HashAlgorithmName.SHA1);
            var sha256 = clientCert.GetCertHashString(HashAlgorithmName.SHA256);
            var matched = false;
            foreach (var allowed in configuredThumbprints)
            {
                if ((allowed.Length == 40 && string.Equals(sha1, allowed, StringComparison.OrdinalIgnoreCase)) ||
                    (allowed.Length == 64 && string.Equals(sha256, allowed, StringComparison.OrdinalIgnoreCase)))
                {
                    matched = true;
                    break;
                }
            }

            if (!matched)
            {
                return false;
            }
        }

        if (caCert is not null)
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(caCert);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.VerificationTime = nowUtc.ToLocalTime();
            chain.ChainPolicy.ApplicationPolicy.Add(ClientAuthenticationEku);
            if (!chain.Build(clientCert))
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasValidClientAuthenticationEku(X509Certificate2 cert)
    {
        var hasEkuExtension = false;
        foreach (var extension in cert.Extensions)
        {
            if (extension is X509EnhancedKeyUsageExtension eku)
            {
                hasEkuExtension = true;
                foreach (var oid in eku.EnhancedKeyUsages)
                {
                    if (string.Equals(oid.Value, ClientAuthenticationEku.Value, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }
        }

        // If an EKU extension is present, it MUST include Client Authentication (1.3.6.1.5.5.7.3.2).
        return !hasEkuExtension;
    }

    public static void ConfigureLanEndpoint(
        KestrelServerOptions options,
        LanSecuritySettings settings,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(settings);

        if (!settings.Enabled)
        {
            return;
        }

        settings.Validate();

        var password = string.IsNullOrEmpty(settings.ServerCertificatePassword)
            ? Environment.GetEnvironmentVariable(ServerCertPasswordEnvVar)
            : settings.ServerCertificatePassword;

        var serverCert = X509CertificateLoader.LoadPkcs12FromFile(
            settings.ServerCertificatePath,
            string.IsNullOrEmpty(password) ? null : password,
            X509KeyStorageFlags.DefaultKeySet);

        if (!serverCert.HasPrivateKey)
        {
            serverCert.Dispose();
            throw new InvalidOperationException("LAN server certificate must include a private key (.pfx).");
        }

        X509Certificate2? caCert = null;
        if (!string.IsNullOrWhiteSpace(settings.TrustedClientCaPath))
        {
            try
            {
                caCert = X509CertificateLoader.LoadCertificateFromFile(settings.TrustedClientCaPath);
            }
            catch
            {
                serverCert.Dispose();
                throw;
            }
        }

        var listenIp = IPAddress.Parse(settings.ListenAddress.Trim());
        options.Listen(listenIp, settings.HttpsPort, listenOptions =>
        {
            listenOptions.UseHttps(httpsOptions =>
            {
                httpsOptions.ServerCertificate = serverCert;
                httpsOptions.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
                httpsOptions.ClientCertificateMode = settings.RequireClientCertificate
                    ? ClientCertificateMode.RequireCertificate
                    : ClientCertificateMode.NoCertificate;

                if (settings.RequireClientCertificate)
                {
                    httpsOptions.ClientCertificateValidation = (cert, _, _) =>
                    {
                        var isValid = ValidateClientCertificate(cert, settings, caCert);
                        if (!isValid)
                        {
                            logger?.LogWarning(
                                "Rejected LAN client certificate (Subject={Subject}, Thumbprint={Thumbprint})",
                                cert?.Subject ?? "<none>",
                                cert?.Thumbprint ?? "<none>");
                        }

                        return isValid;
                    };
                }
            });
        });

        logger?.LogInformation(
            "Configured opt-in LAN HTTPS endpoint on https://{Address}:{Port} (RequireClientCertificate={RequireClientCertificate}, WebAppEnabled={WebAppEnabled})",
            listenIp,
            settings.HttpsPort,
            settings.RequireClientCertificate,
            settings.WebAppEnabled);

        if (settings.FamilyPortalEnabled)
        {
            options.Listen(listenIp, settings.FamilyHttpsPort, listenOptions =>
            {
                listenOptions.UseHttps(httpsOptions =>
                {
                    httpsOptions.ServerCertificate = serverCert;
                    httpsOptions.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
                    httpsOptions.ClientCertificateMode = ClientCertificateMode.NoCertificate;
                });
            });

            logger?.LogInformation(
                "Configured opt-in Family HTTPS portal endpoint on https://{Address}:{Port} (ClientCertificateMode=NoCertificate; relies on TLS 1.2/1.3 + per-member 256-bit HMAC authentication)",
                listenIp,
                settings.FamilyHttpsPort);
        }
    }

    private static List<string> GetNormalizedThumbprints(LanSecuritySettings settings)
    {
        var list = new List<string>();
        if (settings.AllowedClientThumbprints is null)
        {
            return list;
        }

        foreach (var raw in settings.AllowedClientThumbprints)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var normalized = LanSecuritySettings.NormalizeThumbprint(raw);
            if (normalized.Length is 40 or 64)
            {
                list.Add(normalized);
            }
        }

        return list;
    }
}
