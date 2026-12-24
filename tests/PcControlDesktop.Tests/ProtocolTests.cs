using System.Text;
using System.Text.Json;
using PcControl.Protocol;
using PcControlDesktop.Services;
using Xunit;

namespace PcControlDesktop.Tests;

public sealed class ProtocolTests
{
    // =========================================================================
    // BootOrderParser — Linux efibootmgr -v
    // =========================================================================

    [Fact]
    public void BootOrderParser_ParsesLinuxEfiBootMgrVerboseOutputAndDetectsStickyDefault()
    {
        const string sample = """
        BootCurrent: 0002
        Timeout: 1 seconds
        BootOrder: 0002,0001,0003,0004
        BootNext: 0001
        Boot0001* Windows Boot Manager	HD(1,GPT,11111111-2222-3333-4444-555555555555,0x800,0x32000)/File(\EFI\Microsoft\Boot\bootmgfw.efi)WINDOWS.........
        Boot0002* ubuntu	HD(1,GPT,11111111-2222-3333-4444-555555555555,0x800,0x32000)/\EFI\ubuntu\shimx64.efi
        Boot0003  UEFI: Built-in EFI Shell	VenMedia(5023b95c-db26-429b-a648-bd47664c8012)..BO
        Boot0004* Fedora	HD(2,GPT,aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee,0x800,0x100000)/File(\EFI\fedora\shimx64.efi)
        Boot0005* UEFI OS	HD(1,GPT,11111111-2222-3333-4444-555555555555,0x800,0x32000)/File(\EFI\BOOT\BOOTX64.EFI)
        """;

        BootStateInfo state = BootOrderParser.ParseEfiBootMgr(sample, ProtocolConstants.OsLinux);

        Assert.True(state.IsUefi);
        Assert.Equal(ProtocolConstants.OsLinux, state.CurrentOs);
        Assert.Equal("0002", state.StickyDefaultId);
        Assert.Equal(ProtocolConstants.OsLinux, state.StickyDefaultOs);
        Assert.Equal("ubuntu", state.StickyDefaultLabel);
        Assert.Equal("0001", state.BootNextId);
        Assert.Equal(["0002", "0001", "0003", "0004"], state.BootOrder);
        Assert.Equal(5, state.Entries.Count);

        // Entries are sorted by BootOrder first, with unordered entries appended at the end
        Assert.Equal("0002", state.Entries[0].Id);
        Assert.True(state.Entries[0].IsCurrent);
        Assert.True(state.Entries[0].IsDefault);
        Assert.False(state.Entries[0].IsNext);
        Assert.True(state.Entries[0].IsActive);
        Assert.Equal(ProtocolConstants.OsLinux, state.Entries[0].OsKind);

        Assert.Equal("0001", state.Entries[1].Id);
        Assert.Equal("Windows Boot Manager", state.Entries[1].Label);
        Assert.Equal(ProtocolConstants.OsWindows, state.Entries[1].OsKind);
        Assert.True(state.Entries[1].IsNext);
        Assert.False(state.Entries[1].IsDefault);

        Assert.Equal("0003", state.Entries[2].Id);
        Assert.False(state.Entries[2].IsActive);
        Assert.Equal(ProtocolConstants.OsOther, state.Entries[2].OsKind);

        Assert.Equal("0004", state.Entries[3].Id);
        Assert.Equal(ProtocolConstants.OsLinux, state.Entries[3].OsKind);

        Assert.Equal("0005", state.Entries[4].Id);
        Assert.Equal(ProtocolConstants.OsOther, state.Entries[4].OsKind);
    }

