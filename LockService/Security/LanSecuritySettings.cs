using System.Net;

namespace LockService.Security;

public sealed class LanSecuritySettings
{
    public bool Enabled { get; set; }
    public string ListenAddress { get; set; } = "0.0.0.0";
    public int HttpsPort { get; set; } = 42832;
    public string ServerCertificatePath { get; set; } = "";
    public string ServerCertificatePassword { get; set; } = "";
    public string TrustedClientCaPath { get; set; } = "";
    public string[] AllowedClientThumbprints { get; set; } = [];
    public bool RequireClientCertificate { get; set; } = true;
    public bool WebAppEnabled { get; set; } = true;
    public bool FamilyPortalEnabled { get; set; } = false;
    public int FamilyHttpsPort { get; set; } = 42833;

    public void Validate()
    {
        if (!Enabled)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(ListenAddress) || !IPAddress.TryParse(ListenAddress.Trim(), out _))
        {
            throw new InvalidOperationException("Lan:ListenAddress must be a valid IP address.");
        }

        if (HttpsPort is < 1 or > 65535)
        {
            throw new InvalidOperationException("Lan:HttpsPort must be between 1 and 65535.");
        }

        if (FamilyPortalEnabled)
        {
            if (FamilyHttpsPort is < 1 or > 65535)
            {
                throw new InvalidOperationException("Lan:FamilyHttpsPort must be between 1 and 65535.");
            }

            if (FamilyHttpsPort == HttpsPort)
            {
                throw new InvalidOperationException("Lan:FamilyHttpsPort must be different from Lan:HttpsPort.");
            }
        }

        if (string.IsNullOrWhiteSpace(ServerCertificatePath))
        {
            throw new InvalidOperationException("Lan:ServerCertificatePath is required when LAN HTTPS is enabled. Plaintext HTTP is never permitted on LAN.");
        }

        ServerCertificatePath = Environment.ExpandEnvironmentVariables(ServerCertificatePath.Trim());
        if (!Path.IsPathFullyQualified(ServerCertificatePath))
        {
            throw new InvalidOperationException("Lan:ServerCertificatePath must be an absolute file path.");
        }

        if (!File.Exists(ServerCertificatePath))
        {
            throw new InvalidOperationException($"Lan:ServerCertificatePath file does not exist: '{ServerCertificatePath}'.");
        }

        var hasCa = false;
        if (!string.IsNullOrWhiteSpace(TrustedClientCaPath))
        {
            TrustedClientCaPath = Environment.ExpandEnvironmentVariables(TrustedClientCaPath.Trim());
            if (!Path.IsPathFullyQualified(TrustedClientCaPath))
            {
                throw new InvalidOperationException("Lan:TrustedClientCaPath must be an absolute file path.");
            }

            if (!File.Exists(TrustedClientCaPath))
            {
                throw new InvalidOperationException($"Lan:TrustedClientCaPath file does not exist: '{TrustedClientCaPath}'.");
            }

            hasCa = true;
        }

        var validThumbprintCount = 0;
        if (AllowedClientThumbprints is not null)
        {
            foreach (var raw in AllowedClientThumbprints)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                if (!IsValidThumbprint(raw))
                {
                    throw new InvalidOperationException(
                        $"Lan:AllowedClientThumbprints contains an invalid thumbprint '{raw}'. Provide a 40-character SHA-1 or 64-character SHA-256 hex thumbprint.");
                }

                validThumbprintCount++;
            }
        }

        if (RequireClientCertificate && !hasCa && validThumbprintCount == 0)
        {
            throw new InvalidOperationException(
                "When Lan:RequireClientCertificate is true, configure an existing Lan:TrustedClientCaPath or at least one valid thumbprint in Lan:AllowedClientThumbprints.");
        }
    }

    public static string NormalizeThumbprint(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var chars = new char[value.Length];
        var length = 0;
        foreach (var ch in value)
        {
            if (ch is ':' or ' ' or '\t' or '\r' or '\n')
            {
                continue;
            }

            chars[length++] = char.ToUpperInvariant(ch);
        }

        return new string(chars, 0, length);
    }

    public static bool IsValidThumbprint(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var normalized = NormalizeThumbprint(value);
        if (normalized.Length is not (40 or 64))
        {
            return false;
        }

        foreach (var ch in normalized)
        {
            if (!Uri.IsHexDigit(ch))
            {
                return false;
            }
        }

        return true;
    }
}
