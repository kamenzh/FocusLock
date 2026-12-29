using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FocusLock.Companion.Services;
using Xunit;

namespace FocusLock.Companion.Tests;

public sealed class CompanionSettingsTests : IDisposable
{
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), "FocusLockCompanionTests_" + Guid.NewGuid().ToString("N"));

    public CompanionSettingsTests() => Directory.CreateDirectory(tempDir);

    public void Dispose()
    {
        if (Directory.Exists(tempDir))
            Directory.Delete(tempDir, recursive: true);
    }

    [Fact]
    public void Defaults_AreSafeLoopbackAndTrayFriendly()
    {
        var settings = new CompanionSettings();
        settings.Validate();

        Assert.Equal("127.0.0.1", settings.Host);
        Assert.Equal(42831, settings.Port);
        Assert.Equal(2, settings.PollIntervalSeconds);
        Assert.Equal("Dark", settings.Theme);
        Assert.True(settings.MinimizeToTrayOnClose);
        Assert.True(settings.LowTimeWarningsEnabled);
        Assert.Equal(new Uri("http://127.0.0.1:42831/"), settings.GetBaseAddress());
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("192.168.1.50")]
    [InlineData("0.0.0.0")]
    [InlineData("example.com")]
    [InlineData("")]
    public void Validate_RejectsNonLoopbackHost(string host)
    {
        var settings = new CompanionSettings { Host = host };
        Assert.Throws<InvalidOperationException>(() => settings.Validate());
        Assert.Throws<InvalidOperationException>(() => settings.GetBaseAddress());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    public void Validate_RejectsInvalidPort(int port)
    {
        var settings = new CompanionSettings { Port = port };
        Assert.Throws<InvalidOperationException>(() => settings.Validate());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-2)]
    [InlineData(31)]
    [InlineData(120)]
    public void Validate_RejectsInvalidPollInterval(int pollSeconds)
    {
        var settings = new CompanionSettings { PollIntervalSeconds = pollSeconds };
        Assert.Throws<InvalidOperationException>(() => settings.Validate());
    }

    [Fact]
    public void Validate_RejectsUnknownTheme()
    {
        var settings = new CompanionSettings { Theme = "NeonPink" };
        Assert.Throws<InvalidOperationException>(() => settings.Validate());
    }

    [Fact]
    public async Task LoadAsync_MergesBaseLocalJsonAndEnvironmentOverrides()
    {
        await File.WriteAllTextAsync(Path.Combine(tempDir, "appsettings.json"), """
        {
          "Host": "127.0.0.1",
          "Port": 42831,
          "PollIntervalSeconds": 2,
          "Theme": "Dark",
          "MinimizeToTrayOnClose": true,
          "LowTimeWarningsEnabled": true
        }
        """);

        await File.WriteAllTextAsync(Path.Combine(tempDir, "appsettings.Local.json"), """
        {
          "port": 42888,
          "theme": "Light",
          "pollIntervalSeconds": 5
        }
        """);

        var env = new Dictionary<string, string?>
        {
            ["FocusLockCompanion__Port"] = "42910",
            ["FocusLockCompanion__MinimizeToTrayOnClose"] = "false",
            ["FocusLockCompanion__LowTimeWarningsEnabled"] = "false"
        };

        var settings = await CompanionSettings.LoadAsync(tempDir, key => env.GetValueOrDefault(key));

        Assert.Equal("127.0.0.1", settings.Host);
        Assert.Equal(42910, settings.Port);
        Assert.Equal(5, settings.PollIntervalSeconds);
        Assert.Equal("Light", settings.Theme);
        Assert.False(settings.MinimizeToTrayOnClose);
        Assert.False(settings.LowTimeWarningsEnabled);
        Assert.Equal(new Uri("http://127.0.0.1:42910/"), settings.GetBaseAddress());
    }

    [Fact]
    public async Task LoadAsync_RejectsInvalidEnvironmentOverrides()
    {
        var badPortEnv = new Dictionary<string, string?> { ["FocusLockCompanion__Port"] = "not-a-number" };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CompanionSettings.LoadAsync(tempDir, key => badPortEnv.GetValueOrDefault(key)));

        var badPollEnv = new Dictionary<string, string?> { ["FocusLockCompanion__PollIntervalSeconds"] = "99" };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CompanionSettings.LoadAsync(tempDir, key => badPollEnv.GetValueOrDefault(key)));

        var badHostEnv = new Dictionary<string, string?> { ["FocusLockCompanion__Host"] = "10.0.0.5" };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CompanionSettings.LoadAsync(tempDir, key => badHostEnv.GetValueOrDefault(key)));

        var badBoolEnv = new Dictionary<string, string?> { ["FocusLockCompanion__LowTimeWarningsEnabled"] = "maybe" };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CompanionSettings.LoadAsync(tempDir, key => badBoolEnv.GetValueOrDefault(key)));
    }

    [Fact]
    public void Themes_DarkAndLightDictionaries_DefineIdenticalBrushKeys()
    {
        var repoRoot = FindRepoRoot();
        var darkPath = Path.Combine(repoRoot, "FocusLock.Companion", "Themes", "DarkTheme.xaml");
        var lightPath = Path.Combine(repoRoot, "FocusLock.Companion", "Themes", "LightTheme.xaml");

        var darkKeys = ReadResourceKeys(darkPath);
        var lightKeys = ReadResourceKeys(lightPath);

        Assert.NotEmpty(darkKeys);
        Assert.Equal(darkKeys, lightKeys);
    }

    [Fact]
    public void XamlFiles_EveryDynamicResourceKeyExistsInBothThemes()
    {
        var repoRoot = FindRepoRoot();
        var companionDir = Path.Combine(repoRoot, "FocusLock.Companion");
        var darkKeys = ReadResourceKeys(Path.Combine(companionDir, "Themes", "DarkTheme.xaml"));
        var lightKeys = ReadResourceKeys(Path.Combine(companionDir, "Themes", "LightTheme.xaml"));

        var dynamicResourcePattern = new Regex(@"\{DynamicResource\s+([A-Za-z0-9_]+)\}");
        var xamlFiles = Directory.GetFiles(companionDir, "*.xaml", SearchOption.AllDirectories)
            .Where(f => !f.EndsWith("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase) &&
                        !f.EndsWith("LightTheme.xaml", StringComparison.OrdinalIgnoreCase));

        foreach (var file in xamlFiles)
        {
            var content = File.ReadAllText(file);
            foreach (Match match in dynamicResourcePattern.Matches(content))
            {
                var key = match.Groups[1].Value;
                Assert.True(darkKeys.Contains(key), $"Missing '{key}' in DarkTheme.xaml (used in {Path.GetFileName(file)})");
                Assert.True(lightKeys.Contains(key), $"Missing '{key}' in LightTheme.xaml (used in {Path.GetFileName(file)})");
            }
        }
    }

    [Fact]
    public void XamlFiles_EveryProgressBarValueBindingUsesModeOneWay()
    {
        var repoRoot = FindRepoRoot();
        var companionDir = Path.Combine(repoRoot, "FocusLock.Companion");
        var xamlFiles = Directory.GetFiles(companionDir, "*.xaml", SearchOption.AllDirectories);
        var foundAnyProgressBar = false;

        foreach (var file in xamlFiles)
        {
            var doc = XDocument.Load(file);
            foreach (var el in doc.Descendants().Where(e => e.Name.LocalName == "ProgressBar"))
            {
                var valueAttr = el.Attribute("Value")?.Value;
                if (valueAttr is null || !valueAttr.Contains("{Binding", StringComparison.Ordinal))
                    continue;

                foundAnyProgressBar = true;
                Assert.Contains("Mode=OneWay", valueAttr, StringComparison.Ordinal);
            }
        }

        Assert.True(foundAnyProgressBar, "Expected at least one data-bound ProgressBar in FocusLock.Companion.");
    }

    [Fact]
    public async Task CompanionApiClient_Conflict409_ThrowsFriendlyApiException()
    {
        using var handler = new StubHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Conflict)
            {
                Content = new StringContent("""{"success":false,"message":"Already locked by schedule."}""", Encoding.UTF8, "application/json")
            };
            return response;
        });

        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:42831/") };
        using var client = new CompanionApiClient(http);

        var ex = await Assert.ThrowsAsync<CompanionApiException>(() => client.SelfLockAsync(30, "Study"));
        Assert.Equal(CompanionApiFailureKind.Api, ex.Kind);
        Assert.Equal(HttpStatusCode.Conflict, ex.StatusCode);
        Assert.Equal("Already locked by schedule.", ex.Message);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private static HashSet<string> ReadResourceKeys(string xamlPath)
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var doc = XDocument.Load(xamlPath);
        return doc.Root!
            .Elements()
            .Select(el => el.Attribute(x + "Key")?.Value)
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Select(k => k!)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "FocusLock.Companion")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root from test base directory.");
    }
}
