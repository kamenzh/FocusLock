using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using FocusLock.Client;

namespace LockController;

public sealed class ControllerProfile
{
    public string Name { get; set; } = "Local PC";
    public string Transport { get; set; } = ControllerSettings.TransportLoopbackHttp;
    public string TargetHostname { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 42831;
    public string PipeName { get; set; } = FocusLockTransport.DefaultPipeName;
    public string SecretFile { get; set; } = ControllerSettings.DefaultSecretFile;
    public string SecretScope { get; set; } = ControllerSettings.ScopeCurrentUser;
    public int LanHttpsPort { get; set; } = 42832;
    public string? ClientCertificatePath { get; set; }
    public string? ClientCertificatePassword { get; set; }
    public string? ServerThumbprint { get; set; }
    public string? TrustedCaPath { get; set; }

    public override string ToString() => Name;

    public string NormalizedTransport => NormalizeTransport(Transport);

    public string TransportDisplayLabel => NormalizedTransport switch
    {
        ControllerSettings.TransportNamedPipe => "Named Pipe",
        ControllerSettings.TransportLanMtls => "LAN mTLS",
        _ => "Loopback HTTP"
    };

    public string EndpointSummary => NormalizedTransport switch
    {
        ControllerSettings.TransportNamedPipe => $@"\\.\pipe\{PipeName}",
        ControllerSettings.TransportLanMtls => $"https://{TargetHostname}:{LanHttpsPort}",
        _ => $"http://{TargetHostname}:{Port}"
    };

    public DataProtectionScope GetSecretScope()
    {
        if (string.Equals(SecretScope, ControllerSettings.ScopeCurrentUser, StringComparison.OrdinalIgnoreCase))
            return DataProtectionScope.CurrentUser;
        if (string.Equals(SecretScope, ControllerSettings.ScopeLocalMachine, StringComparison.OrdinalIgnoreCase))
            return DataProtectionScope.LocalMachine;
        throw new InvalidOperationException($"Invalid SecretScope '{SecretScope}' in profile '{Name}'. Use 'CurrentUser' or 'LocalMachine'.");
    }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name))
            throw new InvalidOperationException("Profile Name must be non-empty.");
        if (string.IsNullOrWhiteSpace(SecretFile))
            throw new InvalidOperationException($"SecretFile must be configured in profile '{Name}'.");
        _ = GetSecretScope();

        switch (NormalizedTransport)
        {
            case ControllerSettings.TransportLoopbackHttp:
                _ = GetLoopbackBaseAddress();
                break;
            case ControllerSettings.TransportNamedPipe:
                ValidatePipeName();
                break;
            case ControllerSettings.TransportLanMtls:
                _ = GetLanBaseAddress();
                ValidateMtls();
                break;
            default:
                throw new InvalidOperationException(
                    $"Unsupported Transport '{Transport}' in profile '{Name}'. Supported values: LoopbackHttp, NamedPipe, LanMtls.");
        }
    }

    public Uri GetBaseAddress() => NormalizedTransport switch
    {
        ControllerSettings.TransportLoopbackHttp => GetLoopbackBaseAddress(),
        ControllerSettings.TransportLanMtls => GetValidatedLanBaseAddress(),
        ControllerSettings.TransportNamedPipe => GetNamedPipeBaseAddress(),
        _ => throw new InvalidOperationException($"Unsupported Transport '{Transport}' in profile '{Name}'.")
    };

    public Uri GetLanBaseAddress()
    {
        if (LanHttpsPort is < 1 or > 65535 || string.IsNullOrWhiteSpace(TargetHostname) ||
            Uri.CheckHostName(TargetHostname) == UriHostNameType.Unknown)
        {
            throw new InvalidOperationException($"Invalid TargetHostname or LanHttpsPort in profile '{Name}'.");
        }
        var uri = new UriBuilder(Uri.UriSchemeHttps, TargetHostname, LanHttpsPort).Uri;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"LAN mTLS transport requires HTTPS in profile '{Name}'.");
        return uri;
    }

    private Uri GetValidatedLanBaseAddress()
    {
        ValidateMtls();
        return GetLanBaseAddress();
    }

    private Uri GetLoopbackBaseAddress()
    {
        if (Port is < 1 or > 65535 || string.IsNullOrWhiteSpace(TargetHostname) ||
            Uri.CheckHostName(TargetHostname) == UriHostNameType.Unknown)
        {
            throw new InvalidOperationException($"Invalid TargetHostname or Port in profile '{Name}'.");
        }
        if (!string.Equals(TargetHostname, "127.0.0.1", StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"LoopbackHttp transport only allows TargetHostname '127.0.0.1' (got '{TargetHostname}' in profile '{Name}'). Use LanMtls for remote hosts.");
        return new UriBuilder(Uri.UriSchemeHttp, TargetHostname, Port).Uri;
    }

    private Uri GetNamedPipeBaseAddress()
    {
        ValidatePipeName();
        return new Uri("http://localhost");
    }

    private void ValidatePipeName()
    {
        if (string.IsNullOrWhiteSpace(PipeName) || PipeName.Length > 200 ||
            PipeName.Any(c => c is '\\' or '/' or ':' || char.IsControl(c)))
        {
            throw new InvalidOperationException($"Invalid PipeName '{PipeName}' in profile '{Name}'. Use a simple local pipe name.");
        }
    }

    private void ValidateMtls()
    {
        if (string.IsNullOrWhiteSpace(ClientCertificatePath))
            throw new InvalidOperationException($"LanMtls profile '{Name}' requires ClientCertificatePath.");
        if (string.IsNullOrWhiteSpace(ServerThumbprint) && string.IsNullOrWhiteSpace(TrustedCaPath))
            throw new InvalidOperationException($"LanMtls profile '{Name}' requires either ServerThumbprint or TrustedCaPath.");

        if (!string.IsNullOrWhiteSpace(ServerThumbprint))
        {
            var normalized = ServerThumbprint
                .Replace(":", "", StringComparison.Ordinal)
                .Replace(" ", "", StringComparison.Ordinal)
                .Trim();
            if ((normalized.Length != 40 && normalized.Length != 64) || !normalized.All(Uri.IsHexDigit))
                throw new InvalidOperationException($"Invalid ServerThumbprint in profile '{Name}'. Expected a 40- or 64-character hex thumbprint.");
        }
    }

    private static string NormalizeTransport(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return ControllerSettings.TransportLoopbackHttp;
        if (value.Equals(ControllerSettings.TransportLoopbackHttp, StringComparison.OrdinalIgnoreCase))
            return ControllerSettings.TransportLoopbackHttp;
        if (value.Equals(ControllerSettings.TransportNamedPipe, StringComparison.OrdinalIgnoreCase))
            return ControllerSettings.TransportNamedPipe;
        if (value.Equals(ControllerSettings.TransportLanMtls, StringComparison.OrdinalIgnoreCase))
            return ControllerSettings.TransportLanMtls;
        return value.Trim();
    }

    public ControllerProfile Clone() => new()
    {
        Name = Name,
        Transport = Transport,
        TargetHostname = TargetHostname,
        Port = Port,
        PipeName = PipeName,
        SecretFile = SecretFile,
        SecretScope = SecretScope,
        LanHttpsPort = LanHttpsPort,
        ClientCertificatePath = ClientCertificatePath,
        ClientCertificatePassword = ClientCertificatePassword,
        ServerThumbprint = ServerThumbprint,
        TrustedCaPath = TrustedCaPath
    };
}

