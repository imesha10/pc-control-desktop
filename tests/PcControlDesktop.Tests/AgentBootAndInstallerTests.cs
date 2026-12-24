using System.IO;
using System.Text.Json;
using PcControl.Protocol;
using PcControlAgent;
using PcControlAgent.Services;
using Xunit;

namespace PcControlDesktop.Tests;

public sealed class AgentBootAndInstallerTests : IDisposable
{
    private readonly string _tempRoot;

    public AgentBootAndInstallerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"pccontrol-boot-inst-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup
        }
    }

    // =========================================================================
    // BootManagerService.ParseWindowsBcdEditQueryResult
    // =========================================================================

    [Fact]
    public void BootManagerService_NonElevatedBcdEditAccessDeniedOnStdOut_ReturnsAdminInstallHint()
    {
        const string stdOut = "The boot configuration data store could not be opened.\r\nAccess is denied.\r\n";

        BootStateInfo state = BootManagerService.ParseWindowsBcdEditQueryResult(
            ok: false,
            stdOut: stdOut,
            stdErr: string.Empty,
            isElevated: false);

        Assert.False(state.IsUefi);
        Assert.False(state.CanModifyBootOrder);
        Assert.Equal(ProtocolConstants.OsWindows, state.CurrentOs);
        Assert.Contains("without Administrator privileges", state.SetupHint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("PcControlAgent.exe install", state.SetupHint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("No UEFI firmware boot manager", state.SetupHint, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BootManagerService_ElevatedBcdEditAccessDeniedOnStdOut_StillReturnsAdminInstallHint()
    {
        const string stdOut = "The boot configuration data store could not be opened.\r\nAccess is denied.\r\n";

        BootStateInfo state = BootManagerService.ParseWindowsBcdEditQueryResult(
            ok: false,
            stdOut: stdOut,
            stdErr: string.Empty,
            isElevated: true);

        Assert.False(state.IsUefi);
        Assert.False(state.CanModifyBootOrder);
        Assert.Contains("without Administrator privileges", state.SetupHint, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BootManagerService_ElevatedBcdEditOtherFailure_SurfacesCombinedOutput()
    {
        BootStateInfo state = BootManagerService.ParseWindowsBcdEditQueryResult(
            ok: false,
            stdOut: "Firmware store unavailable on BIOS machine.",
            stdErr: "ERROR: 0x00000001",
            isElevated: true);

        Assert.False(state.IsUefi);
        Assert.False(state.CanModifyBootOrder);
        Assert.Contains("ERROR: 0x00000001", state.SetupHint, StringComparison.Ordinal);
        Assert.Contains("Firmware store unavailable on BIOS machine.", state.SetupHint, StringComparison.Ordinal);
        Assert.DoesNotContain("without Administrator privileges", state.SetupHint, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BootManagerService_ValidUefiOutput_ReflectsElevationAndEntries()
    {
        const string bcdSample = """
            Firmware Boot Manager
            ---------------------
            identifier              {fwbootmgr}
            displayorder            {bootmgr}
                                    {11111111-2222-3333-4444-555555555555}
            timeout                 2

            Windows Boot Manager
            --------------------
            identifier              {bootmgr}
            device                  partition=\Device\HarddiskVolume1
            path                    \EFI\Microsoft\Boot\bootmgfw.efi
            description             Windows Boot Manager

            Firmware Application (101fffff)
            -------------------------------
            identifier              {11111111-2222-3333-4444-555555555555}
            device                  partition=\Device\HarddiskVolume1
            path                    \EFI\ubuntu\shimx64.efi
            description             ubuntu
            """;

        BootStateInfo elevated = BootManagerService.ParseWindowsBcdEditQueryResult(
            ok: true, stdOut: bcdSample, stdErr: string.Empty, isElevated: true);
        Assert.True(elevated.IsUefi);
        Assert.True(elevated.CanModifyBootOrder);
        Assert.True(string.IsNullOrEmpty(elevated.SetupHint));
        Assert.Equal(ProtocolConstants.OsWindows, elevated.StickyDefaultOs);
        Assert.Equal(2, elevated.Entries.Count);

        BootStateInfo nonElevated = BootManagerService.ParseWindowsBcdEditQueryResult(
            ok: true, stdOut: bcdSample, stdErr: string.Empty, isElevated: false);
        Assert.True(nonElevated.IsUefi);
        Assert.False(nonElevated.CanModifyBootOrder);
        Assert.Contains("without Administrator privileges", nonElevated.SetupHint, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BootManagerService_ElevatedLegacyBiosEmptyBcd_ReturnsLegacyHint()
    {
        BootStateInfo state = BootManagerService.ParseWindowsBcdEditQueryResult(
            ok: true,
            stdOut: "Windows Boot Manager\r\nidentifier {bootmgr}\r\n",
            stdErr: string.Empty,
            isElevated: true);

        Assert.False(state.IsUefi);
        Assert.False(state.CanModifyBootOrder);
        Assert.Contains("No UEFI firmware boot manager", state.SetupHint, StringComparison.OrdinalIgnoreCase);
    }

    // =========================================================================
    // ServiceInstaller: Process Matching, Binary Staging & Seamless Migration
    // =========================================================================

    [Theory]
    [InlineData("PcControlAgent", true)]
    [InlineData("PcControlAgent.exe", true)]
    [InlineData("PC-Control-Agent-v2.0.0-win-x64", true)]
    [InlineData("PC-Control-Agent-v2.0.0-win-x64.exe", true)]
    [InlineData("pccontrol-agent", true)]
    [InlineData("pccontrol-agent-linux-x64", true)]
    [InlineData("PcControlDesktop", false)]
    [InlineData("PC-Control-Desktop-v2.0.0-win-x64-standalone", false)]
    [InlineData("dotnet", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void ServiceInstaller_IsAgentProcessName_MatchesOnlyAgentBinaries(string? procName, bool expected)
    {
        Assert.Equal(expected, ServiceInstaller.IsAgentProcessName(procName));
    }

    [Fact]
    public void ServiceInstaller_StageBinaryForService_CopiesSingleFileAndNoOpsWhenSamePath()
    {
        string downloadsDir = Path.Combine(_tempRoot, "downloads");
        string programFilesDir = Path.Combine(_tempRoot, "program-files", "PcControlAgent");
        Directory.CreateDirectory(downloadsDir);

        string srcExe = Path.Combine(downloadsDir, "PC-Control-Agent-v2.0.0-win-x64.exe");
        string dstExe = Path.Combine(programFilesDir, "PcControlAgent.exe");
        byte[] fakeBinary = "FAKE-AGENT-BINARY-PAYLOAD-V2"u8.ToArray();
        File.WriteAllBytes(srcExe, fakeBinary);

        string staged = ServiceInstaller.StageBinaryForService(srcExe, dstExe);
        Assert.Equal(Path.GetFullPath(dstExe), staged);
        Assert.True(File.Exists(dstExe));
        Assert.Equal(fakeBinary, File.ReadAllBytes(dstExe));
        Assert.Equal(ServiceInstaller.LinuxStagedBinaryPath, ServiceInstaller.GetDefaultLinuxStagedBinaryPath(srcExe));

        // Same-path staging must succeed as a no-op
        string reStaged = ServiceInstaller.StageBinaryForService(dstExe, dstExe);
        Assert.Equal(Path.GetFullPath(dstExe), reStaged);
    }

    [Fact]
    public void ServiceInstaller_StageBinaryForService_CopiesCompanionFilesForMultiFileBuild()
    {
        string srcDir = Path.Combine(_tempRoot, "multi-src");
        string dstDir = Path.Combine(_tempRoot, "multi-dst");
        Directory.CreateDirectory(srcDir);

        string srcExe = Path.Combine(srcDir, "PcControlAgent");
        File.WriteAllText(srcExe, "exe");
        File.WriteAllText(Path.Combine(srcDir, "PcControlAgent.dll"), "dll");
        File.WriteAllText(Path.Combine(srcDir, "PcControl.Protocol.dll"), "proto");
        File.WriteAllText(Path.Combine(srcDir, "PcControlAgent.deps.json"), "{}");
        File.WriteAllText(Path.Combine(srcDir, "PcControlAgent.runtimeconfig.json"), "{}");

        Assert.Equal("/opt/pccontrol-agent/PcControlAgent", ServiceInstaller.GetDefaultLinuxStagedBinaryPath(srcExe));

        string dstExe = Path.Combine(dstDir, "PcControlAgent");
        ServiceInstaller.StageBinaryForService(srcExe, dstExe);

        Assert.True(File.Exists(dstExe));
        Assert.True(File.Exists(Path.Combine(dstDir, "PcControlAgent.dll")));
        Assert.True(File.Exists(Path.Combine(dstDir, "PcControl.Protocol.dll")));
        Assert.True(File.Exists(Path.Combine(dstDir, "PcControlAgent.deps.json")));
        Assert.True(File.Exists(Path.Combine(dstDir, "PcControlAgent.runtimeconfig.json")));
    }

    [Fact]
    public void ServiceInstaller_TryMigrateUserDataDirectory_CarriesPairedCredsAndLegacyConfigAndSkipsExistingPairedTarget()
    {
        string userDirCertOnly = Path.Combine(_tempRoot, "user-cert-only");
        string userDirPaired = Path.Combine(_tempRoot, "user-paired");
        string systemDir = Path.Combine(_tempRoot, "system-data");
        Directory.CreateDirectory(userDirCertOnly);
        Directory.CreateDirectory(userDirPaired);

        File.WriteAllText(Path.Combine(userDirCertOnly, "server.pfx"), "OLD-UNPAIRED-CERT");

        var pairedList = new List<PairedClientRecord>
        {
            new()
            {
                ClientId = "cli-001",
                ClientName = "Desktop",
                SaltBase64 = "AAAA",
                TokenHashHex = "0123456789ABCDEF"
            }
        };
        File.WriteAllText(
            Path.Combine(userDirPaired, "paired_clients.json"),
            JsonSerializer.Serialize(pairedList, ProtocolJson.Default));
        File.WriteAllText(Path.Combine(userDirPaired, "server.pfx"), "PAIRED-PFX-BYTES");
        File.WriteAllText(Path.Combine(userDirPaired, "agent.json"), """{"machineId":"m-1","osId":"os-1"}""");
        File.WriteAllText(Path.Combine(userDirPaired, "local.secret"), "secret-123");

        // Should prefer the paired candidate over cert-only candidate and rename legacy agent.json -> agent-config.json
        var first = ServiceInstaller.TryMigrateUserDataDirectory(
            systemDir,
            [Path.Combine(_tempRoot, "nonexistent"), systemDir, userDirCertOnly, userDirPaired]);

        Assert.True(first.Migrated);
        Assert.Equal(Path.GetFullPath(userDirPaired), first.SourceDirectory);
        Assert.Contains("paired_clients.json", first.CopiedFiles);
        Assert.Contains("server.pfx", first.CopiedFiles);
        Assert.Contains("agent-config.json", first.CopiedFiles);
        Assert.Contains("local.secret", first.CopiedFiles);
        Assert.Equal("PAIRED-PFX-BYTES", File.ReadAllText(Path.Combine(systemDir, "server.pfx")));
        Assert.Contains("\"m-1\"", File.ReadAllText(Path.Combine(systemDir, "agent-config.json")));

        // Subsequent migration MUST NOT overwrite an already-paired system directory
        File.WriteAllText(Path.Combine(userDirPaired, "server.pfx"), "DIFFERENT-CERT");
        var second = ServiceInstaller.TryMigrateUserDataDirectory(systemDir, [userDirPaired]);
        Assert.False(second.Migrated);
        Assert.Equal("PAIRED-PFX-BYTES", File.ReadAllText(Path.Combine(systemDir, "server.pfx")));
    }
}
