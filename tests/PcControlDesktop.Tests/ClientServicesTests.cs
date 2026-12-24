using PcControl.Protocol;
using PcControlDesktop.Models;
using PcControlDesktop.Services;
using Xunit;

namespace PcControlDesktop.Tests;

public sealed class ClientServicesTests
{
    [Fact]
    public void AppConfig_AddOrUpdatePairedAgentHost_LinksDualBootSiblingsInheritsWolAndSyncsStickyBoot()
    {
        var cfg = new AppConfig();
        cfg.EnsureHostsMigrated();

        var winInfo = new AgentInfoResponse
        {
            MachineId = "hw-machine-001",
            OsId = "os-win-001",
            OsKind = ProtocolConstants.OsWindows,
            Hostname = "WORKSTATION",
            DisplayName = "Workstation (Windows)",
            AgentPort = 47820,
            TlsThumbprint = "aa:bb:cc:dd:ee:ff:00:11:22:33:44:55:66:77:88:99",
            MacAddress = "00:11:22:33:44:55",
            PrimaryIp = "192.168.1.50",
            BroadcastAddress = "192.168.1.255",
            SshUser = "winuser",
            SshPort = 22,
            BootState = new BootStateInfo
            {
                IsUefi = true,
                StickyDefaultOs = ProtocolConstants.OsWindows,
                StickyDefaultLabel = "Windows Boot Manager"
            }
        };

        HostWorkspace winWs = cfg.AddOrUpdatePairedAgentHost("192.168.1.50", winInfo, "cli-win", "tok-win-secret");
        Assert.Single(cfg.Hosts); // Reused initial blank workspace
        Assert.True(winWs.Profile.IsAgentPaired);
        Assert.True(winWs.Profile.UseAgent);
        Assert.Equal("AABBCCDDEEFF00112233445566778899", winWs.Profile.Agent.NormalizedThumbprint);
        Assert.Equal("00-11-22-33-44-55", winWs.Profile.MacAddress);
        Assert.Equal(RemoteOsKind.Windows, winWs.Profile.LastKnownStickyOs);

        // Pair Linux dual-boot sibling on the same machine (without MAC populated in payload -> inherits from Windows!)
        var linuxInfo = new AgentInfoResponse
        {
            MachineId = "hw-machine-001",
            OsId = "os-linux-002",
            OsKind = ProtocolConstants.OsLinux,
            Hostname = "workstation-linux",
            DisplayName = "Workstation (Ubuntu)",
            AgentPort = 47820,
            TlsThumbprint = "11223344556677889900AABBCCDDEEFF",
            MacAddress = "",
            PrimaryIp = "192.168.1.50",
            BroadcastAddress = "",
            SshUser = "linuxuser",
            SshPort = 22,
            BootState = new BootStateInfo
            {
                IsUefi = true,
                StickyDefaultOs = ProtocolConstants.OsLinux,
                StickyDefaultLabel = "ubuntu"
            }
        };

        HostWorkspace linuxWs = cfg.AddOrUpdatePairedAgentHost("192.168.1.50", linuxInfo, "cli-lin", "tok-lin-secret");
        Assert.Equal(2, cfg.Hosts.Count);
        Assert.Equal("00-11-22-33-44-55", linuxWs.Profile.MacAddress);
        Assert.Equal("192.168.1.255", linuxWs.Profile.BroadcastAddress);

        // Dual-boot sibling lookup works symmetrically
        Assert.Equal(winWs.Id, cfg.FindDualBootSibling(linuxWs)?.Id);
        Assert.Equal(linuxWs.Id, cfg.FindDualBootSibling(winWs)?.Id);

        // Sticky boot state propagated to Windows sibling too
        Assert.Equal(RemoteOsKind.Linux, winWs.Profile.LastKnownStickyOs);
        Assert.Equal("ubuntu", winWs.Profile.LastKnownStickyLabel);
    }

    [Fact]
    public void ConfigImportExport_NeverLeaksAgentAuthTokensIntoExportedJson()
    {
        var cfg = new AppConfig
        {
            AutoSwitchDualBoot = false,
            Profile = new PcProfile
            {
                DisplayName = "Workstation",
                HostIp = "192.168.1.50",
                Agent = new AgentConnectionConfig
                {
                    Enabled = true,
                    Port = 47820,
                    MachineId = "m-1",
                    OsId = "os-1",
                    TlsThumbprint = "AABBCCDDEEFF",
                    ClientId = "cli-secret-id",
                    AuthToken = "super-secret-agent-token-xyz"
                }
            },
            Bridge = new BridgeSettings
            {
                AutoConnectOnOnline = true,
                Forwards = [new PortForwardRule { Id = "f1", Name = "API", LocalPort = 18080, RemotePort = 18080 }]
            }
        };

        string exported = ConfigImportExport.ExportUnifiedJson(cfg);
        Assert.DoesNotContain("super-secret-agent-token-xyz", exported, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cli-secret-id", exported, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"autoConnectOnOnline\": true", exported);
        Assert.Contains("\"autoSwitchDualBoot\": false", exported);

        AppConfig imported = ConfigImportExport.ImportJson(exported, new AppConfig());
        Assert.True(imported.Bridge.AutoConnectOnOnline);
        Assert.False(imported.AutoSwitchDualBoot);
    }

