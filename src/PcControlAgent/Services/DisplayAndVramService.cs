using System.Diagnostics;
using System.Globalization;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PcControl.Protocol;

namespace PcControlAgent.Services;

/// <summary>
/// Cross-platform live GPU VRAM telemetry, D0/D3 PCIe power state monitor,
/// WebSocket VRAM streamer, and display mode controller (Windows VDD/CCD/Explorer/DWM/Sunshine
/// via <see cref="Session1Helper"/>; Linux DRM sysfs/fdinfo + Display Manager + systemd default target).
/// Strictly respects GPU D3 sleep: never opens DRM or collects PDH counters while the GPU is in D3.
/// </summary>
public sealed partial class DisplayAndVramService : IDisposable
{
    private const string DisplayClassGuid = "{4d36e968-e325-11ce-bfc1-08002be10318}";
    private const string MonitorClassGuid = "{4d36e96e-e325-11ce-bfc1-08002be10318}";

    private readonly AgentConfig _config;
    private readonly SemaphoreSlim _modeGate = new(1, 1);
    private readonly object _pdhLock = new();

    private IntPtr _pdhQuery = IntPtr.Zero;
    private IntPtr _pdhDed = IntPtr.Zero;
    private IntPtr _pdhShr = IntPtr.Zero;
    private IntPtr _pdhProc = IntPtr.Zero;
    private bool _pdhInitialized;
    private bool _disposed;