    [Fact]
    public void BootOrderParser_ParseEfiBootMgr_SkipsInactiveFirstEntryForStickyDefaultAndHandlesSpaceSeparatedPaths()
    {
        const string sample = """
        BootCurrent: 0002
        BootOrder: 0003,0001,0002,0001
        Boot0003  Windows Boot Manager   HD(1,GPT,11111111-2222-3333-4444-555555555555,0x800,0x32000)/File(\EFI\Microsoft\Boot\bootmgfw.efi)
        Boot0001* Windows Boot Manager   HD(1,GPT,11111111-2222-3333-4444-555555555555,0x800,0x32000)/File(\EFI\Microsoft\Boot\bootmgfw.efi)
        Boot0002* Arch Linux   HD(1,GPT,11111111-2222-3333-4444-555555555555,0x800,0x32000)/File(\EFI\systemd\systemd-bootx64.efi)
        """;

        BootStateInfo state = BootOrderParser.ParseEfiBootMgr(sample);

        Assert.True(state.IsUefi);
        // Deduplicates repeated 0001 in BootOrder
        Assert.Equal(["0003", "0001", "0002"], state.BootOrder);
        // First active entry in BootOrder is 0001 (0003 is inactive)
        Assert.Equal("0001", state.StickyDefaultId);
        Assert.Equal(ProtocolConstants.OsWindows, state.StickyDefaultOs);
        Assert.Equal("Windows Boot Manager", state.Entries.Single(e => e.Id == "0001").Label);
        Assert.StartsWith("HD(1,GPT,", state.Entries.Single(e => e.Id == "0001").Path);
        Assert.Equal(ProtocolConstants.OsLinux, state.Entries.Single(e => e.Id == "0002").OsKind);
    }

    [Fact]
    public void BootOrderParser_ParseEfiBootMgr_HandlesLegacyBiosAndEmptyInput()
    {
        BootStateInfo legacy = BootOrderParser.ParseEfiBootMgr("EFI variables are not supported on this system.");
        Assert.False(legacy.IsUefi);
        Assert.Empty(legacy.Entries);
        Assert.Empty(legacy.BootOrder);

        BootStateInfo empty = BootOrderParser.ParseEfiBootMgr("   ");
        Assert.False(empty.IsUefi);
        Assert.Equal(ProtocolConstants.OsLinux, empty.CurrentOs);
    }

    // =========================================================================
    // BootOrderParser — Windows bcdedit /enum firmware
    // =========================================================================

    [Fact]
    public void BootOrderParser_ParsesWindowsBcdEditFirmwareOutput()
    {
        const string sample = """
        Firmware Boot Manager
        ---------------------
        identifier              {fwbootmgr}
        displayorder            {12345678-1234-1234-1234-123456789abc}
                                {bootmgr}
                                {87654321-4321-4321-4321-cba987654321}
        bootsequence            {bootmgr}
        timeout                 1

        Windows Boot Manager
        --------------------
        identifier              {bootmgr}
        device                  partition=\Device\HarddiskVolume1
        path                    \EFI\Microsoft\Boot\bootmgfw.efi
        description             Windows Boot Manager
        locale                  en-US
        default                 {current}
        displayorder            {current}
        timeout                 30

        Firmware Application (101fffff)
        -------------------------------
        identifier              {12345678-1234-1234-1234-123456789abc}
        device                  partition=\Device\HarddiskVolume1
        path                    \EFI\ubuntu\shimx64.efi
        description             ubuntu

        Firmware Application (101fffff)
        -------------------------------
        identifier              {87654321-4321-4321-4321-cba987654321}
        description             UEFI: PXE IPv4 NIC
        """;

        BootStateInfo state = BootOrderParser.ParseBcdEditFirmware(sample, ProtocolConstants.OsWindows);

        Assert.True(state.IsUefi);
        Assert.Equal(ProtocolConstants.OsWindows, state.CurrentOs);
        Assert.Equal("{12345678-1234-1234-1234-123456789abc}", state.StickyDefaultId);
        Assert.Equal(ProtocolConstants.OsLinux, state.StickyDefaultOs);
        Assert.Equal("ubuntu", state.StickyDefaultLabel);
        Assert.Equal("{bootmgr}", state.BootNextId);
        Assert.Equal(
            ["{12345678-1234-1234-1234-123456789abc}", "{bootmgr}", "{87654321-4321-4321-4321-cba987654321}"],
            state.BootOrder);

        Assert.Equal(3, state.Entries.Count);
        Assert.Equal("{12345678-1234-1234-1234-123456789abc}", state.Entries[0].Id);
        Assert.True(state.Entries[0].IsDefault);
        Assert.False(state.Entries[0].IsCurrent);

        Assert.Equal("{bootmgr}", state.Entries[1].Id);
        Assert.Equal(ProtocolConstants.OsWindows, state.Entries[1].OsKind);
        Assert.True(state.Entries[1].IsCurrent);
        Assert.True(state.Entries[1].IsNext);
        Assert.False(state.Entries[1].IsDefault);

        Assert.Equal(ProtocolConstants.OsOther, state.Entries[2].OsKind);
    }

