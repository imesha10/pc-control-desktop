using System.Text.RegularExpressions;
using PcControl.Protocol;

namespace PcControlAgent.Services;

/// <summary>
/// Cross-platform UEFI firmware boot order inspection and persistent ("sticky") dual-boot switching.
/// <list type="bullet">
///   <item>Linux: <c>efibootmgr -v</c>, <c>efibootmgr -N</c>, <c>efibootmgr -o</c>, optional <c>grub-set-default 0</c>, strict read-back verification before <c>systemctl reboot -i</c>.</item>
///   <item>Windows: <c>bcdedit.exe /enum firmware</c>, <c>bcdedit /deletevalue {fwbootmgr} bootsequence</c>, <c>bcdedit /set {fwbootmgr} displayorder &lt;id&gt; /addfirst</c>, strict read-back verification before <c>shutdown.exe /r /t 2</c>.</item>
/// </list>
/// </summary>
public sealed partial class BootManagerService
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(30);

    private readonly PowerAndKeepAwakeService _powerService;
    private readonly SemaphoreSlim _bootOpGate = new(1, 1);
    private readonly object _cacheLock = new();

    private BootStateInfo? _cachedState;
    private DateTimeOffset _cachedAtUtc = DateTimeOffset.MinValue;

    [GeneratedRegex(@"^[0-9A-Fa-f]{4}$")]
    private static partial Regex SafeEfiHexIdRegex();

    [GeneratedRegex(@"^\{[A-Za-z0-9\-]{1,64}\}$")]
    private static partial Regex SafeBcdIdRegex();

    public BootManagerService(PowerAndKeepAwakeService powerService)
    {
        _powerService = powerService ?? throw new ArgumentNullException(nameof(powerService));
    }

    /// <summary>
    /// Fast non-blocking getter used by <c>LanDiscoveryService</c> beacons.
    /// </summary>
    public BootStateInfo? GetCachedBootState()
    {
        lock (_cacheLock)
            return _cachedState;
    }

    public async Task<BootStateInfo> GetBootStateAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        if (!forceRefresh)
        {
            lock (_cacheLock)
            {
                if (_cachedState is not null && (DateTimeOffset.UtcNow - _cachedAtUtc) < CacheLifetime)
                    return _cachedState;
            }
        }

        BootStateInfo fresh = OperatingSystem.IsLinux()
            ? await QueryLinuxBootStateAsync(ct)
            : (OperatingSystem.IsWindows()
                ? await QueryWindowsBootStateAsync(ct)
                : new BootStateInfo { IsUefi = false, CurrentOs = AgentConfig.CurrentOsKind });

        lock (_cacheLock)
        {
            _cachedState = fresh;
            _cachedAtUtc = DateTimeOffset.UtcNow;
        }

        return fresh;
    }

    public async Task<BootSwitchResponse> SwitchBootOsAsync(BootSwitchRequest request, CancellationToken ct = default)
    {
        if (request is null)
        {
            return new BootSwitchResponse
            {
                Success = false,
                Message = "Missing boot switch request payload."
            };
        }

        await _bootOpGate.WaitAsync(ct);
        try
        {
            return OperatingSystem.IsLinux()
                ? await SwitchLinuxBootOsAsync(request, ct)
                : (OperatingSystem.IsWindows()
                    ? await SwitchWindowsBootOsAsync(request, ct)
                    : new BootSwitchResponse
                    {
                        Success = false,
                        Message = "UEFI boot switching is only supported on Windows and Linux."
                    });
        }
        finally
        {
            _bootOpGate.Release();
        }
    }

    // =========================================================================
    // Linux: efibootmgr + GRUB savedefault reset + verification
    // =========================================================================

    private async Task<BootStateInfo> QueryLinuxBootStateAsync(CancellationToken ct)
    {
        if (!Directory.Exists("/sys/firmware/efi"))
        {
            return new BootStateInfo
            {
                IsUefi = false,
                CurrentOs = ProtocolConstants.OsLinux,
                CanModifyBootOrder = false,
                SetupHint = "Host is booted in Legacy BIOS mode (/sys/firmware/efi not present)."
            };
        }

        string? efibootmgr = ResolveLinuxEfiBootMgr();
        if (string.IsNullOrWhiteSpace(efibootmgr))
        {
            return new BootStateInfo
            {
                IsUefi = true,
                CurrentOs = ProtocolConstants.OsLinux,
                CanModifyBootOrder = false,
                SetupHint = "Install efibootmgr (e.g. 'sudo apt install efibootmgr') to manage UEFI boot order."
            };
        }

        var (ok, stdOut, stdErr) = await PowerAndKeepAwakeService.RunCommandAsync(efibootmgr, ["-v"], 8, ct);
        if (!ok && string.IsNullOrWhiteSpace(stdOut))
        {
            return new BootStateInfo
            {
                IsUefi = true,
                CurrentOs = ProtocolConstants.OsLinux,
                CanModifyBootOrder = false,
                SetupHint = string.IsNullOrWhiteSpace(stdErr)
                    ? "efibootmgr -v failed to read UEFI variables."
                    : stdErr
            };
        }

        var parsed = BootOrderParser.ParseEfiBootMgr(stdOut, ProtocolConstants.OsLinux);
        bool elevated = AgentConfig.IsElevated();
        bool canModify = parsed.IsUefi && elevated;
        if (parsed.IsUefi && !elevated)
        {
            var (sudoOk, _, _) = await PowerAndKeepAwakeService.RunCommandAsync("sudo", ["-n", efibootmgr, "--version"], 3, ct);
            canModify = sudoOk;
        }

        parsed.CanModifyBootOrder = canModify;
        if (parsed.IsUefi && !canModify)
        {
            parsed.SetupHint = "Run pccontrol-agent as root (systemd service) to modify UEFI BootOrder.";
        }

        return parsed;
    }

    private async Task<BootSwitchResponse> SwitchLinuxBootOsAsync(BootSwitchRequest request, CancellationToken ct)
    {
        string? efibootmgr = ResolveLinuxEfiBootMgr();
        if (string.IsNullOrWhiteSpace(efibootmgr))
        {
            return new BootSwitchResponse
            {
                Success = false,
                Message = "efibootmgr is not installed on this Linux host."
            };
        }

        var current = await GetBootStateAsync(forceRefresh: true, ct);
        if (!current.IsUefi)
        {
            return new BootSwitchResponse
            {
                Success = false,
                Message = string.IsNullOrWhiteSpace(current.SetupHint)
                    ? "UEFI firmware variables are not available on this Linux host."
                    : current.SetupHint,
                BootState = current
            };
        }

        var target = BootOrderParser.ResolveTargetEntry(current, request.TargetOs, request.TargetId);
        if (target is null)
        {
            string avail = string.Join(", ", current.Entries.Select(e => $"{e.Id}:{e.Label} ({e.OsKind})"));
            return new BootSwitchResponse
            {
                Success = false,
                Message = $"No matching UEFI boot entry found for target '{request.TargetId}' / '{request.TargetOs}'. Available: {avail}",
                BootState = current
            };
        }

        if (!SafeEfiHexIdRegex().IsMatch(target.Id))
        {
            return new BootSwitchResponse
            {
                Success = false,
                Message = $"Refusing unsafe UEFI boot entry ID '{target.Id}'.",
                BootState = current
            };
        }

        if (request.Sticky)
        {
            // 1. Clear any stale one-shot BootNext (ignore exit code if BootNext is not currently set)
            await RunLinuxEfiCommandAsync(efibootmgr, ["-N"], 8, ct);

            // 2. Write persistent BootOrder with target first
            string newOrder = BootOrderParser.BuildNewEfiBootOrder(current.BootOrder, target.Id);
            var (orderOk, _, orderErr) = await RunLinuxEfiCommandAsync(efibootmgr, ["-o", newOrder], 10, ct);
            if (!orderOk)
            {
                return new BootSwitchResponse
                {
                    Success = false,
                    Message = string.IsNullOrWhiteSpace(orderErr)
                        ? $"efibootmgr -o {newOrder} failed."
                        : $"Failed to update UEFI BootOrder: {orderErr}",
                    BootState = current
                };
            }

            // 3. Reset GRUB saved default to 0 (if grub-set-default is installed) so GRUB never bounces back
            string? grubSetDefault = PowerAndKeepAwakeService.FindExecutableOnLinux(
                "grub-set-default",
                "/usr/sbin/grub-set-default",
                "/sbin/grub-set-default",
                "/usr/bin/grub-set-default");
            if (!string.IsNullOrWhiteSpace(grubSetDefault))
            {
                await RunLinuxEfiCommandAsync(grubSetDefault, ["0"], 6, ct);
            }

            // 4. Re-read efibootmgr -v to VERIFY target is now #1 in BootOrder BEFORE rebooting!
            var verified = await GetBootStateAsync(forceRefresh: true, ct);
            bool isFirstInOrder = verified.BootOrder.Count > 0 &&
                                  verified.BootOrder[0].Equals(target.Id, StringComparison.OrdinalIgnoreCase);
            bool isSticky = verified.StickyDefaultId.Equals(target.Id, StringComparison.OrdinalIgnoreCase);

            if (!isFirstInOrder && !isSticky)
            {
                return new BootSwitchResponse
                {
                    Success = false,
                    Message = $"UEFI BootOrder verification failed: expected '{target.Id}' first, got '{verified.StickyDefaultId}' (BootOrder: {string.Join(',', verified.BootOrder)}). Reboot aborted for safety.",
                    BootState = verified
                };
            }

            if (request.Reboot)
            {
                await _powerService.ReleaseKeepAwakeAsync(ct);
                PowerAndKeepAwakeService.ScheduleDetachedLinuxSystemctl("reboot");
                return new BootSwitchResponse
                {
                    Success = true,
                    Message = $"Sticky default OS set to {target.Label} (Boot{target.Id}) and verified. Rebooting now…",
                    BootState = verified
                };
            }

            return new BootSwitchResponse
            {
                Success = true,
                Message = $"Sticky default OS set to {target.Label} (Boot{target.Id}) and verified.",
                BootState = verified
            };
        }
        else
        {
            // One-shot BootNext
            var (nextOk, _, nextErr) = await RunLinuxEfiCommandAsync(efibootmgr, ["-n", target.Id], 10, ct);
            if (!nextOk)
            {
                return new BootSwitchResponse
                {
                    Success = false,
                    Message = string.IsNullOrWhiteSpace(nextErr)
                        ? $"efibootmgr -n {target.Id} failed."
                        : $"Failed to set UEFI BootNext: {nextErr}",
                    BootState = current
                };
            }

            var verified = await GetBootStateAsync(forceRefresh: true, ct);
            if (!verified.BootNextId.Equals(target.Id, StringComparison.OrdinalIgnoreCase))
            {
                return new BootSwitchResponse
                {
                    Success = false,
                    Message = $"UEFI BootNext verification failed: expected '{target.Id}', got '{verified.BootNextId}'. Reboot aborted.",
                    BootState = verified
                };
            }

            if (request.Reboot)
            {
                await _powerService.ReleaseKeepAwakeAsync(ct);
                PowerAndKeepAwakeService.ScheduleDetachedLinuxSystemctl("reboot");
                return new BootSwitchResponse
                {
                    Success = true,
                    Message = $"One-shot BootNext set to {target.Label} (Boot{target.Id}). Rebooting now…",
                    BootState = verified
                };
            }

            return new BootSwitchResponse
            {
                Success = true,
                Message = $"One-shot BootNext set to {target.Label} (Boot{target.Id}).",
                BootState = verified
            };
        }
    }

    private static string? ResolveLinuxEfiBootMgr()
        => PowerAndKeepAwakeService.FindExecutableOnLinux(
            "efibootmgr",
            "/usr/bin/efibootmgr",
            "/usr/sbin/efibootmgr",
            "/sbin/efibootmgr",
            "/bin/efibootmgr");

    private static Task<(bool Ok, string StdOut, string StdErr)> RunLinuxEfiCommandAsync(
        string binaryPath,
        IEnumerable<string> args,
        int timeoutSeconds,
        CancellationToken ct)
    {
        if (AgentConfig.IsElevated())
            return PowerAndKeepAwakeService.RunCommandAsync(binaryPath, args, timeoutSeconds, ct);

        var sudoArgs = new List<string> { "-n", binaryPath };
        sudoArgs.AddRange(args);
        return PowerAndKeepAwakeService.RunCommandAsync("sudo", sudoArgs, timeoutSeconds, ct);
    }

    // =========================================================================
    // Windows: bcdedit /enum firmware + /set {fwbootmgr} displayorder + verification
    // =========================================================================

    private async Task<BootStateInfo> QueryWindowsBootStateAsync(CancellationToken ct)
    {
        string bcdedit = PowerAndKeepAwakeService.ResolveWindowsSystemExe("bcdedit.exe");
        var (ok, stdOut, stdErr) = await PowerAndKeepAwakeService.RunCommandAsync(bcdedit, ["/enum", "firmware"], 10, ct);
        return ParseWindowsBcdEditQueryResult(ok, stdOut, stdErr, AgentConfig.IsElevated());
    }

    internal static BootStateInfo ParseWindowsBcdEditQueryResult(bool ok, string? stdOut, string? stdErr, bool isElevated)
    {
        const string AdminInstallHint =
            "PcControlAgent is running without Administrator privileges — run 'PcControlAgent.exe install' in an Administrator terminal to install it as a LocalSystem Windows Service.";

        string outText = (stdOut ?? string.Empty).Trim();
        string errText = (stdErr ?? string.Empty).Trim();

        if (!ok)
        {
            string combined = CombineProcessOutput(errText, outText);
            bool accessDenied = !isElevated || IsBcdAccessDeniedText(combined);
            return new BootStateInfo
            {
                IsUefi = false,
                CurrentOs = ProtocolConstants.OsWindows,
                CanModifyBootOrder = false,
                SetupHint = accessDenied
                    ? AdminInstallHint
                    : (string.IsNullOrWhiteSpace(combined) ? "bcdedit /enum firmware failed." : combined)
            };
        }

        var parsed = BootOrderParser.ParseBcdEditFirmware(outText, ProtocolConstants.OsWindows);
        parsed.CanModifyBootOrder = parsed.IsUefi && isElevated;
        if (parsed.IsUefi && !parsed.CanModifyBootOrder)
        {
            parsed.SetupHint = AdminInstallHint;
        }
        else if (!parsed.IsUefi)
        {
            string combined = CombineProcessOutput(errText, outText);
            parsed.SetupHint = (!isElevated || IsBcdAccessDeniedText(combined))
                ? AdminInstallHint
                : "No UEFI firmware boot manager ({fwbootmgr}) entries were reported by bcdedit.";
        }

        return parsed;
    }

    private static bool IsBcdAccessDeniedText(string text)
        => !string.IsNullOrWhiteSpace(text) &&
           (text.Contains("access is denied", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("could not be opened", StringComparison.OrdinalIgnoreCase));

    private static string CombineProcessOutput(string? stdErr, string? stdOut)
    {
        string err = (stdErr ?? string.Empty).Trim();
        string output = (stdOut ?? string.Empty).Trim();

        string raw = string.IsNullOrEmpty(err)
            ? output
            : (string.IsNullOrEmpty(output) || err.Equals(output, StringComparison.OrdinalIgnoreCase)
                ? err
                : $"{err} {output}");

        if (string.IsNullOrEmpty(raw))
            return string.Empty;

        string singleLine = string.Join(" ", raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return singleLine.Length > 300 ? singleLine[..297].TrimEnd() + "…" : singleLine;
    }

    private async Task<BootSwitchResponse> SwitchWindowsBootOsAsync(BootSwitchRequest request, CancellationToken ct)
    {
        string bcdedit = PowerAndKeepAwakeService.ResolveWindowsSystemExe("bcdedit.exe");
        var current = await GetBootStateAsync(forceRefresh: true, ct);

        if (!current.IsUefi)
        {
            return new BootSwitchResponse
            {
                Success = false,
                Message = string.IsNullOrWhiteSpace(current.SetupHint)
                    ? "UEFI firmware boot manager is not available on this Windows host."
                    : current.SetupHint,
                BootState = current
            };
        }

        var target = BootOrderParser.ResolveTargetEntry(current, request.TargetOs, request.TargetId);
        if (target is null)
        {
            string avail = string.Join(", ", current.Entries.Select(e => $"{e.Id}:{e.Label} ({e.OsKind})"));
            return new BootSwitchResponse
            {
                Success = false,
                Message = $"No matching UEFI firmware entry found for '{request.TargetId}' / '{request.TargetOs}'. Available: {avail}",
                BootState = current
            };
        }

        if (!SafeBcdIdRegex().IsMatch(target.Id))
        {
            return new BootSwitchResponse
            {
                Success = false,
                Message = $"Refusing unsafe BCD firmware identifier '{target.Id}'.",
                BootState = current
            };
        }

        if (request.Sticky)
        {
            // 1. Delete any stale one-shot bootsequence (ignore if not currently set)
            await PowerAndKeepAwakeService.RunCommandAsync(bcdedit, ["/deletevalue", "{fwbootmgr}", "bootsequence"], 8, ct);

            // 2. Promote target to #1 in persistent firmware displayorder
            var (setOk, setOut, setErr) = await PowerAndKeepAwakeService.RunCommandAsync(
                bcdedit,
                ["/set", "{fwbootmgr}", "displayorder", target.Id, "/addfirst"],
                10,
                ct);
            if (!setOk)
            {
                string detail = CombineProcessOutput(setErr, setOut);
                string message = (!AgentConfig.IsElevated() || IsBcdAccessDeniedText(detail))
                    ? "PcControlAgent is running without Administrator privileges — run 'PcControlAgent.exe install' in an Administrator terminal to install it as a LocalSystem Windows Service."
                    : (string.IsNullOrWhiteSpace(detail)
                        ? $"bcdedit failed to set displayorder to {target.Id}."
                        : $"Failed to update UEFI displayorder: {detail}");
                return new BootSwitchResponse
                {
                    Success = false,
                    Message = message,
                    BootState = current
                };
            }

            // 3. VERIFY directly via bcdedit /enum {fwbootmgr} AND refresh full firmware cache BEFORE rebooting!
            var (verOk, fwRaw, _) = await PowerAndKeepAwakeService.RunCommandAsync(bcdedit, ["/enum", "{fwbootmgr}"], 8, ct);
            var fwCheck = verOk ? BootOrderParser.ParseBcdEditFirmware(fwRaw, ProtocolConstants.OsWindows) : null;
            var verified = await GetBootStateAsync(forceRefresh: true, ct);

            bool firstMatches = (fwCheck is not null && fwCheck.StickyDefaultId.Equals(target.Id, StringComparison.OrdinalIgnoreCase)) ||
                                verified.StickyDefaultId.Equals(target.Id, StringComparison.OrdinalIgnoreCase);

            if (!firstMatches)
            {
                return new BootSwitchResponse
                {
                    Success = false,
                    Message = $"UEFI displayorder verification failed: expected '{target.Id}' first, got '{verified.StickyDefaultId}'. Reboot aborted for safety.",
                    BootState = verified
                };
            }

            if (request.Reboot)
            {
                await _powerService.ReleaseKeepAwakeAsync(ct);
                var (rebOk, rebOut, rebErr) = await PowerAndKeepAwakeService.RunCommandAsync(
                    PowerAndKeepAwakeService.ResolveWindowsSystemExe("shutdown.exe"),
                    ["/r", "/t", "2"],
                    8,
                    ct);
                if (!rebOk)
                {
                    string rebDetail = CombineProcessOutput(rebErr, rebOut);
                    return new BootSwitchResponse
                    {
                        Success = false,
                        Message = $"Sticky default OS set to {target.Label}, but reboot command failed: {(string.IsNullOrWhiteSpace(rebDetail) ? "shutdown /r failed." : rebDetail)}",
                        BootState = verified
                    };
                }

                return new BootSwitchResponse
                {
                    Success = true,
                    Message = $"Sticky default OS set to {target.Label} and verified. Rebooting now…",
                    BootState = verified
                };
            }

            return new BootSwitchResponse
            {
                Success = true,
                Message = $"Sticky default OS set to {target.Label} and verified.",
                BootState = verified
            };
        }
        else
        {
            // One-shot bootsequence
            var (seqOk, seqOut, seqErr) = await PowerAndKeepAwakeService.RunCommandAsync(
                bcdedit,
                ["/set", "{fwbootmgr}", "bootsequence", target.Id],
                10,
                ct);
            if (!seqOk)
            {
                string detail = CombineProcessOutput(seqErr, seqOut);
                string message = (!AgentConfig.IsElevated() || IsBcdAccessDeniedText(detail))
                    ? "PcControlAgent is running without Administrator privileges — run 'PcControlAgent.exe install' in an Administrator terminal to install it as a LocalSystem Windows Service."
                    : (string.IsNullOrWhiteSpace(detail)
                        ? $"bcdedit failed to set bootsequence to {target.Id}."
                        : $"Failed to set UEFI bootsequence: {detail}");
                return new BootSwitchResponse
                {
                    Success = false,
                    Message = message,
                    BootState = current
                };
            }

            var verified = await GetBootStateAsync(forceRefresh: true, ct);
            if (!verified.BootNextId.Equals(target.Id, StringComparison.OrdinalIgnoreCase))
            {
                return new BootSwitchResponse
                {
                    Success = false,
                    Message = $"UEFI bootsequence verification failed: expected '{target.Id}', got '{verified.BootNextId}'. Reboot aborted.",
                    BootState = verified
                };
            }

            if (request.Reboot)
            {
                await _powerService.ReleaseKeepAwakeAsync(ct);
                var (rebOk, rebOut, rebErr) = await PowerAndKeepAwakeService.RunCommandAsync(
                    PowerAndKeepAwakeService.ResolveWindowsSystemExe("shutdown.exe"),
                    ["/r", "/t", "2"],
                    8,
                    ct);
                if (!rebOk)
                {
                    string rebDetail = CombineProcessOutput(rebErr, rebOut);
                    return new BootSwitchResponse
                    {
                        Success = false,
                        Message = $"One-shot bootsequence set to {target.Label}, but reboot command failed: {(string.IsNullOrWhiteSpace(rebDetail) ? "shutdown /r failed." : rebDetail)}",
                        BootState = verified
                    };
                }

                return new BootSwitchResponse
                {
                    Success = true,
                    Message = $"One-shot next boot set to {target.Label}. Rebooting now…",
                    BootState = verified
                };
            }

            return new BootSwitchResponse
            {
                Success = true,
                Message = $"One-shot next boot set to {target.Label}.",
                BootState = verified
            };
        }
    }
}
