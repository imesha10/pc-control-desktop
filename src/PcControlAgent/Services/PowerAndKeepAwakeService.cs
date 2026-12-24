using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using PcControl.Protocol;

namespace PcControlAgent.Services;

/// <summary>
/// Native cross-platform power management, renewable in-process Keep-Awake leases
/// (Windows <c>PowerRequestSystemRequired</c> without waking GPU/displays; Linux
/// <c>systemd-inhibit --what=sleep:idle --mode=block</c>), and sleep policy queries.
/// </summary>
public sealed partial class PowerAndKeepAwakeService : IDisposable
{
    private const string SubSleepGuid = "238c9fa8-0aad-41ed-83f4-97be242c8f20";
    private const string UnattendSleepGuid = "7bc4a2f9-d8fc-4469-b07b-33eb785aaca0";
    private const string StandbyIdleGuid = "29f6c1db-86da-48c5-9fdb-f2b67b1f44da";

    private readonly AgentConfig _config;
    private readonly object _leaseGate = new();

    private Timer? _expiryTimer;
    private DateTimeOffset? _leaseExpiresAtUtc;
    private bool _leaseActive;
    private bool _disposed;

    // Windows PowerRequest handle (SystemRequired ONLY — never DisplayRequired, preserves GPU D3 sleep)
    private IntPtr _winPowerRequest = IntPtr.Zero;
    private CancellationTokenSource? _winFallbackThreadCts;

    // Linux systemd-inhibit child process (stdin pipe kept open until release/expiry)
    private Process? _linuxInhibitProc;

    [GeneratedRegex(@"Current AC Power Setting Index:\s*0x([0-9a-fA-F]+)", RegexOptions.IgnoreCase)]
    private static partial Regex PowerCfgAcIndexRegex();

    [GeneratedRegex(@"Wake-on:\s*[^\s]*g", RegexOptions.IgnoreCase)]
    private static partial Regex EthtoolWolRegex();

    [GeneratedRegex(@"^(\d+)\s*([smh])?$", RegexOptions.IgnoreCase)]
    private static partial Regex LogindIdleSecRegex();

    [GeneratedRegex(@"^menuentry\s+['""]([^'""]+)['""]", RegexOptions.IgnoreCase)]
    private static partial Regex GrubMenuEntryRegex();

