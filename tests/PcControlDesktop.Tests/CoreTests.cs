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
    public void ConfigImportExport_RoundTripsMultiPortUnifiedJsonAndAndroidSchema()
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
                Forwards =
                [
                    new PortForwardRule { Id = "f1", Name = "InferZero LLM", LocalPort = 18080, RemotePort = 18080, Enabled = true },
                    new PortForwardRule { Id = "f2", Name = "Sunshine", LocalPort = 47990, RemotePort = 47990, UseHttps = true, Enabled = true },
                    new PortForwardRule { Id = "f3", Name = "ComfyUI Redirect", LocalPort = 3000, RemotePort = 8188, Enabled = false }
                ],
                AutoReconnect = true
            },
            Display = new DisplaySettings
            {
                ManageSunshine = true,
                SyncSunshineOutput = true,
                SuspendShellInServerMode = true,
                TrimOverlaysInServerMode = false,
                RecycleDwmInServerMode = true
            }
        };

        string exported = ConfigImportExport.ExportUnifiedJson(original);
        Assert.Contains("\"profile\"", exported);
        Assert.Contains("\"forwards\"", exported);
        Assert.Contains("\"display\"", exported);
        Assert.Contains("\"useHttps\": true", exported);
        Assert.Contains("\"AMOLED\"", exported);

        AppConfig reimported = ConfigImportExport.ImportJson(exported, new AppConfig());
        Assert.Equal("Studio Rig", reimported.Profile.DisplayName);
        Assert.Equal(3, reimported.Bridge.Forwards.Count);
        Assert.True(reimported.Display.SyncSunshineOutput);
        Assert.False(reimported.Display.TrimOverlaysInServerMode);
        Assert.Equal(18080, reimported.Bridge.Forwards[0].LocalPort);
        Assert.True(reimported.Bridge.Forwards[0].Enabled);
        Assert.False(reimported.Bridge.Forwards[0].UseHttps);
        Assert.Equal(47990, reimported.Bridge.Forwards[1].LocalPort);
        Assert.True(reimported.Bridge.Forwards[1].UseHttps);
        Assert.Equal("https://127.0.0.1:47990", reimported.Bridge.Forwards[1].BuildLocalUrl());
        Assert.Equal(3000, reimported.Bridge.Forwards[2].LocalPort);
        Assert.Equal(8188, reimported.Bridge.Forwards[2].RemotePort);
        Assert.True(reimported.Bridge.Forwards[2].IsRedirected);
        Assert.False(reimported.Bridge.Forwards[2].Enabled);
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
        Assert.Single(imported.WindowsServices);
        Assert.NotEmpty(imported.Bridge.Forwards);
    }

    [Fact]
    public void ConfigImportExport_MigratesLegacyLoopBridgeSinglePortIntoForwardsList()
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
        Assert.Contains(imported.Bridge.Forwards, f => f.LocalPort == 8090 && f.RemotePort == 18080);
        Assert.True(imported.Bridge.AutoConnectOnLaunch);
    }

    [Fact]
    public void SshConfigService_ParsesAliasesPrioritizingDirectHostsAndSkippingWildcards()
    {
        string[] lines =
        [
            "# Comment",
            "Host jump-cmd",
            "  HostName 192.168.1.99",
            "  RemoteCommand pwsh",
            "",
            "Host workstation",
            "  HostName 192.168.1.50",
            "  User admin",
            "  Port 2222",
            "",
            "Host *",
            "  ServerAliveInterval 30"
        ];

        var hosts = SshConfigService.ParseConfigLines(lines);
        Assert.Equal(2, hosts.Count);
        Assert.Equal("workstation", hosts[0].Alias); // Non-RemoteCommand prioritized first
        Assert.False(hosts[0].HasRemoteCommand);
        Assert.Equal("jump-cmd", hosts[1].Alias);    // Still selectable since we pass -o RemoteCommand=none
        Assert.True(hosts[1].HasRemoteCommand);
    }

    [Fact]
    public void SshTunnelService_ValidatesInputsDetectsPortConflictsAndBuildsOpenCodeSnippet()
    {
        Assert.True(SshTunnelService.ValidateInputs("WORKSTATION", 18080, 18080, out _));
        Assert.False(SshTunnelService.ValidateInputs("-oProxyCommand=bad", 18080, 18080, out _));
        Assert.False(SshTunnelService.ValidateInputs("WORKSTATION", 80, 18080, out _));

        var rules = new List<PortForwardRule>
        {
            new() { Id = "r1", Name = "LLM", LocalPort = 18080, RemotePort = 18080 },
            new() { Id = "r2", Name = "Web", LocalPort = 8000, RemotePort = 8000 }
        };
        Assert.NotNull(SshTunnelService.FindLocalPortConflict(rules, 18080));
        Assert.Null(SshTunnelService.FindLocalPortConflict(rules, 18080, excludeRuleId: "r1"));
        Assert.Null(SshTunnelService.FindLocalPortConflict(rules, 8188));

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
    public void PowerController_UsesDirectEncodedCommandForShortScriptsAndStdinLoaderForLongScripts()
    {
        var (shortCmd, shortStdin) = PowerController.BuildRemotePowerShellInvocation("Write-Output 'ok'");
        Assert.Null(shortStdin);
        Assert.Contains("-EncodedCommand", shortCmd);
        Assert.True(shortCmd.Length < 400);

        string longScript = "# " + new string('x', 4000) + "\nWrite-Output 'ok'";
        var (longCmd, longStdin) = PowerController.BuildRemotePowerShellInvocation(longScript);
        Assert.NotNull(longStdin);
        Assert.True(longCmd.Length < 500, $"Expected compact loader command < 500 chars, got {longCmd.Length}");
        Assert.Equal(longScript, System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(longStdin!)));
    }

    [Fact]
    public void RemoteServicesController_ParsesAndSortsAutoScannedRemotePorts()
    {
        const string sampleJson = """
        [
          {"port": 5432, "bindAddress": "127.0.0.1", "loopbackOnly": true, "pid": 401, "processName": "postgres.exe", "suggestedName": "PostgreSQL", "protocol": "TCP", "detail": "postgres.exe · PID 401"},
          {"port": 8188, "bindAddress": "127.0.0.1", "loopbackOnly": true, "pid": 822, "processName": "python.exe", "suggestedName": "ComfyUI", "protocol": "HTTP", "detail": "ComfyUI"},
          {"port": 47990, "bindAddress": "0.0.0.0", "loopbackOnly": false, "pid": 2804, "processName": "sunshine.exe", "suggestedName": "Sunshine", "protocol": "HTTPS", "useHttps": true, "detail": "Web UI · Login (Sunshine Gamestream Host)"},
          {"port": 18080, "bindAddress": "127.0.0.1", "loopbackOnly": true, "pid": 911, "processName": "serverz.exe", "suggestedName": "InferZero", "protocol": "LLM API", "detail": "Model: Qwen4-35B", "loadedModel": "Qwen4-35B"}
        ]
        """;

        var parsed = RemoteServicesController.ParseScannedPortsJson(sampleJson);
        Assert.Equal(4, parsed.Count);
        Assert.Equal("LLM API", parsed[0].Protocol);
        Assert.Equal(18080, parsed[0].Port);
        Assert.Equal("HTTPS", parsed[1].Protocol);
        Assert.True(parsed[1].UseHttps);
        Assert.Equal(47990, parsed[1].Port);
        Assert.Equal("HTTP", parsed[2].Protocol);
        Assert.Equal(8188, parsed[2].Port);
        Assert.Equal("TCP", parsed[3].Protocol);
    }

    [Fact]
    public void BridgeSettings_GroupsMultiplePortsByNormalizedAppNamePreservingOrder()
    {
        var forwards = new List<PortForwardRule>
        {
            new() { Id = "f1", Name = "InferZero LLM", LocalPort = 18080, RemotePort = 18080 },
            new() { Id = "f2", Name = "Sunshine", LocalPort = 47990, RemotePort = 47990, UseHttps = true },
            new() { Id = "f3", Name = "ComfyUI", LocalPort = 3000, RemotePort = 8188 },
            new() { Id = "f4", Name = " sunshine ", LocalPort = 47989, RemotePort = 47989 },
            new() { Id = "f5", Name = "SUNSHINE", LocalPort = 48010, RemotePort = 48010 }
        };

        var groups = BridgeSettings.GroupForwardsByAppName(forwards);
        Assert.Equal(3, groups.Count);

        Assert.Equal("InferZero LLM", groups[0].GroupName);
        Assert.False(groups[0].IsMultiPort);
        Assert.Single(groups[0].Rules);

        Assert.Equal("Sunshine", groups[1].GroupName);
        Assert.True(groups[1].IsMultiPort);
        Assert.Equal(3, groups[1].Rules.Count);
        Assert.Equal(new[] { 47990, 47989, 48010 }, groups[1].Rules.Select(r => r.RemotePort).ToArray());

        Assert.Equal("ComfyUI", groups[2].GroupName);
        Assert.False(groups[2].IsMultiPort);
    }

    [Fact]
    public void PortForwardRule_UsesRuntimeHttpsFallbackForSchemeAndUrl()
    {
        var rule = new PortForwardRule { Name = "Sunshine", LocalPort = 47991, RemotePort = 47990, UseHttps = false };
        Assert.Equal("http://127.0.0.1:47991", rule.BuildLocalUrl());
        Assert.Equal("https://127.0.0.1:47991", rule.BuildLocalUrl(runtimeDetectedHttps: true));

        string httpsSnippet = SshTunnelService.BuildOpenCodeSnippet(47991, "model-a", useHttps: true);
        Assert.Contains("https://127.0.0.1:47991/v1", httpsSnippet);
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

    [Fact]
    public void RemoteDisplayController_ParsesSnapshotInfersAllModesAndFormatsVram()
    {
        const string sampleJson = """
        {
          "gpuName": "Intel(R) Arc(TM) A770 Graphics",
          "gpuPowerState": "D0",
          "totalVramMb": 16258,
          "usedDedicatedVramMb": 295.2,
          "usedSharedVramMb": 64.1,
          "vddDetected": true,
          "vddFriendlyName": "Virtual Display Driver",
          "vddInstanceId": "ROOT\\DISPLAY\\0000",
          "vddEnabled": true,
          "physicalMonitorConnected": false,
          "explorerRunning": true,
          "sunshineInstalled": true,
          "sunshineRunning": true,
          "sunshineOutputName": "\\\\.\\DISPLAY7",
          "interactiveSessionActive": true,
          "activeDisplays": [
            {"gdiName": "\\\\.\\DISPLAY7", "friendlyName": "VDD by MTT", "isVirtual": true, "active": true, "primary": true, "width": 1920, "height": 1080, "refreshHz": 60}
          ],
          "topVramProcesses": [
            {"pid": 1780, "name": "dwm", "dedicatedMb": 139.4},
            {"pid": 2456, "name": "explorer", "dedicatedMb": 231.8}
          ]
        }
        """;

        var snap = RemoteDisplayController.ParseDisplaySnapshotJson(sampleJson);
        Assert.NotNull(snap);
        Assert.Equal("Intel(R) Arc(TM) A770 Graphics", snap!.GpuName);
        Assert.Equal("D0", snap.GpuPowerState);
        Assert.Equal(DisplayModePreset.MoonlightVdd, RemoteDisplayController.InferDisplayMode(snap));
        Assert.Equal("explorer", snap.TopVramProcesses[0].Name); // Sorted descending!
        Assert.Equal("15.88 GB", RemoteDisplayController.FormatVram(16258));
        Assert.Equal("14.5 MB", RemoteDisplayController.FormatVram(14.5));

        // Headless Server inference
        var serverSnap = new RemoteDisplaySnapshot { VddEnabled = false, ExplorerRunning = false, SunshineRunning = false };
        Assert.Equal(DisplayModePreset.HeadlessServer, RemoteDisplayController.InferDisplayMode(serverSnap));

        // Desk Monitor inference
        var deskSnap = new RemoteDisplaySnapshot
        {
            VddEnabled = false,
            ExplorerRunning = true,
            PhysicalMonitorConnected = true,
            ActiveDisplays = [new RemoteDisplayOutput { GdiName = @"\\.\DISPLAY1", FriendlyName = "27-inch IPS Monitor", IsVirtual = false, Active = true }]
        };
        Assert.Equal(DisplayModePreset.DeskMonitor, RemoteDisplayController.InferDisplayMode(deskSnap));

        // Hybrid inference (both physical + VDD active)
        var hybridSnap = new RemoteDisplaySnapshot
        {
            VddEnabled = true,
            ExplorerRunning = true,
            PhysicalMonitorConnected = true,
            ActiveDisplays =
            [
                new RemoteDisplayOutput { GdiName = @"\\.\DISPLAY1", IsVirtual = false, Active = true },
                new RemoteDisplayOutput { GdiName = @"\\.\DISPLAY7", IsVirtual = true, Active = true }
            ]
        };
        Assert.Equal(DisplayModePreset.Hybrid, RemoteDisplayController.InferDisplayMode(hybridSnap));
    }

    [Fact]
    public void RemoteServicesController_ParsesDirectoryListingAutoDetectAndLocalPorts()
    {
        const string dirJson = """
        {
          "currentPath": "C:\\Users\\demo\\Apps",
          "displayPath": "~/Apps",
          "parentPath": "C:\\Users\\demo",
          "userHome": "C:\\Users\\demo",
          "drives": ["C:\\", "D:\\"],
          "entries": [
            {"name": "ComfyUI", "fullPath": "C:\\Users\\demo\\Apps\\ComfyUI", "isDirectory": true, "extension": "", "sizeBytes": 0, "modified": "2026-12-13 18:00"},
            {"name": "start-app.ps1", "fullPath": "C:\\Users\\demo\\Apps\\start-app.ps1", "isDirectory": false, "extension": ".ps1", "sizeBytes": 512, "modified": "2026-12-13 18:05"}
          ]
        }
        """;

        var listing = RemoteServicesController.ParseRemoteDirectoryJson(dirJson);
        Assert.NotNull(listing);
        Assert.Equal("~/Apps", listing!.DisplayPath);
        Assert.Equal(2, listing.Drives.Count);
        Assert.Equal(2, listing.Entries.Count);
        Assert.True(listing.Entries[0].IsDirectory);

        const string detectJson = """
        {
          "displayName": "ComfyUI",
          "workingDirectory": "~/Apps/ComfyUI",
          "startCommand": "pwsh -NoProfile -ExecutionPolicy Bypass -File \"{script}\"",
          "processName": "python",
          "processCommandMatch": "main.py",
          "scriptGlob": "start-*.ps1",
          "selectedScript": "start-fp16.ps1",
          "matchingScriptCount": 3,
          "localHealthUrl": "http://127.0.0.1:8188",
          "localPropsUrl": "",
          "detectedPort": 8188,
          "summary": "Process: python (main.py) · Port :8188 · 3 scripts (start-*.ps1)"
        }
        """;

        var det = RemoteServicesController.ParseScriptAutoDetectJson(detectJson);
        Assert.NotNull(det);
        Assert.Equal("ComfyUI", det!.DisplayName);
        Assert.Equal("python", det.ProcessName);
        Assert.Equal("start-*.ps1", det.ScriptGlob);
        Assert.Equal(8188, det.DetectedPort);

        Assert.Equal(8188, RemoteServicesController.TryExtractLocalPort("http://127.0.0.1:8188/health"));
        Assert.Equal(47990, RemoteServicesController.TryExtractLocalPort("https://127.0.0.1:47990/"));
        Assert.Null(RemoteServicesController.TryExtractLocalPort("not-a-url"));
    }

    [Fact]
    public void PowerController_FormatsCliXmlStdErrIntoCleanHumanReadableMessage()
    {
        const string rawCliXml = """
        #< CLIXML
        <Objs Version="1.1.0.1" xmlns="http://schemas.microsoft.com/powershell/2004/04"><S S="Error">taskkill.exe : ERROR: The process with PID 13376 (child process of PID 8644) could not be terminated._x000D__x000A_</S><S S="Error">At line:17 char:9_x000D__x000A_</S><S S="Error">+ &amp; taskkill.exe /T /F /PID $p.ProcessId 2&gt;$null | Out-Null_x000D__x000A_</S><S S="Error">    + FullyQualifiedErrorId : NativeCommandError_x000D__x000A_</S></Objs>
        """;

        string clean = PowerController.FormatRemoteError(rawCliXml);
        Assert.DoesNotContain("<Objs", clean);
        Assert.DoesNotContain("_x000D_", clean);
        Assert.DoesNotContain("At line:", clean);
        Assert.Contains("PID 13376", clean);
        Assert.Contains("could not be terminated", clean);
    }

    [Fact]
    public void RemoteConsoleStreamService_ParsesAndStripsAnsiColorAndControlSequences()
    {
        string raw = "\x1B]0;ComfyUI Server\x07\x1B[1;32mREADY\x1B[0m \x1B[38;2;56;189;248mhttp://127.0.0.1:8188\x1B[0m\x1B[?25h";
        string plain = RemoteConsoleStreamService.StripAnsiCodes(raw);
        Assert.Equal("READY http://127.0.0.1:8188", plain);

        var segs = RemoteConsoleStreamService.ParseAnsiLine(raw);
        Assert.Equal(3, segs.Count);
        Assert.Equal("READY", segs[0].Text);
        Assert.Equal("#34D399", segs[0].ForegroundHex);
        Assert.True(segs[0].IsBold);
        Assert.Equal(" ", segs[1].Text);
        Assert.Null(segs[1].ForegroundHex);
        Assert.Equal("http://127.0.0.1:8188", segs[2].Text);
        Assert.Equal("#38BDF8", segs[2].ForegroundHex);
    }

    [Fact]
    public void RemoteConsoleStreamService_ComputeConsoleDeltaHandlesGrowthScrollAndProgressOverwrite()
    {
        // Initial load
        var init = RemoteConsoleStreamService.ComputeConsoleDelta([], ["line 1", "line 2", "progress 10%"]);
        Assert.Equal(3, init.Count);
        Assert.All(init, op => Assert.Equal(ConsoleDeltaKind.Append, op.Kind));

        // In-place \r progress overwrite + 1 new line
        var grow = RemoteConsoleStreamService.ComputeConsoleDelta(
            ["line 1", "line 2", "progress 10%"],
            ["line 1", "line 2", "progress 100%", "done"]);
        Assert.Equal(2, grow.Count);
        Assert.Equal(new ConsoleDeltaOp(ConsoleDeltaKind.ReplaceLast, "progress 100%"), grow[0]);
        Assert.Equal(new ConsoleDeltaOp(ConsoleDeltaKind.Append, "done"), grow[1]);

        // Windows Terminal ConPTY fixed-height scroll up by 2 lines (no Clear, only new lines!)
        var scrolled = RemoteConsoleStreamService.ComputeConsoleDelta(
            ["L1", "L2", "L3", "L4", "L5"],
            ["L3", "L4", "L5", "L6", "L7"]);
        Assert.Equal(2, scrolled.Count);
        Assert.Equal(new ConsoleDeltaOp(ConsoleDeltaKind.Append, "L6"), scrolled[0]);
        Assert.Equal(new ConsoleDeltaOp(ConsoleDeltaKind.Append, "L7"), scrolled[1]);

        // Full screen clear (cls)
        var cleared = RemoteConsoleStreamService.ComputeConsoleDelta(
            ["old 1", "old 2", "old 3"],
            ["fresh start"]);
        Assert.Equal(2, cleared.Count);
        Assert.Equal(ConsoleDeltaKind.Clear, cleared[0].Kind);
        Assert.Equal(new ConsoleDeltaOp(ConsoleDeltaKind.Append, "fresh start"), cleared[1]);
    }

    [Fact]
    public void ConsoleChunkLineSplitter_HandlesSplitCrLfAndInPlaceProgressBars()
    {
        var splitter = new ConsoleChunkLineSplitter();

        var ops1 = splitter.PushChunk("Booting...\r\nStep 10%\rStep 50%\r");
        Assert.Equal(ConsoleDeltaKind.Append, ops1[0].Kind);
        Assert.Equal("Booting...", ops1[0].Text);
        Assert.Contains(ops1, o => o.Kind == ConsoleDeltaKind.ReplaceLast && o.Text == "Step 50%");

        var ops2 = splitter.PushChunk("Step 100%\r\nReady!\n");
        Assert.Contains(ops2, o => o.Kind == ConsoleDeltaKind.ReplaceLast && o.Text == "Step 100%");
        Assert.Contains(ops2, o => o.Kind == ConsoleDeltaKind.Append && o.Text == "Ready!");
    }

    [Fact]
    public void RemoteConsoleStreamService_ParsesConsoleSourceJsonAndWrapperHasUnbufferedPython()
    {
        const string json = """
        {
          "sourceKind": "LiveConsole",
          "isRunning": true,
          "targetPid": 12964,
          "targetSessionId": 1,
          "currentSessionId": 0,
          "interactiveSessionActive": true,
          "logFilePath": "",
          "fallbackLogPath": "C:\\Apps\\ComfyUI\\user\\comfyui.log",
          "serviceName": "",
          "detail": "Attached to live remote console buffer (PID 12964 · Session 1)"
        }
        """;

        var src = RemoteConsoleStreamService.ParseConsoleSourceJson(json);
        Assert.NotNull(src);
        Assert.Equal(ConsoleSourceKind.LiveConsole, src!.Kind);
        Assert.True(src.IsRunning);
        Assert.Equal(12964, src.TargetPid);
        Assert.Equal(1, src.TargetSessionId);

        string bat = RemoteServicesController.BuildScriptWrapperBatContent(@"C:\Apps\ComfyUI", "cmd.exe /c \"run.bat\"");
        Assert.Contains("PYTHONUNBUFFERED=1", bat);
        Assert.Contains("PYTHONIOENCODING=utf-8", bat);
    }

    [Fact]
    public void RemoteKeepAwakeService_ParsesPowerCfgPolicyFormatsDurationsAndBuildsCompactHolder()
    {
        const string samplePowerCfg = """
          Power Setting GUID: 7bc4a2f9-d8fc-4469-b07b-33eb785aaca0  (System unattended sleep timeout)
            GUID Alias: UNATTENDSLEEP
          Current AC Power Setting Index: 0x00000078
          Current DC Power Setting Index: 0x00000078
        """;

        Assert.Equal(120, RemoteKeepAwakeService.ParsePowerCfgAcSeconds(samplePowerCfg));
        Assert.Equal("2 min", RemoteKeepAwakeService.FormatSleepDuration(120));
        Assert.Equal("30 min", RemoteKeepAwakeService.FormatSleepDuration(1800));
        Assert.Equal("1 hr", RemoteKeepAwakeService.FormatSleepDuration(3600));
        Assert.Equal("Never", RemoteKeepAwakeService.FormatSleepDuration(0));

        const string policyJson = """
        {
          "activeSchemeName": "Balanced",
          "unattendedSleepSeconds": 120,
          "normalSleepSeconds": 0,
          "activeSystemRequests": ["[PROCESS] PC Control Desktop remote session"]
        }
        """;
        var policy = RemoteKeepAwakeService.ParseSleepPolicyJson(policyJson);
        Assert.NotNull(policy);
        Assert.Equal("Balanced", policy!.ActiveSchemeName);
        Assert.True(policy.IsAggressiveDefault);
        Assert.Single(policy.ActiveSystemRequests);

        string leaseScript = RemoteKeepAwakeService.BuildAcquireOrRenewLeaseScript(95);
        Assert.Contains("PcControlKeepAwakeHolder", leaseScript);
        Assert.Contains("keepawake.lease", leaseScript);
        Assert.Contains("keepawake.pid", leaseScript);

        string releaseScript = RemoteKeepAwakeService.BuildReleaseLeaseScript();
        Assert.Contains("keepawake.lease", releaseScript);
        Assert.Contains("RELEASED", releaseScript);

        // Verify KeepAwake settings round-trip cleanly in unified config JSON
        var cfg = new AppConfig
        {
            KeepAwake = new KeepAwakeSettings { AutoKeepAwakeOnWake = true, AutoKeepAwakeWithBridge = false }
        };
        string exported = ConfigImportExport.ExportUnifiedJson(cfg);
        var imported = ConfigImportExport.ImportJson(exported, new AppConfig());
        Assert.True(imported.KeepAwake.AutoKeepAwakeOnWake);
        Assert.False(imported.KeepAwake.AutoKeepAwakeWithBridge);
    }

    [Fact]
    public void RemoteDisplayController_Builds100msPdhStreamScriptAndParsesVramFrame()
    {
        string script = RemoteDisplayController.BuildGpuVramStreamScript(string.Empty, 100);
        Assert.Contains("PcCtrlVramStream", script);
        Assert.Contains("PdhCollectQueryData", script);
        Assert.Contains("A45C254E-DF1C-4EFD-8020-67D146A850E0", script);
        Assert.Contains("[PcCtrlVramStream]::Run(100,", script);

        // Clamps extreme values safely into [100, 5000]
        string clampedFast = RemoteDisplayController.BuildGpuVramStreamScript(string.Empty, 10);
        Assert.Contains("[PcCtrlVramStream]::Run(100,", clampedFast);

        const string sampleLine = "{\"gpuPowerState\":\"D0\",\"usedDedicatedVramMb\":23.6,\"usedSharedVramMb\":6.1,\"vddDetected\":true,\"vddFriendlyName\":\"Virtual Display Driver\",\"vddInstanceId\":\"ROOT\\\\DISPLAY\\\\0000\",\"vddEnabled\":false,\"explorerRunning\":false,\"sunshineInstalled\":true,\"sunshineRunning\":false,\"topVramProcesses\":[{\"pid\":1812,\"name\":\"LogonUI\",\"dedicatedMb\":11.6},{\"pid\":1820,\"name\":\"dwm\",\"dedicatedMb\":9.8}]}";
        var snap = RemoteDisplayController.ParseDisplaySnapshotJson(sampleLine);
        Assert.NotNull(snap);
        Assert.Equal("D0", snap!.GpuPowerState);
        Assert.Equal(23.6, snap.UsedDedicatedVramMb);
        Assert.Equal(2, snap.TopVramProcesses.Count);
        Assert.Equal("LogonUI", snap.TopVramProcesses[0].Name);
    }

    [Fact]
    public void SshConfigService_ParsesHostKeyAliasAndClassifiesActionShortcuts()
    {
        string[] lines =
        [
            "Host linux-box",
            "  HostName 192.168.1.50",
            "  User serveruser",
            "  HostKeyAlias linux-host-key",
            "",
            "Host win-box win-alias",
            "  HostName 192.168.1.50",
            "  User winuser",
            "  RemoteCommand pwsh",
            "  HostKeyAlias win-host-key",
            "",
            "Host win-box-Off",
            "  HostName 192.168.1.50",
            "  User winuser",
            "  RemoteCommand cd shortcuts; ./shutdown",
            "  HostKeyAlias win-host-key"
        ];

        var primaries = SshConfigService.ParsePrimaryHosts(lines, includeActionShortcuts: false);
        Assert.Equal(2, primaries.Count);
        Assert.Equal("linux-box", primaries[0].Alias);
        Assert.Equal("linux-host-key", primaries[0].HostKeyAlias);
        Assert.False(primaries[0].IsActionShortcut);

        Assert.Equal("win-box", primaries[1].Alias);
        Assert.Equal("win-host-key", primaries[1].HostKeyAlias);
        Assert.True(primaries[1].HasRemoteCommand);
        Assert.False(primaries[1].IsActionShortcut);

        var withShortcuts = SshConfigService.ParsePrimaryHosts(lines, includeActionShortcuts: true);
        Assert.Equal(3, withShortcuts.Count);
        Assert.True(withShortcuts[2].IsActionShortcut);
    }

    [Fact]
    public void PowerController_DetectsOsFromSshBannerAndBuildsBashBase64Invocation()
    {
        Assert.Equal(RemoteOsKind.Linux, PowerController.DetectOsFromSshBanner("SSH-2.0-OpenSSH_10.2p1 Ubuntu-2ubuntu3.8"));
        Assert.Equal(RemoteOsKind.Linux, PowerController.DetectOsFromSshBanner("SSH-2.0-OpenSSH_9.6p1 Debian-1"));
        Assert.Equal(RemoteOsKind.Windows, PowerController.DetectOsFromSshBanner("SSH-2.0-OpenSSH_for_Windows_9.5"));
        Assert.Equal(RemoteOsKind.Auto, PowerController.DetectOsFromSshBanner("SSH-2.0-OpenSSH_9.9"));

        var (cmd, stdin) = PowerController.BuildRemoteBashInvocation("echo line1\r\necho line2");
        Assert.Contains("base64 -d | bash", cmd);
        Assert.NotNull(stdin);
        string decoded = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(stdin!));
        Assert.Equal("echo line1\necho line2", decoded);
    }

    [Fact]
    public void AppConfig_MultiHostMigrationSwitchingAndDualBootMacInheritance()
    {
        var cfg = new AppConfig
        {
            Profile = new PcProfile
            {
                DisplayName = "Main Win",
                SshHost = "win-box",
                HostIp = "192.168.1.50",
                OsKind = RemoteOsKind.Windows,
                MacAddress = "AA-BB-CC-DD-EE-FF",
                BroadcastAddress = "192.168.1.255",
                WolPort = 9
            },
            Bridge = new BridgeSettings
            {
                SshHost = "win-box",
                Forwards = [new PortForwardRule { Id = "f1", Name = "API", LocalPort = 18080, RemotePort = 18080 }]
            }
        };

        cfg.EnsureHostsMigrated();
        Assert.Single(cfg.Hosts);

        var entry = new SshConfigService.SshHostEntry("linux-box", "192.168.1.50", "server", 22, false, "linux-key");
        var linuxWs = cfg.AddOrSwitchSshHost(entry, RemoteOsKind.Linux);
        Assert.Equal(2, cfg.Hosts.Count);
        Assert.Equal("linux-box", cfg.Profile.SshHost);
        Assert.Equal(RemoteOsKind.Linux, cfg.Profile.OsKind);
        // Inherits WoL MAC/Broadcast from sibling Windows host on same IP!
        Assert.Equal("AA-BB-CC-DD-EE-FF", linuxWs.Profile.MacAddress);
        Assert.Equal("192.168.1.255", linuxWs.Profile.BroadcastAddress);

        Assert.True(cfg.SwitchToHost(cfg.Hosts[0].Id));
        Assert.Equal("win-box", cfg.Profile.SshHost);
        Assert.Single(cfg.Bridge.Forwards);
    }

    [Fact]
    public void RemoteDisplayController_WindowsD3ShortCircuitAndLinuxSnapshotInference()
    {
        // v1.7.3 Windows D3 short-circuit before PDH
        string winStream = RemoteDisplayController.BuildGpuVramStreamScript(string.Empty, 100);
        int powerIdx = winStream.IndexOf("gpuPower = ReadGpuPower", StringComparison.Ordinal);
        int guardIdx = winStream.IndexOf("!string.Equals(gpuPower, \"D3\"", StringComparison.Ordinal);
        int pdhIdx = winStream.IndexOf("PdhCollectQueryData(q)", StringComparison.Ordinal);
        Assert.True(powerIdx > 0 && guardIdx > powerIdx && pdhIdx > guardIdx);

        // Linux headless & desktop mode inference
        const string linuxHeadlessJson = """
        {
          "isLinux": true,
          "gpuName": "Intel(R) Arc(TM) A770 Graphics",
          "gpuPowerState": "D3",
          "totalVramMb": 16384,
          "usedDedicatedVramMb": 0.0,
          "usedSharedVramMb": 0.0,
          "consoleDisplayState": 0,
          "displayManagerName": "gdm3",
          "displayManagerRunning": false,
          "systemdDefaultTarget": "multi-user.target",
          "sunshineInstalled": false,
          "sunshineRunning": false,
          "topVramProcesses": []
        }
        """;
        var lSnap = RemoteDisplayController.ParseDisplaySnapshotJson(linuxHeadlessJson);
        Assert.NotNull(lSnap);
        Assert.True(lSnap!.IsLinux);
        Assert.Equal(0, lSnap.ConsoleDisplayState);
        Assert.Equal(DisplayModePreset.HeadlessServer, RemoteDisplayController.InferDisplayMode(lSnap));

        lSnap.DisplayManagerRunning = true;
        Assert.Equal(DisplayModePreset.DeskMonitor, RemoteDisplayController.InferDisplayMode(lSnap));

        lSnap.SunshineRunning = true;
        Assert.Equal(DisplayModePreset.MoonlightVdd, RemoteDisplayController.InferDisplayMode(lSnap));
    }

    [Fact]
    public void RemoteServicesController_AndKeepAwake_SupportLinuxUnitsScriptsAndLeases()
    {
        Assert.True(RemoteServicesController.IsSafeServiceName("user:xedeek.service"));
        Assert.True(RemoteServicesController.IsSafeServiceName("user@1000.service"));
        Assert.False(RemoteServicesController.IsSafeServiceName("foo; rm -rf /"));

        var shSvc = new ManagedScriptService
        {
            Id = "sh-test",
            DisplayName = "XeDeek",
            StartCommand = "bash \"{script}\"",
            ScriptGlob = "start-*.sh",
            SelectedScript = "start-heretic-webui.sh"
        };
        Assert.Equal("bash \"start-heretic-webui.sh\"", RemoteServicesController.ResolveEffectiveScriptCommand(shSvc));

        string linuxLease = RemoteKeepAwakeService.BuildLinuxAcquireOrRenewLeaseScript(95);
        Assert.Contains("systemd-inhibit", linuxLease);
        Assert.Contains("keepawake.lease", linuxLease);
        Assert.Contains("kill -0 \"$newPid\"", linuxLease);

        string linuxRel = RemoteKeepAwakeService.BuildLinuxReleaseLeaseScript();
        Assert.Contains("RELEASED", linuxRel);

        // Scoped sudoers preflight must check /usr/bin/systemctl directly (not just `sudo -n true`)
        string poweroffCheck = PowerController.BuildLinuxSudoSystemctlPreflight("poweroff");
        Assert.Contains("sudo -n /usr/bin/systemctl --version", poweroffCheck);
        Assert.Contains("poweroff", poweroffCheck);
    }

    [Fact]
    public void PowerController_LinuxSleepScript_UsesImmediateIgnoreInhibitorsAndOptionalVramUnload()
    {
        string sleepWithUnload = PowerController.BuildLinuxSleepScript(unloadGpuVram: true);
        Assert.Contains("keepawake.pid", sleepWithUnload);
        Assert.Contains("suspend.target", sleepWithUnload);
        Assert.Contains("sleep.target", sleepWithUnload);
        Assert.Contains("/sys/power/state", sleepWithUnload);
        Assert.Contains("if [ \"1\" = \"1\" ]; then", sleepWithUnload);
        Assert.Contains("unload", sleepWithUnload);
        Assert.Contains("sudo -n /usr/bin/systemctl suspend -i --no-block", sleepWithUnload);
        Assert.DoesNotContain("sleep 2", sleepWithUnload);

        string sleepNoUnload = PowerController.BuildLinuxSleepScript(unloadGpuVram: false);
        Assert.Contains("if [ \"0\" = \"1\" ]; then", sleepNoUnload);
    }

    [Fact]
    public void PowerController_ParsesLinuxSuspendFailureDiagnosticsCleanly()
    {
        string oomSample = """
===MEM_SLEEP===
s2idle [deep]
===INHIBIT===
===SUSPEND_UNIT===
systemd-suspend.service: Main process exited, code=exited, status=1/FAILURE
===KERNEL_PM===
xe 0000:28:00.0: [drm] *ERROR* Evicting VRAM failed: -12
PM: dpm_run_callback(): pci_pm_suspend returns -12
===GPU_STAT===
{"gpuPowerState":"D0","usedDedicatedVramMb":15612.6}
""";
        string oomDiag = PowerController.ParseLinuxSleepDiagnostic(oomSample);
        Assert.Contains("-ENOMEM", oomDiag);
        Assert.Contains("15.2 GiB", oomDiag);

        string wakeSample = """
===MEM_SLEEP===
s2idle [deep]
===INHIBIT===
===SUSPEND_UNIT===
===KERNEL_PM===
PM: suspend entry (deep)
PM: suspend exit
===GPU_STAT===
""";
        string wakeDiag = PowerController.ParseLinuxSleepDiagnostic(wakeSample);
        Assert.Contains("immediately woke back up", wakeDiag);
        Assert.Contains("/proc/acpi/wakeup", wakeDiag);

        string inhibitSample = """
===MEM_SLEEP===
s2idle [deep]
===INHIBIT===
===SUSPEND_UNIT===
Operation inhibited by "unattended-upgrades" (PID 1234, user root)
===KERNEL_PM===
===GPU_STAT===
""";
        string inhibitDiag = PowerController.ParseLinuxSleepDiagnostic(inhibitSample);
        Assert.Contains("inhibitor", inhibitDiag, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("unattended-upgrades", inhibitDiag);
    }

    [Fact]
    public void ScriptOptionParser_ParsesDirectivesInlineChoicesJsonAndDefaultsAcrossCommentStyles()
    {
        const string bashScript = """
        #!/usr/bin/env bash
        # @pccontrol:option name=CONTEXT_LEVEL label="Context Size" custom="true" desc="Model context window"
        # @pccontrol:choice for=CONTEXT_LEVEL value="4k"  label="4K"  desc="Fastest"
        # @pccontrol:choice for=CONTEXT_LEVEL value="32k" label="32K" desc="Balanced"
        # @pccontrol:choice value="64k" label="64K" desc="Extended"
        # @pccontrol:option name=ENABLE_CACHE label="KV Cache" type="bool" default="true"
        # @pccontrol:option name=BAD-NAME! label="Should Ignore" default="x"
        CONTEXT_LEVEL="${CONTEXT_LEVEL:-32k}"
        """;

        var opts = ScriptOptionParser.Parse(bashScript);
        Assert.Equal(2, opts.Count);

        var ctx = opts[0];
        Assert.Equal("CONTEXT_LEVEL", ctx.Name);
        Assert.Equal("Context Size", ctx.Label);
        Assert.Equal(ScriptOptionKind.Choice, ctx.Kind);
        Assert.Equal("32k", ctx.DefaultValue); // inferred from CONTEXT_LEVEL="${CONTEXT_LEVEL:-32k}"
        Assert.True(ctx.AllowCustom);
        Assert.Equal(3, ctx.Choices.Count);
        Assert.Equal("64K", ctx.Choices[2].Label);

        var cache = opts[1];
        Assert.Equal("ENABLE_CACHE", cache.Name);
        Assert.Equal(ScriptOptionKind.Bool, cache.Kind);
        Assert.Equal("true", cache.DefaultValue);
        Assert.Equal("On", cache.FormatValueLabel("true"));
        Assert.Equal("Off", cache.FormatValueLabel("false"));

        // Windows Batch (:: and REM) + compact inline choices + JSON format
        const string batAndJson = """
        @echo off
        :: @pccontrol:option name=PRESET label="Preset" choices="fast:Fast,balanced:Balanced,max:Max" default="balanced"
        REM @pccontrol:option-json {"name":"WORKERS","label":"Workers","type":"text","default":"4","arg":"--workers {value}"}
        """;
        var batOpts = ScriptOptionParser.Parse(batAndJson);
        Assert.Equal(2, batOpts.Count);
        Assert.Equal(3, batOpts[0].Choices.Count);
        Assert.Equal("Balanced", batOpts[0].FormatValueLabel("balanced"));
        Assert.Equal(ScriptOptionKind.Text, batOpts[1].Kind);
        Assert.Equal("--workers {value}", batOpts[1].ArgTemplate);
    }

    [Fact]
    public void ScriptOptionParser_ExtractsPathsBuildsSafeEnvWrappersAndTracksPendingRestart()
    {
        Assert.Equal("~/apps/server/start-app.sh",
            ScriptOptionParser.ExtractScriptFilePath("~/apps/server", "bash \"start-app.sh\""));
        Assert.Equal("~/Desktop/my run.bat",
            ScriptOptionParser.ExtractScriptFilePath("~/Desktop", "cmd.exe /c \"my run.bat\""));
        Assert.Equal("/opt/server/launch.sh",
            ScriptOptionParser.ExtractScriptFilePath("~", "bash \"/opt/server/launch.sh\" --serve"));
        Assert.Equal(@"C:\Apps\Demo\start.ps1",
            ScriptOptionParser.ExtractScriptFilePath(@"C:\Apps\Demo", "pwsh -NoProfile -File \"./start.ps1\""));

        var svc = new ManagedScriptService
        {
            Id = "llm-app",
            DisplayName = "Demo LLM",
            WorkingDirectory = "~/apps/llm",
            StartCommand = "bash \"start.sh\"",
            DetectedOptions =
            [
                new ScriptOptionDefinition
                {
                    Name = "CONTEXT_LEVEL",
                    Label = "Context Size",
                    Kind = ScriptOptionKind.Choice,
                    DefaultValue = "32k",
                    AllowCustom = true,
                    Choices =
                    [
                        new ScriptOptionChoice { Value = "32k", Label = "32K" },
                        new ScriptOptionChoice { Value = "64k", Label = "64K" },
                        new ScriptOptionChoice { Value = "128k", Label = "128K" }
                    ]
                },
                new ScriptOptionDefinition
                {
                    Name = "EXTRA_NOTE",
                    Label = "Note",
                    Kind = ScriptOptionKind.Text,
                    DefaultValue = "a'b$(rm)",
                    ArgTemplate = "--note {value}"
                }
            ]
        };

        ScriptOptionParser.SetOptionValue(svc, "CONTEXT_LEVEL", "64k");
        var resolved = ScriptOptionParser.ResolveLaunchOptions(svc);
        Assert.Equal("64k", resolved["CONTEXT_LEVEL"]);

        string linuxEnv = ScriptOptionParser.BuildLinuxEnvExports(resolved);
        Assert.Contains("export CONTEXT_LEVEL='64k'", linuxEnv);
        Assert.Contains("export EXTRA_NOTE='a'\"'\"'b$(rm)'", linuxEnv);

        string winBat = RemoteServicesController.BuildScriptWrapperBatContent(@"C:\Apps\Demo", "cmd.exe /c \"run.bat\"", resolved);
        Assert.Contains("set \"CONTEXT_LEVEL=64k\"", winBat);

        string linuxCmdWithArgs = ScriptOptionParser.AppendCliOptionArgs("bash \"start.sh\"", svc, isLinux: true);
        Assert.Contains("--note 'a'\"'\"'b$(rm)'", linuxCmdWithArgs);

        // Running at 32K (via live ContextLength telemetry without .opts.json) while user selected 64k -> pending restart!
        var live32k = new RemoteScriptServiceStatus { Id = "llm-app", Running = true, ContextLength = 32768 };
        Assert.Equal("32k", ScriptOptionParser.TryInferRunningOptionValue(svc.DetectedOptions[0], live32k));
        Assert.True(ScriptOptionParser.HasPendingOptionChanges(svc, live32k));

        // Running at 64K (65536) matches "64k" -> no pending restart!
        var live64k = new RemoteScriptServiceStatus
        {
            Id = "llm-app",
            Running = true,
            ContextLength = 65536,
            AppliedOptionValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["CONTEXT_LEVEL"] = "64k",
                ["EXTRA_NOTE"] = "a'b$(rm)"
            }
        };
        Assert.False(ScriptOptionParser.HasPendingOptionChanges(svc, live64k));

        // First-time discovery seeds live running value so user doesn't see a false pending-restart warning
        var freshSvc = new ManagedScriptService { Id = "fresh", DisplayName = "Fresh" };
        var liveScan = new RemoteScriptServiceStatus
        {
            Id = "fresh",
            Running = true,
            ContextLength = 131072,
            ScriptMetadataScanned = true,
            ScriptMetadataHeader = "# @pccontrol:option name=CONTEXT_LEVEL label=\"Context Size\" choices=\"32k:32K,128k:128K\" default=\"32k\""
        };
        Assert.True(ScriptOptionParser.SyncDetectedOptions(freshSvc, liveScan));
        Assert.Single(freshSvc.DetectedOptions);
        Assert.Equal("128k", ScriptOptionParser.GetEffectiveOptionValue(freshSvc, freshSvc.DetectedOptions[0]));
        Assert.False(ScriptOptionParser.HasPendingOptionChanges(freshSvc, liveScan));

        // ConfigImportExport round-trips OptionValues & DetectedOptions
        var cfg = new AppConfig { ScriptServices = [svc] };
        string exported = ConfigImportExport.ExportUnifiedJson(cfg);
        var reimported = ConfigImportExport.ImportJson(exported, new AppConfig());
        Assert.Equal("64k", reimported.ScriptServices[0].OptionValues["CONTEXT_LEVEL"]);
        Assert.Equal(2, reimported.ScriptServices[0].DetectedOptions.Count);

        // ParseScriptAutoDetectJson parses header metadata and annotates Summary
        const string detectJson = """
        {
          "displayName": "LLM Server",
          "workingDirectory": "~/apps/llm",
          "startCommand": "bash \"start.sh\"",
          "processName": "python3",
          "summary": "Process: python3 · Port :8090",
          "scriptMetadataHeader": "# @pccontrol:option name=CONTEXT_LEVEL label=\"Context Size\" choices=\"4k:4K,32k:32K\" default=\"32k\""
        }
        """;
        var parsedDetect = RemoteServicesController.ParseScriptAutoDetectJson(detectJson);
        Assert.NotNull(parsedDetect);
        Assert.Single(parsedDetect!.DetectedOptions);
        Assert.Contains("1 option (Context Size)", parsedDetect.Summary);
    }
}
