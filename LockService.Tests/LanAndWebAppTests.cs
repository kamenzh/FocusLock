using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FocusLock.Security;
using LockService;
using LockService.Security;
using LockService.WebApp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LockService.Tests;

public sealed class LanAndWebAppTests
{
    [Fact]
    public void LanSettingsDisabledByDefaultPassesValidationWithoutCerts()
    {
        var settings = new LanSecuritySettings();
        Assert.False(settings.Enabled);
        Assert.True(settings.RequireClientCertificate);
        Assert.True(settings.WebAppEnabled);
        Assert.Equal("0.0.0.0", settings.ListenAddress);
        Assert.Equal(42832, settings.HttpsPort);

        settings.Validate();
    }

    [Theory]
    [InlineData("not-an-ip")]
    [InlineData("")]
    [InlineData("999.999.999.999")]
    public void LanSettingsEnabledRejectsInvalidListenAddress(string address)
    {
        using var temp = new TempDir();
        var serverPfx = temp.CreateDummyFile("server.pfx");
        var settings = new LanSecuritySettings
        {
            Enabled = true,
            ListenAddress = address,
            ServerCertificatePath = serverPfx,
            AllowedClientThumbprints = [new string('A', 40)]
        };

        Assert.Throws<InvalidOperationException>(() => settings.Validate());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    public void LanSettingsEnabledRejectsInvalidPort(int port)
    {
        using var temp = new TempDir();
        var serverPfx = temp.CreateDummyFile("server.pfx");
        var settings = new LanSecuritySettings
        {
            Enabled = true,
            HttpsPort = port,
            ServerCertificatePath = serverPfx,
            AllowedClientThumbprints = [new string('A', 40)]
        };

        Assert.Throws<InvalidOperationException>(() => settings.Validate());
    }

    [Theory]
    [InlineData("")]
    [InlineData("relative\\server.pfx")]
    [InlineData("C:\\FocusLock\\DoesNotExist\\missing-server.pfx")]
    public void LanSettingsEnabledRejectsMissingOrRelativeServerCert(string certPath)
    {
        var settings = new LanSecuritySettings
        {
            Enabled = true,
            ServerCertificatePath = certPath,
            AllowedClientThumbprints = [new string('A', 40)]
        };

        Assert.Throws<InvalidOperationException>(() => settings.Validate());
    }

    [Fact]
    public void LanSettingsEnabledWithClientCertRequiredRejectsMissingCaAndThumbprints()
    {
        using var temp = new TempDir();
        var serverPfx = temp.CreateDummyFile("server.pfx");
        var settings = new LanSecuritySettings
        {
            Enabled = true,
            ServerCertificatePath = serverPfx,
            RequireClientCertificate = true,
            TrustedClientCaPath = "",
            AllowedClientThumbprints = []
        };

        Assert.Throws<InvalidOperationException>(() => settings.Validate());
    }

    [Fact]
    public void LanSettingsEnabledRejectsMalformedThumbprintAndMissingCaFile()
    {
        using var temp = new TempDir();
        var serverPfx = temp.CreateDummyFile("server.pfx");

        var badThumb = new LanSecuritySettings
        {
            Enabled = true,
            ServerCertificatePath = serverPfx,
            AllowedClientThumbprints = ["NOT-HEX-THUMBPRINT"]
        };
        Assert.Throws<InvalidOperationException>(() => badThumb.Validate());

        var missingCa = new LanSecuritySettings
        {
            Enabled = true,
            ServerCertificatePath = serverPfx,
            TrustedClientCaPath = Path.Combine(temp.Path, "missing-ca.cer")
        };
        Assert.Throws<InvalidOperationException>(() => missingCa.Validate());
    }

    [Fact]
    public void LanSettingsEnabledAcceptsValidServerCertWithThumbprintOrCa()
    {
        using var temp = new TempDir();
        var serverPfx = temp.CreateDummyFile("server.pfx");
        var caCer = temp.CreateDummyFile("ca.cer");

        var withThumbprint = new LanSecuritySettings
        {
            Enabled = true,
            ServerCertificatePath = serverPfx,
            RequireClientCertificate = true,
            AllowedClientThumbprints = ["aa:bb:cc:dd:ee:ff:00:11:22:33:44:55:66:77:88:99:aa:bb:cc:dd"]
        };
        withThumbprint.Validate();

        var withCa = new LanSecuritySettings
        {
            Enabled = true,
            ServerCertificatePath = serverPfx,
            RequireClientCertificate = true,
            TrustedClientCaPath = caCer
        };
        withCa.Validate();

        var withoutMtls = new LanSecuritySettings
        {
            Enabled = true,
            ServerCertificatePath = serverPfx,
            RequireClientCertificate = false
        };
        withoutMtls.Validate();
    }

    [Fact]
    public void ValidateClientCertificateAcceptsValidCaSignedClientCert()
    {
        using var pki = EphemeralPki.Create();
        var settings = new LanSecuritySettings { Enabled = true, RequireClientCertificate = true };

        Assert.True(LanKestrelConfigurator.ValidateClientCertificate(pki.ClientCert, settings, pki.CaCert));
    }

    [Fact]
    public void ValidateClientCertificateRejectsNullUntrustedExpiredAndMismatchedThumbprint()
    {
        using var pki = EphemeralPki.Create();
        var caOnlySettings = new LanSecuritySettings { Enabled = true, RequireClientCertificate = true };

        // Null certificate is rejected.
        Assert.False(LanKestrelConfigurator.ValidateClientCertificate(null, caOnlySettings, pki.CaCert));

        // Untrusted self-signed client certificate is rejected against our private CA.
        Assert.False(LanKestrelConfigurator.ValidateClientCertificate(pki.UntrustedSelfSignedCert, caOnlySettings, pki.CaCert));

        // Expired certificate is rejected even when signed by the trusted CA.
        Assert.False(LanKestrelConfigurator.ValidateClientCertificate(pki.ExpiredClientCert, caOnlySettings, pki.CaCert));

        // Future certificate evaluated before NotBefore is rejected.
        Assert.False(LanKestrelConfigurator.ValidateClientCertificate(
            pki.ClientCert,
            caOnlySettings,
            pki.CaCert,
            utcNow: pki.ClientCert.NotBefore.ToUniversalTime().AddMinutes(-10)));

        // Mismatched pinned thumbprint is rejected even when CA chain is valid.
        var wrongPinSettings = new LanSecuritySettings
        {
            Enabled = true,
            RequireClientCertificate = true,
            AllowedClientThumbprints = [new string('0', 40)]
        };
        Assert.False(LanKestrelConfigurator.ValidateClientCertificate(pki.ClientCert, wrongPinSettings, pki.CaCert));

        // Fail-closed when RequireClientCertificate=true and neither CA nor thumbprint is supplied.
        Assert.False(LanKestrelConfigurator.ValidateClientCertificate(pki.ClientCert, caOnlySettings, caCert: null));
    }

    [Fact]
    public void ValidateClientCertificateAcceptsMatchingPinnedSha1AndSha256Thumbprints()
    {
        using var pki = EphemeralPki.Create();

        var sha1WithColons = string.Join(':', Enumerable.Range(0, pki.ClientCert.Thumbprint.Length / 2)
            .Select(i => pki.ClientCert.Thumbprint.Substring(i * 2, 2).ToLowerInvariant()));
        var sha1Settings = new LanSecuritySettings
        {
            Enabled = true,
            RequireClientCertificate = true,
            AllowedClientThumbprints = [sha1WithColons]
        };
        Assert.True(LanKestrelConfigurator.ValidateClientCertificate(pki.ClientCert, sha1Settings, caCert: null));

        var sha256 = pki.ClientCert.GetCertHashString(HashAlgorithmName.SHA256);
        var sha256WithSpaces = $" {sha256[..32].ToLowerInvariant()} {sha256[32..].ToUpperInvariant()} ";
        var sha256Settings = new LanSecuritySettings
        {
            Enabled = true,
            RequireClientCertificate = true,
            AllowedClientThumbprints = [sha256WithSpaces]
        };
        Assert.True(LanKestrelConfigurator.ValidateClientCertificate(pki.ClientCert, sha256Settings, pki.CaCert));
    }

    [Fact]
    public async Task ConfigureLanEndpointBindsHttpsWithPfxAndDerOrPemCa()
    {
        using var temp = new TempDir();
        using var pki = EphemeralPki.Create();

        var password = "FocusLock-Test-Pfx-Password!";
        var serverPfxPath = Path.Combine(temp.Path, "server.pfx");
        File.WriteAllBytes(serverPfxPath, pki.ServerCert.Export(X509ContentType.Pfx, password));

        var caDerPath = Path.Combine(temp.Path, "ca.cer");
        File.WriteAllBytes(caDerPath, pki.CaCert.Export(X509ContentType.Cert));

        var caPemPath = Path.Combine(temp.Path, "ca.pem");
        File.WriteAllText(caPemPath, pki.CaCert.ExportCertificatePem());

        static async Task ConfigureWithKestrelAsync(LanSecuritySettings lanSettings)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options =>
                LanKestrelConfigurator.ConfigureLanEndpoint(options, lanSettings, NullLogger.Instance));
            await using var app = builder.Build();
            _ = app.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value;
        }