    [Fact]
    public void AgentDiscoveryService_TryReconcilePairedHost_RequiresBothOsIdAndThumbprintMatch()
    {
        var cfg = new AppConfig();
        cfg.EnsureHostsMigrated();
        var winWs = cfg.AddOrUpdatePairedAgentHost(
            "192.168.1.50",
            new AgentInfoResponse
            {
                MachineId = "m-1",
                OsId = "os-win",
                OsKind = ProtocolConstants.OsWindows,
                TlsThumbprint = "AABBCCDDEEFF11223344556677889900",
                MacAddress = "00-11-22-33-44-55",
                BroadcastAddress = "192.168.1.255"
            },
            "cli-1",
            "tok-1");

        // Spoofed beacon with matching OsId but WRONG thumbprint MUST be rejected (prevents LAN IP redirection!)
        var spoofedAgent = new DiscoveredAgent
        {
            Key = "os:os-win",
            IpAddress = "192.168.1.250",
            Beacon = new DiscoveryBeacon
            {
                OsId = "os-win",
                TlsThumbprint = "DEADBEEFDEADBEEFDEADBEEFDEADBEEF",
                AgentPort = 47820
            }
        };
        Assert.False(AgentDiscoveryService.TryReconcilePairedHost(cfg, spoofedAgent, out _, out _));
        Assert.Equal("192.168.1.50", winWs.Profile.HostIp);

        // Legitimate beacon with BOTH OsId and TlsThumbprint matching updates DHCP IP & sticky boot metadata
        var legitAgent = new DiscoveredAgent
        {
            Key = "os:os-win",
            IpAddress = "192.168.1.65",
            Beacon = new DiscoveryBeacon
            {
                MachineId = "m-1",
                OsId = "os-win",
                OsKind = ProtocolConstants.OsWindows,
                TlsThumbprint = "aa:bb:cc:dd:ee:ff:11:22:33:44:55:66:77:88:99:00",
                BroadcastAddress = "192.168.1.255",
                AgentPort = 47820,
                StickyDefaultOs = ProtocolConstants.OsLinux,
                StickyDefaultLabel = "ubuntu"
            }
        };

        Assert.True(AgentDiscoveryService.TryReconcilePairedHost(cfg, legitAgent, out var matched, out string? oldIp));
        Assert.Equal(winWs.Id, matched?.Id);
        Assert.Equal("192.168.1.50", oldIp);
        Assert.Equal("192.168.1.65", winWs.Profile.HostIp);
        Assert.Equal(RemoteOsKind.Linux, winWs.Profile.LastKnownStickyOs);
        Assert.Equal("ubuntu", winWs.Profile.LastKnownStickyLabel);
    }

    [Fact]
    public void PcProfile_ConnectionModeResolutionRespectsManualOverrideAndPairingState()
    {
        var profile = new PcProfile
        {
            HostIp = "192.168.1.50",
            SshHost = "workstation",
            ConnectionMode = HostConnectionMode.Auto,
            Agent = new AgentConnectionConfig { Enabled = false }
        };

        Assert.False(profile.IsAgentPaired);
        Assert.Equal(HostConnectionMode.Ssh, profile.EffectiveConnectionMode);
        Assert.False(profile.UseAgent);

        profile.Agent.Enabled = true;
        profile.Agent.ClientId = "cli-1";
        profile.Agent.AuthToken = "tok-1";
        profile.Agent.TlsThumbprint = "AABBCC";

        Assert.True(profile.IsAgentPaired);
        Assert.Equal(HostConnectionMode.Agent, profile.EffectiveConnectionMode);
        Assert.True(profile.UseAgent);

        // Explicit SSH override disables Agent dispatch even when paired
        profile.ConnectionMode = HostConnectionMode.Ssh;
        Assert.Equal(HostConnectionMode.Ssh, profile.EffectiveConnectionMode);
        Assert.False(profile.UseAgent);
    }
}
