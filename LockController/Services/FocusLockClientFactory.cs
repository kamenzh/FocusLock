using System.IO;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using FocusLock.Client;
using FocusLock.Security;

namespace LockController.Services;

public interface IFocusLockClientSession : IDisposable
{
    ControllerProfile Profile { get; }
    IFocusLockClient Client { get; }
}

public interface IFocusLockClientFactory
{
    IFocusLockClientSession CreateSession(ControllerProfile profile);
}

public sealed class FocusLockClientSession : IFocusLockClientSession
{
    private readonly HttpClient httpClient;
    private readonly CachingSecretStore secretStore;
    private readonly X509Certificate2? clientCertificate;
    private readonly X509Certificate2? caCertificate;
    private int disposed;

    public FocusLockClientSession(
        ControllerProfile profile,
        HttpClient httpClient,
        CachingSecretStore secretStore,
        X509Certificate2? clientCertificate = null,
        X509Certificate2? caCertificate = null)
    {
        Profile = profile ?? throw new ArgumentNullException(nameof(profile));
        this.httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        this.secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        this.clientCertificate = clientCertificate;
        this.caCertificate = caCertificate;
        Client = new FocusLockApiClient(httpClient, secretStore);
    }

    public ControllerProfile Profile { get; }
    public IFocusLockClient Client { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        httpClient.Dispose();
        secretStore.Dispose();
        clientCertificate?.Dispose();
        caCertificate?.Dispose();
    }
}

public sealed class FocusLockClientFactory : IFocusLockClientFactory
{
    public IFocusLockClientSession CreateSession(ControllerProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        profile.Validate();

        var scope = profile.GetSecretScope();
        var dpapiStore = new DpapiSecretStore(profile.SecretFile, scope);
        var cachingStore = new CachingSecretStore(dpapiStore, profile.SecretFile, TimeSpan.FromSeconds(30));

        HttpClient? http = null;
        X509Certificate2? clientCert = null;
        X509Certificate2? caCert = null;

        try
        {
            switch (profile.NormalizedTransport)
            {
                case ControllerSettings.TransportLoopbackHttp:
                    http = FocusLockTransport.CreateLoopbackHttpClient(profile.TargetHostname, profile.Port);
                    break;

                case ControllerSettings.TransportNamedPipe:
                    http = FocusLockTransport.CreateNamedPipeHttpClient(profile.PipeName);
                    break;

                case ControllerSettings.TransportLanMtls:
                    var certPath = Environment.ExpandEnvironmentVariables(profile.ClientCertificatePath!);
                    if (!File.Exists(certPath))
                        throw new FileNotFoundException($"Client certificate not found: '{certPath}'.", certPath);

                    clientCert = X509CertificateLoader.LoadPkcs12FromFile(
                        certPath,
                        string.IsNullOrEmpty(profile.ClientCertificatePassword) ? null : profile.ClientCertificatePassword,
                        X509KeyStorageFlags.DefaultKeySet);
                    if (!clientCert.HasPrivateKey)
                        throw new InvalidOperationException($"Client certificate '{certPath}' must include a private key (.pfx).");

                    if (!string.IsNullOrWhiteSpace(profile.TrustedCaPath))
                    {
                        var caPath = Environment.ExpandEnvironmentVariables(profile.TrustedCaPath);
                        if (!File.Exists(caPath))
                            throw new FileNotFoundException($"Trusted CA certificate not found: '{caPath}'.", caPath);
                        caCert = X509CertificateLoader.LoadCertificateFromFile(caPath);
                    }

                    http = FocusLockTransport.CreateMtlsHttpClient(
                        profile.GetLanBaseAddress(),
                        clientCert,
                        profile.ServerThumbprint,
                        caCert);
                    break;

                default:
                    throw new InvalidOperationException($"Unsupported transport '{profile.Transport}'.");
            }

            return new FocusLockClientSession(profile, http, cachingStore, clientCert, caCert);
        }
        catch
        {
            http?.Dispose();
            clientCert?.Dispose();
            caCert?.Dispose();
            cachingStore.Dispose();
            throw;
        }
    }
}