public sealed class ControllerSettings
{
    public const string TransportLoopbackHttp = "LoopbackHttp";
    public const string TransportNamedPipe = "NamedPipe";
    public const string TransportLanMtls = "LanMtls";

    public const string ScopeCurrentUser = "CurrentUser";
    public const string ScopeLocalMachine = "LocalMachine";

    public static string DefaultSecretFile { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FocusLock", "Secrets", "controller.secret.dpapi");

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public string TargetHostname { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 42831;
    public string Transport { get; set; } = TransportLoopbackHttp;
    public string PipeName { get; set; } = FocusLockTransport.DefaultPipeName;
    public string SecretFile { get; set; } = DefaultSecretFile;
    public string SecretScope { get; set; } = ScopeCurrentUser;
    public string? ActiveProfileName { get; set; }
    public List<ControllerProfile> Profiles { get; set; } = [];
    public string Theme { get; set; } = "Dark";
    public bool MinimizeToTrayOnClose { get; set; }
    public int PollIntervalSeconds { get; set; } = 2;

    public IReadOnlyList<ControllerProfile> GetEffectiveProfiles()
    {
        if (Profiles is { Count: > 0 })
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var profile in Profiles)
            {
                if (profile is null)
                    throw new InvalidOperationException("Profiles cannot contain null entries.");
                profile.Validate();
                if (!seen.Add(profile.Name))
                    throw new InvalidOperationException($"Duplicate profile name '{profile.Name}'.");
            }
            return Profiles;
        }

        var legacy = new ControllerProfile
        {
            Name = "Local PC",
            Transport = Transport,
            TargetHostname = TargetHostname,
            Port = Port,
            PipeName = PipeName,
            SecretFile = SecretFile,
            SecretScope = SecretScope
        };
        legacy.Validate();
        return [legacy];
    }

