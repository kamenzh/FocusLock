using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FocusLock.Companion;

public sealed class CompanionSettings
{
    public const string LoopbackHost = "127.0.0.1";
    public const int DefaultPort = 42831;
    public const int MinPollIntervalSeconds = 1;
    public const int MaxPollIntervalSeconds = 30;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public string Host { get; set; } = LoopbackHost;
    public int Port { get; set; } = DefaultPort;
    public int PollIntervalSeconds { get; set; } = 2;
    public string Theme { get; set; } = "Dark";
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool LowTimeWarningsEnabled { get; set; } = true;

    public Uri GetBaseAddress()
    {
        ValidateHostAndPort();
        return new UriBuilder(Uri.UriSchemeHttp, LoopbackHost, Port).Uri;
    }

    public void Validate()
    {
        ValidateHostAndPort();

        if (PollIntervalSeconds is < MinPollIntervalSeconds or > MaxPollIntervalSeconds)
        {
            throw new InvalidOperationException(
                $"PollIntervalSeconds must be between {MinPollIntervalSeconds} and {MaxPollIntervalSeconds} (got {PollIntervalSeconds}).");
        }

        if (!string.Equals(Theme, "Dark", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(Theme, "Light", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Invalid Theme '{Theme}'. Supported values are 'Dark' and 'Light'.");
        }
    }

    private void ValidateHostAndPort()
    {
        var trimmedHost = Host?.Trim();
        if (!string.Equals(trimmedHost, LoopbackHost, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"FocusLock Companion only connects to loopback '{LoopbackHost}' (got '{Host}'). Non-loopback hosts are not allowed.");
        }

        if (Port is < 1 or > 65535)
        {
            throw new InvalidOperationException(
                $"Port must be between 1 and 65535 (got {Port}).");
        }
    }

    public static Task<CompanionSettings> LoadAsync(CancellationToken cancellationToken = default) =>
        LoadAsync(AppContext.BaseDirectory, Environment.GetEnvironmentVariable, cancellationToken);

    public static async Task<CompanionSettings> LoadAsync(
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

        CompanionSettings settings;
        if (merged.Count == 0)
        {
            settings = new CompanionSettings();
        }
        else
        {
            settings = merged.Deserialize<CompanionSettings>(JsonOptions)
                ?? throw new JsonException("Companion settings cannot be null.");
        }

        ApplyEnvironmentOverrides(settings, getEnvironmentVariable);
        settings.Validate();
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
            throw new JsonException($"Companion settings file '{Path.GetFileName(path)}' cannot be null.");
        if (node is not JsonObject obj)
            throw new JsonException($"Companion settings file '{Path.GetFileName(path)}' must be a JSON object.");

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

    private static void ApplyEnvironmentOverrides(CompanionSettings settings, Func<string, string?> getEnv)
    {
        var host = getEnv("FocusLockCompanion__Host");
        var portRaw = getEnv("FocusLockCompanion__Port");
        var pollRaw = getEnv("FocusLockCompanion__PollIntervalSeconds");
        var theme = getEnv("FocusLockCompanion__Theme");
        var trayRaw = getEnv("FocusLockCompanion__MinimizeToTrayOnClose");
        var lowTimeRaw = getEnv("FocusLockCompanion__LowTimeWarningsEnabled");

        if (!string.IsNullOrWhiteSpace(host))
            settings.Host = host.Trim();

        if (!string.IsNullOrWhiteSpace(portRaw))
        {
            if (!int.TryParse(portRaw, out var parsedPort))
                throw new InvalidOperationException($"Invalid FocusLockCompanion__Port environment variable '{portRaw}'.");
            settings.Port = parsedPort;
        }

        if (!string.IsNullOrWhiteSpace(pollRaw))
        {
            if (!int.TryParse(pollRaw, out var parsedPoll))
                throw new InvalidOperationException($"Invalid FocusLockCompanion__PollIntervalSeconds environment variable '{pollRaw}'.");
            settings.PollIntervalSeconds = parsedPoll;
        }

        if (!string.IsNullOrWhiteSpace(theme))
            settings.Theme = theme.Trim();

        if (!string.IsNullOrWhiteSpace(trayRaw))
        {
            if (!bool.TryParse(trayRaw, out var parsedTray))
                throw new InvalidOperationException($"Invalid FocusLockCompanion__MinimizeToTrayOnClose environment variable '{trayRaw}'.");
            settings.MinimizeToTrayOnClose = parsedTray;
        }

        if (!string.IsNullOrWhiteSpace(lowTimeRaw))
        {
            if (!bool.TryParse(lowTimeRaw, out var parsedLowTime))
                throw new InvalidOperationException($"Invalid FocusLockCompanion__LowTimeWarningsEnabled environment variable '{lowTimeRaw}'.");
            settings.LowTimeWarningsEnabled = parsedLowTime;
        }
    }
}