    [Fact]
    public void BootOrderParser_ParsesPartialFwBootMgrOutputAndLocalizedHeaders()
    {
        const string partialFwMgr = """
        Start-Manager der Firmware
        --------------------------
        identifier              {fwbootmgr}
        displayorder            {bootmgr}
                                {aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee}
        timeout                 0
        """;

        BootStateInfo state = BootOrderParser.ParseBcdEditFirmware(partialFwMgr);
        Assert.True(state.IsUefi);
        Assert.Equal("{bootmgr}", state.StickyDefaultId);
        Assert.Equal(ProtocolConstants.OsWindows, state.StickyDefaultOs);
        Assert.Equal("Windows Boot Manager", state.StickyDefaultLabel);
        Assert.Equal(["{bootmgr}", "{aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee}"], state.BootOrder);

        BootStateInfo err = BootOrderParser.ParseBcdEditFirmware("The boot configuration data store could not be opened.\r\nAccess is denied.");
        Assert.False(err.IsUefi);
        Assert.Empty(err.Entries);
    }

    // =========================================================================
    // BootOrderParser — Rewriting, Classification, Target Resolution
    // =========================================================================

    [Fact]
    public void BootOrderParser_RewritesOrderDeduplicatesAndNormalizesIds()
    {
        Assert.Equal("0002,0001,0003", BootOrderParser.BuildNewEfiBootOrder(["0001", "0002", "0003"], "0002"));
        Assert.Equal("000A,0001,0002", BootOrderParser.BuildNewEfiBootOrder("0001, 0002, 000a, 0001", "Boot000a"));
        Assert.Equal("0005", BootOrderParser.BuildNewEfiBootOrder((string?)null, "0005"));
        Assert.Equal(
            ["{12345678-1234-1234-1234-123456789abc}", "{bootmgr}"],
            BootOrderParser.ReorderBootList(["{bootmgr}", "{12345678-1234-1234-1234-123456789abc}"], "{12345678-1234-1234-1234-123456789abc}"));

        Assert.Throws<ArgumentException>(() => BootOrderParser.BuildNewEfiBootOrder(["0001"], "   "));
    }

    [Theory]
    [InlineData("Windows Boot Manager", @"\EFI\Microsoft\Boot\bootmgfw.efi", ProtocolConstants.OsWindows)]
    [InlineData("Custom Entry", @"\EFI\Microsoft\Boot\winload.efi", ProtocolConstants.OsWindows)]
    [InlineData("UEFI OS", @"/EFI/ubuntu/shimx64.efi", ProtocolConstants.OsLinux)]
    [InlineData("Linux", @"\EFI\Microsoft\Boot\bootmgfw.efi", ProtocolConstants.OsWindows)] // Path wins over label
    [InlineData("CachyOS", "", ProtocolConstants.OsLinux)]
    [InlineData("Pop!_OS 24.04", "", ProtocolConstants.OsLinux)]
    [InlineData("systemd-boot", "", ProtocolConstants.OsLinux)]
    [InlineData("UEFI: PXE IPv4", "", ProtocolConstants.OsOther)]
    public void BootOrderParser_ClassifiesBootEntriesAccurately(string label, string path, string expected)
    {
        Assert.Equal(expected, BootOrderParser.ClassifyBootEntryOs(label, path));
    }