        var derSettings = new LanSecuritySettings
        {
            Enabled = true,
            ListenAddress = "127.0.0.1",
            HttpsPort = 42891,
            ServerCertificatePath = serverPfxPath,
            ServerCertificatePassword = password,
            TrustedClientCaPath = caDerPath,
            RequireClientCertificate = true
        };
        await ConfigureWithKestrelAsync(derSettings);

        var pemSettings = new LanSecuritySettings
        {
            Enabled = true,
            ListenAddress = "127.0.0.1",
            HttpsPort = 42892,
            ServerCertificatePath = serverPfxPath,
            ServerCertificatePassword = password,
            TrustedClientCaPath = caPemPath,
            RequireClientCertificate = true
        };
        await ConfigureWithKestrelAsync(pemSettings);

        // Disabled settings leave Kestrel untouched without requiring certs.
        await ConfigureWithKestrelAsync(new LanSecuritySettings { Enabled = false });

        // Password falls back to Lan__ServerCertificatePassword environment variable when property is empty.
        var previousEnv = Environment.GetEnvironmentVariable(LanKestrelConfigurator.ServerCertPasswordEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(LanKestrelConfigurator.ServerCertPasswordEnvVar, password);
            var envPasswordSettings = new LanSecuritySettings
            {
                Enabled = true,
                ListenAddress = "127.0.0.1",
                HttpsPort = 42893,
                ServerCertificatePath = serverPfxPath,
                ServerCertificatePassword = "",
                TrustedClientCaPath = caDerPath,
                RequireClientCertificate = true
            };
            await ConfigureWithKestrelAsync(envPasswordSettings);
        }
        finally
        {
            Environment.SetEnvironmentVariable(LanKestrelConfigurator.ServerCertPasswordEnvVar, previousEnv);
        }
    }

    [Fact]
    public async Task WebAppRoutesServePwaShellManifestServiceWorkerAndIconWithStrictHeaders()
    {
        await using var host = await WebAppHostFixture.StartAsync(webAppEnabled: true);

        // 1. /app HTML shell
        using var appResponse = await host.Http.GetAsync("/app");
        Assert.Equal(HttpStatusCode.OK, appResponse.StatusCode);
        Assert.Equal("text/html", appResponse.Content.Headers.ContentType?.MediaType);
        Assert.Equal("utf-8", appResponse.Content.Headers.ContentType?.CharSet);
        AssertStrictSecurityHeaders(appResponse);
        Assert.Equal("no-store", appResponse.Headers.CacheControl?.ToString());

        var html = await appResponse.Content.ReadAsStringAsync();
        Assert.Contains("FocusLock-HMAC-SHA256-v1", html, StringComparison.Ordinal);
        Assert.Contains("FocusLock-HMAC-SHA256-Response-v1", html, StringComparison.Ordinal);
        Assert.Contains("X-FocusLock-Response-Signature", html, StringComparison.Ordinal);
        Assert.Contains("crypto.subtle", html, StringComparison.Ordinal);
        Assert.Contains("sessionStorage", html, StringComparison.Ordinal);
        Assert.Contains("tab-control", html, StringComparison.Ordinal);
        Assert.Contains("tab-schedule", html, StringComparison.Ordinal);
        Assert.Contains("tab-quota", html, StringComparison.Ordinal);
        Assert.Contains("tab-audit", html, StringComparison.Ordinal);

        // 2. /app/manifest.json
        using var manifestResponse = await host.Http.GetAsync("/app/manifest.json");
        Assert.Equal(HttpStatusCode.OK, manifestResponse.StatusCode);
        Assert.Equal("application/manifest+json", manifestResponse.Content.Headers.ContentType?.MediaType);
        AssertStrictSecurityHeaders(manifestResponse);

        using var manifestDoc = JsonDocument.Parse(await manifestResponse.Content.ReadAsStringAsync());
        Assert.Equal("FocusLock", manifestDoc.RootElement.GetProperty("name").GetString());
        Assert.Equal("standalone", manifestDoc.RootElement.GetProperty("display").GetString());
        Assert.Equal("#0F172A", manifestDoc.RootElement.GetProperty("theme_color").GetString());
        Assert.Equal("#0B1120", manifestDoc.RootElement.GetProperty("background_color").GetString());
        Assert.Equal("/app/icon.svg", manifestDoc.RootElement.GetProperty("icons")[0].GetProperty("src").GetString());

        // 3. /app/sw.js
        using var swResponse = await host.Http.GetAsync("/app/sw.js");
        Assert.Equal(HttpStatusCode.OK, swResponse.StatusCode);
        Assert.Equal("application/javascript", swResponse.Content.Headers.ContentType?.MediaType);
        AssertStrictSecurityHeaders(swResponse);
        Assert.Equal("no-cache", swResponse.Headers.CacheControl?.ToString());
        Assert.Equal("/app", Assert.Single(swResponse.Headers.GetValues("Service-Worker-Allowed")));

        var swJs = await swResponse.Content.ReadAsStringAsync();
        Assert.Contains("/api/", swJs, StringComparison.Ordinal);
        Assert.Contains("SHELL_ASSETS", swJs, StringComparison.Ordinal);

        // 4. /app/icon.svg
        using var iconResponse = await host.Http.GetAsync("/app/icon.svg");
        Assert.Equal(HttpStatusCode.OK, iconResponse.StatusCode);
        Assert.Equal("image/svg+xml", iconResponse.Content.Headers.ContentType?.MediaType);
        AssertStrictSecurityHeaders(iconResponse);

        var svgXml = XDocument.Parse(await iconResponse.Content.ReadAsStringAsync());
        Assert.Equal("svg", svgXml.Root?.Name.LocalName);

        // Protected API remains fail-closed even when /app is mapped publicly.
        using var statusResponse = await host.Http.GetAsync("/api/status");
        Assert.Equal(HttpStatusCode.Unauthorized, statusResponse.StatusCode);
    }

    [Theory]
    [InlineData("/app")]
    [InlineData("/app/manifest.json")]
    [InlineData("/app/sw.js")]
    [InlineData("/app/icon.svg")]
    public async Task WebAppDisabledReturns404ForAllRoutes(string path)
    {
        await using var host = await WebAppHostFixture.StartAsync(webAppEnabled: false);
        using var response = await host.Http.GetAsync(path);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public void WebAppCspAllowsSameOriginWorkersAndIndexHtmlAvoidsSvgClassNameAssignment()
    {
        Assert.Contains("worker-src 'self'", WebAppEndpoints.ContentSecurityPolicy, StringComparison.Ordinal);

        var html = WebAppAssets.IndexHtml;
        var scriptMatch = Regex.Match(html, "<script>([\\s\\S]*?)</script>", RegexOptions.Singleline);
        Assert.True(scriptMatch.Success, "Expected inline <script> block in WebAppAssets.IndexHtml.");
        var script = scriptMatch.Groups[1].Value;

        // Finding #5: SVG elements expose SVGAnimatedString for .className, so assigning .className throws.
        Assert.DoesNotMatch(new Regex(@"\b(?:circle|ringProgress|svg)\s*\.\s*className\s*="), script);
        Assert.Contains("circle.setAttribute('class', 'ring-progress unlocked')", script, StringComparison.Ordinal);
        Assert.Contains("circle.setAttribute('class', 'ring-progress grace')", script, StringComparison.Ordinal);
        Assert.Contains("circle.setAttribute('class', 'ring-progress locked')", script, StringComparison.Ordinal);

        // Finding #19: service worker registration keeps scope '/app' and surfaces failure instead of silently swallowing.
        Assert.Contains("navigator.serviceWorker.register('/app/sw.js', { scope: '/app' })", script, StringComparison.Ordinal);
        Assert.DoesNotContain(".register('/app/sw.js', { scope: '/app' }).catch(() => {})", script, StringComparison.Ordinal);
        Assert.Contains("console.warn('FocusLock service worker registration failed:'", script, StringComparison.Ordinal);
    }

    [Fact]
    public void WebAppIndexHtmlHandlesHttp429BeforeSignatureCheckAndPreservesScheduleDraftEdits()
    {
        var html = WebAppAssets.IndexHtml;
        var scriptMatch = Regex.Match(html, "<script>([\\s\\S]*?)</script>", RegexOptions.Singleline);
        Assert.True(scriptMatch.Success, "Expected inline <script> block in WebAppAssets.IndexHtml.");
        var script = scriptMatch.Groups[1].Value;

        // Finding #18: HTTP 429 must be handled BEFORE reading/trusting body or requiring response signature.
        var idx429 = script.IndexOf("if (response.status === 429)", StringComparison.Ordinal);
        var idxAuth = script.IndexOf("if (response.status === 401 || response.status === 403)", StringComparison.Ordinal);
        var idxBody = script.IndexOf("await response.arrayBuffer()", StringComparison.Ordinal);
        var idxSig = script.IndexOf("response.headers.get('X-FocusLock-Response-Signature')", StringComparison.Ordinal);

        Assert.True(idx429 >= 0, "Expected explicit 429 status check in signedApiRequest.");
        Assert.True(idx429 < idxAuth, "429 check must occur before 401/403 authentication check.");
        Assert.True(idx429 < idxBody, "429 check must occur before reading response body.");
        Assert.True(idx429 < idxSig, "429 check must occur before requiring X-FocusLock-Response-Signature.");
        Assert.Contains("class RateLimitError", script, StringComparison.Ordinal);
        Assert.Contains("scheduleNextPoll(nextDelayMs)", script, StringComparison.Ordinal);
        Assert.Contains("err.isRateLimit", script, StringComparison.Ordinal);

        // Finding #14: schedule enabled checkbox and timezone input immediately sync into in-memory draft model.
        Assert.Contains("$('scheduleEnabledChk').addEventListener('change'", script, StringComparison.Ordinal);
        Assert.Contains("state.schedule.enabled = !!e.target.checked", script, StringComparison.Ordinal);
        Assert.Contains("$('scheduleTzInput').addEventListener('input'", script, StringComparison.Ordinal);
        Assert.Contains("state.schedule.timeZoneId = e.target.value", script, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("scripts\\New-FocusLockLanCerts.ps1")]
    [InlineData("scripts\\Set-FocusLockFirewall.ps1")]
    [InlineData("scripts\\Install-FocusLockService.ps1")]
    [InlineData("scripts\\Uninstall-FocusLockService.ps1")]
    [InlineData("scripts\\Recover-TargetAccount.ps1")]
    public void PowerShellScriptsHaveZeroSyntaxParseErrors(string relativeScriptPath)
    {
        var repoRoot = FindRepoRoot();
        var scriptPath = Path.Combine(repoRoot, relativeScriptPath);
        Assert.True(File.Exists(scriptPath), $"Expected PowerShell script at '{scriptPath}'.");

        var escaped = scriptPath.Replace("'", "''", StringComparison.Ordinal);
        var command =
            "$tokens = $null; $errors = $null; " +
            $"[void][System.Management.Automation.Language.Parser]::ParseFile('{escaped}', [ref]$tokens, [ref]$errors); " +
            "if ($errors -and $errors.Count -gt 0) { $errors | ForEach-Object { [Console]::Error.WriteLine($_.ToString()) }; exit 1 }";

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(command);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start powershell.exe.");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(15000), "PowerShell parser timed out.");
        Assert.True(process.ExitCode == 0, $"PowerShell parse failed for {relativeScriptPath}: {stderr} {stdout}");
    }

    private static void AssertStrictSecurityHeaders(HttpResponseMessage response)
    {
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("DENY", Assert.Single(response.Headers.GetValues("X-Frame-Options")));
        Assert.Equal("no-referrer", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
        var csp = Assert.Single(response.Headers.GetValues("Content-Security-Policy"));
        Assert.Equal(WebAppEndpoints.ContentSecurityPolicy, csp);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "FocusLock.sln")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate FocusLock.sln from test base directory.");
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "FocusLockLanTests_" + Guid.NewGuid().ToString("N"));

        public TempDir() => Directory.CreateDirectory(Path);

        public string CreateDummyFile(string fileName)
        {
            var full = System.IO.Path.Combine(Path, fileName);
            File.WriteAllText(full, "placeholder");
            return full;
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup of temp test directory.
            }
        }
    }

    private sealed class EphemeralPki : IDisposable
    {
        public X509Certificate2 CaCert { get; }
        public X509Certificate2 ServerCert { get; }
        public X509Certificate2 ClientCert { get; }
        public X509Certificate2 ExpiredClientCert { get; }
        public X509Certificate2 UntrustedSelfSignedCert { get; }

        private EphemeralPki(
            X509Certificate2 caCert,
            X509Certificate2 serverCert,
            X509Certificate2 clientCert,
            X509Certificate2 expiredClientCert,
            X509Certificate2 untrustedSelfSignedCert)
        {
            CaCert = caCert;
            ServerCert = serverCert;
            ClientCert = clientCert;
            ExpiredClientCert = expiredClientCert;
            UntrustedSelfSignedCert = untrustedSelfSignedCert;
        }

        public static EphemeralPki Create()
        {
            var now = DateTimeOffset.UtcNow;

            using var caKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var caReq = new CertificateRequest("CN=FocusLock Test Root CA", caKey, HashAlgorithmName.SHA256);
            caReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
            caReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            caReq.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(caReq.PublicKey, false));
            var caCert = caReq.CreateSelfSigned(now.AddDays(-10), now.AddYears(2));

            using var serverKey = RSA.Create(2048);
            var serverReq = new CertificateRequest("CN=localhost", serverKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            serverReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            serverReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
            serverReq.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName("localhost");
            san.AddIpAddress(IPAddress.Loopback);
            serverReq.CertificateExtensions.Add(san.Build());
            var caSigner = X509SignatureGenerator.CreateForECDsa(caKey);
            using var serverPub = serverReq.Create(caCert.SubjectName, caSigner, now.AddDays(-1), now.AddDays(90), RandomNumberGenerator.GetBytes(16));
            var serverCert = serverPub.CopyWithPrivateKey(serverKey);

            using var clientKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var clientReq = new CertificateRequest("CN=FocusLock-Test-Admin", clientKey, HashAlgorithmName.SHA256);
            clientReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            clientReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            clientReq.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.2")], false));
            using var clientPub = clientReq.Create(caCert, now.AddDays(-1), now.AddDays(90), RandomNumberGenerator.GetBytes(16));
            var clientCert = clientPub.CopyWithPrivateKey(clientKey);

            using var expiredKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var expiredReq = new CertificateRequest("CN=FocusLock-Expired-Admin", expiredKey, HashAlgorithmName.SHA256);
            expiredReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            expiredReq.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.2")], false));
            using var expiredPub = expiredReq.Create(caCert, now.AddDays(-5), now.AddDays(-1), RandomNumberGenerator.GetBytes(16));
            var expiredClientCert = expiredPub.CopyWithPrivateKey(expiredKey);

            using var rogueKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var rogueReq = new CertificateRequest("CN=Untrusted-Client", rogueKey, HashAlgorithmName.SHA256);
            rogueReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            var untrustedSelfSignedCert = rogueReq.CreateSelfSigned(now.AddDays(-1), now.AddDays(30));

            return new EphemeralPki(caCert, serverCert, clientCert, expiredClientCert, untrustedSelfSignedCert);
        }

        public void Dispose()
        {
            CaCert.Dispose();
            ServerCert.Dispose();
            ClientCert.Dispose();
            ExpiredClientCert.Dispose();
            UntrustedSelfSignedCert.Dispose();
        }
    }

    private sealed class WebAppHostFixture : IAsyncDisposable
    {
        public WebApplication App { get; }
        public HttpClient Http { get; }

        private WebAppHostFixture(WebApplication app, HttpClient http)
        {
            App = app;
            Http = http;
        }

        public static async Task<WebAppHostFixture> StartAsync(bool webAppEnabled)
        {
            var clock = new SecurityTestClock();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
            builder.Logging.ClearProviders();
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton<IClock>(clock);
            builder.Services.AddSingleton<ISecretStore>(new TestSecretStore());
            builder.Services.AddSingleton<INonceStore>(new NonceStore(clock));
            builder.Services.AddSingleton<IRequestAuthenticator, RequestAuthenticator>();
            builder.Services.AddSingleton<ISecurityAudit, NullSecurityAudit>();
            builder.Services.AddSingleton(new LockManager(
                clock,
                new InMemoryStore(),
                new AccountEnforcementSettings(),
                new NoOpAccountManager()));

            var app = builder.Build();
            app.UseRouting();
            app.UseMiddleware<AuthenticationMiddleware>();
            app.MapFocusLockApi();
            app.MapFocusLockWebApp(enabled: webAppEnabled);
            await app.StartAsync();

            return new WebAppHostFixture(app, app.GetTestClient());
        }

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await App.DisposeAsync();
        }

        private sealed class InMemoryStore : ILockStateStore
        {
            private LockState state = LockState.Unlocked;
            public Task<LockState> LoadAsync(CancellationToken ct) => Task.FromResult(state);
            public Task SaveAsync(LockState newState, CancellationToken ct) { state = newState; return Task.CompletedTask; }
        }

        private sealed class NoOpAccountManager : IAccountManager
        {
            public AccountDetails GetTargetAccount() => new("FocusLockTest", "S-1-5-21-1-2-3-1001", true, true, false, false, false);
            public IReadOnlyList<AccountSession> GetInteractiveSessions() => [];
            public void DisableTarget(string expectedSid) { }
            public void EnableTarget(string expectedSid) { }
            public void LogOffTargetSession(int sessionId, string expectedSid) { }
        }
    }
}