    public ControllerProfile GetActiveProfile() => ResolveActiveProfile(GetEffectiveProfiles());

    public ControllerProfile ResolveActiveProfile(IReadOnlyList<ControllerProfile> effectiveProfiles)
    {
        ArgumentNullException.ThrowIfNull(effectiveProfiles);
        if (effectiveProfiles.Count == 0)
            throw new InvalidOperationException("No controller profiles are available.");

        if (string.IsNullOrWhiteSpace(ActiveProfileName))
            return effectiveProfiles[0];

        var match = effectiveProfiles.FirstOrDefault(p => string.Equals(p.Name, ActiveProfileName, StringComparison.OrdinalIgnoreCase));
        if (match is null)
            throw new InvalidOperationException($"ActiveProfileName '{ActiveProfileName}' does not match any configured profile.");
        return match;
    }

    public Uri GetBaseAddress() => GetActiveProfile().GetBaseAddress();

    public void Validate()
    {
        _ = GetActiveProfile();
        if (PollIntervalSeconds is < 1 or > 60)
            throw new InvalidOperationException("PollIntervalSeconds must be between 1 and 60.");
    }

    public static Task<ControllerSettings> LoadAsync(CancellationToken cancellationToken = default) =>
        LoadAsync(AppContext.BaseDirectory, Environment.GetEnvironmentVariable, cancellationToken);

    public static async Task<ControllerSettings> LoadAsync(
        string baseDirectory,
        Func<string, string?>? getEnvironmentVariable = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);
        getEnvironmentVariable ??= Environment.GetEnvironmentVariable;

        var merged = new JsonObject();
        var basePath = Path.Combine(baseDirectory, "appsettings.json");
        var localPath = Path.Combine(baseDirectory, "appsettings.Local.json");

        if (File.Exists(basePath))
            await MergeJsonFileAsync(merged, basePath, cancellationToken);
        if (File.Exists(localPath))
            await MergeJsonFileAsync(merged, localPath, cancellationToken);

        ControllerSettings settings;
        if (merged.Count == 0)
        {
            settings = new ControllerSettings();
        }
        else
        {
            settings = merged.Deserialize<ControllerSettings>(JsonOptions)
                ?? throw new JsonException("Controller settings cannot be null.");
        }

