using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using PcControl.Protocol;
using PcControlDesktop.Models;

namespace PcControlDesktop.Services;

public static class WakeOnLanMath
{
    public static byte[] ParseMacAddress(string mac)
    {
        string cleaned = mac.Replace("-", "").Replace(":", "").Replace(" ", "").Trim();
        if (cleaned.Length != 12)
            throw new FormatException($"Invalid MAC address: '{mac}'. Expected 12 hex digits.");

        var bytes = new byte[6];
        for (int i = 0; i < 6; i++)
        {
            bytes[i] = Convert.ToByte(cleaned.Substring(i * 2, 2), 16);
        }
        return bytes;
    }

    public static string FormatMacAddress(string mac, char separator = '-')
    {
        try
        {
            byte[] bytes = ParseMacAddress(mac);
            return string.Join(separator, bytes.Select(b => b.ToString("X2")));
        }
        catch
        {
            return mac.Trim().ToUpperInvariant();
        }
    }

    public static byte[] BuildMagicPacket(byte[] macBytes)
    {
        if (macBytes.Length != 6)
            throw new ArgumentException("MAC address must be exactly 6 bytes.", nameof(macBytes));

        var packet = new byte[6 + 16 * 6];
        for (int i = 0; i < 6; i++) packet[i] = 0xFF;
        for (int i = 0; i < 16; i++) Buffer.BlockCopy(macBytes, 0, packet, 6 + i * 6, 6);
        return packet;
    }

    public static string? CalculateBroadcastAddress(string ipv4, int prefixLength)
    {
        if (!IPAddress.TryParse(ipv4.Trim(), out IPAddress? ip) || ip.AddressFamily != AddressFamily.InterNetwork)
            return null;
        if (prefixLength is < 0 or > 32)
            return null;

        byte[] ipBytes = ip.GetAddressBytes();
        uint ipUint = ((uint)ipBytes[0] << 24) | ((uint)ipBytes[1] << 16) | ((uint)ipBytes[2] << 8) | ipBytes[3];
        uint mask = prefixLength == 0 ? 0u : uint.MaxValue << (32 - prefixLength);
        uint bcast = ipUint | ~mask;

        return new IPAddress(
        [
            (byte)((bcast >> 24) & 0xFF),
            (byte)((bcast >> 16) & 0xFF),
            (byte)((bcast >> 8) & 0xFF),
            (byte)(bcast & 0xFF)
        ]).ToString();
    }

    public static bool IsInSameSubnet(IPAddress a, IPAddress b, IPAddress mask)
    {
        byte[] aBytes = a.GetAddressBytes();
        byte[] bBytes = b.GetAddressBytes();
        byte[] mBytes = mask.GetAddressBytes();
        if (aBytes.Length != 4 || bBytes.Length != 4 || mBytes.Length != 4)
            return false;

        for (int i = 0; i < 4; i++)
        {
            if ((aBytes[i] & mBytes[i]) != (bBytes[i] & mBytes[i]))
                return false;
        }
        return true;
    }
}