    [GeneratedRegex(@"^\s*(\d+(?:\.\d+)?)\s*(B|KiB|KB|MiB|MB|GiB|GB)?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex FdInfoSizeRegex();

    [GeneratedRegex(@"\s*\(rev [^)]+\)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex LspciRevRegex();

    [GeneratedRegex(@"^(\d+)x(\d+)")]
    private static partial Regex DrmModeResRegex();

    [GeneratedRegex(@"^\s*output_name\s*=\s*(.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex SunshineOutputLineRegex();

    public DisplayAndVramService(AgentConfig config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    // =========================================================================
    // 1. Display & GPU VRAM Snapshot
    // =========================================================================

    public Task<DisplaySnapshotDto> GetSnapshotAsync(
        string? preferredVdd = null,
        bool fastOnly = false,
        CancellationToken ct = default)
    {
        if (OperatingSystem.IsLinux())
            return QueryLinuxSnapshotAsync(fastOnly, ct);

        if (OperatingSystem.IsWindows())
            return QueryWindowsSnapshotAsync(preferredVdd, fastOnly, activeDisplaysOverride: null, ct);

        return Task.FromResult(new DisplaySnapshotDto { CapturedAt = DateTime.UtcNow });
    }

    // =========================================================================
    // 2. Live WebSocket VRAM Streaming (/ws/vram)
    // =========================================================================

    public async Task StreamVramAsync(
        WebSocket webSocket,
        int intervalMs,
        string? preferredVdd,
        CancellationToken ct = default)
    {
        int clampedMs = Math.Clamp(intervalMs <= 0 ? 1000 : intervalMs, 100, 5000);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        // Background receive loop detects client close or explicit "q" command immediately
        Task recvTask = Task.Run(async () =>
        {
            byte[] buf = new byte[512];
            try
            {
                while (!linkedCts.Token.IsCancellationRequested && webSocket.State == WebSocketState.Open)
                {
                    var result = await webSocket.ReceiveAsync(buf.AsMemory(), linkedCts.Token);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        linkedCts.Cancel();
                        break;
                    }
                    if (result.MessageType == WebSocketMessageType.Text && result.Count > 0)
                    {
                        string msg = Encoding.UTF8.GetString(buf, 0, result.Count).Trim();
                        if (msg.Equals("q", StringComparison.OrdinalIgnoreCase) ||
                            msg.Equals("quit", StringComparison.OrdinalIgnoreCase))
                        {
                            linkedCts.Cancel();
                            break;
                        }
                    }
                }
            }
            catch
            {
                try { linkedCts.Cancel(); } catch { }
            }
        }, CancellationToken.None);

        try
        {
            // Initial full snapshot populates static GPU name, total VRAM, active displays, boot target, etc.
            DisplaySnapshotDto baseline = await GetSnapshotAsync(preferredVdd, fastOnly: false, linkedCts.Token);
            await SendJsonFrameAsync(webSocket, baseline, linkedCts.Token);

            var tickSw = new Stopwatch();
            var metaSw = Stopwatch.StartNew();

            while (!linkedCts.Token.IsCancellationRequested && webSocket.State == WebSocketState.Open)
            {
                tickSw.Restart();

                int waitMs = clampedMs;
                if (waitMs > 0)
                    await Task.Delay(waitMs, linkedCts.Token);

                if (linkedCts.Token.IsCancellationRequested || webSocket.State != WebSocketState.Open)
                    break;

                bool refreshMeta = metaSw.ElapsedMilliseconds >= 2000;
                if (refreshMeta)
                    metaSw.Restart();

                DisplaySnapshotDto sample = OperatingSystem.IsLinux()
                    ? await QueryLinuxFastStreamSampleAsync(baseline, refreshMeta, linkedCts.Token)
                    : (OperatingSystem.IsWindows()
                        ? await QueryWindowsFastStreamSampleAsync(preferredVdd, baseline, refreshMeta, linkedCts.Token)
                        : baseline);

                MergeStaticFields(sample, baseline);
                baseline = sample;

                await SendJsonFrameAsync(webSocket, sample, linkedCts.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal client disconnect or shutdown
        }
        catch (WebSocketException)
        {
            // Peer closed connection
        }
        finally
        {
            try { linkedCts.Cancel(); } catch { }
            try { await recvTask.WaitAsync(TimeSpan.FromMilliseconds(400)); } catch { }
            if (webSocket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try
                {
                    using var closeCts = new CancellationTokenSource(500);
                    await webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "VRAM stream ended", closeCts.Token);
                }
                catch { }
            }
        }
    }

    private static async Task SendJsonFrameAsync<T>(WebSocket ws, T payload, CancellationToken ct)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload, ProtocolJson.Default);
        await ws.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, endOfMessage: true, ct);
    }

    private static void MergeStaticFields(DisplaySnapshotDto fast, DisplaySnapshotDto previous)
    {
        if (string.IsNullOrWhiteSpace(fast.GpuName)) fast.GpuName = previous.GpuName;
        if (fast.TotalVramMb <= 0) fast.TotalVramMb = previous.TotalVramMb;
        fast.IsLinux = previous.IsLinux || fast.IsLinux;
        if (string.IsNullOrWhiteSpace(fast.DisplayManagerName)) fast.DisplayManagerName = previous.DisplayManagerName;
        if (string.IsNullOrWhiteSpace(fast.SystemdDefaultTarget)) fast.SystemdDefaultTarget = previous.SystemdDefaultTarget;
        fast.ConsoleDisplayState ??= previous.ConsoleDisplayState;
        if (!fast.PhysicalMonitorConnected && previous.PhysicalMonitorConnected)
        {
            fast.PhysicalMonitorConnected = previous.PhysicalMonitorConnected;
            if (string.IsNullOrWhiteSpace(fast.PhysicalMonitorName))
                fast.PhysicalMonitorName = previous.PhysicalMonitorName;
        }
        if (string.IsNullOrWhiteSpace(fast.SunshineOutputName)) fast.SunshineOutputName = previous.SunshineOutputName;
        if (!fast.IsLinux)
        {
            fast.InteractiveSessionActive = previous.InteractiveSessionActive;
            fast.ActiveDisplays = (!fast.VddEnabled && !fast.ExplorerRunning)
                ? []
                : previous.ActiveDisplays.Where(d => !d.IsVirtual || fast.VddEnabled).ToList();
        }
        else if (fast.ActiveDisplays.Count == 0 && previous.ActiveDisplays.Count > 0 && fast.DisplayManagerRunning)
        {
            fast.ActiveDisplays = previous.ActiveDisplays;
        }
    }

    // =========================================================================
    // 3. Display Mode Switching & Actions
    // =========================================================================

    public async Task<DisplayModeResponseDto> ApplyDisplayModeAsync(
        DisplayModeRequestDto request,
        CancellationToken ct = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Mode))
        {
            return new DisplayModeResponseDto
            {
                Success = false,
                Message = "Missing display mode action."
            };
        }

        await _modeGate.WaitAsync(ct);
        try
        {
            if (OperatingSystem.IsLinux())
                return await ApplyLinuxDisplayModeAsync(request, ct);

            if (OperatingSystem.IsWindows())
                return await ApplyWindowsDisplayModeAsync(request, ct);

            return new DisplayModeResponseDto
            {
                Success = false,
                Message = "Display mode control is only supported on Windows and Linux."
            };
        }
        finally
        {
            _modeGate.Release();
        }
    }

    // =========================================================================
    // Linux Implementation (sysfs runtime_status D3 short-circuit, fdinfo, DM)
    // =========================================================================

    private sealed record LinuxGpuCard(string CardDir, string DeviceDir, string VendorHex, string PciBdf);

    private static LinuxGpuCard? FindPrimaryLinuxGpu()
    {
        if (!Directory.Exists("/sys/class/drm"))
            return null;

        LinuxGpuCard? chosen = null;
        try
        {
            var cards = Directory.EnumerateDirectories("/sys/class/drm", "card*")
                .Where(c => !Path.GetFileName(c).Contains('-'))
                .OrderBy(c => Path.GetFileName(c), StringComparer.Ordinal)
                .ToList();

            foreach (string card in cards)
            {
                string dev = Path.Combine(card, "device");
                if (!Directory.Exists(dev)) continue;

                string vendor = ReadSysfsText(Path.Combine(dev, "vendor")).ToLowerInvariant();
                if (vendor is "0x8086" or "0x10de" or "0x1002")
                {
                    string bdf = ResolveRealDirName(dev);
                    var candidate = new LinuxGpuCard(card, dev, vendor, bdf);
                    chosen = candidate;
                    if (vendor != "0x8086" || ReadLinuxTotalVramMb(dev) >= 1024)
                        break;
                }
            }
        }
        catch { }

        return chosen;
    }

    private static double ReadLinuxTotalVramMb(string devPath)
    {
        // Only read driver-provided mem_info_vram_total when GPU is NOT runtime-suspended in D3
        string rt = ReadSysfsText(Path.Combine(devPath, "power", "runtime_status")).ToLowerInvariant();
        string ps = ReadSysfsText(Path.Combine(devPath, "power_state")).ToUpperInvariant();
        if (rt != "suspended" && !ps.StartsWith("D3", StringComparison.Ordinal))
        {
            string mt = ReadSysfsText(Path.Combine(devPath, "mem_info_vram_total"));
            if (ulong.TryParse(mt, out ulong totalBytes) && totalBytes > 0)
                return Math.Round(totalBytes / 1048576.0, 0);
        }

        // Pure kernel PCI BAR resource table (never wakes PCIe D3!)
        string resource = ReadSysfsText(Path.Combine(devPath, "resource"));
        ulong best = 0;
        foreach (string line in resource.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3) continue;
            if (!TryParseHexUInt64(parts[0], out ulong start) ||
                !TryParseHexUInt64(parts[1], out ulong end) ||
                !TryParseHexUInt64(parts[2], out ulong flags))
            {
                continue;
            }
            if (end <= start) continue;
            ulong size = end - start + 1;
            if ((flags & 0x0100UL) == 0 && (flags & 0x2000UL) != 0 && size >= 536_870_912UL && size > best)
                best = size;
        }

        return best > 0 ? Math.Round(best / 1048576.0, 0) : 0.0;
    }

    private static (string GpuPowerState, double UsedDedMb, double UsedShrMb, List<GpuVramProcessDto> TopProcs)
        ReadLinuxGpuPowerAndVram(LinuxGpuCard? card)
    {
        if (card is null)
            return (string.Empty, 0.0, 0.0, []);

        // CRITICAL: Check PCI PM runtime_status & power_state FIRST before touching any DRM/VRAM counters!
        string rt = ReadSysfsText(Path.Combine(card.DeviceDir, "power", "runtime_status")).ToLowerInvariant();
        string ps = ReadSysfsText(Path.Combine(card.DeviceDir, "power_state")).ToUpperInvariant();

        if (rt == "suspended" || ps.StartsWith("D3", StringComparison.Ordinal))
        {
            return ("D3", 0.0, 0.0, []);
        }

        string powerState = ps == "D0" ? "D0" : (!string.IsNullOrEmpty(ps) ? ps : "D0");

        // GPU is active: scan /proc/[0-9]*/fdinfo/* natively for DRM client VRAM + GTT usage
        var clients = new Dictionary<(string Pdev, string ClientId), (int Pid, string Name, long Vram, long Gtt)>();
        try
        {
            foreach (string procDir in Directory.EnumerateDirectories("/proc"))
            {
                string pidStr = Path.GetFileName(procDir);
                if (pidStr.Length == 0 || !char.IsAsciiDigit(pidStr[0]) || !int.TryParse(pidStr, out int pid))
                    continue;

                string fdInfoDir = Path.Combine(procDir, "fdinfo");
                if (!Directory.Exists(fdInfoDir))
                    continue;

                IEnumerable<string> fdFiles;
                try { fdFiles = Directory.EnumerateFiles(fdInfoDir); }
                catch { continue; }

                string? cachedComm = null;
                foreach (string fdFile in fdFiles)
                {
                    string text;
                    try { text = File.ReadAllText(fdFile); }
                    catch { continue; }

                    if (!text.Contains("drm-driver:", StringComparison.Ordinal))
                        continue;

                    var kv = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (string line in text.Split('\n'))
                    {
                        if (!line.StartsWith("drm-", StringComparison.Ordinal)) continue;
                        int colon = line.IndexOf(':');
                        if (colon <= 0) continue;
                        kv[line[..colon].Trim()] = line[(colon + 1)..].Trim();
                    }

                    if (kv.TryGetValue("drm-pdev", out string? pdev) &&
                        !string.IsNullOrEmpty(pdev) &&
                        !string.IsNullOrEmpty(card.PciBdf) &&
                        !pdev.Equals(card.PciBdf, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (!kv.TryGetValue("drm-client-id", out string? cid) || string.IsNullOrEmpty(cid))
                        continue;

                    long vramBytes = 0;
                    foreach (string vk in new[] { "drm-resident-vram0", "drm-resident-local0", "drm-resident-vram", "drm-memory-vram" })
                    {
                        if (kv.TryGetValue(vk, out string? vRaw))
                        {
                            vramBytes = ParseSizeBytes(vRaw);
                            break;
                        }
                    }

                    long gttBytes = 0;
                    foreach (string gk in new[] { "drm-resident-gtt", "drm-memory-gtt" })
                    {
                        if (kv.TryGetValue(gk, out string? gRaw))
                        {
                            gttBytes = ParseSizeBytes(gRaw);
                            break;
                        }
                    }

                    cachedComm ??= ReadSysfsText(Path.Combine(procDir, "comm"));
                    string procName = string.IsNullOrWhiteSpace(cachedComm) ? $"PID {pid}" : cachedComm;

                    var key = (string.IsNullOrEmpty(pdev) ? card.PciBdf : pdev, cid);
                    if (!clients.TryGetValue(key, out var existing) || pid > existing.Pid)
                    {
                        clients[key] = (pid, procName, vramBytes, gttBytes);
                    }
                }
            }
        }
        catch { }

        long totalVram = 0;
        long totalGtt = 0;
        var byPid = new Dictionary<int, (string Name, long Bytes)>();

        foreach (var c in clients.Values)
        {
            totalVram += c.Vram;
            totalGtt += c.Gtt;
            if (c.Vram > 0)
            {
                if (byPid.TryGetValue(c.Pid, out var cur))
                    byPid[c.Pid] = (cur.Name, cur.Bytes + c.Vram);
                else
                    byPid[c.Pid] = (c.Name, c.Vram);
            }
        }

        // Cross-check AMD/Intel sysfs mem_info_vram_used (only while GPU is active!)
        string memUsedText = ReadSysfsText(Path.Combine(card.DeviceDir, "mem_info_vram_used"));
        if (long.TryParse(memUsedText, out long sysfsUsed) && sysfsUsed > totalVram)
            totalVram = sysfsUsed;

        var topProcs = byPid
            .OrderByDescending(kv => kv.Value.Bytes)
            .Take(10)
            .Where(kv => kv.Value.Bytes >= 104_857) // >= 0.1 MB
            .Select(kv => new GpuVramProcessDto
            {
                Pid = kv.Key,
                Name = kv.Value.Name,
                DedicatedMb = Math.Round(kv.Value.Bytes / 1048576.0, 1)
            })
            .ToList();

        return (
            powerState,
            Math.Round(totalVram / 1048576.0, 1),
            Math.Round(totalGtt / 1048576.0, 1),
            topProcs);
    }

    private async Task<(string DmName, bool DmRunning)> DetectLinuxDisplayManagerAsync(CancellationToken ct)
    {
        string foundName = string.Empty;
        foreach (string cand in new[] { "gdm3", "gdm", "sddm", "lightdm" })
        {
            var (_, active, _) = await PowerAndKeepAwakeService.RunCommandAsync("systemctl", ["is-active", cand], 3, ct);
            if (active.Equals("active", StringComparison.OrdinalIgnoreCase))
                return (cand, true);

            if (string.IsNullOrEmpty(foundName))
            {
                var (_, unitFiles, _) = await PowerAndKeepAwakeService.RunCommandAsync("systemctl", ["list-unit-files", $"{cand}.service", "--no-legend"], 3, ct);
                if (unitFiles.StartsWith($"{cand}.service", StringComparison.OrdinalIgnoreCase))
                    foundName = cand;
            }
        }

        return (string.IsNullOrEmpty(foundName) ? "gdm3" : foundName, false);
    }

    private async Task<(bool Installed, bool Running, bool IsUserUnit)> DetectLinuxSunshineAsync(CancellationToken ct)
    {
        // Check desktop user systemd --user unit first
        var (_, userFiles, _) = await PowerAndKeepAwakeService.RunAsLinuxDesktopUserAsync(
            _config, "systemctl", ["--user", "list-unit-files", "sunshine.service", "--no-legend"], 3, ct);
        if (userFiles.Contains("sunshine.service", StringComparison.OrdinalIgnoreCase))
        {
            var (_, active, _) = await PowerAndKeepAwakeService.RunAsLinuxDesktopUserAsync(
                _config, "systemctl", ["--user", "is-active", "sunshine.service"], 3, ct);
            return (true, active.Equals("active", StringComparison.OrdinalIgnoreCase), true);
        }

        // Check system unit
        var (_, sysFiles, _) = await PowerAndKeepAwakeService.RunCommandAsync(
            "systemctl", ["list-unit-files", "sunshine.service", "--no-legend"], 3, ct);
        if (sysFiles.Contains("sunshine.service", StringComparison.OrdinalIgnoreCase))
        {
            var (_, active, _) = await PowerAndKeepAwakeService.RunCommandAsync(
                "systemctl", ["is-active", "sunshine.service"], 3, ct);
            return (true, active.Equals("active", StringComparison.OrdinalIgnoreCase), false);
        }

        return (false, false, false);
    }

    private async Task<DisplaySnapshotDto> QueryLinuxSnapshotAsync(bool fastOnly, CancellationToken ct)
    {
        var card = FindPrimaryLinuxGpu();
        double totalMb = card is not null ? ReadLinuxTotalVramMb(card.DeviceDir) : 0.0;
        var (gpuPower, usedDed, usedShr, topProcs) = ReadLinuxGpuPowerAndVram(card);
        var (dmName, dmRunning) = await DetectLinuxDisplayManagerAsync(ct);
        var (sunInstalled, sunRunning, _) = await DetectLinuxSunshineAsync(ct);

        var snap = new DisplaySnapshotDto
        {
            IsLinux = true,
            GpuPowerState = gpuPower,
            TotalVramMb = totalMb,
            UsedDedicatedVramMb = usedDed,
            UsedSharedVramMb = usedShr,
            DisplayManagerName = dmName,
            DisplayManagerRunning = dmRunning,
            ExplorerRunning = dmRunning,
            VddDetected = false,
            VddEnabled = false,
            SunshineInstalled = sunInstalled,
            SunshineRunning = sunRunning,
            TopVramProcesses = topProcs,
            CapturedAt = DateTime.UtcNow
        };

        if (fastOnly)
            return snap;

        // Full snapshot fields
        string gpuName = string.Empty;
        if (card is not null && !string.IsNullOrEmpty(card.PciBdf))
        {
            var (_, lspciOut, _) = await PowerAndKeepAwakeService.RunCommandAsync("lspci", ["-s", card.PciBdf], 3, ct);
            if (lspciOut.Contains(':'))
            {
                string[] parts = lspciOut.Split(':', 3);
                string desc = parts[^1].Trim();
                desc = LspciRevRegex().Replace(desc, string.Empty).Trim();
                if (desc.Contains("DG2 [Arc A770]", StringComparison.OrdinalIgnoreCase))
                    desc = "Intel(R) Arc(TM) A770 Graphics";
                gpuName = desc;
            }
        }

        if (string.IsNullOrWhiteSpace(gpuName) && gpuPower != "D3" && card?.VendorHex == "0x10de")
        {
            var (_, nvs, _) = await PowerAndKeepAwakeService.RunCommandAsync(
                "nvidia-smi", ["--query-gpu=name", "--format=csv,noheader"], 3, ct);
            if (!string.IsNullOrWhiteSpace(nvs))
                gpuName = nvs.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? string.Empty;
        }

        var (_, defaultTarget, _) = await PowerAndKeepAwakeService.RunCommandAsync("systemctl", ["get-default"], 3, ct);

        var activeDisplays = new List<DisplayOutputDto>();
        bool physConn = false;
        string physName = string.Empty;
        int? dispState = card is not null ? 0 : null;

        // Avoid touching DRM connector sysfs if GPU is currently suspended in D3!
        if (card is not null && gpuPower != "D3")
        {
            string cardBase = Path.GetFileName(card.CardDir);
            try
            {
                foreach (string conn in Directory.EnumerateDirectories("/sys/class/drm", $"{cardBase}-*").OrderBy(x => x, StringComparer.Ordinal))
                {
                    string cname = Path.GetFileName(conn);
                    string shortName = cname.StartsWith(cardBase + "-", StringComparison.Ordinal)
                        ? cname[(cardBase.Length + 1)..]
                        : cname;

                    string status = ReadSysfsText(Path.Combine(conn, "status"));
                    string enabled = ReadSysfsText(Path.Combine(conn, "enabled"));
                    string dpms = ReadSysfsText(Path.Combine(conn, "dpms"));

                    if (status.Equals("connected", StringComparison.OrdinalIgnoreCase))
                    {
                        physConn = true;
                        if (string.IsNullOrEmpty(physName)) physName = shortName;
                    }

                    if (dpms.Equals("on", StringComparison.OrdinalIgnoreCase) &&
                        enabled.Equals("enabled", StringComparison.OrdinalIgnoreCase))
                    {
                        dispState = 1;
                    }

                    if (enabled.Equals("enabled", StringComparison.OrdinalIgnoreCase) ||
                        (dmRunning && status.Equals("connected", StringComparison.OrdinalIgnoreCase)))
                    {
                        int w = 0, h = 0;
                        string modesFirst = ReadSysfsText(Path.Combine(conn, "modes"))
                            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                            .FirstOrDefault() ?? string.Empty;
                        Match mm = DrmModeResRegex().Match(modesFirst);
                        if (mm.Success)
                        {
                            int.TryParse(mm.Groups[1].Value, out w);
                            int.TryParse(mm.Groups[2].Value, out h);
                        }

                        activeDisplays.Add(new DisplayOutputDto
                        {
                            GdiName = shortName,
                            FriendlyName = $"{shortName} (DRM)",
                            IsVirtual = false,
                            Active = enabled.Equals("enabled", StringComparison.OrdinalIgnoreCase),
                            Primary = activeDisplays.Count == 0,
                            Width = w,
                            Height = h,
                            RefreshHz = 0
                        });
                    }
                }
            }
            catch { }
        }

        snap.GpuName = string.IsNullOrWhiteSpace(gpuName) ? "Linux GPU" : gpuName;
        snap.SystemdDefaultTarget = defaultTarget;
        snap.PhysicalMonitorConnected = physConn;
        snap.PhysicalMonitorName = physName;
        snap.ConsoleDisplayState = dispState;
        snap.InteractiveSessionActive = dmRunning;
        snap.ActiveDisplays = activeDisplays;
        return snap;
    }

    private async Task<DisplaySnapshotDto> QueryLinuxFastStreamSampleAsync(
        DisplaySnapshotDto previous,
        bool refreshMeta,
        CancellationToken ct)
    {
        var card = FindPrimaryLinuxGpu();
        var (gpuPower, usedDed, usedShr, topProcs) = ReadLinuxGpuPowerAndVram(card);

        string dmName = previous.DisplayManagerName;
        bool dmRunning = previous.DisplayManagerRunning;
        bool sunInstalled = previous.SunshineInstalled;
        bool sunRunning = previous.SunshineRunning;

        if (refreshMeta)
        {
            (dmName, dmRunning) = await DetectLinuxDisplayManagerAsync(ct);
            (sunInstalled, sunRunning, _) = await DetectLinuxSunshineAsync(ct);
        }

        return new DisplaySnapshotDto
        {
            IsLinux = true,
            GpuPowerState = gpuPower,
            TotalVramMb = previous.TotalVramMb,
            UsedDedicatedVramMb = usedDed,
            UsedSharedVramMb = usedShr,
            DisplayManagerName = dmName,
            DisplayManagerRunning = dmRunning,
            ExplorerRunning = dmRunning,
            InteractiveSessionActive = dmRunning,
            VddDetected = false,
            VddEnabled = false,
            SunshineInstalled = sunInstalled,
            SunshineRunning = sunRunning,
            TopVramProcesses = topProcs,
            CapturedAt = DateTime.UtcNow
        };
    }

    private async Task<DisplayModeResponseDto> ApplyLinuxDisplayModeAsync(
        DisplayModeRequestDto request,
        CancellationToken ct)
    {
        string mode = request.Mode.Trim().ToLowerInvariant();
        var (dmName, _) = await DetectLinuxDisplayManagerAsync(ct);
        var (sunInstalled, _, sunIsUser) = await DetectLinuxSunshineAsync(ct);

        async Task ControlSunshineAsync(string action)
        {
            if (!sunInstalled) return;
            if (sunIsUser)
            {
                await PowerAndKeepAwakeService.RunAsLinuxDesktopUserAsync(
                    _config, "systemctl", ["--user", action, "sunshine.service"], 10, ct);
            }
            else
            {
                await RunLinuxSystemctlElevatedAsync([action, "sunshine.service"], 10, ct);
            }
        }

        switch (mode)
        {
            case "setboottarget":
            {
                string target = request.HeadlessBoot == true ? "multi-user.target" : "graphical.target";
                var (ok, _, err) = await RunLinuxSystemctlElevatedAsync(["set-default", target], 12, ct);
                if (!ok)
                    return new DisplayModeResponseDto { Success = false, Message = string.IsNullOrWhiteSpace(err) ? $"Failed to set default target {target}." : err };

                var snap = await QueryLinuxSnapshotAsync(fastOnly: false, ct);
                return new DisplayModeResponseDto
                {
                    Success = true,
                    Message = $"Default boot target set to {target}.",
                    Snapshot = snap
                };
            }

            case "monitoron":
            {
                var (ok, _, err) = await RunLinuxSystemctlElevatedAsync(["start", dmName], 16, ct);
                if (!ok) return new DisplayModeResponseDto { Success = false, Message = string.IsNullOrWhiteSpace(err) ? $"Failed to start {dmName}." : err };
                await Task.Delay(1500, ct);
                var snap = await QueryLinuxSnapshotAsync(fastOnly: false, ct);
                return new DisplayModeResponseDto { Success = true, Message = $"Started {dmName} (GUI desktop).", Snapshot = snap };
            }

            case "monitoroff":
            {
                var (ok, _, err) = await RunLinuxSystemctlElevatedAsync(["stop", dmName], 16, ct);
                if (!ok) return new DisplayModeResponseDto { Success = false, Message = string.IsNullOrWhiteSpace(err) ? $"Failed to stop {dmName}." : err };
                await Task.Delay(1200, ct);
                var snap = await QueryLinuxSnapshotAsync(fastOnly: false, ct);
                return new DisplayModeResponseDto { Success = true, Message = $"Stopped {dmName} (headless).", Snapshot = snap };
            }

            case "restartshell":
            {
                var (ok, _, err) = await RunLinuxSystemctlElevatedAsync(["restart", dmName], 18, ct);
                if (!ok) return new DisplayModeResponseDto { Success = false, Message = string.IsNullOrWhiteSpace(err) ? $"Failed to restart {dmName}." : err };
                await Task.Delay(1500, ct);
                var snap = await QueryLinuxSnapshotAsync(fastOnly: false, ct);
                return new DisplayModeResponseDto { Success = true, Message = $"Restarted {dmName} desktop session.", Snapshot = snap };
            }

            case "headlessserver":
            case "headless":
            {
                if (request.ManageSunshine)
                    await ControlSunshineAsync("stop");

                var (ok, _, err) = await RunLinuxSystemctlElevatedAsync(["stop", dmName], 18, ct);
                if (!ok) return new DisplayModeResponseDto { Success = false, Message = string.IsNullOrWhiteSpace(err) ? $"Failed to stop {dmName}." : err };

                await Task.Delay(1500, ct);
                var snap = await QueryLinuxSnapshotAsync(fastOnly: false, ct);
                return new DisplayModeResponseDto
                {
                    Success = true,
                    Message = $"Switched to Headless Server mode ({snap.DisplayManagerName} stopped, {FormatVram(snap.UsedDedicatedVramMb)} VRAM).",
                    Snapshot = snap
                };
            }

            case "deskmonitor":
            case "desk":
            {
                if (request.ManageSunshine)
                    await ControlSunshineAsync("stop");

                var (ok, _, err) = await RunLinuxSystemctlElevatedAsync(["start", dmName], 18, ct);
                if (!ok) return new DisplayModeResponseDto { Success = false, Message = string.IsNullOrWhiteSpace(err) ? $"Failed to start {dmName}." : err };

                await Task.Delay(2200, ct);
                var snap = await QueryLinuxSnapshotAsync(fastOnly: false, ct);
                return new DisplayModeResponseDto
                {
                    Success = true,
                    Message = $"Switched to Desktop mode ({snap.DisplayManagerName} active).",
                    Snapshot = snap
                };
            }

            case "moonlightvdd":
            case "moonlight":
            {
                if (!sunInstalled)
                {
                    return new DisplayModeResponseDto
                    {
                        Success = false,
                        Message = "Sunshine is not installed on this Linux host."
                    };
                }

                var (ok, _, err) = await RunLinuxSystemctlElevatedAsync(["start", dmName], 18, ct);
                if (!ok) return new DisplayModeResponseDto { Success = false, Message = string.IsNullOrWhiteSpace(err) ? $"Failed to start {dmName}." : err };

                await ControlSunshineAsync("start");
                await Task.Delay(2000, ct);
                var snap = await QueryLinuxSnapshotAsync(fastOnly: false, ct);
                return new DisplayModeResponseDto
                {
                    Success = true,
                    Message = "Switched to Desktop + Sunshine streaming mode.",
                    Snapshot = snap
                };
            }

            default:
                return new DisplayModeResponseDto
                {
                    Success = false,
                    Message = $"Unsupported display mode action '{request.Mode}'."
                };
        }
    }

    private static Task<(bool Ok, string StdOut, string StdErr)> RunLinuxSystemctlElevatedAsync(
        IEnumerable<string> args,
        int timeoutSeconds,
        CancellationToken ct)
    {
        if (AgentConfig.IsElevated())
            return PowerAndKeepAwakeService.RunCommandAsync("/usr/bin/systemctl", args, timeoutSeconds, ct);

        var sudoArgs = new List<string> { "-n", "/usr/bin/systemctl" };
        sudoArgs.AddRange(args);
        return PowerAndKeepAwakeService.RunCommandAsync("sudo", sudoArgs, timeoutSeconds, ct);
    }

    // =========================================================================
    // Windows Implementation (CfgMgr32 D0/D3, PDH VRAM, VDD PnP, Session 1 CCD)
    // =========================================================================

    private sealed record WinPnpDeviceInfo(
        string InstanceId,
        string FriendlyName,
        string Manufacturer,
        bool IsStarted,
        string PowerState);

    private async Task<DisplaySnapshotDto> QueryWindowsSnapshotAsync(
        string? preferredVdd,
        bool fastOnly,
        List<DisplayOutputDto>? activeDisplaysOverride,
        CancellationToken ct)
    {
        var displayDevices = EnumerateWindowsPnpClass(DisplayClassGuid);
        var pciGpu = displayDevices.FirstOrDefault(d =>
            d.IsStarted && d.InstanceId.StartsWith(@"PCI\VEN_", StringComparison.OrdinalIgnoreCase));
        string gpuPower = pciGpu?.PowerState ?? string.Empty;

        var vdd = FindWindowsVdd(displayDevices, preferredVdd);
        bool vddDetected = vdd is not null;
        bool vddEnabled = vdd is { IsStarted: true };

        // CRITICAL: Short-circuit BEFORE PDH or Session 1 display queries whenever GPU is in D3 sleep!
        double usedDed = 0.0;
        double usedShr = 0.0;
        var topProcs = new List<GpuVramProcessDto>();

        if (!gpuPower.Equals("D3", StringComparison.OrdinalIgnoreCase))
        {
            (usedDed, usedShr, topProcs) = SampleWindowsPdhVram();
        }

        bool explorerRunning = IsWindowsProcessRunning("explorer");
        var (sunInstalled, sunRunning) = QueryWindowsSunshineState();

        var snap = new DisplaySnapshotDto
        {
            IsLinux = false,
            GpuPowerState = gpuPower,
            UsedDedicatedVramMb = Math.Round(usedDed, 1),
            UsedSharedVramMb = Math.Round(usedShr, 1),
            VddDetected = vddDetected,
            VddFriendlyName = vdd?.FriendlyName ?? string.Empty,
            VddInstanceId = vdd?.InstanceId ?? string.Empty,
            VddEnabled = vddEnabled,
            ExplorerRunning = explorerRunning,
            SunshineInstalled = sunInstalled,
            SunshineRunning = sunRunning,
            TopVramProcesses = topProcs,
            CapturedAt = DateTime.UtcNow
        };

        if (fastOnly)
            return snap;

        var (gpuName, totalVramMb) = ReadWindowsPrimaryGpuRegistryInfo();
        var monitors = EnumerateWindowsPnpClass(MonitorClassGuid);
        var physMon = monitors.FirstOrDefault(m =>
            m.IsStarted &&
            !IsVirtualNameOrId(m.InstanceId, m.FriendlyName, m.Manufacturer));

        bool interactive = Session1Helper.IsInteractiveConsoleSessionActive();

        // Never spawn a Session 1 display query if the GPU is in D3 sleep or clearly headless!
        bool skipSessionProbe = gpuPower.Equals("D3", StringComparison.OrdinalIgnoreCase) ||
                                (!vddEnabled && physMon is null && !explorerRunning);

        List<DisplayOutputDto> activeDisplays;
        if (activeDisplaysOverride is not null)
        {
            activeDisplays = activeDisplaysOverride;
        }
        else if (interactive && !skipSessionProbe)
        {
            activeDisplays = await Session1Helper.QueryActiveDisplaysAsync(ct);
        }
        else
        {
            activeDisplays = [];
        }

        snap.GpuName = gpuName;
        snap.TotalVramMb = Math.Round(totalVramMb, 0);
        snap.ConsoleDisplayState = QueryWindowsConsoleDisplayState();
        snap.PhysicalMonitorConnected = physMon is not null || activeDisplays.Any(d => !d.IsVirtual);
        snap.PhysicalMonitorName = physMon?.FriendlyName ?? string.Empty;
        snap.SunshineOutputName = ReadWindowsSunshineOutputName();
        snap.InteractiveSessionActive = interactive;
        snap.ActiveDisplays = activeDisplays;
        return snap;
    }

    private Task<DisplaySnapshotDto> QueryWindowsFastStreamSampleAsync(
        string? preferredVdd,
        DisplaySnapshotDto previous,
        bool refreshMeta,
        CancellationToken ct)
    {
        var displayDevices = EnumerateWindowsPnpClass(DisplayClassGuid);
        var pciGpu = displayDevices.FirstOrDefault(d =>
            d.IsStarted && d.InstanceId.StartsWith(@"PCI\VEN_", StringComparison.OrdinalIgnoreCase));
        string gpuPower = pciGpu?.PowerState ?? string.Empty;

        var vdd = FindWindowsVdd(displayDevices, preferredVdd);
        double usedDed = 0.0;
        double usedShr = 0.0;
        var topProcs = new List<GpuVramProcessDto>();

        // D3 short-circuit: NEVER call PdhCollectQueryData while GPU is asleep in D3!
        if (!gpuPower.Equals("D3", StringComparison.OrdinalIgnoreCase))
        {
            (usedDed, usedShr, topProcs) = SampleWindowsPdhVram();
        }

        bool explorerRunning = refreshMeta ? IsWindowsProcessRunning("explorer") : previous.ExplorerRunning;
        bool sunInstalled = previous.SunshineInstalled;
        bool sunRunning = previous.SunshineRunning;
        if (refreshMeta)
        {
            (sunInstalled, sunRunning) = QueryWindowsSunshineState();
        }

        return Task.FromResult(new DisplaySnapshotDto
        {
            IsLinux = false,
            GpuPowerState = gpuPower,
            UsedDedicatedVramMb = Math.Round(usedDed, 1),
            UsedSharedVramMb = Math.Round(usedShr, 1),
            VddDetected = vdd is not null,
            VddFriendlyName = vdd?.FriendlyName ?? string.Empty,
            VddInstanceId = vdd?.InstanceId ?? string.Empty,
            VddEnabled = vdd is { IsStarted: true },
            ExplorerRunning = explorerRunning,
            SunshineInstalled = sunInstalled,
            SunshineRunning = sunRunning,
            TopVramProcesses = topProcs,
            CapturedAt = DateTime.UtcNow
        });
    }

    private async Task<DisplayModeResponseDto> ApplyWindowsDisplayModeAsync(
        DisplayModeRequestDto request,
        CancellationToken ct)
    {
        string mode = request.Mode.Trim().ToLowerInvariant();
        string overlayMarkerFile = Path.Combine(_config.DataDir, "paused_overlays.json");

        switch (mode)
        {
            case "monitoron":
            case "monitoroff":
            {
                bool turnOn = mode == "monitoron";
                await Session1Helper.DispatchSystemConsoleMonitorPowerAsync(turnOn, ct);
                if (Session1Helper.IsInteractiveConsoleSessionActive())
                    await Session1Helper.RunDisplayActionAsync(turnOn ? "monitor-on" : "monitor-off", wantJson: false, ct);

                var snap = await QueryWindowsSnapshotAsync(request.PreferredVddInstanceId, fastOnly: false, activeDisplaysOverride: null, ct);
                return new DisplayModeResponseDto
                {
                    Success = true,
                    Message = turnOn ? "Sent wake signal to physical monitor." : "Powered off physical monitor (DPMS standby).",
                    Snapshot = snap
                };
            }

            case "restartshell":
            {
                KillProcessesByName("explorer");
                await Task.Delay(600, ct);
                await Session1Helper.LaunchInConsoleSessionAsync("explorer.exe", string.Empty, null, ct);
                await Task.Delay(1200, ct);
                var snap = await QueryWindowsSnapshotAsync(request.PreferredVddInstanceId, fastOnly: false, activeDisplaysOverride: null, ct);
                return new DisplayModeResponseDto
                {
                    Success = true,
                    Message = "Desktop shell (explorer.exe) started in console session.",
                    Snapshot = snap
                };
            }

            case "deskmonitor":
            case "desk":
            {
                if (request.ManageSunshine)
                    await StopWindowsSunshineIfRunningAsync(ct);

                var vdd = FindWindowsVdd(EnumerateWindowsPnpClass(DisplayClassGuid), request.PreferredVddInstanceId);
                if (vdd is { IsStarted: true })
                {
                    await SetWindowsPnpDeviceEnabledAsync(vdd.InstanceId, enable: false, ct);
                    await Task.Delay(1200, ct);
                }

                if (!IsWindowsProcessRunning("explorer"))
                {
                    await Session1Helper.LaunchInConsoleSessionAsync("explorer.exe", string.Empty, null, ct);
                    await Task.Delay(1500, ct);
                }

                await RestorePausedOverlaysAsync(overlayMarkerFile, ct);

                var active = await Session1Helper.RunDisplayActionAsync("isolate-physical", wantJson: true, ct);
                await Task.Delay(800, ct);
                var snap = await QueryWindowsSnapshotAsync(request.PreferredVddInstanceId, fastOnly: false, activeDisplaysOverride: active, ct);
                return new DisplayModeResponseDto
                {
                    Success = true,
                    Message = "Switched to Desk Monitor mode (VDD disabled, desktop ready).",
                    Snapshot = snap
                };
            }

            case "moonlightvdd":
            case "moonlight":
            {
                var vdd = FindWindowsVdd(EnumerateWindowsPnpClass(DisplayClassGuid), request.PreferredVddInstanceId);
                if (vdd is null)
                {
                    return new DisplayModeResponseDto
                    {
                        Success = false,
                        Message = "No Virtual Display Driver (VDD) was found on this Windows PC."
                    };
                }

                bool vddWasDisabled = !vdd.IsStarted;
                if (vddWasDisabled)
                {
                    var (enOk, enErr) = await SetWindowsPnpDeviceEnabledAsync(vdd.InstanceId, enable: true, ct);
                    if (!enOk)
                    {
                        return new DisplayModeResponseDto
                        {
                            Success = false,
                            Message = string.IsNullOrWhiteSpace(enErr) ? "Failed to enable Virtual Display Driver." : enErr
                        };
                    }
                    await Task.Delay(2000, ct);
                }

                if (!IsWindowsProcessRunning("explorer"))
                {
                    await Session1Helper.LaunchInConsoleSessionAsync("explorer.exe", string.Empty, null, ct);
                    await Task.Delay(1800, ct);
                }

                await RestorePausedOverlaysAsync(overlayMarkerFile, ct);

                var active = await Session1Helper.RunDisplayActionAsync("isolate-vdd", wantJson: true, ct);
                var vddOut = active.FirstOrDefault(d => d.IsVirtual && !string.IsNullOrWhiteSpace(d.GdiName));
                if (vddOut is null)
                {
                    await Task.Delay(1500, ct);
                    active = await Session1Helper.RunDisplayActionAsync("isolate-vdd", wantJson: true, ct);
                    vddOut = active.FirstOrDefault(d => d.IsVirtual && !string.IsNullOrWhiteSpace(d.GdiName));
                }

                bool sunChanged = false;
                if (request.SyncSunshineOutput && vddOut is not null && !string.IsNullOrWhiteSpace(vddOut.GdiName))
                {
                    sunChanged = SyncWindowsSunshineOutputName(vddOut.GdiName);
                }

                if (request.ManageSunshine)
                {
                    await EnsureWindowsSunshineRunningAsync(restartIfRunning: vddWasDisabled || sunChanged, ct);
                }

                await Task.Delay(1000, ct);
                var snap = await QueryWindowsSnapshotAsync(request.PreferredVddInstanceId, fastOnly: false, activeDisplaysOverride: active, ct);
                string msg = string.IsNullOrWhiteSpace(snap.SunshineOutputName)
                    ? "Switched to Moonlight / Virtual Display mode."
                    : $"Switched to Moonlight / VDD mode (Sunshine synced to {snap.SunshineOutputName}).";

                return new DisplayModeResponseDto
                {
                    Success = true,
                    Message = msg,
                    Snapshot = snap
                };
            }

            case "headlessserver":
            case "headless":
            {
                if (request.ManageSunshine)
                    await StopWindowsSunshineIfRunningAsync(ct);

                var vdd = FindWindowsVdd(EnumerateWindowsPnpClass(DisplayClassGuid), request.PreferredVddInstanceId);
                if (vdd is { IsStarted: true })
                {
                    await SetWindowsPnpDeviceEnabledAsync(vdd.InstanceId, enable: false, ct);
                    await Task.Delay(1200, ct);
                }

                if (request.TrimOverlaysInServerMode)
                {
                    TrimOverlaysAndSaveRestoreMarker(overlayMarkerFile);
                }

                if (request.SuspendShellInServerMode)
                {
                    await PowerAndKeepAwakeService.RunCommandAsync(
                        PowerAndKeepAwakeService.ResolveWindowsSystemExe("taskkill.exe"),
                        ["/F", "/IM", "explorer.exe"],
                        6,
                        ct);

                    foreach (string sh in new[]
                    {
                        "StartMenuExperienceHost", "ShellExperienceHost", "LockApp",
                        "ApplicationFrameHost", "PhoneExperienceHost", "SearchHost",
                        "TextInputHost", "ShellHost"
                    })
                    {
                        KillProcessesByName(sh);
                    }

                    await Task.Delay(900, ct);

                    if (request.RecycleDwmInServerMode)
                    {
                        KillProcessesByName("dwm");
                        await Task.Delay(1800, ct);
                        // Stop any ShellHost respawned during headless DWM restart
                        KillProcessesByName("ShellHost");
                        await Task.Delay(500, ct);
                    }
                }
                else
                {
                    await Task.Delay(600, ct);
                }

                // Power off monitor AFTER shell suspension & DWM recycle so DWM respawn never wakes GPU back to D0!
                await Session1Helper.DispatchSystemConsoleMonitorPowerAsync(turnOn: false, ct);
                if (Session1Helper.IsInteractiveConsoleSessionActive())
                    await Session1Helper.RunDisplayActionAsync("monitor-off", wantJson: false, ct);

                await Task.Delay(400, ct);

                // Pass empty ActiveDisplays override so snapshot building never spawns a Session 1 CCD probe!
                var snap = await QueryWindowsSnapshotAsync(request.PreferredVddInstanceId, fastOnly: false, activeDisplaysOverride: [], ct);
                return new DisplayModeResponseDto
                {
                    Success = true,
                    Message = $"Switched to Headless Server mode ({FormatVram(snap.UsedDedicatedVramMb)} VRAM used).",
                    Snapshot = snap
                };
            }

            default:
                return new DisplayModeResponseDto
                {
                    Success = false,
                    Message = $"Unsupported display mode action '{request.Mode}'."
                };
        }
    }

    private static void TrimOverlaysAndSaveRestoreMarker(string markerFile)
    {
        var restoreExes = new List<string>();
        try
        {
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    string name = proc.ProcessName;
                    if (name.Equals("PowerToys", StringComparison.OrdinalIgnoreCase))
                    {
                        string? exe = proc.MainModule?.FileName;
                        if (!string.IsNullOrWhiteSpace(exe) && !restoreExes.Any(x => x.Equals(exe, StringComparison.OrdinalIgnoreCase)))
                            restoreExes.Add(exe);
                        proc.Kill();
                    }
                    else if (name.StartsWith("PowerToys.", StringComparison.OrdinalIgnoreCase) ||
                             name.Equals("IntelGraphicsSoftware.Overlay", StringComparison.OrdinalIgnoreCase) ||
                             name.Equals("NVIDIA Overlay", StringComparison.OrdinalIgnoreCase))
                    {
                        proc.Kill();
                    }
                }
                catch { }
                finally { proc.Dispose(); }
            }

            if (restoreExes.Count > 0)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(markerFile) ?? ".");
                File.WriteAllText(markerFile, JsonSerializer.Serialize(restoreExes, ProtocolJson.Default));
            }
        }
        catch { }
    }

    private static async Task RestorePausedOverlaysAsync(string markerFile, CancellationToken ct)
    {
        if (!File.Exists(markerFile))
            return;

        try
        {
            string raw = await File.ReadAllTextAsync(markerFile, ct);
            var saved = JsonSerializer.Deserialize<List<string>>(raw, ProtocolJson.Default);
            if (saved is not null)
            {
                foreach (string exePath in saved)
                {
                    if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
                        await Session1Helper.LaunchInConsoleSessionAsync(exePath, string.Empty, Path.GetDirectoryName(exePath), ct);
                }
            }
        }
        catch { }
        finally
        {
            try { File.Delete(markerFile); } catch { }
        }
    }

    private static async Task<(bool Ok, string Error)> SetWindowsPnpDeviceEnabledAsync(
        string instanceId,
        bool enable,
        CancellationToken ct)
    {
        string flag = enable ? "/enable-device" : "/disable-device";
        string pnputil = PowerAndKeepAwakeService.ResolveWindowsSystemExe("pnputil.exe");
        var (ok, stdOut, stdErr) = await PowerAndKeepAwakeService.RunCommandAsync(pnputil, [flag, instanceId], 15, ct);
        if (ok)
            return (true, string.Empty);

        // Fallback for Windows builds where pnputil lacks /enable-device or returns exit 259/3010
        string cmdlet = enable ? "Enable-PnpDevice" : "Disable-PnpDevice";
        string esc = instanceId.Replace("'", "''", StringComparison.Ordinal);
        string ps = $"$ErrorActionPreference='Stop'; {cmdlet} -InstanceId '{esc}' -Confirm:$false";
        var (psOk, _, psErr) = await PowerAndKeepAwakeService.RunCommandAsync(
            "powershell.exe",
            ["-NoProfile", "-NonInteractive", "-Command", ps],
            15,
            ct);

        if (psOk)
            return (true, string.Empty);

        string err = !string.IsNullOrWhiteSpace(psErr) ? psErr : (!string.IsNullOrWhiteSpace(stdErr) ? stdErr : stdOut);
        return (false, err);
    }

    private static (bool Installed, bool Running) QueryWindowsSunshineState()
    {
        var st = WinScmHelper.QuerySingleService("SunshineService");
        if (!st.Exists)
            st = WinScmHelper.QuerySingleService("SunshineSvc");

        return (st.Exists, st.Exists && st.Status.Equals("Running", StringComparison.OrdinalIgnoreCase));
    }

    private static Task StopWindowsSunshineIfRunningAsync(CancellationToken ct)
    {
        return Task.Run(() =>
        {
            var st = WinScmHelper.QuerySingleService("SunshineService");
            string name = st.Exists ? st.ActualName : (WinScmHelper.QuerySingleService("SunshineSvc").Exists ? "SunshineSvc" : string.Empty);
            if (!string.IsNullOrEmpty(name))
                WinScmHelper.ControlService(name, "stop", ct);
        }, ct);
    }

    private static Task EnsureWindowsSunshineRunningAsync(bool restartIfRunning, CancellationToken ct)
    {
        return Task.Run(() =>
        {
            var st = WinScmHelper.QuerySingleService("SunshineService");
            if (!st.Exists) st = WinScmHelper.QuerySingleService("SunshineSvc");
            if (!st.Exists) return;

            if (st.StartType.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
                WinScmHelper.SetStartType(st.ActualName, "Manual");

            if (st.Status.Equals("Running", StringComparison.OrdinalIgnoreCase))
            {
                if (restartIfRunning)
                    WinScmHelper.ControlService(st.ActualName, "restart", ct);
            }
            else
            {
                WinScmHelper.ControlService(st.ActualName, "start", ct);
            }
        }, ct);
    }

    private static string GetWindowsSunshineConfPath()
    {
        string[] candidates =
        [
            @"C:\Program Files\Sunshine\config\sunshine.conf",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Sunshine", "config", "sunshine.conf")
        ];
        return candidates.FirstOrDefault(File.Exists) ?? string.Empty;
    }

    private static string ReadWindowsSunshineOutputName()
    {
        string cp = GetWindowsSunshineConfPath();
        if (string.IsNullOrEmpty(cp)) return string.Empty;
        try
        {
            foreach (string line in File.ReadLines(cp))
            {
                Match m = SunshineOutputLineRegex().Match(line);
                if (m.Success)
                    return m.Groups[1].Value.Trim();
            }
        }
        catch { }
        return string.Empty;
    }

    private static bool SyncWindowsSunshineOutputName(string gdiName)
    {
        if (string.IsNullOrWhiteSpace(gdiName)) return false;
        string cp = GetWindowsSunshineConfPath();
        if (string.IsNullOrEmpty(cp)) return false;

        try
        {
            var lines = File.ReadAllLines(cp).ToList();
            bool found = false;
            bool changed = false;

            for (int i = 0; i < lines.Count; i++)
            {
                Match m = SunshineOutputLineRegex().Match(lines[i]);
                if (m.Success)
                {
                    found = true;
                    string cur = m.Groups[1].Value.Trim();
                    if (!cur.Equals(gdiName, StringComparison.OrdinalIgnoreCase))
                    {
                        lines[i] = $"output_name = {gdiName}";
                        changed = true;
                    }
                    break;
                }
            }

            if (!found)
            {
                lines.Add($"output_name = {gdiName}");
                changed = true;
            }

            if (changed)
            {
                File.WriteAllLines(cp, lines, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }

            return changed;
        }
        catch
        {
            return false;
        }
    }

    private static WinPnpDeviceInfo? FindWindowsVdd(List<WinPnpDeviceInfo> allDisplayDevices, string? preferredVddId)
    {
        if (!string.IsNullOrWhiteSpace(preferredVddId))
        {
            var exact = allDisplayDevices.FirstOrDefault(d =>
                d.InstanceId.Equals(preferredVddId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
                return exact;
        }

        return allDisplayDevices.FirstOrDefault(d => IsVirtualNameOrId(d.InstanceId, d.FriendlyName, d.Manufacturer));
    }

    private static bool IsVirtualNameOrId(string? instanceId, string? friendlyName, string? manufacturer)
    {
        string id = instanceId ?? string.Empty;
        string name = friendlyName ?? string.Empty;
        string mfr = manufacturer ?? string.Empty;

        if (Regex.IsMatch(id, @"^ROOT\\(DISPLAY|MTTVDD|IDD|PARSEC|SUDO)", RegexOptions.IgnoreCase) ||
            Regex.IsMatch(id, @"MTT1337|MTTVDD|VDD|IDDSAMPLE|PARSEC|SUDO", RegexOptions.IgnoreCase))
        {
            return true;
        }

        if (Regex.IsMatch(name, @"Virtual Display|VDD|Indirect Display|IddSample|Parsec Virtual|Apollo|SudoMaker|Amyuni", RegexOptions.IgnoreCase))
            return true;

        if (Regex.IsMatch(mfr, @"MikeTheTech|Parsec|Amyuni|SudoMaker", RegexOptions.IgnoreCase))
            return true;

        return false;
    }

    private static List<WinPnpDeviceInfo> EnumerateWindowsPnpClass(string classGuid)
    {
        var results = new List<WinPnpDeviceInfo>();
        if (!OperatingSystem.IsWindows())
            return results;

        try
        {
            const uint filter = 0x00000200u; // CM_GETIDLIST_FILTER_CLASS
            if (WinNative.CM_Get_Device_ID_List_SizeW(out uint charLen, classGuid, filter) != 0 || charLen <= 1)
                return results;

            char[] buf = new char[charLen];
            if (WinNative.CM_Get_Device_ID_ListW(classGuid, buf, charLen, filter) != 0)
                return results;

            int start = 0;
            for (int i = 0; i < buf.Length; i++)
            {
                if (buf[i] != '\0') continue;
                if (i == start) break; // Double-null terminator

                string instId = new(buf, start, i - start);
                start = i + 1;

                uint dn;
                if (WinNative.CM_Locate_DevNodeW(out dn, instId, 0 /* CM_LOCATE_DEVNODE_NORMAL */) != 0)
                    continue;

                bool isStarted = false;
                if (WinNative.CM_Get_DevNode_Status(out uint st, out uint prob, dn, 0) == 0)
                    isStarted = (st & 0x00000008u /* DN_STARTED */) != 0 && prob == 0;

                string friendly = ReadDevNodeStringProperty(dn, WinNative.DEVPKEY_Device_FriendlyName);
                if (string.IsNullOrWhiteSpace(friendly))
                    friendly = ReadDevNodeStringProperty(dn, WinNative.DEVPKEY_Device_DeviceDesc);

                string mfr = ReadDevNodeStringProperty(dn, WinNative.DEVPKEY_Device_Manufacturer);
                string powerState = ReadDevNodePowerState(dn);

                results.Add(new WinPnpDeviceInfo(instId, friendly, mfr, isStarted, powerState));
            }
        }
        catch { }

        return results;
    }

    private static string ReadDevNodeStringProperty(uint dn, WinNative.DEVPROPKEY key)
    {
        uint len = 512;
        byte[] buf = new byte[len];
        if (WinNative.CM_Get_DevNode_PropertyW(dn, ref key, out _, buf, ref len, 0) == 0 && len >= 2)
        {
            return Encoding.Unicode.GetString(buf, 0, (int)len).TrimEnd('\0').Trim();
        }
        return string.Empty;
    }

    private static string ReadDevNodePowerState(uint dn)
    {
        var key = WinNative.DEVPKEY_Device_PowerData;
        uint len = 128;
        byte[] buf = new byte[len];
        if (WinNative.CM_Get_DevNode_PropertyW(dn, ref key, out _, buf, ref len, 0) == 0 && len >= 8)
        {
            int state = (int)BitConverter.ToUInt32(buf, 4);
            return state switch
            {
                1 => "D0",
                2 => "D1",
                3 => "D2",
                4 => "D3",
                _ => string.Empty
            };
        }
        return string.Empty;
    }

    private static (string GpuName, double TotalVramMb) ReadWindowsPrimaryGpuRegistryInfo()
    {
        if (!OperatingSystem.IsWindows())
            return (string.Empty, 0.0);

        string gpuName = string.Empty;
        double totalMb = 0.0;

        const string classKeyPath = @"SYSTEM\ControlSet001\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
        if (WinNative.RegOpenKeyExW(WinNative.HKEY_LOCAL_MACHINE, classKeyPath, 0, WinNative.KEY_READ, out IntPtr hClass) != 0)
            return (gpuName, totalMb);

        try
        {
            var nameBuf = new StringBuilder(64);
            for (uint index = 0; index < 64; index++)
            {
                uint nameLen = (uint)nameBuf.Capacity;
                nameBuf.Clear();
                int rc = WinNative.RegEnumKeyExW(hClass, index, nameBuf, ref nameLen, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (rc != 0) break;

                string sub = nameBuf.ToString();
                if (!sub.StartsWith('0')) continue;

                if (WinNative.RegOpenKeyExW(hClass, sub, 0, WinNative.KEY_READ, out IntPtr hSub) != 0)
                    continue;

                try
                {
                    string desc = ReadRegString(hSub, "DriverDesc");
                    string matchId = ReadRegString(hSub, "MatchingDeviceId");
                    if (string.IsNullOrWhiteSpace(desc)) continue;
                    if (matchId.Contains(@"root\", StringComparison.OrdinalIgnoreCase) ||
                        matchId.Contains("basicdisplay", StringComparison.OrdinalIgnoreCase) ||
                        desc.Contains("Virtual Display", StringComparison.OrdinalIgnoreCase) ||
                        desc.Contains("Basic Display", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    ulong bytes = ReadRegUInt64(hSub, "HardwareInformation.qwMemorySize");
                    if (bytes == 0)
                        bytes = ReadRegUInt64(hSub, "HardwareInformation.MemorySize");

                    double mb = bytes > 0 ? Math.Round(bytes / 1048576.0, 0) : 0.0;
                    if (mb > totalMb || string.IsNullOrEmpty(gpuName))
                    {
                        gpuName = desc.Trim();
                        if (mb > totalMb) totalMb = mb;
                    }
                }
                finally
                {
                    WinNative.RegCloseKey(hSub);
                }
            }
        }
        finally
        {
            WinNative.RegCloseKey(hClass);
        }

        return (gpuName, totalMb);
    }

    private static string ReadRegString(IntPtr hKey, string valueName)
    {
        uint size = 0;
        if (WinNative.RegQueryValueExW(hKey, valueName, IntPtr.Zero, out uint type, null, ref size) != 0 || size == 0)
            return string.Empty;
        if (type is not (1 /* REG_SZ */ or 2 /* REG_EXPAND_SZ */))
            return string.Empty;

        byte[] data = new byte[size];
        if (WinNative.RegQueryValueExW(hKey, valueName, IntPtr.Zero, out _, data, ref size) != 0)
            return string.Empty;

        return Encoding.Unicode.GetString(data, 0, (int)size).TrimEnd('\0').Trim();
    }

    private static ulong ReadRegUInt64(IntPtr hKey, string valueName)
    {
        uint size = 0;
        if (WinNative.RegQueryValueExW(hKey, valueName, IntPtr.Zero, out uint type, null, ref size) != 0 || size == 0 || size > 16)
            return 0;

        byte[] data = new byte[size];
        if (WinNative.RegQueryValueExW(hKey, valueName, IntPtr.Zero, out _, data, ref size) != 0)
            return 0;

        if (size >= 8)
            return BitConverter.ToUInt64(data, 0);
        if (size >= 4)
            return BitConverter.ToUInt32(data, 0);

        return 0;
    }

    private static int? QueryWindowsConsoleDisplayState()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            int lastState = -1;
            WinNative.DeviceNotifyCallbackRoutine cb = (IntPtr _, uint type, IntPtr setting) =>
            {
                if (type == 0x8013u && setting != IntPtr.Zero)
                {
                    var pbs = Marshal.PtrToStructure<WinNative.POWERBROADCAST_SETTING>(setting);
                    if (pbs.DataLength >= 4)
                        Volatile.Write(ref lastState, (int)pbs.Data);
                }
                return 0;
            };

            Guid guid = new("6fe69556-704a-47a0-8f24-c28d936fda47"); // GUID_CONSOLE_DISPLAY_STATE
            var recipient = new WinNative.DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
            {
                Callback = Marshal.GetFunctionPointerForDelegate(cb),
                Context = IntPtr.Zero
            };

            if (WinNative.PowerSettingRegisterNotification(ref guid, 2u /* DEVICE_NOTIFY_CALLBACK */, ref recipient, out IntPtr handle) == 0 &&
                handle != IntPtr.Zero)
            {
                try
                {
                    for (int i = 0; i < 15 && Volatile.Read(ref lastState) < 0; i++)
                        Thread.Sleep(15);
                }
                finally
                {
                    WinNative.PowerSettingUnregisterNotification(handle);
                }
            }

            GC.KeepAlive(cb);
            int val = Volatile.Read(ref lastState);
            return val >= 0 ? val : null;
        }
        catch
        {
            return null;
        }
    }

    private (double UsedDedMb, double UsedShrMb, List<GpuVramProcessDto> TopProcs) SampleWindowsPdhVram()
    {
        if (!OperatingSystem.IsWindows())
            return (0.0, 0.0, []);

        lock (_pdhLock)
        {
            if (_disposed)
                return (0.0, 0.0, []);

            if (!_pdhInitialized)
            {
                _pdhInitialized = true;
                if (WinNative.PdhOpenQuery(null, IntPtr.Zero, out _pdhQuery) == 0 && _pdhQuery != IntPtr.Zero)
                {
                    WinNative.PdhAddEnglishCounter(_pdhQuery, @"\GPU Adapter Memory(*)\Dedicated Usage", IntPtr.Zero, out _pdhDed);
                    WinNative.PdhAddEnglishCounter(_pdhQuery, @"\GPU Adapter Memory(*)\Shared Usage", IntPtr.Zero, out _pdhShr);
                    WinNative.PdhAddEnglishCounter(_pdhQuery, @"\GPU Process Memory(*)\Dedicated Usage", IntPtr.Zero, out _pdhProc);
                }
            }

            if (_pdhQuery == IntPtr.Zero || WinNative.PdhCollectQueryData(_pdhQuery) != 0)
                return (0.0, 0.0, []);

            double dedMb = ReadPdhSumMb(_pdhDed);
            double shrMb = ReadPdhSumMb(_pdhShr);
            var byPid = ReadPdhProcessBytes(_pdhProc);

            var topProcs = new List<GpuVramProcessDto>();
            if (byPid.Count > 0)
            {
                var procMap = BuildWindowsProcessNameMap();
                foreach (var kv in byPid.OrderByDescending(x => x.Value).Take(10))
                {
                    double mb = Math.Round(kv.Value / 1048576.0, 1);
                    if (mb < 0.1) continue;
                    string name = procMap.TryGetValue(kv.Key, out string? n) ? n : $"PID {kv.Key}";
                    topProcs.Add(new GpuVramProcessDto
                    {
                        Pid = kv.Key,
                        Name = name,
                        DedicatedMb = mb
                    });
                }
            }

            return (dedMb, shrMb, topProcs);
        }
    }

    private static double ReadPdhSumMb(IntPtr counter)
    {
        if (counter == IntPtr.Zero) return 0.0;
        uint bs = 0, cnt = 0;
        WinNative.PdhGetFormattedCounterArray(counter, 0x00000400u /* PDH_FMT_LARGE */, ref bs, ref cnt, IntPtr.Zero);
        if (bs == 0 || cnt == 0) return 0.0;

        IntPtr mem = Marshal.AllocHGlobal((int)bs);
        try
        {
            if (WinNative.PdhGetFormattedCounterArray(counter, 0x00000400u, ref bs, ref cnt, mem) != 0)
                return 0.0;

            int sz = Marshal.SizeOf<WinNative.PDH_FMT_COUNTERVALUE_ITEM>();
            long sum = 0;
            for (int i = 0; i < cnt; i++)
            {
                var it = Marshal.PtrToStructure<WinNative.PDH_FMT_COUNTERVALUE_ITEM>(IntPtr.Add(mem, i * sz));
                if (it.FmtValue.CStatus == 0 && it.FmtValue.LargeValue > 0)
                    sum += it.FmtValue.LargeValue;
            }
            return sum / 1048576.0;
        }
        finally
        {
            Marshal.FreeHGlobal(mem);
        }
    }

    private static Dictionary<int, long> ReadPdhProcessBytes(IntPtr counter)
    {
        var byPid = new Dictionary<int, long>();
        if (counter == IntPtr.Zero) return byPid;

        uint bs = 0, cnt = 0;
        WinNative.PdhGetFormattedCounterArray(counter, 0x00000400u, ref bs, ref cnt, IntPtr.Zero);
        if (bs == 0 || cnt == 0) return byPid;

        IntPtr mem = Marshal.AllocHGlobal((int)bs);
        try
        {
            if (WinNative.PdhGetFormattedCounterArray(counter, 0x00000400u, ref bs, ref cnt, mem) != 0)
                return byPid;

            int sz = Marshal.SizeOf<WinNative.PDH_FMT_COUNTERVALUE_ITEM>();
            for (int i = 0; i < cnt; i++)
            {
                var it = Marshal.PtrToStructure<WinNative.PDH_FMT_COUNTERVALUE_ITEM>(IntPtr.Add(mem, i * sz));
                if (it.FmtValue.CStatus != 0 || it.FmtValue.LargeValue <= 0 || it.szName == IntPtr.Zero)
                    continue;

                string? name = Marshal.PtrToStringUni(it.szName);
                if (string.IsNullOrEmpty(name)) continue;

                int idx = name.IndexOf("pid_", StringComparison.OrdinalIgnoreCase);
                if (idx < 0) continue;
                int start = idx + 4;
                int end = start;
                while (end < name.Length && name[end] is >= '0' and <= '9') end++;
                if (end <= start) continue;

                if (int.TryParse(name.AsSpan(start, end - start), out int pid))
                {
                    byPid[pid] = byPid.TryGetValue(pid, out long cur)
                        ? cur + it.FmtValue.LargeValue
                        : it.FmtValue.LargeValue;
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(mem);
        }

        return byPid;
    }

    private static Dictionary<int, string> BuildWindowsProcessNameMap()
    {
        var map = new Dictionary<int, string>();
        foreach (var proc in Process.GetProcesses())
        {
            try { map[proc.Id] = proc.ProcessName; }
            catch { }
            finally { proc.Dispose(); }
        }
        return map;
    }

    private static bool IsWindowsProcessRunning(string name)
    {
        var procs = Process.GetProcessesByName(name);
        bool running = procs.Length > 0;
        foreach (var p in procs) p.Dispose();
        return running;
    }

    private static void KillProcessesByName(string name)
    {
        foreach (var p in Process.GetProcessesByName(name))
        {
            try { p.Kill(); } catch { }
            finally { p.Dispose(); }
        }
    }

    // =========================================================================
    // Small Utilities
    // =========================================================================

    private static string ReadSysfsText(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path).Trim() : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string ResolveRealDirName(string path)
    {
        try
        {
            var info = new DirectoryInfo(path);
            string resolved = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? info.FullName;
            return Path.GetFileName(resolved.TrimEnd('/', '\\'));
        }
        catch
        {
            return Path.GetFileName(path.TrimEnd('/', '\\'));
        }
    }

    private static long ParseSizeBytes(string val)
    {
        Match m = FdInfoSizeRegex().Match(val);
        if (!m.Success) return 0;
        if (!double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double num))
            return 0;

        string unit = (m.Groups[2].Value ?? "B").ToLowerInvariant();
        return unit switch
        {
            "kib" or "kb" => (long)(num * 1024.0),
            "mib" or "mb" => (long)(num * 1048576.0),
            "gib" or "gb" => (long)(num * 1073741824.0),
            _ => (long)num
        };
    }

    private static bool TryParseHexUInt64(string raw, out ulong val)
    {
        string s = raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? raw[2..] : raw;
        return ulong.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out val);
    }

    private static string FormatVram(double mb)
        => mb >= 1024.0 ? $"{mb / 1024.0:F2} GB" : $"{Math.Round(mb, 1):0.#} MB";

    public void Dispose()
    {
        lock (_pdhLock)
        {
            if (_disposed) return;
            _disposed = true;
            if (_pdhQuery != IntPtr.Zero)
            {
                try { WinNative.PdhCloseQuery(_pdhQuery); } catch { }
                _pdhQuery = IntPtr.Zero;
                _pdhDed = IntPtr.Zero;
                _pdhShr = IntPtr.Zero;
                _pdhProc = IntPtr.Zero;
            }
        }
    }

    private static class WinNative
    {
        internal static readonly IntPtr HKEY_LOCAL_MACHINE = new(unchecked((int)0x80000002));
        internal const uint KEY_READ = 0x20019u;

        [StructLayout(LayoutKind.Sequential)]
        internal struct DEVPROPKEY
        {
            public Guid fmtid;
            public uint pid;
        }

        internal static readonly DEVPROPKEY DEVPKEY_Device_DeviceDesc = new()
        {
            fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
            pid = 2
        };

        internal static readonly DEVPROPKEY DEVPKEY_Device_Manufacturer = new()
        {
            fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
            pid = 13
        };

        internal static readonly DEVPROPKEY DEVPKEY_Device_FriendlyName = new()
        {
            fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
            pid = 14
        };

        internal static readonly DEVPROPKEY DEVPKEY_Device_PowerData = new()
        {
            fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
            pid = 32
        };

        [StructLayout(LayoutKind.Sequential)]
        internal struct PDH_FMT_COUNTERVALUE { public uint CStatus; public long LargeValue; }

        [StructLayout(LayoutKind.Sequential)]
        internal struct PDH_FMT_COUNTERVALUE_ITEM { public IntPtr szName; public PDH_FMT_COUNTERVALUE FmtValue; }

        [StructLayout(LayoutKind.Sequential)]
        internal struct DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
        {
            public IntPtr Callback;
            public IntPtr Context;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct POWERBROADCAST_SETTING
        {
            public Guid PowerSetting;
            public uint DataLength;
            public uint Data;
        }

        internal delegate uint DeviceNotifyCallbackRoutine(IntPtr ctx, uint type, IntPtr setting);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        internal static extern uint CM_Get_Device_ID_List_SizeW(out uint pulLen, string pszFilter, uint ulFlags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        internal static extern uint CM_Get_Device_ID_ListW(string pszFilter, [Out] char[] buffer, uint bufferLen, uint ulFlags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        internal static extern uint CM_Locate_DevNodeW(out uint dn, string devId, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        internal static extern uint CM_Get_DevNode_PropertyW(uint dn, ref DEVPROPKEY key, out uint propType, [Out] byte[] buf, ref uint bufLen, uint flags);

        [DllImport("cfgmgr32.dll")]
        internal static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint dn, uint flags);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        internal static extern uint PdhOpenQuery(string? ds, IntPtr ud, out IntPtr q);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        internal static extern uint PdhAddEnglishCounter(IntPtr q, string path, IntPtr ud, out IntPtr c);

        [DllImport("pdh.dll")]
        internal static extern uint PdhCollectQueryData(IntPtr q);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        internal static extern uint PdhGetFormattedCounterArray(IntPtr c, uint fmt, ref uint bufSize, ref uint count, IntPtr buf);

        [DllImport("pdh.dll")]
        internal static extern uint PdhCloseQuery(IntPtr q);

        [DllImport("powrprof.dll")]
        internal static extern uint PowerSettingRegisterNotification(
            ref Guid settingGuid,
            uint flags,
            ref DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS recipient,
            out IntPtr handle);

        [DllImport("powrprof.dll")]
        internal static extern uint PowerSettingUnregisterNotification(IntPtr handle);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        internal static extern int RegOpenKeyExW(IntPtr hKey, string subKey, uint options, uint samDesired, out IntPtr hkResult);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        internal static extern int RegEnumKeyExW(IntPtr hKey, uint index, StringBuilder name, ref uint nameLen, IntPtr reserved, IntPtr classBuf, IntPtr classLen, IntPtr lastWrite);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        internal static extern int RegQueryValueExW(IntPtr hKey, string valueName, IntPtr reserved, out uint type, [Out] byte[]? data, ref uint size);

        [DllImport("advapi32.dll")]
        internal static extern int RegCloseKey(IntPtr hKey);
    }
}
