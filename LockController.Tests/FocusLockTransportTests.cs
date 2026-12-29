using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using FocusLock.Client;
using LockController.Services;
using Xunit;

namespace LockController.Tests;

public sealed class FocusLockTransportTests : IDisposable
{
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), "FocusLockTransportTests_" + Guid.NewGuid().ToString("N"));

    public FocusLockTransportTests() => Directory.CreateDirectory(tempDir);

    public void Dispose()
    {
        if (Directory.Exists(tempDir))
            Directory.Delete(tempDir, recursive: true);
    }

    private static (X509Certificate2 Cert, byte[] PfxBytes) CreateSelfSignedCert(string subjectName, string? password = null)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest(subjectName, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));

        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        req.CertificateExtensions.Add(san.Build());

        using var ephemeral = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        var pfxBytes = ephemeral.Export(X509ContentType.Pfx, password);
        var cert = X509CertificateLoader.LoadPkcs12(pfxBytes, password, X509KeyStorageFlags.DefaultKeySet);
        return (cert, pfxBytes);
    }

    [Fact]
    public void ValidateServerCertificate_MatchesBothSha1AndSha256Thumbprints()
    {
        var (serverCert, _) = CreateSelfSignedCert("CN=FocusLockTestServer");
        using (serverCert)
        {
            var sha1 = serverCert.GetCertHashString(HashAlgorithmName.SHA1);
            var sha256 = serverCert.GetCertHashString(HashAlgorithmName.SHA256);

            Assert.Equal(40, sha1.Length);
            Assert.Equal(64, sha256.Length);

            // Exact and formatted SHA-1
            Assert.True(FocusLockTransport.ValidateServerCertificate(serverCert, sha1));
            Assert.True(FocusLockTransport.ValidateServerCertificate(serverCert, FormatWithColons(sha1.ToLowerInvariant())));

            // Exact and formatted SHA-256
            Assert.True(FocusLockTransport.ValidateServerCertificate(serverCert, sha256));
            Assert.True(FocusLockTransport.ValidateServerCertificate(serverCert, FormatWithColons(sha256.ToLowerInvariant())));

            // Mismatched SHA-1 and SHA-256 rejected
            var wrongSha1 = (sha1[0] == 'A' ? 'B' : 'A') + sha1[1..];
            var wrongSha256 = (sha256[0] == 'A' ? 'B' : 'A') + sha256[1..];
            Assert.False(FocusLockTransport.ValidateServerCertificate(serverCert, wrongSha1));
            Assert.False(FocusLockTransport.ValidateServerCertificate(serverCert, wrongSha256));
        }
    }

    [Fact]
    public void CreateMtlsHttpClient_RejectsMalformedThumbprintLength()
    {
        var (clientCert, _) = CreateSelfSignedCert("CN=FocusLockTestClient");
        using (clientCert)
        {
            Assert.Throws<ArgumentException>(() => FocusLockTransport.CreateMtlsHttpClient(
                new Uri("https://127.0.0.1:42832"),
                clientCert,
                expectedServerThumbprint: "ABCD1234"));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateMtlsHttpClient_EndToEndTlsHandshake_AcceptsSha1AndSha256Thumbprints(bool useSha256)
    {
        var (serverCert, _) = CreateSelfSignedCert("CN=FocusLockTestServer");
        var (clientCert, _) = CreateSelfSignedCert("CN=FocusLockTestClient");
        using (serverCert)
        using (clientCert)
        {
            var expectedThumbprint = useSha256
                ? serverCert.GetCertHashString(HashAlgorithmName.SHA256)
                : serverCert.GetCertHashString(HashAlgorithmName.SHA1);

            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;

            var serverTask = Task.Run(async () =>
            {
                using var tcp = await listener.AcceptTcpClientAsync();
                await using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false, (_, _, _, _) => true);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = serverCert,
                    ClientCertificateRequired = true,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                });

                var buffer = new byte[4096];
                _ = await ssl.ReadAsync(buffer);
                var response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK");
                await ssl.WriteAsync(response);
                await ssl.FlushAsync();
                return ssl.RemoteCertificate is not null;
            });

            using var http = FocusLockTransport.CreateMtlsHttpClient(
                new Uri($"https://127.0.0.1:{port}"),
                clientCert,
                expectedServerThumbprint: expectedThumbprint,
                timeout: TimeSpan.FromSeconds(5));

            using var resp = await http.GetAsync("/ping");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Equal("OK", await resp.Content.ReadAsStringAsync());
            Assert.True(await serverTask.WaitAsync(TimeSpan.FromSeconds(5)));
        }
    }

    [Fact]
    public async Task CreateMtlsHttpClient_EndToEndTlsHandshake_RejectsMismatchedSha256Thumbprint()
    {
        var (serverCert, _) = CreateSelfSignedCert("CN=FocusLockTestServer");
        var (clientCert, _) = CreateSelfSignedCert("CN=FocusLockTestClient");
        using (serverCert)
        using (clientCert)
        {
            var sha256 = serverCert.GetCertHashString(HashAlgorithmName.SHA256);
            var wrongSha256 = (sha256[0] == 'A' ? 'B' : 'A') + sha256[1..];

            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;

            var serverTask = Task.Run(async () =>
            {
                try
                {
                    using var tcp = await listener.AcceptTcpClientAsync();
                    await using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false, (_, _, _, _) => true);
                    await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = serverCert,
                        ClientCertificateRequired = true,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                    });
                }
                catch
                {
                    // Expected when client aborts TLS handshake due to thumbprint mismatch.
                }
            });

            using var http = FocusLockTransport.CreateMtlsHttpClient(
                new Uri($"https://127.0.0.1:{port}"),
                clientCert,
                expectedServerThumbprint: wrongSha256,
                timeout: TimeSpan.FromSeconds(5));

            await Assert.ThrowsAnyAsync<HttpRequestException>(() => http.GetAsync("/ping"));
            await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public void FocusLockClientFactory_LanMtls_LoadsPasswordlessAndPasswordProtectedPfxAndRejectsMissingPrivateKey()
    {
        var factory = new FocusLockClientFactory();
        var (certWithKey, pfxNoPassword) = CreateSelfSignedCert("CN=ClientNoPass", password: null);
        var (certWithPass, pfxWithPassword) = CreateSelfSignedCert("CN=ClientWithPass", password: "test-password-123");
        using (certWithKey)
        using (certWithPass)
        {
            var sha256 = certWithKey.GetCertHashString(HashAlgorithmName.SHA256);

            var noPassPath = Path.Combine(tempDir, "client-nopass.pfx");
            File.WriteAllBytes(noPassPath, pfxNoPassword);

            var withPassPath = Path.Combine(tempDir, "client-pass.pfx");
            File.WriteAllBytes(withPassPath, pfxWithPassword);

            // Empty string password should work with passwordless PFX
            using (var session = factory.CreateSession(new ControllerProfile
            {
                Name = "LAN NoPass",
                Transport = ControllerSettings.TransportLanMtls,
                TargetHostname = "127.0.0.1",
                LanHttpsPort = 42832,
                SecretFile = Path.Combine(tempDir, "s.dpapi"),
                ClientCertificatePath = noPassPath,
                ClientCertificatePassword = "",
                ServerThumbprint = sha256
            }))
            {
                Assert.NotNull(session.Client);
            }

            // Explicit password works with password-protected PFX
            using (var session = factory.CreateSession(new ControllerProfile
            {
                Name = "LAN WithPass",
                Transport = ControllerSettings.TransportLanMtls,
                TargetHostname = "127.0.0.1",
                LanHttpsPort = 42832,
                SecretFile = Path.Combine(tempDir, "s.dpapi"),
                ClientCertificatePath = withPassPath,
                ClientCertificatePassword = "test-password-123",
                ServerThumbprint = sha256
            }))
            {
                Assert.NotNull(session.Client);
            }

            // PKCS#12 containing only public cert (no private key) must throw clear InvalidOperationException
            var publicOnlyPath = Path.Combine(tempDir, "public-only.pfx");
            using var publicOnlyCert = X509CertificateLoader.LoadCertificate(certWithKey.RawData);
            var publicOnlyPfx = publicOnlyCert.Export(X509ContentType.Pfx);
            File.WriteAllBytes(publicOnlyPath, publicOnlyPfx);

            var ex = Assert.Throws<InvalidOperationException>(() => factory.CreateSession(new ControllerProfile
            {
                Name = "LAN PublicOnly",
                Transport = ControllerSettings.TransportLanMtls,
                TargetHostname = "127.0.0.1",
                LanHttpsPort = 42832,
                SecretFile = Path.Combine(tempDir, "s.dpapi"),
                ClientCertificatePath = publicOnlyPath,
                ServerThumbprint = sha256
            }));
            Assert.Contains("private key", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static string FormatWithColons(string hex) =>
        string.Join(':', Enumerable.Range(0, hex.Length / 2).Select(i => hex.Substring(i * 2, 2)));
}