    [Fact]
    public void BootOrderParser_ResolveTargetEntry_PrefersExplicitIdThenActiveOrderedOsMatch()
    {
        var state = new BootStateInfo
        {
            IsUefi = true,
            BootOrder = ["0002", "0001"],
            Entries =
            [
                new UefiBootEntry { Id = "0009", Label = "Windows Inactive", OsKind = ProtocolConstants.OsWindows, IsActive = false },
                new UefiBootEntry { Id = "0001", Label = "Windows Boot Manager", OsKind = ProtocolConstants.OsWindows, Path = @"\EFI\Microsoft\Boot\bootmgfw.efi", IsActive = true },
                new UefiBootEntry { Id = "0002", Label = "ubuntu", OsKind = ProtocolConstants.OsLinux, Path = @"\EFI\ubuntu\shimx64.efi", IsActive = true }
            ]
        };

        Assert.Equal("0001", BootOrderParser.ResolveTargetEntry(state, ProtocolConstants.OsWindows)?.Id);
        Assert.Equal("0002", BootOrderParser.ResolveTargetEntry(state, ProtocolConstants.OsLinux)?.Id);
        Assert.Equal("0009", BootOrderParser.ResolveTargetEntry(state, ProtocolConstants.OsWindows, "Boot0009")?.Id);
        Assert.Null(BootOrderParser.ResolveTargetEntry(state, "UnknownOs"));
    }

    // =========================================================================
    // DualBootMatcher
    // =========================================================================

    [Theory]
    [InlineData("aa:bb:cc:dd:ee:ff", "AABBCCDDEEFF")]
    [InlineData("00-11-22-33-44-55", "001122334455")]
    [InlineData("0011.2233.4455", "001122334455")]
    [InlineData("00:00:00:00:00:00", "")]
    [InlineData("ff-ff-ff-ff-ff-ff", "")]
    [InlineData("not-a-mac", "")]
    [InlineData("aa:bb:cc", "")]
    [InlineData(null, "")]
    public void DualBootMatcher_NormalizesAndRejectsInvalidMacs(string? raw, string expected)
    {
        Assert.Equal(expected, DualBootMatcher.NormalizeMac(raw));
    }

    [Fact]
    public void DualBootMatcher_ScoresPhysicalMachineMatchesAndFindsBestDualBootSibling()
    {
        var winHost = new HostIdentity("h-win", "machine-uuid-1", "AA-BB-CC-DD-EE-FF", "192.168.1.50", "Windows", "os-win");
        var linuxSameMachineId = new HostIdentity("h-lin-1", "machine-uuid-1", "11-22-33-44-55-66", "192.168.1.99", "Linux", "os-lin-1");
        var linuxSameMac = new HostIdentity("h-lin-2", "", "aa:bb:cc:dd:ee:ff", "192.168.1.88", "Linux", "os-lin-2");
        var linuxSameIpOnly = new HostIdentity("h-lin-3", "", "", "192.168.1.50", "Linux", "os-lin-3");
        var linuxDifferentMacSameIp = new HostIdentity("h-lin-4", "", "99:88:77:66:55:44", "192.168.1.50", "Linux", "os-lin-4");
        var winSameMachine = new HostIdentity("h-win-2", "machine-uuid-1", "AA-BB-CC-DD-EE-FF", "192.168.1.50", "Windows", "os-win-2");

        Assert.Equal(3, DualBootMatcher.GetPhysicalMachineMatchScore(winHost, linuxSameMachineId));
        Assert.Equal(2, DualBootMatcher.GetPhysicalMachineMatchScore(winHost, linuxSameMac));
        Assert.Equal(1, DualBootMatcher.GetPhysicalMachineMatchScore(winHost, linuxSameIpOnly));
        Assert.Equal(0, DualBootMatcher.GetPhysicalMachineMatchScore(winHost, linuxDifferentMacSameIp));

        Assert.True(DualBootMatcher.AreDualBootSiblings(winHost, linuxSameMachineId));
        Assert.True(DualBootMatcher.AreDualBootSiblings(winHost, linuxSameMac));
        Assert.True(DualBootMatcher.AreDualBootSiblings(winHost, linuxSameIpOnly));
        Assert.False(DualBootMatcher.AreDualBootSiblings(winHost, linuxDifferentMacSameIp));
        Assert.False(DualBootMatcher.AreDualBootSiblings(winHost, winSameMachine)); // same OS
        Assert.False(DualBootMatcher.AreDualBootSiblings(winHost, winHost));        // self

        // Highest-score match wins (MachineId=3 > MAC=2 > IP=1)
        var best = DualBootMatcher.FindDualBootSibling(winHost, [linuxSameIpOnly, linuxSameMac, linuxDifferentMacSameIp, linuxSameMachineId]);
        Assert.Equal("h-lin-1", best?.Id);

        var allSiblings = DualBootMatcher.FindAllSiblingsOnSameMachine(winHost, [winHost, linuxSameIpOnly, linuxDifferentMacSameIp, linuxSameMac, linuxSameMachineId]);
        Assert.Equal(["h-lin-1", "h-lin-2", "h-lin-3"], allSiblings.Select(s => s.Id ?? string.Empty).ToArray());
    }