public sealed class PowerController
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly ConcurrentDictionary<string, RemoteOsKind> OsCache = new(StringComparer.OrdinalIgnoreCase);

    private readonly AgentClient _agentClient;

    public PowerController(AgentClient? agentClient = null)
    {
        _agentClient = agentClient ?? AgentClient.Shared;
    }

    public static void ClearOsCache(string? sshTarget = null)
    {
        if (string.IsNullOrWhiteSpace(sshTarget))
            OsCache.Clear();
        else
            OsCache.TryRemove(sshTarget.Trim(), out _);
    }

    public static RemoteOsKind DetectOsFromSshBanner(string? banner)
    {
        if (string.IsNullOrWhiteSpace(banner))
            return RemoteOsKind.Auto;

        if (banner.Contains("Windows", StringComparison.OrdinalIgnoreCase))
            return RemoteOsKind.Windows;

        if (banner.Contains("Ubuntu", StringComparison.OrdinalIgnoreCase) ||
            banner.Contains("Debian", StringComparison.OrdinalIgnoreCase) ||
            banner.Contains("Linux", StringComparison.OrdinalIgnoreCase) ||
            banner.Contains("Fedora", StringComparison.OrdinalIgnoreCase) ||
            banner.Contains("Arch", StringComparison.OrdinalIgnoreCase) ||
            banner.Contains("Alpine", StringComparison.OrdinalIgnoreCase) ||
            banner.Contains("RHEL", StringComparison.OrdinalIgnoreCase) ||
            banner.Contains("CentOS", StringComparison.OrdinalIgnoreCase) ||
            banner.Contains("SUSE", StringComparison.OrdinalIgnoreCase) ||
            banner.Contains("FreeBSD", StringComparison.OrdinalIgnoreCase) ||
            banner.Contains("Raspbian", StringComparison.OrdinalIgnoreCase))
        {
            return RemoteOsKind.Linux;
        }

        return RemoteOsKind.Auto;
    }

    public async Task<RemoteOsKind> ResolveRemoteOsAsync(PcProfile profile, CancellationToken ct)
    {
        if (profile.OsKind != RemoteOsKind.Auto)
            return profile.OsKind;

        if (profile.RuntimeDetectedOs != RemoteOsKind.Auto)
            return profile.RuntimeDetectedOs;

        if (profile.UseAgent)
        {
            var infoRes = await _agentClient.GetInfoAsync(profile, ct, timeoutMs: 2500);
            if (infoRes.Success && infoRes.Info is not null)
            {
                RemoteOsKind agentOs = PcProfile.ParseOsKind(infoRes.Info.OsKind);
                if (agentOs != RemoteOsKind.Auto)
                {
                    profile.RuntimeDetectedOs = agentOs;
                    if (!string.IsNullOrWhiteSpace(profile.EffectiveSshTarget))
                        OsCache[profile.EffectiveSshTarget] = agentOs;
                    return agentOs;
                }
            }
        }

        string target = profile.EffectiveSshTarget;
        if (string.IsNullOrWhiteSpace(target))
            return RemoteOsKind.Windows;

        if (OsCache.TryGetValue(target, out var cached) && cached != RemoteOsKind.Auto)
        {
            profile.RuntimeDetectedOs = cached;
            return cached;
        }

        // Fast SSH banner sniff first (no shell execution cost)
        if (profile.IsNetworkConfigured)
        {
            var (ok, _, banner) = await ProbeSshPortAsync(profile.HostIp.Trim(), profile.SshPort, 1200, ct, allowEmptyBannerRetry: true);
            if (ok)
            {
                var bannerOs = DetectOsFromSshBanner(banner);
                if (bannerOs != RemoteOsKind.Auto)
                {
                    OsCache[target] = bannerOs;
                    profile.RuntimeDetectedOs = bannerOs;
                    return bannerOs;
                }
            }
        }

        // Fallback uname probe over SSH
        var (sshOk, stdOut, _) = await RunSshRawAsync(profile, "uname -s 2>/dev/null || echo WINDOWS", 8, ct);
        if (sshOk)
        {
            RemoteOsKind detected = stdOut.Contains("Linux", StringComparison.OrdinalIgnoreCase) ||
                                    stdOut.Contains("Darwin", StringComparison.OrdinalIgnoreCase)
                ? RemoteOsKind.Linux
                : RemoteOsKind.Windows;
            OsCache[target] = detected;
            profile.RuntimeDetectedOs = detected;
            return detected;
        }

        return RemoteOsKind.Windows;
    }

    private static void TryRecordOsCache(PcProfile profile, RemoteOsKind detectedOs)
    {
        if (detectedOs == RemoteOsKind.Auto)
            return;

        // Guard against OsCache poisoning on dual-boot hosts when the opposite OS is booted on the same IP
        if (profile.OsKind != RemoteOsKind.Auto && detectedOs != profile.OsKind)
            return;

        if (profile.OsKind == RemoteOsKind.Auto)
            profile.RuntimeDetectedOs = detectedOs;

        string target = profile.EffectiveSshTarget;
        if (!string.IsNullOrWhiteSpace(target))
            OsCache[target] = detectedOs;
    }

    public async Task<ProbeResult> CheckStatusAsync(PcProfile profile, CancellationToken ct, bool fastOfflineProbe = false)
    {
        if (!profile.IsNetworkConfigured)
            return new ProbeResult(PcState.NotConfigured);

        string host = profile.HostIp.Trim();

        // Agent-first status probe when paired and Agent mode is active
        if (profile.UseAgent)
        {
            if (fastOfflineProbe)
            {
                Task<ProbeResult> agentTask = _agentClient.CheckStatusAsync(profile, ct, 550, fastOfflineProbe: true);
                Task<(bool Ok, long LatencyMs)> pingTask = SendFastPingAsync(host, 450, ct);
                await Task.WhenAll(agentTask, pingTask);

                ProbeResult agentProbe = await agentTask;
                if (agentProbe.State == PcState.Online)
                {
                    TryRecordOsCache(profile, agentProbe.BannerOs);
                    return agentProbe;
                }

                if (profile.ConnectionMode == HostConnectionMode.Auto && profile.IsSshConfigured)
                {
                    var (sshOk, sshMs, sshBanner) = await ProbeSshPortAsync(host, profile.SshPort, 550, ct, allowEmptyBannerRetry: false);
                    if (sshOk)
                    {
                        RemoteOsKind bannerOs = DetectOsFromSshBanner(sshBanner);
                        TryRecordOsCache(profile, bannerOs);
                        return new ProbeResult(PcState.Online, sshMs, bannerOs, sshBanner);
                    }
                }

                var (fastPingOk, pingMs) = await pingTask;
                return fastPingOk ? new ProbeResult(PcState.Booting, pingMs) : new ProbeResult(PcState.Offline);
            }

            ProbeResult probe = await _agentClient.CheckStatusAsync(profile, ct, 1500, fastOfflineProbe: false);
            if (probe.State == PcState.Online)
            {
                TryRecordOsCache(profile, probe.BannerOs);
                return probe;
            }

            // In Auto mode, gracefully fall back to SSH probe if Agent is stopped/unreachable
            if (profile.ConnectionMode != HostConnectionMode.Auto || !profile.IsSshConfigured)
            {
                var (agentPingOk, agentPingMs) = await SendFastPingAsync(host, 800, ct);
                return agentPingOk ? new ProbeResult(PcState.Booting, agentPingMs) : new ProbeResult(PcState.Offline);
            }
        }

        if (fastOfflineProbe)
        {
            // During Sleep/Shutdown/Restart transitions, probe TCP and ICMP in parallel with tight timeouts
            // so going offline is confirmed in ~550ms instead of serial 1200ms + 800ms = 2000ms.
            Task<(bool Ok, long? LatencyMs, string Banner)> tcpTask = ProbeSshPortAsync(host, profile.SshPort, 550, ct, allowEmptyBannerRetry: false);
            Task<(bool Ok, long LatencyMs)> pingTask = SendFastPingAsync(host, 450, ct);
            await Task.WhenAll(tcpTask, pingTask);

            var (fastTcpOk, fastLatency, fastBanner) = await tcpTask;
            if (fastTcpOk)
            {
                RemoteOsKind bannerOs = DetectOsFromSshBanner(fastBanner);
                TryRecordOsCache(profile, bannerOs);
                return new ProbeResult(PcState.Online, fastLatency, bannerOs, fastBanner);
            }

            var (fastPingOk, pingMs) = await pingTask;
            return fastPingOk ? new ProbeResult(PcState.Booting, pingMs) : new ProbeResult(PcState.Offline);
        }

        // 1. Check SSH TCP port first — proves OS & sshd are ready, records latency, and sniffs OS banner
        var (tcpOk, latencyMs, banner) = await ProbeSshPortAsync(host, profile.SshPort, 1200, ct, allowEmptyBannerRetry: true);
        if (tcpOk)
        {
            RemoteOsKind bannerOs = DetectOsFromSshBanner(banner);
            TryRecordOsCache(profile, bannerOs);
            return new ProbeResult(PcState.Online, latencyMs, bannerOs, banner);
        }

        // 2. Fallback ICMP ping — detects PC booting before sshd comes online
        var (pingOk, rttMs) = await SendFastPingAsync(host, 800, ct);
        if (pingOk)
            return new ProbeResult(PcState.Booting, rttMs);

        return new ProbeResult(PcState.Offline);
    }

    private static async Task<(bool Ok, long LatencyMs)> SendFastPingAsync(string host, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var ping = new Ping();
            PingReply reply = await ping.SendPingAsync(host, timeoutMs).WaitAsync(ct);
            if (reply.Status == IPStatus.Success)
                return (true, reply.RoundtripTime);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Report Offline
        }

        return (false, 0);
    }

    public async Task<CommandResult> SendWakeOnLanAsync(PcProfile profile, CancellationToken ct)
    {
        byte[] macBytes;
        try
        {
            macBytes = WakeOnLanMath.ParseMacAddress(profile.MacAddress);
        }
        catch (Exception ex)
        {
            return new CommandResult(false, ex.Message);
        }

        byte[] packet = WakeOnLanMath.BuildMagicPacket(macBytes);

        IPAddress broadcastIp = IPAddress.TryParse(profile.BroadcastAddress?.Trim(), out IPAddress? parsedBroadcast)
            ? parsedBroadcast
            : IPAddress.Broadcast;

        IPAddress? hostIp = IPAddress.TryParse(profile.HostIp?.Trim(), out IPAddress? parsedHost) ? parsedHost : null;
        int[] ports = profile.WolPort == 7 ? [7, 9] : [profile.WolPort, 7];

        List<IPAddress> localEndpoints = GetMatchingLocalIPv4Addresses(hostIp);
        if (localEndpoints.Count == 0)
            localEndpoints.Add(IPAddress.Any);

        int packetsSent = 0;
        for (int burst = 0; burst < 3; burst++)
        {
            ct.ThrowIfCancellationRequested();

            foreach (IPAddress localIp in localEndpoints)
            {
                using var udp = new UdpClient(new IPEndPoint(localIp, 0));
                udp.EnableBroadcast = true;

                foreach (int port in ports)
                {
                    try
                    {
                        await udp.SendAsync(packet, packet.Length, new IPEndPoint(broadcastIp, port));
                        packetsSent++;
                    }
                    catch
                    {
                        // Continue trying fallback broadcast endpoints
                    }

                    if (!broadcastIp.Equals(IPAddress.Broadcast))
                    {
                        try
                        {
                            await udp.SendAsync(packet, packet.Length, new IPEndPoint(IPAddress.Broadcast, port));
                        }
                        catch
                        {
                            // Ignore fallback errors
                        }
                    }
                }
            }

            if (burst < 2)
                await Task.Delay(150, ct);
        }

        string formattedMac = WakeOnLanMath.FormatMacAddress(profile.MacAddress);
        return packetsSent > 0
            ? new CommandResult(true, $"Magic Packet sent to {formattedMac} via {broadcastIp}.")
            : new CommandResult(false, "Failed to send Wake-on-LAN packet on any active network adapter.");
    }

    internal static string BuildLinuxSudoSystemctlPreflight(string action) =>
        $"sudo -n /usr/bin/systemctl --version >/dev/null 2>&1 || sudo -n true >/dev/null 2>&1 || sudo -n -l 2>/dev/null | grep -Eq 'NOPASSWD:.*(ALL|/systemctl([[:space:]]+{action}|[[:space:]]*,|[[:space:]]*$))'";

    private const string LinuxInBandKeepAwakeCleanup = """
dir="/tmp/pccontrol-logs-${USER:-$(id -un)}"
if [ -f "$dir/keepawake.pid" ]; then
  holderPid="$(tr -dc '0-9' < "$dir/keepawake.pid" || true)"
  if [ -n "$holderPid" ] && kill -0 "$holderPid" 2>/dev/null; then
    kill -KILL -- -"$holderPid" 2>/dev/null || kill -KILL "$holderPid" 2>/dev/null || true
  fi
fi
rm -f "$dir/keepawake.lease" "$dir/keepawake.pid"
""";

    internal static string BuildLinuxSleepScript(bool unloadGpuVram = true)
    {
        string unloadFlag = unloadGpuVram ? "1" : "0";
        return $$"""
set -euo pipefail
{{LinuxInBandKeepAwakeCleanup}}

state_suspend="$(systemctl is-enabled suspend.target 2>/dev/null || true)"
state_sleep="$(systemctl is-enabled sleep.target 2>/dev/null || true)"
if [ "$state_suspend" = "masked" ] || [ "$state_sleep" = "masked" ]; then
  echo "ERR:Suspend is masked on this Linux host (suspend.target=$state_suspend, sleep.target=$state_sleep). Unmask it or use Shut Down / Restart." >&2
  exit 1
fi
if [ -r /sys/power/state ] && ! grep -qwE 'mem|freeze' /sys/power/state; then
  echo "ERR:Kernel /sys/power/state does not advertise suspend support ($(cat /sys/power/state 2>/dev/null || true))." >&2
  exit 1
fi

unloaded_vram=0
if [ "{{unloadFlag}}" = "1" ]; then
  gpu_active=0
  for st in /sys/class/drm/card[0-9]*/device/power/runtime_status; do
    if [ -r "$st" ] && [ "$(cat "$st" 2>/dev/null || true)" = "active" ]; then
      gpu_active=1
      break
    fi
  done
  if [ "$gpu_active" = "1" ]; then
    xedeek_bin="$(command -v xedeek 2>/dev/null || true)"
    if [ -z "$xedeek_bin" ] && [ -x "$HOME/.local/bin/xedeek" ]; then
      xedeek_bin="$HOME/.local/bin/xedeek"
    elif [ -z "$xedeek_bin" ] && [ -x "$HOME/.cargo/bin/xedeek" ]; then
      xedeek_bin="$HOME/.cargo/bin/xedeek"
    fi
    if [ -n "$xedeek_bin" ] && pgrep -x xedeek >/dev/null 2>&1; then
      status_json="$(timeout 3 "$xedeek_bin" --json status 2>/dev/null || true)"
      runner_pid="$({ printf '%s\n' "$status_json" | awk -F: '/"runner_pid"/ { gsub(/[^0-9]/, "", $2); if ($2 != "") { print $2; exit } }'; } || true)"
      if [ -n "$runner_pid" ] || { printf '%s\n' "$status_json" | grep -qE '"state"[[:space:]]*:[[:space:]]*"(ready|loading|busy)"'; }; then
        if timeout 6 "$xedeek_bin" unload >/dev/null 2>&1; then
          unloaded_vram=1
          if [ -n "$runner_pid" ]; then
            for _ in 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15 16 17 18 19 20; do
              kill -0 "$runner_pid" 2>/dev/null || break
              sleep 0.1
            done
          fi
        fi
      fi
    fi
  fi
fi

vram_note=""
if [ "$unloaded_vram" = "1" ]; then
  vram_note=" · VRAM unloaded"
fi

if sudo -n /usr/bin/systemctl --version >/dev/null 2>&1 || sudo -n true >/dev/null 2>&1; then
  sudo -n /usr/bin/systemctl suspend -i --no-block
  echo "Sleep command sent (Linux suspend${vram_note} — WoL stays armed)."
elif sudo -n -l 2>/dev/null | grep -Eq 'NOPASSWD:.*(ALL|/systemctl([[:space:]]+suspend|[[:space:]]*,|[[:space:]]*$))'; then
  setsid sh -c 'sleep 0.3; sudo -n /usr/bin/systemctl suspend' >/dev/null 2>&1 </dev/null &
  echo "Sleep command sent (Linux suspend${vram_note} — WoL stays armed)."
else
  systemctl suspend -i --no-block
  echo "Sleep command sent via polkit (Linux suspend${vram_note})."
fi
""";
    }

    public Task<CommandResult> SleepAsync(PcProfile profile, CancellationToken ct)
        => SleepAsync(profile, unloadGpuVramOnLinux: true, ct);

    public async Task<CommandResult> SleepAsync(PcProfile profile, bool unloadGpuVramOnLinux, CancellationToken ct)
    {
        if (profile.UseAgent)
            return await _agentClient.SleepAsync(profile, unloadGpuVramOnLinux, ct);

        if (await ResolveRemoteOsAsync(profile, ct) == RemoteOsKind.Linux)
        {
            string script = BuildLinuxSleepScript(unloadGpuVramOnLinux);
            var (ok, stdOut, err) = await RunRemoteBashAsync(profile, script, 16, ct);
            if (ok)
                return new CommandResult(true, string.IsNullOrWhiteSpace(stdOut) ? "Sleep command sent (Linux suspend)." : stdOut);

            // If the host entered suspend so quickly that SSH dropped after printing confirmation, treat as success
            if (stdOut.Contains("Sleep command sent", StringComparison.OrdinalIgnoreCase))
                return new CommandResult(true, stdOut);

            return new CommandResult(false, err);
        }

        // Detached WMI process survives SSH disconnect, gives SSH ~1s to exit cleanly (0.5s + Add-Type compile),
        // then triggers true S3 Standby (keeps WoL armed)
        const string innerScript =
            "Start-Sleep -Milliseconds 500; " +
            "Add-Type -Namespace Win32 -Name Power -MemberDefinition '[DllImport(\"powrprof.dll\", SetLastError=true)] public static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);'; " +
            "[Win32.Power]::SetSuspendState($false, $false, $false) | Out-Null";

        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(innerScript));
        string launcher =
            $"Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{{ CommandLine = 'powershell.exe -NoProfile -WindowStyle Hidden -EncodedCommand {encoded}' }} | Out-Null";

        return await RunRemotePowerShellOutcomeAsync(profile, launcher, 12, "Sleep command sent (true S3 standby — WoL stays armed).", ct);
    }

    public async Task<string> DiagnoseLinuxSleepFailureAsync(PcProfile profile, CancellationToken ct)
    {
        const string diagScript = """
echo "===MEM_SLEEP==="
cat /sys/power/mem_sleep 2>/dev/null || true
echo "===INHIBIT==="
systemd-inhibit --list --no-legend 2>/dev/null || true
echo "===SUSPEND_UNIT==="
journalctl -u systemd-suspend.service --since "-90s" --no-pager -n 12 2>/dev/null || systemctl status systemd-suspend.service --no-pager -n 8 2>/dev/null || true
echo "===KERNEL_PM==="
{ journalctl -k --since "-90s" --no-pager 2>/dev/null | grep -iE 'PM: suspend|failed to suspend|Evicting VRAM|ENOMEM|error -12|dpm_run_callback|early wake|wakeup|abort|inhibit' | tail -n 15; } || true
echo "===GPU_STAT==="
if [ -x /usr/local/bin/pccontrol-gpu-stat ]; then
  sudo -n /usr/local/bin/pccontrol-gpu-stat 2>/dev/null || true
fi
""";
        var (ok, stdOut, err) = await RunRemoteBashAsync(profile, diagScript, 8, ct);
        if (!ok || string.IsNullOrWhiteSpace(stdOut))
            return string.IsNullOrWhiteSpace(err)
                ? "Host stayed online after suspend request. Run 'journalctl -b -u systemd-suspend.service' on the Linux host to inspect."
                : $"Host stayed online after suspend request ({err}).";

        return ParseLinuxSleepDiagnostic(stdOut);
    }

    internal static string ParseLinuxSleepDiagnostic(string rawOutput)
    {
        if (string.IsNullOrWhiteSpace(rawOutput))
            return "Host stayed online after suspend request. Check 'journalctl -b -u systemd-suspend.service' on the Linux host.";

        string Section(string name)
        {
            string marker = $"==={name}===";
            int idx = rawOutput.IndexOf(marker, StringComparison.Ordinal);
            if (idx < 0) return string.Empty;
            int start = idx + marker.Length;
            int next = rawOutput.IndexOf("\n===", start, StringComparison.Ordinal);
            return (next >= 0 ? rawOutput[start..next] : rawOutput[start..]).Trim();
        }

        string memSleep = Section("MEM_SLEEP");
        string suspendUnit = Section("SUSPEND_UNIT");
        string kernelPm = Section("KERNEL_PM");
        string gpuStat = Section("GPU_STAT");

        string vramNote = string.Empty;
        if (gpuStat.Contains("usedDedicatedVramMb", StringComparison.OrdinalIgnoreCase))
        {
            Match m = Regex.Match(gpuStat, @"""usedDedicatedVramMb""\s*:\s*([0-9]+(?:\.[0-9]+)?)");
            if (m.Success && double.TryParse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out double mb) && mb >= 128)
                vramNote = $" ({mb / 1024.0:F1} GiB GPU VRAM still allocated)";
        }

        string combined = $"{suspendUnit}\n{kernelPm}";

        if (combined.Contains("Evicting VRAM failed", StringComparison.OrdinalIgnoreCase) ||
            (combined.Contains("xe", StringComparison.OrdinalIgnoreCase) &&
             (combined.Contains("-12", StringComparison.Ordinal) || combined.Contains("ENOMEM", StringComparison.OrdinalIgnoreCase))))
        {
            return $"Kernel aborted sleep: GPU VRAM eviction ran out of RAM/swap (-ENOMEM){vramNote}. Unload or close heavy GPU apps before sleeping.";
        }

        if (combined.Contains("Operation inhibited", StringComparison.OrdinalIgnoreCase))
        {
            string line = combined.Split('\n').FirstOrDefault(l => l.Contains("inhibit", StringComparison.OrdinalIgnoreCase))?.Trim() ?? "active inhibitor lock";
            return $"Sleep blocked by systemd inhibitor: {line}";
        }

        Match failLine = Regex.Match(kernelPm, @"^.*(failed to suspend|dpm_run_callback.*returns -\d+).*$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        if (failLine.Success)
            return $"Kernel aborted sleep: {failLine.Value.Trim()}{vramNote}";

        bool sawEntry = kernelPm.Contains("PM: suspend entry", StringComparison.OrdinalIgnoreCase);
        bool sawExit = kernelPm.Contains("PM: suspend exit", StringComparison.OrdinalIgnoreCase);
        if (sawEntry && sawExit)
            return "Host entered sleep and immediately woke back up (an ACPI/PCIe/USB device in /proc/acpi/wakeup likely triggered instant wake).";

        string unitErr = suspendUnit.Split('\n')
            .Select(l => l.Trim())
            .LastOrDefault(l => l.Contains("fail", StringComparison.OrdinalIgnoreCase) ||
                               l.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                               l.Contains("denied", StringComparison.OrdinalIgnoreCase)) ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(unitErr))
            return $"Linux suspend failed: {unitErr}{vramNote}";

        string modeNote = string.IsNullOrWhiteSpace(memSleep) ? string.Empty : $" · mem_sleep={memSleep}";
        return $"Host remained online after suspend request{vramNote}{modeNote}. Check 'journalctl -b -u systemd-suspend.service' on the Linux host.";
    }

    public async Task<CommandResult> ShutdownAsync(PcProfile profile, CancellationToken ct)
    {
        if (profile.UseAgent)
            return await _agentClient.ShutdownAsync(profile, ct);

        if (await ResolveRemoteOsAsync(profile, ct) == RemoteOsKind.Linux)
        {
            string preflight = BuildLinuxSudoSystemctlPreflight("poweroff");
            string script = $$"""
set -euo pipefail
{{LinuxInBandKeepAwakeCleanup}}
if ! ({{preflight}}); then
  echo "Passwordless sudo is not configured for systemctl poweroff on this Linux host." >&2
  exit 1
fi
if sudo -n /usr/bin/systemctl --version >/dev/null 2>&1 || sudo -n true >/dev/null 2>&1; then
  setsid sh -c 'sleep 0.4; sudo -n /usr/bin/systemctl poweroff -i' >/dev/null 2>&1 </dev/null &
else
  setsid sh -c 'sleep 0.4; sudo -n /usr/bin/systemctl poweroff' >/dev/null 2>&1 </dev/null &
fi
echo "Full poweroff command sent (Linux)."
""";
            return await RunRemoteBashOutcomeAsync(profile, script, 12, "Full poweroff command sent (Linux).", ct);
        }

        return await RunSshOutcomeAsync(profile, "shutdown /s /t 2", 12, "Full S5 shutdown command sent (Fast Startup bypassed).", ct);
    }

    public async Task<CommandResult> RestartAsync(PcProfile profile, CancellationToken ct)
    {
        if (profile.UseAgent)
            return await _agentClient.RestartAsync(profile, ct);

        if (await ResolveRemoteOsAsync(profile, ct) == RemoteOsKind.Linux)
        {
            string preflight = BuildLinuxSudoSystemctlPreflight("reboot");
            string script = $$"""
set -euo pipefail
{{LinuxInBandKeepAwakeCleanup}}
if ! ({{preflight}}); then
  echo "Passwordless sudo is not configured for systemctl reboot on this Linux host." >&2
  exit 1
fi
if sudo -n /usr/bin/systemctl --version >/dev/null 2>&1 || sudo -n true >/dev/null 2>&1; then
  setsid sh -c 'sleep 0.4; sudo -n /usr/bin/systemctl reboot -i' >/dev/null 2>&1 </dev/null &
else
  setsid sh -c 'sleep 0.4; sudo -n /usr/bin/systemctl reboot' >/dev/null 2>&1 </dev/null &
fi
echo "Clean restart command sent (Linux)."
""";
            return await RunRemoteBashOutcomeAsync(profile, script, 12, "Clean restart command sent (Linux).", ct);
        }

        return await RunSshOutcomeAsync(profile, "shutdown /r /t 2", 12, "Clean restart command sent.", ct);
    }

    public async Task<CommandResult> RebootToBootEntryAsync(PcProfile profile, string grubMenuEntry, CancellationToken ct)
    {
        string cleaned = (grubMenuEntry ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(cleaned) || cleaned.IndexOfAny(['\r', '\n', '\0']) >= 0)
            return new CommandResult(false, "Invalid GRUB boot entry name.");

        string esc = EscapeBashSingleQuoted(cleaned);
        string script = $@"
set -euo pipefail
{LinuxInBandKeepAwakeCleanup}
sudo -n /usr/sbin/grub-reboot '{esc}'
setsid sh -c 'sleep 0.4; sudo -n /usr/bin/systemctl reboot -i' >/dev/null 2>&1 </dev/null &
echo 'Rebooting into {esc}...'
";
        return await RunRemoteBashOutcomeAsync(profile, script, 14, $"Rebooting into '{cleaned}'…", ct);
    }

    // -------------------------------------------------------------------------
    // UEFI Sticky Boot Control (Agent-First + Linux efibootmgr / Windows bcdedit SSH Fallback)
    // -------------------------------------------------------------------------

    public async Task<BootQueryResult> QueryBootStateAsync(PcProfile profile, CancellationToken ct)
    {
        if (profile.UseAgent)
            return await _agentClient.GetBootStateAsync(profile, ct);

        if (await ResolveRemoteOsAsync(profile, ct) == RemoteOsKind.Linux)
        {
            const string bash = """
efi="$(command -v efibootmgr 2>/dev/null || echo /usr/bin/efibootmgr)"
can_mod="0"
if [ "$(id -u)" -eq 0 ] || sudo -n "$efi" --version >/dev/null 2>&1 || sudo -n true >/dev/null 2>&1 || sudo -n -l 2>/dev/null | grep -Eq 'NOPASSWD:.*(ALL|/efibootmgr)'; then
  can_mod="1"
fi
echo "CAN_MODIFY=$can_mod"
echo "---EFIBOOTMGR---"
"$efi" -v 2>&1 || true
""";
            var (lOk, lOut, lErr) = await RunRemoteBashAsync(profile, bash, 12, ct);
            if (!lOk)
                return new BootQueryResult(false, lErr, null);

            bool canMod = lOut.Contains("CAN_MODIFY=1", StringComparison.Ordinal);
            const string marker = "---EFIBOOTMGR---";
            int idx = lOut.IndexOf(marker, StringComparison.Ordinal);
            string efiRaw = idx >= 0 ? lOut[(idx + marker.Length)..].Trim() : lOut;

            var state = BootOrderParser.ParseEfiBootMgr(efiRaw, ProtocolConstants.OsLinux);
            state.CanModifyBootOrder = state.IsUefi && canMod;
            if (!state.IsUefi)
                state.SetupHint = "UEFI NVRAM variables are unavailable on this Linux host (or efibootmgr is not installed).";
            else if (!canMod)
                state.SetupHint = "Install PcControlAgent or configure passwordless sudo for efibootmgr to switch the sticky UEFI boot default.";

            return new BootQueryResult(true, "UEFI boot state refreshed.", state);
        }

        const string ps = """
$ProgressPreference = 'SilentlyContinue'
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
$isAdmin = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
$out = (& bcdedit.exe /enum firmware 2>&1) -join "`n"
$code = $LASTEXITCODE
Write-Output "IS_ADMIN=$isAdmin"
Write-Output "EXIT_CODE=$code"
Write-Output "---BCDEDIT---"
Write-Output $out
""";
        var (wOk, wOut, wErr) = await RunRemotePowerShellAsync(profile, ps, 14, ct);
        if (!wOk)
            return new BootQueryResult(false, wErr, null);

        bool isAdmin = wOut.Contains("IS_ADMIN=True", StringComparison.OrdinalIgnoreCase);
        bool exitZero = wOut.Contains("EXIT_CODE=0", StringComparison.Ordinal);
        const string bcdMarker = "---BCDEDIT---";
        int bIdx = wOut.IndexOf(bcdMarker, StringComparison.Ordinal);
        string bcdRaw = bIdx >= 0 ? wOut[(bIdx + bcdMarker.Length)..].Trim() : wOut;

        var winState = BootOrderParser.ParseBcdEditFirmware(bcdRaw, ProtocolConstants.OsWindows);
        winState.CanModifyBootOrder = winState.IsUefi && isAdmin && exitZero;
        if (!winState.IsUefi)
            winState.SetupHint = isAdmin
                ? "UEFI firmware boot entries were not detected on this Windows host."
                : "Administrator privileges (or PcControlAgent service) are required to read/modify UEFI firmware boot order.";
        else if (!winState.CanModifyBootOrder)
            winState.SetupHint = "Administrator privileges (or PcControlAgent service) are required to modify UEFI firmware boot order.";

        return new BootQueryResult(true, "UEFI boot state refreshed.", winState);
    }

    public Task<BootSwitchResult> SwitchBootOsAsync(
        PcProfile profile,
        RemoteOsKind targetOs,
        string? targetId = null,
        bool sticky = true,
        bool reboot = true,
        CancellationToken ct = default)
        => SwitchBootOsAsync(
            profile,
            targetOs == RemoteOsKind.Auto ? string.Empty : targetOs.ToString(),
            targetId,
            sticky,
            reboot,
            ct);

    public async Task<BootSwitchResult> SwitchBootOsAsync(
        PcProfile profile,
        string targetOs,
        string? targetId = null,
        bool sticky = true,
        bool reboot = true,
        CancellationToken ct = default)
    {
        if (profile.UseAgent)
            return await _agentClient.SwitchBootOsAsync(profile, targetOs, targetId, sticky, reboot, ct);

        var query = await QueryBootStateAsync(profile, ct);
        if (!query.Success || query.BootState is null)
            return new BootSwitchResult(false, string.IsNullOrWhiteSpace(query.Message) ? "Could not query UEFI boot order." : query.Message, null);

        BootStateInfo current = query.BootState;
        if (!current.IsUefi)
            return new BootSwitchResult(false, string.IsNullOrWhiteSpace(current.SetupHint) ? "Host is not using UEFI firmware." : current.SetupHint, current);

        UefiBootEntry? target = BootOrderParser.ResolveTargetEntry(current, targetOs, targetId);
        if (target is null)
            return new BootSwitchResult(false, $"Could not find a UEFI boot entry matching '{(string.IsNullOrWhiteSpace(targetId) ? targetOs : targetId)}'.", current);

        if (await ResolveRemoteOsAsync(profile, ct) == RemoteOsKind.Linux)
        {
            string cleanId = target.Id.Trim().ToUpperInvariant();
            if (!Regex.IsMatch(cleanId, @"^[0-9A-F]{4}$"))
                return new BootSwitchResult(false, $"Invalid Linux UEFI boot ID '{target.Id}'.", current);

            string newOrder = BootOrderParser.BuildNewEfiBootOrder(current.BootOrder, cleanId);
            if (!Regex.IsMatch(newOrder, @"^[0-9A-F]{4}(,[0-9A-F]{4})*$"))
                return new BootSwitchResult(false, $"Computed invalid UEFI BootOrder '{newOrder}'.", current);

            string stickyFlag = sticky ? "1" : "0";
            string rebootFlag = reboot ? "1" : "0";
            string script = $@"
set -euo pipefail
efi=""$(command -v efibootmgr 2>/dev/null || echo /usr/bin/efibootmgr)""
if [ '{stickyFlag}' = '1' ]; then
  sudo -n ""$efi"" -N >/dev/null 2>&1 || true
  sudo -n ""$efi"" -o '{newOrder}' >/dev/null
  if command -v grub-set-default >/dev/null 2>&1; then
    sudo -n grub-set-default 0 >/dev/null 2>&1 || true
  fi
  verify_out=""$(""$efi"" -v)""
  first_id=""$(printf '%s\n' ""$verify_out"" | awk '/^BootOrder:/ {{ sub(/^BootOrder:[[:space:]]*/, """"); print; exit }}' | cut -d',' -f1 | tr -d ' \r\n' | tr '[:lower:]' '[:upper:]')""
  if [ ""$first_id"" != '{cleanId}' ]; then
    echo ""Failed to verify sticky UEFI BootOrder (expected {cleanId} first, got '$first_id')."" >&2
    exit 1
  fi
else
  sudo -n ""$efi"" -n '{cleanId}' >/dev/null
  verify_out=""$(""$efi"" -v)""
fi
echo ""---EFIBOOTMGR---""
printf '%s\n' ""$verify_out""
if [ '{rebootFlag}' = '1' ]; then
{LinuxInBandKeepAwakeCleanup}
  setsid sh -c 'sleep 0.4; sudo -n /usr/bin/systemctl reboot -i' >/dev/null 2>&1 </dev/null &
fi
";
            var (lOk, lOut, lErr) = await RunRemoteBashAsync(profile, script, 18, ct);
            if (!lOk)
                return new BootSwitchResult(false, lErr, current);

            const string marker = "---EFIBOOTMGR---";
            int idx = lOut.IndexOf(marker, StringComparison.Ordinal);
            string efiRaw = idx >= 0 ? lOut[(idx + marker.Length)..].Trim() : string.Empty;
            var updated = string.IsNullOrWhiteSpace(efiRaw)
                ? current
                : BootOrderParser.ParseEfiBootMgr(efiRaw, ProtocolConstants.OsLinux);
            updated.CanModifyBootOrder = true;

            string actionMsg = sticky
                ? (reboot ? $"Sticky UEFI default set to '{target.Label}' — rebooting…" : $"Sticky UEFI default set to '{target.Label}'.")
                : (reboot ? $"Next boot set to '{target.Label}' — rebooting…" : $"Next boot set to '{target.Label}'.");
            return new BootSwitchResult(true, actionMsg, updated);
        }
        else
        {
            string cleanId = target.Id.Trim();
            if (!Regex.IsMatch(cleanId, @"^\{[A-Za-z0-9\-]+\}$"))
                return new BootSwitchResult(false, $"Invalid Windows BCD firmware ID '{target.Id}'.", current);

            string idEsc = EscapePsSingleQuoted(cleanId);
            string stickyBool = sticky ? "$true" : "$false";
            string rebootBool = reboot ? "$true" : "$false";
            string ps = $@"
$ErrorActionPreference = 'Continue'
$ProgressPreference = 'SilentlyContinue'
$targetId = '{idEsc}'
$sticky = {stickyBool}
$doReboot = {rebootBool}
if ($sticky) {{
    $null = & bcdedit.exe /deletevalue '{{fwbootmgr}}' bootsequence 2>&1
    $setOut = (& bcdedit.exe /set '{{fwbootmgr}}' displayorder $targetId /addfirst 2>&1) -join ""`n""
    if ($LASTEXITCODE -ne 0) {{
        Write-Error (""bcdedit /set displayorder failed (exit $LASTEXITCODE): "" + $setOut.Trim())
        exit 1
    }}
    $fwCheck = (& bcdedit.exe /enum '{{fwbootmgr}}' 2>&1) -join ""`n""
    if ($LASTEXITCODE -ne 0) {{
        Write-Error (""bcdedit /enum {{fwbootmgr}} failed (exit $LASTEXITCODE): "" + $fwCheck.Trim())
        exit 1
    }}
    $m = [regex]::Match($fwCheck, 'displayorder\s+(\{{[^}}]+\}})', 'IgnoreCase')
    if (-not $m.Success -or ($m.Groups[1].Value.Trim() -ine $targetId)) {{
        Write-Error ""Failed to verify sticky UEFI displayorder (expected $targetId first).""
        exit 1
    }}
}} else {{
    $setOut = (& bcdedit.exe /set '{{fwbootmgr}}' bootsequence $targetId 2>&1) -join ""`n""
    if ($LASTEXITCODE -ne 0) {{
        Write-Error (""bcdedit /set bootsequence failed (exit $LASTEXITCODE): "" + $setOut.Trim())
        exit 1
    }}
}}
$fullOut = (& bcdedit.exe /enum firmware 2>&1) -join ""`n""
Write-Output '---BCDEDIT---'
Write-Output $fullOut
if ($doReboot) {{
    $null = & shutdown.exe /r /t 2 2>&1
}}
";
            var (wOk, wOut, wErr) = await RunRemotePowerShellAsync(profile, ps, 20, ct);
            if (!wOk)
                return new BootSwitchResult(false, wErr, current);

            const string bcdMarker = "---BCDEDIT---";
            int bIdx = wOut.IndexOf(bcdMarker, StringComparison.Ordinal);
            string bcdRaw = bIdx >= 0 ? wOut[(bIdx + bcdMarker.Length)..].Trim() : string.Empty;
            var updated = string.IsNullOrWhiteSpace(bcdRaw)
                ? current
                : BootOrderParser.ParseBcdEditFirmware(bcdRaw, ProtocolConstants.OsWindows);
            updated.CanModifyBootOrder = true;

            string actionMsg = sticky
                ? (reboot ? $"Sticky UEFI default set to '{target.Label}' — rebooting…" : $"Sticky UEFI default set to '{target.Label}'.")
                : (reboot ? $"Next boot set to '{target.Label}' — rebooting…" : $"Next boot set to '{target.Label}'.");
            return new BootSwitchResult(true, actionMsg, updated);
        }
    }

    public async Task<CommandResult> TestAgentConnectionAsync(PcProfile profile, CancellationToken ct)
    {
        if (!profile.IsAgentPaired)
            return new CommandResult(false, "This host is not paired with PC Control Agent yet.");

        var res = await _agentClient.GetInfoAsync(profile, ct, timeoutMs: 6000);
        if (res.Success && res.Info is not null)
        {
            RemoteOsKind os = PcProfile.ParseOsKind(res.Info.OsKind);
            TryRecordOsCache(profile, os);
            string latencyNote = res.LatencyMs.HasValue ? $" · {res.LatencyMs.Value} ms" : string.Empty;
            return new CommandResult(true,
                $"PC Control Agent v{res.Info.AgentVersion} verified ({res.Info.OsKind}{latencyNote})!",
                $"TLS 1.3 pinned · {res.Info.Hostname}");
        }

        return new CommandResult(false, string.IsNullOrWhiteSpace(res.Error) ? "Agent connection failed." : res.Error);
    }

    public async Task<CommandResult> TestSshConnectionAsync(PcProfile profile, CancellationToken ct)
    {
        var (ok, stdOut, err) = await RunSshRawAsync(profile, "echo PC_CONTROL_SSH_OK && (uname -s 2>/dev/null || echo Windows)", 10, ct);
        if (ok && stdOut.Contains("PC_CONTROL_SSH_OK", StringComparison.Ordinal))
        {
            RemoteOsKind os = stdOut.Contains("Linux", StringComparison.OrdinalIgnoreCase)
                ? RemoteOsKind.Linux
                : (stdOut.Contains("Windows", StringComparison.OrdinalIgnoreCase) ? RemoteOsKind.Windows : RemoteOsKind.Auto);
            TryRecordOsCache(profile, os);
            string osNote = os != RemoteOsKind.Auto ? $" ({os})" : string.Empty;
            return new CommandResult(true, $"SSH connection to '{profile.EffectiveSshTarget}' verified{osNote}!");
        }
        return new CommandResult(false, string.IsNullOrWhiteSpace(err) ? "SSH connection failed." : err);
    }

    public async Task<(bool Success, RemoteNetworkInfo? Info, string Message)> DetectRemoteNetworkInfoAsync(
        PcProfile profile,
        CancellationToken ct)
    {
        if (profile.UseAgent)
        {
            var agentRes = await _agentClient.GetInfoAsync(profile, ct, timeoutMs: 8000);
            if (!agentRes.Success || agentRes.Info is null)
                return (false, null, string.IsNullOrWhiteSpace(agentRes.Error) ? "Could not fetch host info from Agent." : agentRes.Error);

            var ai = agentRes.Info;
            if (string.IsNullOrWhiteSpace(ai.MacAddress))
                return (false, null, "Agent did not report a network MAC address.");

            string ip = !string.IsNullOrWhiteSpace(ai.PrimaryIp) ? ai.PrimaryIp.Trim() : profile.HostIp.Trim();
            int prefix = ai.PrefixLength is >= 0 and <= 32 ? ai.PrefixLength : 24;
            string formattedMac = WakeOnLanMath.FormatMacAddress(ai.MacAddress);
            string broadcast = !string.IsNullOrWhiteSpace(ai.BroadcastAddress)
                ? ai.BroadcastAddress.Trim()
                : (WakeOnLanMath.CalculateBroadcastAddress(ip, prefix) ?? string.Empty);

            var netInfo = new RemoteNetworkInfo
            {
                MacAddress = formattedMac,
                IpAddress = ip,
                PrefixLength = prefix,
                BroadcastAddress = broadcast,
                AdapterName = ai.AdapterName ?? string.Empty,
                AdapterDescription = ai.AdapterDescription ?? string.Empty,
                ComputerName = ai.Hostname ?? string.Empty
            };

            string adapterLabel = string.IsNullOrWhiteSpace(netInfo.AdapterName) ? "Agent" : netInfo.AdapterName;
            return (true, netInfo, $"Detected MAC {netInfo.MacAddress} ({adapterLabel}).");
        }
        if (await ResolveRemoteOsAsync(profile, ct) == RemoteOsKind.Linux)
        {
            string targetEsc = EscapeBashSingleQuoted(profile.HostIp?.Trim() ?? string.Empty);
            string bash = $@"
python3 - '{targetEsc}' <<'PYEOF'
import json, os, socket, subprocess, sys
target_ip = sys.argv[1].strip()
raw = subprocess.check_output(['ip', '-j', 'addr'], text=True, timeout=5)
ifaces = json.loads(raw)

chosen = None
chosen_addr = None

def pick_ipv4(iface):
    for ai in iface.get('addr_info') or []:
        if ai.get('family') == 'inet' and ai.get('local'):
            return ai
    return None

if target_ip:
    for iface in ifaces:
        for ai in iface.get('addr_info') or []:
            if ai.get('family') == 'inet' and ai.get('local') == target_ip:
                if iface.get('address') and iface.get('ifname') != 'lo':
                    chosen, chosen_addr = iface, ai
                    break
        if chosen:
            break

if not chosen:
    candidates = []
    for iface in ifaces:
        name = iface.get('ifname', '')
        mac = iface.get('address', '')
        if not mac or mac == '00:00:00:00:00:00' or name == 'lo':
            continue
        if iface.get('operstate') != 'UP':
            continue
        if name.startswith(('docker', 'br-', 'veth', 'virbr', 'tun', 'tap')):
            continue
        is_eth = 0 if name.startswith(('en', 'eth')) else 1
        candidates.append((is_eth, name, iface, pick_ipv4(iface)))
    candidates.sort(key=lambda x: (x[0], x[1]))
    if candidates:
        _, _, chosen, chosen_addr = candidates[0]

if not chosen:
    sys.stderr.write('Could not locate an active network adapter with a MAC address on the remote Linux host.\n')
    sys.exit(1)

ifname = chosen.get('ifname', '')
desc = ''
try:
    uevent = open(f'/sys/class/net/{{ifname}}/device/uevent').read()
    for line in uevent.splitlines():
        if line.startswith('DRIVER='):
            desc = line.split('=', 1)[1]
            break
except OSError:
    pass

print(json.dumps({{
    'macAddress': chosen.get('address', ''),
    'ipAddress': (chosen_addr or {{}}).get('local', target_ip),
    'prefixLength': int((chosen_addr or {{}}).get('prefixlen', 24)),
    'adapterName': ifname,
    'adapterDescription': desc or 'Ethernet',
    'computerName': socket.gethostname()
}}))
PYEOF
";
            var (lOk, lOut, lErr) = await RunRemoteBashAsync(profile, bash, 14, ct);
            if (!lOk)
                return (false, null, lErr);

            try
            {
                string jsonObj = ExtractJsonObject(lOut);
                var info = JsonSerializer.Deserialize<RemoteNetworkInfo>(jsonObj, JsonOptions);
                if (info is null || string.IsNullOrWhiteSpace(info.MacAddress))
                    return (false, null, "Remote host returned empty adapter info.");

                info.MacAddress = WakeOnLanMath.FormatMacAddress(info.MacAddress);
                info.BroadcastAddress = WakeOnLanMath.CalculateBroadcastAddress(info.IpAddress, info.PrefixLength) ?? string.Empty;
                return (true, info, $"Detected MAC {info.MacAddress} ({info.AdapterName}).");
            }
            catch (Exception ex)
            {
                return (false, null, $"Could not parse remote network info: {ex.Message}");
            }
        }

        string hostEsc = EscapePsSingleQuoted(profile.HostIp?.Trim() ?? string.Empty);
        string ps = $@"
$ProgressPreference = 'SilentlyContinue'
$targetIp = '{hostEsc}'
$ipObj = $null
if (-not [string]::IsNullOrWhiteSpace($targetIp)) {{
    $ipObj = Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue |
        Where-Object {{ $_.IPAddress -eq $targetIp }} |
        Select-Object -First 1
}}
$adapter = $null
if ($ipObj) {{
    $adapter = Get-NetAdapter -InterfaceIndex $ipObj.InterfaceIndex -ErrorAction SilentlyContinue
}}
if (-not $adapter -or [string]::IsNullOrWhiteSpace($adapter.MacAddress)) {{
    $adapter = Get-NetAdapter -Physical -ErrorAction SilentlyContinue |
        Where-Object {{ $_.Status -eq 'Up' -and -not [string]::IsNullOrWhiteSpace($_.MacAddress) }} |
        Sort-Object @{{ Expression = {{ if ($_.Name -match 'Ethernet') {{ 0 }} else {{ 1 }} }} }} |
        Select-Object -First 1
    if ($adapter) {{
        $ipObj = Get-NetIPAddress -InterfaceIndex $adapter.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue |
            Select-Object -First 1
    }}
}}
if (-not $adapter -or [string]::IsNullOrWhiteSpace($adapter.MacAddress)) {{
    throw 'Could not locate an active network adapter with a MAC address on the remote PC.'
}}
[PSCustomObject]@{{
    macAddress         = [string]$adapter.MacAddress
    ipAddress          = if ($ipObj) {{ [string]$ipObj.IPAddress }} else {{ $targetIp }}
    prefixLength       = if ($ipObj) {{ [int]$ipObj.PrefixLength }} else {{ 24 }}
    adapterName        = [string]$adapter.Name
    adapterDescription = [string]$adapter.InterfaceDescription
    computerName       = [string]$env:COMPUTERNAME
}} | ConvertTo-Json -Compress
";

        var (ok, stdOut, err) = await RunRemotePowerShellAsync(profile, ps, 14, ct);
        if (!ok)
            return (false, null, err);

        try
        {
            string jsonObj = ExtractJsonObject(stdOut);
            var info = JsonSerializer.Deserialize<RemoteNetworkInfo>(jsonObj, JsonOptions);
            if (info is null || string.IsNullOrWhiteSpace(info.MacAddress))
                return (false, null, "Remote PC returned empty adapter info.");

            info.MacAddress = WakeOnLanMath.FormatMacAddress(info.MacAddress);
            info.BroadcastAddress = WakeOnLanMath.CalculateBroadcastAddress(info.IpAddress, info.PrefixLength) ?? string.Empty;
            return (true, info, $"Detected MAC {info.MacAddress} ({info.AdapterName}).");
        }
        catch (Exception ex)
        {
            return (false, null, $"Could not parse remote network info: {ex.Message}");
        }
    }

    private const string StdinBase64LoaderScript =
        "$b=[Console]::In.ReadLine(); if($b){ Invoke-Expression ([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b.Trim()))) }";

    internal static (string RemoteCommand, string? StdInLine) BuildRemotePowerShellInvocation(string psScript)
    {
        string utf16B64 = Convert.ToBase64String(Encoding.Unicode.GetBytes(psScript));

        // Windows OpenSSH Server (cmd.exe) caps command lines at 8,191 characters.
        // For short scripts use direct -EncodedCommand; for longer scripts use a tiny
        // ~393-char stdin Base64 loader so command length is never exceeded.
        if (utf16B64.Length <= 5000)
        {
            return ($"powershell -NoProfile -NonInteractive -EncodedCommand {utf16B64}", null);
        }

        string loaderB64 = Convert.ToBase64String(Encoding.Unicode.GetBytes(StdinBase64LoaderScript));
        string payloadUtf8B64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(psScript));
        return ($"powershell -NoProfile -NonInteractive -EncodedCommand {loaderB64}", payloadUtf8B64);
    }

    internal static (ProcessStartInfo? Psi, string? StdInLine, string Error) CreateStreamingPowerShellStartInfo(
        PcProfile profile,
        string psScript)
    {
        string target = profile.EffectiveSshTarget;
        if (string.IsNullOrWhiteSpace(target))
            return (null, null, "Configure an SSH host alias or IP + username in Settings first.");

        var (remoteCommand, stdInLine) = BuildRemotePowerShellInvocation(psScript);
        string sshExe = ResolveSshExecutable();
        var psi = new ProcessStartInfo
        {
            FileName = sshExe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = stdInLine is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-T");
        if (stdInLine is null)
            psi.ArgumentList.Add("-n");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("RemoteCommand=none");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("RequestTTY=no");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("BatchMode=yes");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("ConnectTimeout=8");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("StrictHostKeyChecking=accept-new");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("ServerAliveInterval=15");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("ServerAliveCountMax=3");

        if (string.IsNullOrWhiteSpace(profile.SshHost) && profile.SshPort is > 0 and not 22)
        {
            psi.ArgumentList.Add("-p");
            psi.ArgumentList.Add(profile.SshPort.ToString());
        }

        psi.ArgumentList.Add(target);
        psi.ArgumentList.Add(remoteCommand);
        return (psi, stdInLine, string.Empty);
    }

    internal static Task<(bool Success, string StdOut, string Error)> RunRemotePowerShellAsync(
        PcProfile profile,
        string psScript,
        int timeoutSeconds,
        CancellationToken ct)
    {
        var (remoteCommand, stdInLine) = BuildRemotePowerShellInvocation(psScript);
        return RunSshRawAsync(profile, remoteCommand, timeoutSeconds, ct, stdInLine);
    }

    internal static async Task<CommandResult> RunRemotePowerShellOutcomeAsync(
        PcProfile profile,
        string psScript,
        int timeoutSeconds,
        string fallbackSuccess,
        CancellationToken ct)
    {
        var (ok, stdOut, err) = await RunRemotePowerShellAsync(profile, psScript, timeoutSeconds, ct);
        return ok
            ? new CommandResult(true, string.IsNullOrWhiteSpace(stdOut) ? fallbackSuccess : stdOut)
            : new CommandResult(false, err);
    }

    internal static async Task<CommandResult> RunSshOutcomeAsync(
        PcProfile profile,
        string remoteCommand,
        int timeoutSeconds,
        string successMessage,
        CancellationToken ct)
    {
        var (ok, _, err) = await RunSshRawAsync(profile, remoteCommand, timeoutSeconds, ct);
        return ok ? new CommandResult(true, successMessage) : new CommandResult(false, err);
    }

    internal static async Task<(bool Success, string StdOut, string Error)> RunSshRawAsync(
        PcProfile profile,
        string remoteCommand,
        int timeoutSeconds,
        CancellationToken ct,
        string? stdInLine = null)
    {
        string target = profile.EffectiveSshTarget;
        if (string.IsNullOrWhiteSpace(target))
            return (false, string.Empty, "Configure an SSH host alias or IP + username in Settings first.");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        string sshExe = ResolveSshExecutable();
        var psi = new ProcessStartInfo
        {
            FileName = sshExe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = stdInLine is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-T");
        if (stdInLine is null)
            psi.ArgumentList.Add("-n");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("RemoteCommand=none");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("RequestTTY=no");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("BatchMode=yes");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("ConnectTimeout=8");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("StrictHostKeyChecking=accept-new");

        // Only pass -p explicitly if not using a ~/.ssh/config alias (aliases may define their own Port)
        if (string.IsNullOrWhiteSpace(profile.SshHost) && profile.SshPort is > 0 and not 22)
        {
            psi.ArgumentList.Add("-p");
            psi.ArgumentList.Add(profile.SshPort.ToString());
        }

        psi.ArgumentList.Add(target);
        psi.ArgumentList.Add(remoteCommand);

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null)
                return (false, string.Empty, "Could not start ssh.exe.");

            Task<string> stdOutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            Task<string> stdErrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

            if (stdInLine is not null)
            {
                try
                {
                    await proc.StandardInput.WriteLineAsync(stdInLine.AsMemory(), timeoutCts.Token);
                    await proc.StandardInput.FlushAsync(timeoutCts.Token);
                }
                catch
                {
                    // Remote process may have closed early; capture real error from stdout/stderr below
                }
                finally
                {
                    try { proc.StandardInput.Close(); } catch { }
                }
            }

            await proc.WaitForExitAsync(timeoutCts.Token);

            string stdOut = (await stdOutTask).Trim();
            string stdErr = (await stdErrTask).Trim();

            if (proc.ExitCode == 0)
                return (true, stdOut, string.Empty);

            string detail = string.IsNullOrWhiteSpace(stdErr)
                ? $"SSH exited with code {proc.ExitCode}."
                : FormatRemoteError(stdErr);
            return (false, stdOut, detail);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, string.Empty, "SSH timed out — is the remote PC online?");
        }
        catch (Exception ex)
        {
            return (false, string.Empty, $"SSH error: {ex.Message}");
        }
    }

    internal static string ResolveSshExecutable()
    {
        string sys32 = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "OpenSSH",
            "ssh.exe");
        return File.Exists(sys32) ? sys32 : "ssh.exe";
    }

    internal static (string RemoteCommand, string? StdInLine) BuildRemoteBashInvocation(string bashScript)
    {
        string normalized = (bashScript ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal);
        string payloadUtf8B64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(normalized));
        return ("bash -c 'IFS= read -r b; printf \"%s\" \"$b\" | base64 -d | bash'", payloadUtf8B64);
    }

    internal static Task<(bool Success, string StdOut, string Error)> RunRemoteBashAsync(
        PcProfile profile,
        string bashScript,
        int timeoutSeconds,
        CancellationToken ct)
    {
        var (remoteCommand, stdInLine) = BuildRemoteBashInvocation(bashScript);
        return RunSshRawAsync(profile, remoteCommand, timeoutSeconds, ct, stdInLine);
    }

    internal static async Task<CommandResult> RunRemoteBashOutcomeAsync(
        PcProfile profile,
        string bashScript,
        int timeoutSeconds,
        string fallbackSuccess,
        CancellationToken ct)
    {
        var (ok, stdOut, err) = await RunRemoteBashAsync(profile, bashScript, timeoutSeconds, ct);
        return ok
            ? new CommandResult(true, string.IsNullOrWhiteSpace(stdOut) ? fallbackSuccess : stdOut)
            : new CommandResult(false, err);
    }

    internal static (ProcessStartInfo? Psi, string Error) CreateStreamingLinuxPythonStartInfo(
        PcProfile profile,
        string pythonScript)
    {
        string target = profile.EffectiveSshTarget;
        if (string.IsNullOrWhiteSpace(target))
            return (null, "Configure an SSH host alias or IP + username in Settings first.");

        string normalized = (pythonScript ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal);
        string payloadB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(normalized));
        string remoteCmd = $"python3 -u -c \"import base64; exec(base64.b64decode('{payloadB64}').decode('utf-8'))\"";

        var psi = new ProcessStartInfo
        {
            FileName = ResolveSshExecutable(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-T");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("RemoteCommand=none");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("RequestTTY=no");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("BatchMode=yes");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("ConnectTimeout=8");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("StrictHostKeyChecking=accept-new");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("ServerAliveInterval=15");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("ServerAliveCountMax=3");

        if (string.IsNullOrWhiteSpace(profile.SshHost) && profile.SshPort is > 0 and not 22)
        {
            psi.ArgumentList.Add("-p");
            psi.ArgumentList.Add(profile.SshPort.ToString());
        }

        psi.ArgumentList.Add(target);
        psi.ArgumentList.Add(remoteCmd);
        return (psi, string.Empty);
    }

    internal static string EscapeBashSingleQuoted(string value) => value.Replace("'", "'\"'\"'");

    internal static string EscapePsSingleQuoted(string value) => value.Replace("'", "''");

    internal static string ExtractJsonArray(string raw)
    {
        int start = raw.IndexOf('[');
        int end = raw.LastIndexOf(']');
        if (start >= 0 && end > start)
            return raw[start..(end + 1)];
        int objStart = raw.IndexOf('{');
        int objEnd = raw.LastIndexOf('}');
        if (objStart >= 0 && objEnd > objStart)
            return $"[{raw[objStart..(objEnd + 1)]}]";
        return "[]";
    }

    internal static string ExtractJsonObject(string raw)
    {
        int start = raw.IndexOf('{');
        int end = raw.LastIndexOf('}');
        return start >= 0 && end > start ? raw[start..(end + 1)] : "{}";
    }

    internal static string FormatRemoteError(string stdErr)
    {
        if (string.IsNullOrWhiteSpace(stdErr))
            return "Remote command failed.";

        string text = stdErr.Trim();

        // Decode PowerShell CLIXML stderr payloads (<Objs ...><S S="Error">...</S></Objs>) into clean plain text
        int objsIdx = text.IndexOf("<Objs", StringComparison.OrdinalIgnoreCase);
        if (objsIdx >= 0)
        {
            string xmlPart = text[objsIdx..];
            var extracted = new List<string>();
            try
            {
                var doc = XDocument.Parse(xmlPart);
                foreach (var el in doc.Descendants().Where(e =>
                    e.Name.LocalName == "S" &&
                    string.Equals((string?)e.Attribute("S"), "Error", StringComparison.OrdinalIgnoreCase)))
                {
                    string chunk = DecodeCliXmlEscapes(el.Value);
                    if (!string.IsNullOrWhiteSpace(chunk))
                        extracted.Add(chunk);
                }
            }
            catch
            {
                foreach (Match m in Regex.Matches(xmlPart, @"<S\s+S=""Error"">([^<]+)</S>", RegexOptions.IgnoreCase))
                {
                    string chunk = DecodeCliXmlEscapes(WebUtility.HtmlDecode(m.Groups[1].Value));
                    if (!string.IsNullOrWhiteSpace(chunk))
                        extracted.Add(chunk);
                }
            }

            if (extracted.Count > 0)
                text = string.Concat(extracted);
        }

        // Filter out PowerShell boilerplate stack-trace noise and pick the clearest human-readable line(s)
        var meaningful = new List<string>();
        foreach (string raw in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("#< CLIXML", StringComparison.OrdinalIgnoreCase)) continue;
            if (line.StartsWith("Pseudo-terminal will not be allocated", StringComparison.OrdinalIgnoreCase)) continue;
            if (line.StartsWith("At line:", StringComparison.OrdinalIgnoreCase)) break;
            if (line.StartsWith("+ ")) continue;
            if (line.StartsWith("CategoryInfo", StringComparison.OrdinalIgnoreCase)) continue;
            if (line.StartsWith("FullyQualifiedErrorId", StringComparison.OrdinalIgnoreCase)) continue;

            meaningful.Add(line);
            if (meaningful.Count >= 2) break;
        }

        string result = meaningful.Count > 0 ? string.Join(" ", meaningful) : text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return result.Length > 260 ? result[..257].TrimEnd() + "…" : result;
    }

    private static string DecodeCliXmlEscapes(string value)
        => value
            .Replace("_x000D__x000A_", "\n", StringComparison.Ordinal)
            .Replace("_x000A_", "\n", StringComparison.Ordinal)
            .Replace("_x000D_", "\r", StringComparison.Ordinal)
            .Replace("_x0009_", " ", StringComparison.Ordinal);

    private static async Task<(bool Ok, long? LatencyMs, string Banner)> ProbeSshPortAsync(
        string host,
        int port,
        int timeoutMs,
        CancellationToken ct,
        bool allowEmptyBannerRetry = true)
    {
        var first = await ProbeSshPortOnceAsync(host, port, timeoutMs, allowEmptyBannerRetry ? 1500 : 550, ct);
        if (!first.Ok || !string.IsNullOrEmpty(first.Banner) || !allowEmptyBannerRetry)
            return first;

        // Dual-boot / sshd-warmup empty-banner retry: if TCP connected but sshd hadn't flushed its
        // banner line yet, retry once after a short pause so OS identification stays reliable.
        try
        {
            await Task.Delay(250, ct);
            var retry = await ProbeSshPortOnceAsync(host, port, timeoutMs, 1500, ct);
            if (retry.Ok && !string.IsNullOrEmpty(retry.Banner))
                return retry;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Keep initial open-port result
        }

        return first;
    }

    private static async Task<(bool Ok, long? LatencyMs, string Banner)> ProbeSshPortOnceAsync(
        string host,
        int port,
        int connectTimeoutMs,
        int bannerTimeoutMs,
        CancellationToken ct)
    {
        try
        {
            var sw = Stopwatch.StartNew();
            using var client = new TcpClient();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(connectTimeoutMs);
            await client.ConnectAsync(host, port, timeoutCts.Token);
            sw.Stop();
            long latency = Math.Max(1, sw.ElapsedMilliseconds);

            string banner = string.Empty;
            try
            {
                using var bannerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                bannerCts.CancelAfter(bannerTimeoutMs);
                NetworkStream stream = client.GetStream();
                byte[] buf = new byte[256];
                int total = 0;

                // Read until newline '\n' or buffer full so fragmented SSH banners are never truncated
                while (total < buf.Length)
                {
                    int read = await stream.ReadAsync(buf.AsMemory(total, buf.Length - total), bannerCts.Token);
                    if (read <= 0)
                        break;
                    total += read;
                    if (Array.IndexOf(buf, (byte)'\n', total - read, read) >= 0)
                        break;
                }

                if (total > 0)
                {
                    banner = Encoding.ASCII.GetString(buf, 0, total)
                        .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                        .FirstOrDefault() ?? string.Empty;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Port is still open even if banner read timed out
            }

            return (client.Connected, latency, banner.Trim());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return (false, null, string.Empty);
        }
    }

    private static List<IPAddress> GetMatchingLocalIPv4Addresses(IPAddress? targetHostIp)
    {
        var sameSubnet = new List<IPAddress>();
        var otherActive = new List<IPAddress>();

        foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up ||
                nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
            {
                continue;
            }

            foreach (UnicastIPAddressInformation unicast in nic.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                    continue;

                if (targetHostIp is not null && unicast.IPv4Mask is not null &&
                    WakeOnLanMath.IsInSameSubnet(unicast.Address, targetHostIp, unicast.IPv4Mask))
                {
                    sameSubnet.Add(unicast.Address);
                }
                else
                {
                    otherActive.Add(unicast.Address);
                }
            }
        }

        return sameSubnet.Count > 0 ? sameSubnet : otherActive;
    }
}