        ApplyEnvironmentOverrides(settings, getEnvironmentVariable);
        return settings;
    }

    private static async Task MergeJsonFileAsync(JsonObject target, string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        var node = await JsonNode.ParseAsync(stream, documentOptions: new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        }, cancellationToken: cancellationToken);

        if (node is null)
            throw new JsonException($"Controller settings file '{Path.GetFileName(path)}' cannot be null.");
        if (node is not JsonObject obj)
            throw new JsonException($"Controller settings file '{Path.GetFileName(path)}' must be a JSON object.");

        foreach (var kvp in obj)
        {
            var existingKey = target
                .Select(pair => pair.Key)
                .FirstOrDefault(k => string.Equals(k, kvp.Key, StringComparison.OrdinalIgnoreCase));
            if (existingKey is not null)
                target.Remove(existingKey);

            target[kvp.Key] = kvp.Value?.DeepClone();
        }
    }

    private static void ApplyEnvironmentOverrides(ControllerSettings settings, Func<string, string?> getEnv)
    {
        var host = getEnv("FocusLock__TargetHostname");
        var portRaw = getEnv("FocusLock__Port");
        var transport = getEnv("FocusLock__Transport");
        var pipeName = getEnv("FocusLock__PipeName");
        var secretFile = getEnv("FocusLock__SecretFile");
        var secretScope = getEnv("FocusLock__SecretScope");
        var activeProfile = getEnv("FocusLock__ActiveProfileName");
        var theme = getEnv("FocusLock__Theme");
        var trayRaw = getEnv("FocusLock__MinimizeToTrayOnClose");
        var pollRaw = getEnv("FocusLock__PollIntervalSeconds");

        if (!string.IsNullOrWhiteSpace(host)) settings.TargetHostname = host.Trim();
        if (!string.IsNullOrWhiteSpace(portRaw))
        {
            if (!int.TryParse(portRaw, out var parsedPort))
                throw new InvalidOperationException($"Invalid FocusLock__Port environment variable '{portRaw}'.");
            settings.Port = parsedPort;
        }
        if (!string.IsNullOrWhiteSpace(transport)) settings.Transport = transport.Trim();
        if (!string.IsNullOrWhiteSpace(pipeName)) settings.PipeName = pipeName.Trim();
        if (!string.IsNullOrWhiteSpace(secretFile)) settings.SecretFile = secretFile.Trim();
        if (!string.IsNullOrWhiteSpace(secretScope)) settings.SecretScope = secretScope.Trim();
        if (!string.IsNullOrWhiteSpace(activeProfile)) settings.ActiveProfileName = activeProfile.Trim();
        if (!string.IsNullOrWhiteSpace(theme)) settings.Theme = theme.Trim();
        if (!string.IsNullOrWhiteSpace(trayRaw))
        {
            if (!bool.TryParse(trayRaw, out var parsedTray))
                throw new InvalidOperationException($"Invalid FocusLock__MinimizeToTrayOnClose environment variable '{trayRaw}'.");
            settings.MinimizeToTrayOnClose = parsedTray;
        }
        if (!string.IsNullOrWhiteSpace(pollRaw))
        {
            if (!int.TryParse(pollRaw, out var parsedPoll))
                throw new InvalidOperationException($"Invalid FocusLock__PollIntervalSeconds environment variable '{pollRaw}'.");
            settings.PollIntervalSeconds = parsedPoll;
        }

        // If Profiles are configured and top-level connection overrides were explicitly supplied via env vars,
        // propagate those overrides to the active profile so env overrides always take effect.
        if (settings.Profiles.Count > 0 &&
            (!string.IsNullOrWhiteSpace(host) || !string.IsNullOrWhiteSpace(portRaw) ||
             !string.IsNullOrWhiteSpace(transport) || !string.IsNullOrWhiteSpace(pipeName) ||
             !string.IsNullOrWhiteSpace(secretFile) || !string.IsNullOrWhiteSpace(secretScope)))
        {
            var targetProfile = string.IsNullOrWhiteSpace(settings.ActiveProfileName)
                ? settings.Profiles[0]
                : settings.Profiles.FirstOrDefault(p =>
                    string.Equals(p.Name, settings.ActiveProfileName, StringComparison.OrdinalIgnoreCase)) ?? settings.Profiles[0];

            if (!string.IsNullOrWhiteSpace(host)) targetProfile.TargetHostname = settings.TargetHostname;
            if (!string.IsNullOrWhiteSpace(portRaw)) targetProfile.Port = settings.Port;
            if (!string.IsNullOrWhiteSpace(transport)) targetProfile.Transport = settings.Transport;
            if (!string.IsNullOrWhiteSpace(pipeName)) targetProfile.PipeName = settings.PipeName;
            if (!string.IsNullOrWhiteSpace(secretFile)) targetProfile.SecretFile = settings.SecretFile;
            if (!string.IsNullOrWhiteSpace(secretScope)) targetProfile.SecretScope = settings.SecretScope;
        }
    }
}