    // =========================================================================
    // SshConfigBlockBuilder
    // =========================================================================

    [Fact]
    public void SshConfigBlockBuilder_SanitizesAliasesAndBuildsDualBootHostKeyAlias()
    {
        Assert.Equal("My-Workstation", SshConfigBlockBuilder.SanitizeAlias("  -My Workstation!  "));
        Assert.Equal("pc-host", SshConfigBlockBuilder.SanitizeAlias("...---   "));
        Assert.Equal("workstation-linux", SshConfigBlockBuilder.BuildDefaultHostKeyAlias("Workstation", "Linux"));
        Assert.Equal("workstation-linux", SshConfigBlockBuilder.BuildDefaultHostKeyAlias("workstation-linux", "Linux"));
        Assert.Equal("workstation-windows", SshConfigBlockBuilder.BuildDefaultHostKeyAlias("Workstation", "Windows"));
    }

    [Fact]
    public void SshConfigBlockBuilder_UpsertIsIdempotentInsertsBeforeWildcardPreservesLineEndingsAndSplitsMultiAlias()
    {
        const string initialCrlf =
            "# Existing personal SSH config\r\n" +
            "\r\n" +
            "Host dev-win dev-alias\r\n" +
            "    HostName 192.168.1.50\r\n" +
            "    User winuser\r\n" +
            "\r\n" +
            "# Global defaults\r\n" +
            "Host *\r\n" +
            "    ServerAliveInterval 30\r\n";

        var winSpec = new SshHostBlockSpec
        {
            Alias = "dev-win",
            HostName = "192.168.1.50",
            User = "winuser",
            Port = 22,
            HostKeyAlias = "dev-windows",
            IdentityFile = @"C:\Users\Demo User\.ssh\id_ed25519",
            CheckHostIp = false,
            IdentitiesOnly = true
        };

        var linuxSpec = new SshHostBlockSpec
        {
            Alias = "dev-linux",
            HostName = "192.168.1.50",
            User = "linuxuser",
            Port = 2222,
            HostKeyAlias = "dev-linux",
            IdentityFile = "~/.ssh/id_ed25519",
            CheckHostIp = false,
            IdentitiesOnly = true
        };

        string afterWin = SshConfigBlockBuilder.UpsertHostBlock(initialCrlf, winSpec);
        // Preserves CRLF
        Assert.Contains("\r\n", afterWin);
        // Split multi-alias line without deleting dev-alias
        Assert.Contains("Host dev-alias\r\n", afterWin);
        Assert.DoesNotContain("Host dev-win dev-alias", afterWin);
        // Quoted IdentityFile with spaces + CheckHostIP no + HostKeyAlias
        Assert.Contains("    IdentityFile \"C:\\Users\\Demo User\\.ssh\\id_ed25519\"", afterWin);
        Assert.Contains("    HostKeyAlias dev-windows", afterWin);
        Assert.Contains("    CheckHostIP no", afterWin);
        // Inserted BEFORE Host * and kept # Global defaults attached to Host *
        Assert.True(afterWin.IndexOf("Host dev-win", StringComparison.Ordinal) < afterWin.IndexOf("# Global defaults", StringComparison.Ordinal));
        Assert.True(afterWin.IndexOf("# Global defaults", StringComparison.Ordinal) < afterWin.IndexOf("Host *", StringComparison.Ordinal));

        // Idempotent second upsert produces identical output (no duplicate marker comments)
        string afterWinAgain = SshConfigBlockBuilder.UpsertHostBlock(afterWin, winSpec);
        Assert.Equal(afterWin, afterWinAgain);

        // Add dual-boot Linux sibling sharing the exact same IP with distinct HostKeyAlias
        string afterBoth = SshConfigBlockBuilder.UpsertHostBlock(afterWinAgain, linuxSpec);
        string afterBothAgain = SshConfigBlockBuilder.UpsertHostBlock(afterBoth, linuxSpec);
        Assert.Equal(afterBoth, afterBothAgain);

        // Parse back with existing SshConfigService to confirm full compatibility
        var parsedHosts = SshConfigService.ParsePrimaryHosts(afterBoth.Split("\r\n"), includeActionShortcuts: false);
        Assert.Contains(parsedHosts, h => h.Alias == "dev-win" && h.HostKeyAlias == "dev-windows");
        Assert.Contains(parsedHosts, h => h.Alias == "dev-linux" && h.HostKeyAlias == "dev-linux" && h.Port == 2222);
        Assert.Contains(parsedHosts, h => h.Alias == "dev-alias");

        // Remove single-alias managed block cleanly
        string afterRemove = SshConfigBlockBuilder.RemoveHostBlock(afterBoth, "dev-linux");
        Assert.DoesNotContain("Host dev-linux", afterRemove);
        Assert.Contains("Host dev-win", afterRemove);
        Assert.Contains("Host *", afterRemove);
    }