    public PowerAndKeepAwakeService(AgentConfig config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    // =========================================================================
    // 1. Renewable In-Process Keep-Awake Lease
    // =========================================================================

    public Task<KeepAwakeLeaseResponseDto> AcquireOrRenewKeepAwakeAsync(
        KeepAwakeLeaseRequestDto? request,
        CancellationToken ct = default)
    {
        if (_disposed)
        {
            return Task.FromResult(new KeepAwakeLeaseResponseDto
            {
                Success = false,
                Active = false,
                Message = "Agent is shutting down."
            });
        }

        int ttl = Math.Clamp(
            request?.TtlSeconds > 0 ? request.TtlSeconds : ProtocolConstants.DefaultKeepAwakeLeaseSeconds,
            30,
            600);
        string reason = SanitizeReason(request?.Reason);
        DateTimeOffset expiresAt = DateTimeOffset.UtcNow.AddSeconds(ttl);

        lock (_leaseGate)
        {
            if (_disposed)
            {
                return Task.FromResult(new KeepAwakeLeaseResponseDto
                {
                    Success = false,
                    Active = false,
                    Message = "Agent is shutting down."
                });
            }

            if (OperatingSystem.IsWindows())
            {
                if (!EnsureWindowsPowerRequestLocked(reason, out string winErr))
                {
                    return Task.FromResult(new KeepAwakeLeaseResponseDto
                    {
                        Success = false,
                        Active = false,
                        Message = string.IsNullOrWhiteSpace(winErr) ? "Failed to acquire Windows SYSTEM power request." : winErr
                    });
                }
            }
            else if (OperatingSystem.IsLinux())
            {
                if (!EnsureLinuxInhibitLocked(reason, out string linuxErr))
                {
                    return Task.FromResult(new KeepAwakeLeaseResponseDto
                    {
                        Success = false,
                        Active = false,
                        Message = string.IsNullOrWhiteSpace(linuxErr) ? "Failed to acquire systemd-inhibit sleep lock." : linuxErr
                    });
                }
            }

            _leaseActive = true;
            _leaseExpiresAtUtc = expiresAt;
            ResetExpiryTimerLocked(ttl);

            return Task.FromResult(new KeepAwakeLeaseResponseDto
            {
                Success = true,
                Active = true,
                ExpiresAtUtc = expiresAt,
                TtlSeconds = ttl,
                Message = OperatingSystem.IsLinux()
                    ? "Holding systemd-inhibit sleep lock (no display/GPU wake)."
                    : "Holding SYSTEM power request (no display/GPU wake)."
            });
        }
    }

    public Task<KeepAwakeLeaseResponseDto> ReleaseKeepAwakeAsync(CancellationToken ct = default)
    {
        ReleaseKeepAwakeInternal();
        return Task.FromResult(new KeepAwakeLeaseResponseDto
        {
            Success = true,
            Active = false,
            ExpiresAtUtc = null,
            TtlSeconds = 0,
            Message = "Keep-Awake lease released."
        });
    }

    internal void ReleaseKeepAwakeInternal()
    {
        lock (_leaseGate)
        {
            ReleaseKeepAwakeLocked();
        }

        // Also clean up any legacy SSH-mode keepawake holder files if present
        CleanupLegacyKeepAwakeArtifacts();
    }

    private void ResetExpiryTimerLocked(int ttlSeconds)
    {
        if (_expiryTimer is null)
        {
            _expiryTimer = new Timer(_ =>
            {
                lock (_leaseGate)
                {
                    if (_leaseActive && _leaseExpiresAtUtc.HasValue && DateTimeOffset.UtcNow >= _leaseExpiresAtUtc.Value)
                    {
                        ReleaseKeepAwakeLocked();
                    }
                }
            }, null, TimeSpan.FromSeconds(ttlSeconds), Timeout.InfiniteTimeSpan);
        }
        else
        {
            _expiryTimer.Change(TimeSpan.FromSeconds(ttlSeconds), Timeout.InfiniteTimeSpan);
        }
    }

    private bool EnsureWindowsPowerRequestLocked(string reason, out string error)
    {
        error = string.Empty;
        if (!OperatingSystem.IsWindows())
            return false;

        if (_winPowerRequest != IntPtr.Zero || (_winFallbackThreadCts is not null && !_winFallbackThreadCts.IsCancellationRequested))
            return true;

        try
        {
            var rc = new WinPower.REASON_CONTEXT
            {
                Version = 0,
                Flags = 1, // POWER_REQUEST_CONTEXT_SIMPLE_STRING
                SimpleReasonString = reason
            };

            IntPtr handle = WinPower.PowerCreateRequest(ref rc);
            if (handle != IntPtr.Zero && handle != new IntPtr(-1))
            {
                // PowerRequestSystemRequired = 1 (NEVER 0 / DisplayRequired so monitors stay off & GPU stays in D3!)
                if (WinPower.PowerSetRequest(handle, 1))
                {
                    _winPowerRequest = handle;
                    return true;
                }

                WinPower.CloseHandle(handle);
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        // Fallback: dedicated background thread holding ES_CONTINUOUS | ES_SYSTEM_REQUIRED
        try
        {
            var cts = new CancellationTokenSource();
            var ready = new ManualResetEventSlim(false);
            var thread = new Thread(() =>
            {
                WinPower.SetThreadExecutionState(0x80000001u); // ES_CONTINUOUS | ES_SYSTEM_REQUIRED
                ready.Set();
                try
                {
                    cts.Token.WaitHandle.WaitOne();
                }
                finally
                {
                    WinPower.SetThreadExecutionState(0x80000000u); // ES_CONTINUOUS (clear)
                }
            })
            {
                IsBackground = true,
                Name = "PcControlKeepAwakeFallback"
            };
            thread.Start();
            ready.Wait(1000);
            _winFallbackThreadCts = cts;
            return true;
        }
        catch (Exception ex)
        {
            error = $"PowerCreateRequest and execution-state fallback failed: {ex.Message}";
            return false;
        }
    }

    private bool EnsureLinuxInhibitLocked(string reason, out string error)
    {
        error = string.Empty;
        if (!OperatingSystem.IsLinux())
            return false;

        if (_linuxInhibitProc is not null)
        {
            try
            {
                if (!_linuxInhibitProc.HasExited)
                    return true;
            }
            catch { }

            try { _linuxInhibitProc.Dispose(); } catch { }
            _linuxInhibitProc = null;
        }

        try
        {
            var psi = new ProcessStartInfo("systemd-inhibit")
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("--what=sleep:idle");
            psi.ArgumentList.Add("--who=PC Control Agent");
            psi.ArgumentList.Add($"--why={reason}");
            psi.ArgumentList.Add("--mode=block");
            psi.ArgumentList.Add("cat");

            var proc = Process.Start(psi);
            if (proc is null)
            {
                error = "Could not start systemd-inhibit.";
                return false;
            }

            // Brief verification that systemd-inhibit didn't immediately fail (e.g. polkit error)
            if (proc.WaitForExit(150))
            {
                string stderr = string.Empty;
                try { stderr = proc.StandardError.ReadToEnd().Trim(); } catch { }
                proc.Dispose();
                error = string.IsNullOrWhiteSpace(stderr)
                    ? "systemd-inhibit exited immediately."
                    : $"systemd-inhibit failed: {stderr}";
                return false;
            }

            _linuxInhibitProc = proc;
            return true;
        }
        catch (Exception ex)
        {
            error = $"systemd-inhibit error: {ex.Message}";
            return false;
        }
    }

    private void ReleaseKeepAwakeLocked()
    {
        _leaseActive = false;
        _leaseExpiresAtUtc = null;
        try { _expiryTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan); } catch { }

        if (OperatingSystem.IsWindows())
        {
            if (_winPowerRequest != IntPtr.Zero)
            {
                try { WinPower.PowerClearRequest(_winPowerRequest, 1); } catch { }
                try { WinPower.CloseHandle(_winPowerRequest); } catch { }
                _winPowerRequest = IntPtr.Zero;
            }

            if (_winFallbackThreadCts is not null)
            {
                try { _winFallbackThreadCts.Cancel(); } catch { }
                try { _winFallbackThreadCts.Dispose(); } catch { }
                _winFallbackThreadCts = null;
            }
        }

        if (_linuxInhibitProc is not null)
        {
            var proc = _linuxInhibitProc;
            _linuxInhibitProc = null;
            try { proc.StandardInput.Close(); } catch { }
            try
            {
                if (!proc.HasExited && !proc.WaitForExit(350))
                    proc.Kill(entireProcessTree: true);
            }
            catch { }
            try { proc.Dispose(); } catch { }
        }
    }

    private void CleanupLegacyKeepAwakeArtifacts()
    {
        if (OperatingSystem.IsLinux())
        {
            try
            {
                var users = new HashSet<string>(StringComparer.Ordinal)
                {
                    Environment.UserName,
                    _config.DesktopUser
                };

                foreach (string user in users.Where(u => !string.IsNullOrWhiteSpace(u)))
                {
                    string dir = $"/tmp/pccontrol-logs-{user.Trim()}";
                    string pidFile = Path.Combine(dir, "keepawake.pid");
                    string leaseFile = Path.Combine(dir, "keepawake.lease");

                    if (File.Exists(pidFile))
                    {
                        string rawPid = File.ReadAllText(pidFile).Trim();
                        if (int.TryParse(rawPid, out int pid) && pid > 1)
                        {
                            try
                            {
                                using var p = Process.GetProcessById(pid);
                                p.Kill(entireProcessTree: true);
                            }
                            catch { }
                        }
                        try { File.Delete(pidFile); } catch { }
                    }

                    if (File.Exists(leaseFile))
                    {
                        try { File.Delete(leaseFile); } catch { }
                    }
                }
            }
            catch { }
        }
        else if (OperatingSystem.IsWindows())
        {
            try
            {
                string dir = Path.Combine(Path.GetTempPath(), "pccontrol-logs");
                string pidFile = Path.Combine(dir, "keepawake.pid");
                string leaseFile = Path.Combine(dir, "keepawake.lease");

                if (File.Exists(leaseFile))
                {
                    try { File.Delete(leaseFile); } catch { }
                }
                if (File.Exists(pidFile))
                {
                    string rawPid = File.ReadAllText(pidFile).Trim();
                    if (int.TryParse(rawPid, out int pid) && pid > 4)
                    {
                        try
                        {
                            using var p = Process.GetProcessById(pid);
                            if (p.ProcessName.Equals("powershell", StringComparison.OrdinalIgnoreCase))
                                p.Kill();
                        }
                        catch { }
                    }
                    try { File.Delete(pidFile); } catch { }
                }
            }
            catch { }
        }
    }

    // =========================================================================
    // 2. Sleep / Restart / Shutdown (Keep-Awake deterministically released first)
    // =========================================================================

    public async Task<ActionResultDto> SleepAsync(SleepRequestDto? request, CancellationToken ct = default)
    {
        ReleaseKeepAwakeInternal();

        if (OperatingSystem.IsLinux())
        {
            bool unloadVram = request?.UnloadGpuVram ?? true;
            return await LinuxSleepAsync(unloadVram, ct);
        }

        if (OperatingSystem.IsWindows())
        {
            // Enable SeShutdownPrivilege (needed for SetSuspendState under LocalSystem service)
            EnableWindowsShutdownPrivilege();

            // Detached short delay lets the HTTPS 200 JSON response flush cleanly before S3 entry
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(450);
                    WinPower.SetSuspendState(hibernate: false, forceCritical: false, disableWakeEvent: false);
                }
                catch { }
            });

            return ActionResultDto.Ok("Sleep command sent (true S3 standby — WoL stays armed).");
        }

