using System.IO;
using System.Security.Cryptography;
using Xunit;

namespace LockController.Tests;

public sealed class ControllerSettingsTests : IDisposable
{
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), "FocusLockControllerTests_" + Guid.NewGuid().ToString("N"));

    public ControllerSettingsTests() => Directory.CreateDirectory(tempDir);

    public void Dispose()
    {
        if (Directory.Exists(tempDir))
            Directory.Delete(tempDir, recursive: true);
    }

    [Fact]
    public async Task LoadAsync_BackwardCompatibleLegacyJson_SynthesizesLoopbackProfile()
    {
        await File.WriteAllTextAsync(Path.Combine(tempDir, "appsettings.json"), """
        {
          "TargetHostname": "127.0.0.1",
          "Port": 42899,
          "SecretFile": "C:\\Secrets\\test.dpapi"
        }
        """);

        var settings = await ControllerSettings.LoadAsync(tempDir, _ => null);
        var active = settings.GetActiveProfile();

        Assert.Equal("Local PC", active.Name);
        Assert.Equal(ControllerSettings.TransportLoopbackHttp, active.NormalizedTransport);
        Assert.Equal("127.0.0.1", active.TargetHostname);
        Assert.Equal(42899, active.Port);
        Assert.Equal(@"C:\Secrets\test.dpapi", active.SecretFile);
        Assert.Equal(new Uri("http://127.0.0.1:42899/"), settings.GetBaseAddress());
    }

    [Fact]
    public async Task LoadAsync_CamelCaseJson_IsParsedCaseInsensitively()
    {
        await File.WriteAllTextAsync(Path.Combine(tempDir, "appsettings.json"), """
        {
          "targetHostname": "127.0.0.1",
          "port": 43001,
          "secretFile": "C:\\Secrets\\camel.dpapi",
          "theme": "Light",
          "minimizeToTrayOnClose": true,
          "pollIntervalSeconds": 3
        }
        """);

        var settings = await ControllerSettings.LoadAsync(tempDir, _ => null);

        Assert.Equal(43001, settings.Port);
        Assert.Equal("Light", settings.Theme);
        Assert.True(settings.MinimizeToTrayOnClose);
        Assert.Equal(3, settings.PollIntervalSeconds);
        Assert.Equal(@"C:\Secrets\camel.dpapi", settings.GetActiveProfile().SecretFile);
    }

    [Fact]
    public async Task LoadAsync_LocalJsonAndEnvironmentVariables_OverrideBaseSettings()
    {
        await File.WriteAllTextAsync(Path.Combine(tempDir, "appsettings.json"), """
        {
          "TargetHostname": "127.0.0.1",
          "Port": 42831,
          "Theme": "Dark",
          "SecretFile": "C:\\Secrets\\base.dpapi"
        }
        """);

        await File.WriteAllTextAsync(Path.Combine(tempDir, "appsettings.Local.json"), """
        {
          "port": 42850,
          "theme": "Light"
        }
        """);

        var env = new Dictionary<string, string?>
        {
            ["FocusLock__Port"] = "42900",
            ["FocusLock__MinimizeToTrayOnClose"] = "true"
        };

        var settings = await ControllerSettings.LoadAsync(tempDir, k => env.GetValueOrDefault(k));

        Assert.Equal(42900, settings.Port);
        Assert.Equal("Light", settings.Theme);
        Assert.True(settings.MinimizeToTrayOnClose);
        Assert.Equal(@"C:\Secrets\base.dpapi", settings.SecretFile);
        Assert.Equal(new Uri("http://127.0.0.1:42900/"), settings.GetBaseAddress());
    }

    [Fact]
    public async Task LoadAsync_MultiProfileJson_SelectsActiveProfileAndValidatesAllTransports()
    {
        var thumbprint = new string('A', 40);
        await File.WriteAllTextAsync(Path.Combine(tempDir, "appsettings.json"), $$"""
        {
          "ActiveProfileName": "Living Room PC",
          "Profiles": [
            {
              "Name": "Local Pipe",
              "Transport": "NamedPipe",
              "PipeName": "FocusLockControl",
              "SecretFile": "C:\\Secrets\\local.dpapi",
              "SecretScope": "CurrentUser"
            },
            {
              "Name": "Living Room PC",
              "Transport": "LanMtls",
              "TargetHostname": "192.168.1.50",
              "LanHttpsPort": 42832,
              "SecretFile": "C:\\Secrets\\lan.dpapi",
              "SecretScope": "LocalMachine",
              "ClientCertificatePath": "C:\\Certs\\client.pfx",
              "ServerThumbprint": "{{thumbprint}}"
            }
          ]
        }
        """);

        var settings = await ControllerSettings.LoadAsync(tempDir, _ => null);
        var profiles = settings.GetEffectiveProfiles();
        var active = settings.GetActiveProfile();

        Assert.Equal(2, profiles.Count);
        Assert.Equal("Living Room PC", active.Name);
        Assert.Equal("LAN mTLS", active.TransportDisplayLabel);
        Assert.Equal(DataProtectionScope.LocalMachine, active.GetSecretScope());
        Assert.Equal(new Uri("https://192.168.1.50:42832/"), active.GetBaseAddress());

        Assert.Equal("Named Pipe", profiles[0].TransportDisplayLabel);
        Assert.Equal(DataProtectionScope.CurrentUser, profiles[0].GetSecretScope());
    }

    [Theory]
    [InlineData("192.168.1.25")]
    [InlineData("localhost")]
    [InlineData("gaming-pc.local")]
    public void LoopbackHttpProfile_RejectsNonLoopbackHostname(string hostname)
    {
        var profile = new ControllerProfile
        {
            Name = "Bad Loopback",
            Transport = ControllerSettings.TransportLoopbackHttp,
            TargetHostname = hostname,
            Port = 42831,
            SecretFile = @"C:\Secrets\s.dpapi"
        };

        var ex = Assert.Throws<InvalidOperationException>(() => profile.Validate());
        Assert.Contains("127.0.0.1", ex.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(@"bad\pipe")]
    [InlineData("bad/pipe")]
    [InlineData("bad:pipe")]
    public void NamedPipeProfile_RejectsInvalidPipeName(string pipeName)
    {
        var profile = new ControllerProfile
        {
            Name = "Pipe",
            Transport = ControllerSettings.TransportNamedPipe,
            PipeName = pipeName,
            SecretFile = @"C:\Secrets\s.dpapi"
        };

        Assert.Throws<InvalidOperationException>(() => profile.Validate());
    }

    [Fact]
    public void LanMtlsProfile_RequiresClientCertAndTrustAnchor()
    {
        var missingCert = new ControllerProfile
        {
            Name = "LAN",
            Transport = ControllerSettings.TransportLanMtls,
            TargetHostname = "192.168.1.10",
            LanHttpsPort = 42832,
            SecretFile = @"C:\Secrets\s.dpapi",
            ServerThumbprint = new string('B', 40)
        };
        Assert.Throws<InvalidOperationException>(() => missingCert.Validate());

        var missingTrust = new ControllerProfile
        {
            Name = "LAN",
            Transport = ControllerSettings.TransportLanMtls,
            TargetHostname = "192.168.1.10",
            LanHttpsPort = 42832,
            SecretFile = @"C:\Secrets\s.dpapi",
            ClientCertificatePath = @"C:\Certs\client.pfx"
        };
        Assert.Throws<InvalidOperationException>(() => missingTrust.Validate());

        var badThumbprint = new ControllerProfile
        {
            Name = "LAN",
            Transport = ControllerSettings.TransportLanMtls,
            TargetHostname = "192.168.1.10",
            LanHttpsPort = 42832,
            SecretFile = @"C:\Secrets\s.dpapi",
            ClientCertificatePath = @"C:\Certs\client.pfx",
            ServerThumbprint = "NOT-HEX"
        };
        Assert.Throws<InvalidOperationException>(() => badThumbprint.Validate());
    }

    [Fact]
    public void Settings_RejectsDuplicateProfileNamesAndUnknownActiveProfile()
    {
        var duplicate = new ControllerSettings
        {
            Profiles =
            [
                new ControllerProfile { Name = "PC1", SecretFile = @"C:\s1.dpapi" },
                new ControllerProfile { Name = "pc1", SecretFile = @"C:\s2.dpapi" }
            ]
        };
        Assert.Throws<InvalidOperationException>(() => duplicate.GetEffectiveProfiles());

        var unknownActive = new ControllerSettings
        {
            ActiveProfileName = "DoesNotExist",
            Profiles = [new ControllerProfile { Name = "PC1", SecretFile = @"C:\s1.dpapi" }]
        };
        Assert.Throws<InvalidOperationException>(() => unknownActive.GetActiveProfile());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(61)]
    [InlineData(120)]
    public void Validate_RejectsOutOfRangePollIntervalSeconds(int pollInterval)
    {
        var settings = new ControllerSettings { PollIntervalSeconds = pollInterval };

        var ex = Assert.Throws<InvalidOperationException>(() => settings.Validate());
        Assert.Contains("PollIntervalSeconds", ex.Message);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(30)]
    [InlineData(60)]
    public void Validate_AcceptsValidPollIntervalSecondsRange(int pollInterval)
    {
        var settings = new ControllerSettings { PollIntervalSeconds = pollInterval };
        settings.Validate();
    }
}
