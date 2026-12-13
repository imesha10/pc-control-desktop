using System.Net;
using System.Text.Json;
using PcControlDesktop.Models;
using PcControlDesktop.Services;
using Xunit;

namespace PcControlDesktop.Tests;

public sealed class CoreTests
{
    [Fact]
    public void WakeOnLanMath_BuildsValid102ByteMagicPacket()
    {
        byte[] mac = WakeOnLanMath.ParseMacAddress("aa:bb:cc:dd:ee:ff");
        byte[] packet = WakeOnLanMath.BuildMagicPacket(mac);

        Assert.Equal(102, packet.Length);
        for (int i = 0; i < 6; i++) Assert.Equal(0xFF, packet[i]);
        for (int rep = 0; rep < 16; rep++)
        {
            Assert.Equal(0xAA, packet[6 + rep * 6 + 0]);
            Assert.Equal(0xFF, packet[6 + rep * 6 + 5]);
        }
    }

    [Theory]
    [InlineData("aa:bb:cc:dd:ee:ff", "AA-BB-CC-DD-EE-FF")]
    [InlineData("001122334455", "00-11-22-33-44-55")]
    [InlineData("12-34-56-78-9a-bc", "12-34-56-78-9A-BC")]
    public void WakeOnLanMath_FormatsMacCleanly(string input, string expected)
    {
        Assert.Equal(expected, WakeOnLanMath.FormatMacAddress(input));
    }

    [Theory]
    [InlineData("192.168.1.50", 24, "192.168.1.255")]
    [InlineData("10.0.4.15", 16, "10.0.255.255")]
    [InlineData("192.168.10.20", 25, "192.168.10.127")]
    public void WakeOnLanMath_CalculatesSubnetBroadcast(string ip, int prefix, string expected)
    {
        Assert.Equal(expected, WakeOnLanMath.CalculateBroadcastAddress(ip, prefix));
    }

    [Fact]
    public void WakeOnLanMath_SubnetComparisonWorks()
    {
        Assert.True(WakeOnLanMath.IsInSameSubnet(
            IPAddress.Parse("192.168.1.10"),
            IPAddress.Parse("192.168.1.50"),
            IPAddress.Parse("255.255.255.0")));

        Assert.False(WakeOnLanMath.IsInSameSubnet(
            IPAddress.Parse("192.168.2.10"),
            IPAddress.Parse("192.168.1.50"),
            IPAddress.Parse("255.255.255.0")));
    }

    [Fact]
    public void ConfigImportExport_RoundTripsUnifiedJsonAndAndroidSchema()
    {
        var original = new AppConfig
        {
            ThemeMode = AppThemeMode.Midnight,
            Profile = new PcProfile
            {
                DisplayName = "Studio Rig",
                SshHost = "STUDIO",
                HostIp = "192.168.1.88",
                SshUsername = "creator",
                SshPort = 2222,
                MacAddress = "AA-BB-CC-DD-EE-FF",
                BroadcastAddress = "192.168.1.255",
                WolPort = 9,
                WakeTimeoutSeconds = 75,
                ConfirmShutdown = false
            },
            WindowsServices =
            [
                new ManagedWindowsService { ServiceName = "SunshineService", DisplayName = "Sunshine", PinnedToHome = true }
            ],
            ScriptServices =
            [
                ConfigImportExport.InferZeroTemplate()
            ],
            Bridge = new BridgeSettings
            {
                SshHost = "STUDIO",
                LocalPort = 18080,
                RemotePort = 18080,
                SyncPorts = true,
                AutoReconnect = true
            }
        };

        string exported = ConfigImportExport.ExportUnifiedJson(original);
        Assert.Contains("\"profile\"", exported);
        Assert.Contains("\"windowsServices\"", exported);
        Assert.Contains("\"scriptServices\"", exported);
        Assert.Contains("\"AMOLED\"", exported); // Android companion compatibility

        AppConfig reimported = ConfigImportExport.ImportJson(exported, new AppConfig());
        Assert.Equal("Studio Rig", reimported.Profile.DisplayName);
        Assert.Equal("192.168.1.88", reimported.Profile.HostIp);
        Assert.Equal(2222, reimported.Profile.SshPort);
        Assert.Equal(AppThemeMode.Midnight, reimported.ThemeMode);
        Assert.Single(reimported.WindowsServices);
        Assert.Single(reimported.ScriptServices);
        Assert.Equal(18080, reimported.Bridge.LocalPort);
    }