    [Fact]
    public void SshConfigBlockBuilder_RejectsNewlineAndDirectiveInjection()
    {
        Assert.Throws<ArgumentException>(() => SshConfigBlockBuilder.RenderHostBlockLines(new SshHostBlockSpec
        {
            Alias = "box\nProxyCommand calc",
            HostName = "192.168.1.50"
        }));

        Assert.Throws<ArgumentException>(() => SshConfigBlockBuilder.RenderHostBlockLines(new SshHostBlockSpec
        {
            Alias = "box*",
            HostName = "192.168.1.50"
        }));

        Assert.Throws<ArgumentException>(() => SshConfigBlockBuilder.RenderHostBlockLines(new SshHostBlockSpec
        {
            Alias = "box",
            HostName = "192.168.1.50\r\nLocalCommand evil"
        }));

        Assert.Throws<ArgumentException>(() => SshConfigBlockBuilder.RenderHostBlockLines(new SshHostBlockSpec
        {
            Alias = "box",
            HostName = "192.168.1.50",
            IdentityFile = "~/.ssh/id_ed25519\nProxyCommand bad"
        }));
    }

    // =========================================================================
    // DiscoveryCodec & Protocol DTO Serialization Compatibility
    // =========================================================================

    [Fact]
    public void DiscoveryCodec_RoundTripsValidPacketsAndRejectsMalformedOrSpoofedPayloads()
    {
        var probe = new DiscoveryProbePacket { ClientId = "client-1", ClientName = "Laptop", Nonce = "abc123" };
        byte[] probeBytes = DiscoveryCodec.SerializeProbe(probe);
        Assert.True(DiscoveryCodec.TryParseProbe(probeBytes, out var parsedProbe));
        Assert.Equal("client-1", parsedProbe!.ClientId);
        Assert.Equal("abc123", parsedProbe.Nonce);
        Assert.False(DiscoveryCodec.TryParseBeacon(probeBytes, out _));

        var beacon = new DiscoveryBeacon
        {
            MachineId = "m-1",
            MacAddress = "AA-BB-CC-DD-EE-FF",
            BroadcastAddress = "192.168.1.255",
            OsId = "os-1",
            OsKind = ProtocolConstants.OsLinux,
            Hostname = "dev-box",
            DisplayName = "Dev Box (Linux)",
            AgentPort = ProtocolConstants.DefaultAgentPort,
            TlsThumbprint = "ABCDEF0123456789",
            PairingActive = true,
            StickyDefaultOs = ProtocolConstants.OsWindows,
            StickyDefaultLabel = "Windows Boot Manager",
            SshUser = "dev",
            SshPort = 22
        };
        byte[] beaconBytes = DiscoveryCodec.SerializeBeacon(beacon);
        Assert.True(DiscoveryCodec.TryParseBeacon(beaconBytes, out var parsedBeacon));
        Assert.Equal("m-1", parsedBeacon!.MachineId);
        Assert.Equal(ProtocolConstants.OsWindows, parsedBeacon.StickyDefaultOs);
        Assert.False(DiscoveryCodec.TryParseProbe(beaconBytes, out _));

        // Reject wrong magic, oversized, empty, and empty-identity beacons
        Assert.False(DiscoveryCodec.TryParseProbe([], out _));
        Assert.False(DiscoveryCodec.TryParseBeacon(Encoding.UTF8.GetBytes("{\"magic\":\"WRONG\",\"kind\":\"beacon\",\"osId\":\"1\"}"), out _));
        Assert.False(DiscoveryCodec.TryParseBeacon(Encoding.UTF8.GetBytes("{\"magic\":\"PCCONTROL_V2\",\"kind\":\"beacon\"}"), out _));
        Assert.False(DiscoveryCodec.TryParseProbe(new byte[9000], out _));
        Assert.False(DiscoveryCodec.TryParseBeacon(new byte[17000], out _));
    }