        return ActionResultDto.Fail("Sleep is not supported on this OS.");
    }

    public async Task<ActionResultDto> RestartAsync(CancellationToken ct = default)
    {
        ReleaseKeepAwakeInternal();

        if (OperatingSystem.IsLinux())
        {
            var (canExec, err) = await EnsureLinuxPowerActionAllowedAsync("reboot", ct);
            if (!canExec)
                return ActionResultDto.Fail(err);

            ScheduleDetachedLinuxSystemctl("reboot");
            return ActionResultDto.Ok("Clean restart command sent (Linux).");
        }

        if (OperatingSystem.IsWindows())
        {
            var (ok, _, err) = await RunCommandAsync(ResolveWindowsSystemExe("shutdown.exe"), ["/r", "/t", "2"], 10, ct);
            return ok
                ? ActionResultDto.Ok("Clean restart command sent.")
                : ActionResultDto.Fail(string.IsNullOrWhiteSpace(err) ? "shutdown /r failed." : err);
        }

        return ActionResultDto.Fail("Restart is not supported on this OS.");
    }

    public async Task<ActionResultDto> ShutdownAsync(CancellationToken ct = default)
    {
        ReleaseKeepAwakeInternal();

        if (OperatingSystem.IsLinux())
        {
            var (canExec, err) = await EnsureLinuxPowerActionAllowedAsync("poweroff", ct);
            if (!canExec)
                return ActionResultDto.Fail(err);

            ScheduleDetachedLinuxSystemctl("poweroff");
            return ActionResultDto.Ok("Full poweroff command sent (Linux).");
        }

        if (OperatingSystem.IsWindows())
        {
            var (ok, _, err) = await RunCommandAsync(ResolveWindowsSystemExe("shutdown.exe"), ["/s", "/t", "2"], 10, ct);
            return ok
                ? ActionResultDto.Ok("Full S5 shutdown command sent (Fast Startup bypassed).")
                : ActionResultDto.Fail(string.IsNullOrWhiteSpace(err) ? "shutdown /s failed." : err);
        }

        return ActionResultDto.Fail("Shutdown is not supported on this OS.");
    }

    private async Task<ActionResultDto> LinuxSleepAsync(bool unloadGpuVram, CancellationToken ct)
    {
        var (_, suspendState, _) = await RunCommandAsync("systemctl", ["is-enabled", "suspend.target"], 4, ct);
        var (_, sleepState, _) = await RunCommandAsync("systemctl", ["is-enabled", "sleep.target"], 4, ct);

        if (suspendState.Equals("masked", StringComparison.OrdinalIgnoreCase) ||
            sleepState.Equals("masked", StringComparison.OrdinalIgnoreCase))
        {
            return ActionResultDto.Fail(
                $"Suspend is masked on this Linux host (suspend.target={suspendState}, sleep.target={sleepState}). Unmask it or use Shut Down / Restart.");
        }

        try
        {
            if (File.Exists("/sys/power/state"))
            {
                string states = (await File.ReadAllTextAsync("/sys/power/state", ct)).Trim();
                string[] tokens = states.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
                if (!tokens.Any(t => t.Equals("mem", StringComparison.Ordinal) || t.Equals("freeze", StringComparison.Ordinal)))
                {
                    return ActionResultDto.Fail($"Kernel /sys/power/state does not advertise suspend support ({states}).");
                }
            }
        }
        catch { }

        bool unloadedVram = false;
        if (unloadGpuVram)
        {
            unloadedVram = await TryUnloadLinuxXeDeekVramIfGpuActiveAsync(ct);
        }

        string vramNote = unloadedVram ? " · VRAM unloaded" : string.Empty;

        // Detached short delay so HTTPS response flushes cleanly before S3 suspend cuts the NIC
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(350);
                if (AgentConfig.IsElevated())
                {
                    await RunCommandAsync("/usr/bin/systemctl", ["suspend", "-i", "--no-block"], 8, CancellationToken.None);
                }
                else
                {
                    var (sudoOk, _, _) = await RunCommandAsync("sudo", ["-n", "/usr/bin/systemctl", "suspend", "-i", "--no-block"], 8, CancellationToken.None);
                    if (!sudoOk)
                    {
                        await RunCommandAsync("systemctl", ["suspend", "-i", "--no-block"], 8, CancellationToken.None);
                    }
                }
            }
            catch { }
        });

        return ActionResultDto.Ok($"Sleep command sent (Linux suspend{vramNote} — WoL stays armed).");
    }

    private async Task<bool> TryUnloadLinuxXeDeekVramIfGpuActiveAsync(CancellationToken ct)
    {
        // Strictly check PCI runtime PM FIRST — never touch xedeek or DRM if GPU is already asleep in D3!
        bool gpuActive = false;
        try
        {
            if (Directory.Exists("/sys/class/drm"))
            {
                foreach (string cardDir in Directory.EnumerateDirectories("/sys/class/drm", "card*"))
                {
                    string name = Path.GetFileName(cardDir);
                    if (name.Contains('-')) continue;
                    string rtPath = Path.Combine(cardDir, "device", "power", "runtime_status");
                    if (!File.Exists(rtPath)) continue;
                    string rt = (await File.ReadAllTextAsync(rtPath, ct)).Trim();
                    if (rt.Equals("active", StringComparison.OrdinalIgnoreCase))
                    {
                        gpuActive = true;
                        break;
                    }
                }
            }
        }
        catch { }

        if (!gpuActive)
            return false;

        // Check whether a process named 'xedeek' is actually running
        if (!IsLinuxProcessNamedRunning("xedeek"))
            return false;

        string desktopHome = _config.ResolveDesktopUserHome();
        string? xedeekBin = FindExecutableOnLinux(
            "xedeek",
            Path.Combine(desktopHome, ".local", "bin", "xedeek"),
            Path.Combine(desktopHome, ".cargo", "bin", "xedeek"),
            "/usr/local/bin/xedeek",
            "/usr/bin/xedeek");

        if (string.IsNullOrWhiteSpace(xedeekBin))
            return false;

        try
        {
            var (_, statusJson, _) = await RunAsLinuxDesktopUserAsync(_config, xedeekBin, ["--json", "status"], 3, ct);
            if (string.IsNullOrWhiteSpace(statusJson))
                return false;

            int runnerPid = 0;
            Match pidMatch = Regex.Match(statusJson, @"""runner_pid""\s*:\s*(\d+)");
            if (pidMatch.Success)
                int.TryParse(pidMatch.Groups[1].Value, out runnerPid);

            bool hasActiveState = Regex.IsMatch(statusJson, @"""state""\s*:\s*""(ready|loading|busy)""", RegexOptions.IgnoreCase);
            if (runnerPid <= 0 && !hasActiveState)
                return false;

            var (unloadOk, _, _) = await RunAsLinuxDesktopUserAsync(_config, xedeekBin, ["unload"], 6, ct);
            if (!unloadOk)
                return false;

            if (runnerPid > 0)
            {
                for (int i = 0; i < 20; i++)
                {
                    if (!Directory.Exists($"/proc/{runnerPid}"))
                        break;
                    await Task.Delay(100, ct);
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<(bool Ok, string Error)> EnsureLinuxPowerActionAllowedAsync(string action, CancellationToken ct)
    {
        if (AgentConfig.IsElevated())
            return (true, string.Empty);

        var (sudoOk, _, _) = await RunCommandAsync("sudo", ["-n", "/usr/bin/systemctl", "--version"], 3, ct);
        if (sudoOk)
            return (true, string.Empty);

        var (trueOk, _, _) = await RunCommandAsync("sudo", ["-n", "true"], 3, ct);
        if (trueOk)
            return (true, string.Empty);

        return (false, $"Agent is not running as root and passwordless sudo is not configured for systemctl {action}.");
    }

    internal static void ScheduleDetachedLinuxSystemctl(string action)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(400);
                if (AgentConfig.IsElevated())
                {
                    await RunCommandAsync("/usr/bin/systemctl", [action, "-i"], 10, CancellationToken.None);
                }
                else
                {
                    var (ok, _, _) = await RunCommandAsync("sudo", ["-n", "/usr/bin/systemctl", action, "-i"], 10, CancellationToken.None);
                    if (!ok)
                        await RunCommandAsync("sudo", ["-n", "/usr/bin/systemctl", action], 10, CancellationToken.None);
                }
            }
            catch { }
        });
    }

    // =========================================================================
    // 3. Sleep Policy Query & Windows UNATTENDSLEEP Setter
    // =========================================================================

    public async Task<SleepPolicyDto> QuerySleepPolicyAsync(CancellationToken ct = default)
    {
        if (OperatingSystem.IsLinux())
            return await QueryLinuxSleepPolicyAsync(ct);

        if (OperatingSystem.IsWindows())
            return await QueryWindowsSleepPolicyAsync(ct);

        return new SleepPolicyDto { CapturedAt = DateTime.UtcNow };
    }

    public async Task<(bool Success, string Message, SleepPolicyDto? Policy)> SetUnattendedSleepAsync(
        UnattendSleepRequestDto request,
        CancellationToken ct = default)
    {
        if (request is null || request.Seconds is < 0 or > 86400)
            return (false, "Unattended sleep timeout must be between 0 (Never) and 86400 seconds.", null);

        if (!OperatingSystem.IsWindows())
        {
            var current = await QuerySleepPolicyAsync(ct);
            return (false, "Unattended WoL sleep timer (powercfg UNATTENDSLEEP) only applies on Windows hosts.", current);
        }

        string powerCfg = ResolveWindowsSystemExe("powercfg.exe");
        string secStr = request.Seconds.ToString(CultureInfo.InvariantCulture);

        // Unhide in Control Panel Power Options for visibility (best-effort)
        await RunCommandAsync(powerCfg, ["/attributes", SubSleepGuid, UnattendSleepGuid, "-ATTRIB_HIDE"], 6, ct);

        var (acOk, _, acErr) = await RunCommandAsync(powerCfg, ["/SETACVALUEINDEX", "SCHEME_CURRENT", SubSleepGuid, UnattendSleepGuid, secStr], 8, ct);
        if (!acOk)
            return (false, string.IsNullOrWhiteSpace(acErr) ? "powercfg /SETACVALUEINDEX failed." : acErr, null);

        await RunCommandAsync(powerCfg, ["/SETDCVALUEINDEX", "SCHEME_CURRENT", SubSleepGuid, UnattendSleepGuid, secStr], 6, ct);

        var (actOk, _, actErr) = await RunCommandAsync(powerCfg, ["/SETACTIVE", "SCHEME_CURRENT"], 8, ct);
        if (!actOk)
            return (false, string.IsNullOrWhiteSpace(actErr) ? "powercfg /SETACTIVE failed." : actErr, null);

        var verified = await QueryWindowsSleepPolicyAsync(ct);
        int effective = verified.UnattendedSleepSeconds >= 0 ? verified.UnattendedSleepSeconds : request.Seconds;
        return (true, $"Remote Unattended WoL Sleep timer set to {FormatSleepDuration(effective)}.", verified);
    }

    private async Task<SleepPolicyDto> QueryWindowsSleepPolicyAsync(CancellationToken ct)
    {
        string powerCfg = ResolveWindowsSystemExe("powercfg.exe");

        var schemeTask = RunCommandAsync(powerCfg, ["/getactivescheme"], 6, ct);
        var unattendTask = RunCommandAsync(powerCfg, ["/qh", "SCHEME_CURRENT", SubSleepGuid, UnattendSleepGuid], 6, ct);
        var normalTask = RunCommandAsync(powerCfg, ["/qh", "SCHEME_CURRENT", SubSleepGuid, StandbyIdleGuid], 6, ct);
        var reqTask = RunCommandAsync(powerCfg, ["/requests"], 6, ct);

        await Task.WhenAll(schemeTask, unattendTask, normalTask, reqTask);

        string schemeName = string.Empty;
        Match sm = Regex.Match(schemeTask.Result.StdOut, @"\(([^)]+)\)");
        if (sm.Success)
            schemeName = sm.Groups[1].Value.Trim();

        var sysReqs = new List<string>();
        bool inSys = false;
        foreach (string rawLine in reqTask.Result.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string t = rawLine.Trim();
            if (Regex.IsMatch(t, @"^(DISPLAY|SYSTEM|AWAYMODE|EXECUTION|PERFBOOST|ACTIVELOCKSCREEN):$", RegexOptions.IgnoreCase))
            {
                inSys = t.Equals("SYSTEM:", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (inSys && !string.IsNullOrWhiteSpace(t) && !t.Equals("None.", StringComparison.OrdinalIgnoreCase))
            {
                sysReqs.Add(t);
            }
        }

        return new SleepPolicyDto
        {
            ActiveSchemeName = schemeName,
            UnattendedSleepSeconds = ParsePowerCfgAcSeconds(unattendTask.Result.StdOut),
            NormalSleepSeconds = ParsePowerCfgAcSeconds(normalTask.Result.StdOut),
            ActiveSystemRequests = sysReqs,
            IsLinux = false,
            CapturedAt = DateTime.UtcNow
        };
    }

    private async Task<SleepPolicyDto> QueryLinuxSleepPolicyAsync(CancellationToken ct)
    {
        var (_, suspendState, _) = await RunCommandAsync("systemctl", ["is-enabled", "suspend.target"], 4, ct);
        bool sleepMasked = suspendState.Equals("masked", StringComparison.OrdinalIgnoreCase);

        string idleAction = string.Empty;
        int idleSec = 0;

        var logindFiles = new List<string> { "/etc/systemd/logind.conf" };
        try
        {
            if (Directory.Exists("/etc/systemd/logind.conf.d"))
                logindFiles.AddRange(Directory.EnumerateFiles("/etc/systemd/logind.conf.d", "*.conf").OrderBy(f => f, StringComparer.Ordinal));
        }
        catch { }

        foreach (string cfg in logindFiles)
        {
            if (!File.Exists(cfg)) continue;
            try
            {
                foreach (string rawLine in await File.ReadAllLinesAsync(cfg, ct))
                {
                    string t = rawLine.Trim();
                    if (t.Length == 0 || t.StartsWith('#')) continue;
                    int eq = t.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = t[..eq].Trim();
                    string v = t[(eq + 1)..].Trim();
                    if (k.Equals("IdleAction", StringComparison.Ordinal))
                    {
                        idleAction = v.ToLowerInvariant();
                    }
                    else if (k.Equals("IdleActionSec", StringComparison.Ordinal))
                    {
                        Match m = LogindIdleSecRegex().Match(v);
                        if (m.Success && int.TryParse(m.Groups[1].Value, out int n))
                        {
                            string u = (m.Groups[2].Value ?? "s").ToLowerInvariant();
                            idleSec = n * (u == "h" ? 3600 : (u == "m" ? 60 : 1));
                        }
                    }
                }
            }
            catch { }
        }

        int normalSec = (sleepMasked || idleAction == "ignore") ? 0 : (idleSec > 0 ? idleSec : 0);

        // Check WoL via ethtool on active wired Ethernet interfaces
        bool wolEnabled = false;
        string? ethtoolBin = FindExecutableOnLinux("ethtool", "/usr/sbin/ethtool", "/sbin/ethtool", "/usr/bin/ethtool");
        if (!string.IsNullOrWhiteSpace(ethtoolBin))
        {
            try
            {
                var eths = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                                (n.Name.StartsWith("en", StringComparison.OrdinalIgnoreCase) ||
                                 n.Name.StartsWith("eth", StringComparison.OrdinalIgnoreCase)))
                    .Select(n => n.Name)
                    .Take(3)
                    .ToList();

                foreach (string eth in eths)
                {
                    var (_, ethOut, _) = await RunCommandAsync(ethtoolBin, [eth], 4, ct);
                    if (EthtoolWolRegex().IsMatch(ethOut))
                    {
                        wolEnabled = true;
                        break;
                    }
                }
            }
            catch { }
        }

        // Active systemd sleep inhibitors
        var reqs = new List<string>();
        var (_, inhOut, _) = await RunCommandAsync("systemd-inhibit", ["--list", "--no-legend"], 4, ct);
        foreach (string line in inhOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = line.Trim();
            if (trimmed.Contains("PC Control", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Contains("sleep", StringComparison.OrdinalIgnoreCase))
            {
                reqs.Add(trimmed.Length > 120 ? trimmed[..120] : trimmed);
            }
        }

        // Informational dual-boot GRUB entry fallback
        string dualBootEntry = string.Empty;
        try
        {
            if (File.Exists("/boot/grub/grub.cfg"))
            {
                foreach (string line in await File.ReadAllLinesAsync("/boot/grub/grub.cfg", ct))
                {
                    Match m = GrubMenuEntryRegex().Match(line.TrimStart());
                    if (m.Success && m.Groups[1].Value.Contains("windows", StringComparison.OrdinalIgnoreCase))
                    {
                        dualBootEntry = m.Groups[1].Value;
                        break;
                    }
                }
            }
        }
        catch { }

        return new SleepPolicyDto
        {
            ActiveSchemeName = "systemd-logind",
            UnattendedSleepSeconds = 0,
            NormalSleepSeconds = normalSec,
            ActiveSystemRequests = reqs,
            IsLinux = true,
            WakeOnLanEnabled = wolEnabled,
            SleepMasked = sleepMasked,
            DualBootTargetEntry = dualBootEntry,
            CapturedAt = DateTime.UtcNow
        };
    }

    // =========================================================================
    // Shared Internal Helpers (Process execution, Linux desktop user runner)
    // =========================================================================

    internal static int ParsePowerCfgAcSeconds(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return -1;
        Match m = PowerCfgAcIndexRegex().Match(raw);
        if (!m.Success) return -1;
        return int.TryParse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int val)
            ? val
            : -1;
    }

    internal static string FormatSleepDuration(int seconds)
    {
        if (seconds < 0) return "Unknown";
        if (seconds == 0) return "Never";
        if (seconds < 60) return $"{seconds}s";
        if (seconds % 3600 == 0)
        {
            int h = seconds / 3600;
            return h == 1 ? "1 hr" : $"{h} hrs";
        }
        if (seconds % 60 == 0)
            return $"{seconds / 60} min";
        return $"{seconds / 60}m {seconds % 60}s";
    }

    internal static string ResolveWindowsSystemExe(string exeName)
    {
        if (!OperatingSystem.IsWindows())
            return exeName;

        string sys32 = Path.Combine(Environment.SystemDirectory, exeName);
        return File.Exists(sys32) ? sys32 : exeName;
    }

    internal static string? FindExecutableOnLinux(string name, params string[] explicitPaths)
    {
        foreach (string p in explicitPaths)
        {
            if (!string.IsNullOrWhiteSpace(p) && File.Exists(p))
                return p;
        }

        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";
        foreach (string dir in pathEnv.Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            string cand = Path.Combine(dir, name);
            if (File.Exists(cand))
                return cand;
        }

        return null;
    }

    internal static bool IsLinuxProcessNamedRunning(string commName)
    {
        if (!OperatingSystem.IsLinux() || !Directory.Exists("/proc"))
            return false;

        try
        {
            foreach (string pdir in Directory.EnumerateDirectories("/proc"))
            {
                string bn = Path.GetFileName(pdir);
                if (bn.Length == 0 || !char.IsAsciiDigit(bn[0])) continue;
                string commPath = Path.Combine(pdir, "comm");
                try
                {
                    if (File.Exists(commPath) &&
                        File.ReadAllText(commPath).Trim().Equals(commName, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
                catch { }
            }
        }
        catch { }

        return false;
    }

    internal static (string User, int Uid, int Gid, string Home, string XdgRuntimeDir, string DbusAddress) ResolveLinuxDesktopUserIdentity(AgentConfig config)
    {
        string user = !string.IsNullOrWhiteSpace(config.DesktopUser)
            ? config.DesktopUser.Trim()
            : AgentConfig.DetectDesktopUser();
        string home = config.ResolveDesktopUserHome();
        int uid = 1000;
        int gid = 1000;

        if (OperatingSystem.IsLinux() && File.Exists("/etc/passwd"))
        {
            try
            {
                foreach (string line in File.ReadLines("/etc/passwd"))
                {
                    string[] parts = line.Split(':');
                    if (parts.Length >= 6 && parts[0].Equals(user, StringComparison.Ordinal))
                    {
                        int.TryParse(parts[2], out uid);
                        int.TryParse(parts[3], out gid);
                        if (!string.IsNullOrWhiteSpace(parts[5]))
                            home = parts[5].Trim();
                        break;
                    }
                }
            }
            catch { }
        }

        string xdg = $"/run/user/{uid}";
        string dbus = $"unix:path={xdg}/bus";
        return (user, uid, gid, home, xdg, dbus);
    }

    internal static Task<(bool Ok, string StdOut, string StdErr)> RunAsLinuxDesktopUserAsync(
        AgentConfig config,
        string executable,
        IEnumerable<string> arguments,
        int timeoutSeconds,
        CancellationToken ct)
    {
        var id = ResolveLinuxDesktopUserIdentity(config);
        bool needSwitch = OperatingSystem.IsLinux() &&
                          AgentConfig.IsElevated() &&
                          !string.IsNullOrWhiteSpace(id.User) &&
                          !id.User.Equals("root", StringComparison.Ordinal);

        if (needSwitch)
        {
            string? runuser = FindExecutableOnLinux("runuser", "/usr/sbin/runuser", "/sbin/runuser");
            var args = new List<string>();
            if (!string.IsNullOrWhiteSpace(runuser))
            {
                args.Add("-u");
                args.Add(id.User);
                args.Add("--");
                args.Add("env");
                args.Add($"HOME={id.Home}");
                args.Add($"USER={id.User}");
                args.Add($"XDG_RUNTIME_DIR={id.XdgRuntimeDir}");
                args.Add($"DBUS_SESSION_BUS_ADDRESS={id.DbusAddress}");
                args.Add(executable);
                args.AddRange(arguments);
                return RunCommandAsync(runuser, args, timeoutSeconds, ct);
            }
        }

        var extraEnv = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["HOME"] = id.Home,
            ["USER"] = id.User,
            ["XDG_RUNTIME_DIR"] = id.XdgRuntimeDir,
            ["DBUS_SESSION_BUS_ADDRESS"] = id.DbusAddress
        };
        return RunCommandAsync(executable, arguments, timeoutSeconds, ct, extraEnv);
    }

    internal static async Task<(bool Ok, string StdOut, string StdErr)> RunCommandAsync(
        string fileName,
        IEnumerable<string> arguments,
        int timeoutSeconds,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? extraEnv = null,
        string? workingDirectory = null)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)));

        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (!string.IsNullOrWhiteSpace(workingDirectory))
            psi.WorkingDirectory = workingDirectory;

        foreach (string arg in arguments)
            psi.ArgumentList.Add(arg);

        if (extraEnv is not null)
        {
            foreach (var kv in extraEnv)
                psi.Environment[kv.Key] = kv.Value;
        }

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null)
                return (false, string.Empty, $"Failed to start '{fileName}'.");

            Task<string> outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            Task<string> errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

            await proc.WaitForExitAsync(timeoutCts.Token);
            string stdOut = (await outTask).Trim();
            string stdErr = (await errTask).Trim();

            return (proc.ExitCode == 0, stdOut, stdErr);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, string.Empty, $"Command '{fileName}' timed out after {timeoutSeconds}s.");
        }
        catch (Exception ex)
        {
            return (false, string.Empty, ex.Message);
        }
    }

    private static string SanitizeReason(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "PC Control Desktop remote session";

        string cleaned = raw.Replace('\r', ' ').Replace('\n', ' ').Replace('\0', ' ').Trim();
        return cleaned.Length > 120 ? cleaned[..120] : cleaned;
    }

    private static void EnableWindowsShutdownPrivilege()
    {
        if (!OperatingSystem.IsWindows())
            return;

        IntPtr token = IntPtr.Zero;
        try
        {
            if (!WinPower.OpenProcessToken(WinPower.GetCurrentProcess(), 0x0028u /* TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY */, out token))
                return;

            if (!WinPower.LookupPrivilegeValueW(null, "SeShutdownPrivilege", out WinPower.LUID luid))
                return;

            var tp = new WinPower.TOKEN_PRIVILEGES
            {
                PrivilegeCount = 1,
                Luid = luid,
                Attributes = 0x00000002u // SE_PRIVILEGE_ENABLED
            };
            WinPower.AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
        }
        catch { }
        finally
        {
            if (token != IntPtr.Zero)
                WinPower.CloseHandle(token);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_leaseGate)
        {
            ReleaseKeepAwakeLocked();
            try { _expiryTimer?.Dispose(); } catch { }
            _expiryTimer = null;
        }
    }

    private static class WinPower
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct REASON_CONTEXT
        {
            public uint Version;
            public uint Flags;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string SimpleReasonString;
            public IntPtr Pad1;
            public IntPtr Pad2;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct LUID
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct TOKEN_PRIVILEGES
        {
            public uint PrivilegeCount;
            public LUID Luid;
            public uint Attributes;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern IntPtr PowerCreateRequest(ref REASON_CONTEXT context);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool PowerSetRequest(IntPtr powerRequest, int requestType);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool PowerClearRequest(IntPtr powerRequest, int requestType);

        [DllImport("kernel32.dll")]
        internal static extern bool CloseHandle(IntPtr h);

        [DllImport("kernel32.dll")]
        internal static extern uint SetThreadExecutionState(uint esFlags);

        [DllImport("kernel32.dll")]
        internal static extern IntPtr GetCurrentProcess();

        [DllImport("powrprof.dll", SetLastError = true)]
        internal static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);

        [DllImport("advapi32.dll", SetLastError = true)]
        internal static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern bool LookupPrivilegeValueW(string? lpSystemName, string lpName, out LUID lpLuid);

        [DllImport("advapi32.dll", SetLastError = true)]
        internal static extern bool AdjustTokenPrivileges(
            IntPtr tokenHandle,
            bool disableAllPrivileges,
            ref TOKEN_PRIVILEGES newState,
            uint bufferLength,
            IntPtr previousState,
            IntPtr returnLength);
    }
}