    [Fact]
    public void ConfigImportExport_ImportsLegacyWakeAndSleepConsoleConfig()
    {
        const string legacyJson = """
        {
          "DisplayName": "Gaming PC",
          "SshHost": "GAMER",
          "HostIp": "192.168.5.42",
          "SshPort": 22,
          "MacAddress": "11-22-33-44-55-66",
          "BroadcastAddress": "192.168.5.255",
          "WolPort": 9,
          "ManagedServices": [
            { "ServiceName": "SunshineService", "DisplayName": "Sunshine" }
          ]
        }
        """;

        AppConfig imported = ConfigImportExport.ImportJson(legacyJson, new AppConfig());
        Assert.Equal("Gaming PC", imported.Profile.DisplayName);
        Assert.Equal("GAMER", imported.Profile.SshHost);
        Assert.Equal("GAMER", imported.Bridge.SshHost);
        Assert.Equal("192.168.5.42", imported.Profile.HostIp);
        Assert.Equal("11-22-33-44-55-66", imported.Profile.MacAddress);
        Assert.Single(imported.WindowsServices);
    }

    [Fact]
    public void ConfigImportExport_ImportsLegacyLoopBridgeSettings()
    {
        const string loopBridgeJson = """
        {
          "SshHost": "AI-BOX",
          "LocalPort": 8090,
          "RemotePort": 18080,
          "SyncPorts": false,
          "AutoReconnect": true,
          "AutoConnectOnLaunch": true
        }
        """;

        AppConfig imported = ConfigImportExport.ImportJson(loopBridgeJson, new AppConfig());
        Assert.Equal("AI-BOX", imported.Bridge.SshHost);
        Assert.Equal(8090, imported.Bridge.LocalPort);
        Assert.Equal(18080, imported.Bridge.RemotePort);
        Assert.False(imported.Bridge.SyncPorts);
        Assert.True(imported.Bridge.AutoConnectOnLaunch);
    }

    [Fact]
    public void SshConfigService_ParsesAliasesAndSkipsWildcardsAndRemoteCommands()
    {
        string[] lines =
        [
            "# Comment",
            "Host workstation",
            "  HostName 192.168.1.50",
            "  User admin",
            "  Port 2222",
            "",
            "Host jump-cmd",
            "  HostName 192.168.1.99",
            "  RemoteCommand tmux attach",
            "",
            "Host *",
            "  ServerAliveInterval 30"
        ];

        var hosts = SshConfigService.ParseConfigLines(lines);
        Assert.Single(hosts);
        Assert.Equal("workstation", hosts[0].Alias);
        Assert.Equal("192.168.1.50", hosts[0].HostName);
        Assert.Equal("admin", hosts[0].User);
        Assert.Equal(2222, hosts[0].Port);
    }

    [Fact]
    public void SshTunnelService_ValidatesInputsAndBuildsOpenCodeSnippet()
    {
        Assert.True(SshTunnelService.ValidateInputs("WORKSTATION", 18080, 18080, out _));
        Assert.False(SshTunnelService.ValidateInputs("-oProxyCommand=bad", 18080, 18080, out _));
        Assert.False(SshTunnelService.ValidateInputs("WORKSTATION", 80, 18080, out _));

        string snippet = SshTunnelService.BuildOpenCodeSnippet(18080, "Qwen4-35B");
        using JsonDocument doc = JsonDocument.Parse(snippet);
        string baseUrl = doc.RootElement
            .GetProperty("provider")
            .GetProperty("pccontrol-bridge")
            .GetProperty("options")
            .GetProperty("baseURL")
            .GetString()!;
        Assert.Equal("http://127.0.0.1:18080/v1", baseUrl);
    }

    [Fact]
    public void RemoteServicesController_ValidatesServiceNamesAndResolvesScriptVariants()
    {
        Assert.True(RemoteServicesController.IsSafeServiceName("SunshineService"));
        Assert.False(RemoteServicesController.IsSafeServiceName("foo; rm -rf /"));

        var iz = ConfigImportExport.InferZeroTemplate();
        iz.SelectedScript = "start-qwen4.ps1";
        string resolved = RemoteServicesController.ResolveEffectiveScriptCommand(iz);
        Assert.Contains("start-qwen4.ps1", resolved);
        Assert.DoesNotContain("{script}", resolved);
    }

    [Fact]
    public void RemoteServicesController_ParsesAuthorizedKeyLineAndComputesSha256Fingerprint()
    {
        const string sampleLine = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8g pc-control@mobile";
        var parsed = RemoteServicesController.ParseAuthorizedKeyLine(sampleLine, @"C:\ProgramData\ssh\administrators_authorized_keys");

        Assert.NotNull(parsed);
        Assert.Equal("ssh-ed25519", parsed!.KeyType);
        Assert.Equal("pc-control@mobile", parsed.Comment);
        Assert.StartsWith("SHA256:", parsed.FingerprintSha256);
    }
}