    [Fact]
    public void ProtocolDtos_SerializeCompatiblyWithDesktopModels()
    {
        var snapDto = new DisplaySnapshotDto
        {
            GpuName = "Intel(R) Arc(TM) A770 Graphics",
            GpuPowerState = "D3",
            TotalVramMb = 16384,
            UsedDedicatedVramMb = 0,
            IsLinux = true,
            DisplayManagerName = "gdm3",
            DisplayManagerRunning = false,
            SystemdDefaultTarget = "multi-user.target"
        };

        string snapJson = JsonSerializer.Serialize(snapDto, ProtocolJson.Default);
        var desktopSnap = RemoteDisplayController.ParseDisplaySnapshotJson(snapJson);
        Assert.NotNull(desktopSnap);
        Assert.True(desktopSnap!.IsLinux);
        Assert.Equal("D3", desktopSnap.GpuPowerState);
        Assert.Equal("gdm3", desktopSnap.DisplayManagerName);

        var policyDto = new SleepPolicyDto
        {
            ActiveSchemeName = "Balanced",
            UnattendedSleepSeconds = 120,
            NormalSleepSeconds = 0,
            ActiveSystemRequests = ["[PROCESS] PcControlAgent"]
        };
        string policyJson = JsonSerializer.Serialize(policyDto, ProtocolJson.Default);
        var desktopPolicy = RemoteKeepAwakeService.ParseSleepPolicyJson(policyJson);
        Assert.NotNull(desktopPolicy);
        Assert.Equal(120, desktopPolicy!.UnattendedSleepSeconds);
        Assert.True(desktopPolicy.IsAggressiveDefault);
    }
}
