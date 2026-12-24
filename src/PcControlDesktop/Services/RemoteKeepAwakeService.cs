using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PcControlDesktop.Models;

namespace PcControlDesktop.Services;

public sealed record SleepPolicyQueryResult(bool Success, string Message, RemoteSleepPolicy? Policy);

/// <summary>
/// Prevents Windows 11's hidden 2-minute unattended Wake-on-LAN sleep timer (UNATTENDSLEEP)
/// from putting the remote PC back to sleep mid-session, using two complementary layers:
///   1. Self-Expiring Remote Keep-Awake Lease: spawns a single hidden remote holder that calls
///      Win32 PowerCreateRequest + PowerSetRequest(PowerRequestSystemRequired) — never waking
///      displays or waking the GPU from PCIe D3 sleep. Renewed every 45s with a 95s TTL:
///        - Toggle Off / Sleep / Restart / Shut Down / Quit releases it deterministically in &lt;1s.
///        - Laptop crash / Wi-Fi drop auto-expires the lease within 95s so Windows' unattended
///          safety net takes over safely with zero orphaned power requests.
///   2. Remote UNATTENDSLEEP Safety Net: queries &amp; configures Windows' hidden unattended sleep
///      timeout via powercfg /qh &amp; /SETACVALUEINDEX so even non-PC-Control wakes stay protected.
/// </summary>
public sealed partial class RemoteKeepAwakeService : IDisposable
{
    private const string SubSleepGuid = "238c9fa8-0aad-41ed-83f4-97be242c8f20";
    private const string UnattendSleepGuid = "7bc4a2f9-d8fc-4469-b07b-33eb785aaca0";
    private const string StandbyIdleGuid = "29f6c1db-86da-48c5-9fdb-f2b67b1f44da";

    internal const int LeaseTtlSeconds = 95;
    internal const int LeaseRenewIntervalSeconds = 45;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly AgentClient _agentClient;
    private readonly object _gate = new();
    private CancellationTokenSource? _runCts;
    private Task? _runTask;
    private PcProfile? _activeProfile;
    private string _activeTarget = string.Empty;
    private string _activeReason = string.Empty;
    private bool _disposed;

    public RemoteKeepAwakeService(AgentClient? agentClient = null)
    {
        _agentClient = agentClient ?? AgentClient.Shared;
    }

    public KeepAwakeState State { get; private set; } = KeepAwakeState.Off;
    public string Detail { get; private set; } = "Off";
    public DateTime? ActiveSince { get; private set; }
    public bool IsRequested => State is KeepAwakeState.Connecting or KeepAwakeState.Active;

    public event Action? StateChanged;
    public event Action<LogEntry>? LogAdded;

    [GeneratedRegex(@"Current AC Power Setting Index:\s*0x([0-9a-fA-F]+)", RegexOptions.IgnoreCase)]
    private static partial Regex PowerCfgAcIndexRegex();

    // -------------------------------------------------------------------------
    // 1. Self-Expiring Remote Keep-Awake Lease (PowerRequestSystemRequired)
    // -------------------------------------------------------------------------

    internal static string BuildAcquireOrRenewLeaseScript(int ttlSeconds = LeaseTtlSeconds)
    {
        int safeTtl = Math.Clamp(ttlSeconds, 30, 600);

        // C# 5.0 holder (compatible with Windows PowerShell 5.1):
        // Holds ONLY PowerRequestSystemRequired (1) — never DisplayRequired, so monitors stay off
        // and Intel Arc / discrete GPUs remain in PCIe D3 sleep (0 MB VRAM).
        // Checks keepawake.lease every 400ms; exits immediately when deleted or past TTL.
        const string holderCs = """
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

public static class PcControlKeepAwakeHolder {
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct REASON_CONTEXT {
        public uint Version;
        public uint Flags;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string SimpleReasonString;
        public IntPtr Pad1;
        public IntPtr Pad2;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr PowerCreateRequest(ref REASON_CONTEXT context);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool PowerSetRequest(IntPtr powerRequest, int requestType);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool PowerClearRequest(IntPtr powerRequest, int requestType);

    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr h);

    [DllImport("kernel32.dll")]
    static extern uint SetThreadExecutionState(uint esFlags);

    static bool LeaseValid(string leaseFile) {
        try {
            if (!File.Exists(leaseFile)) return false;
            string raw = File.ReadAllText(leaseFile).Trim();
            long expUnix;
            if (!long.TryParse(raw, out expUnix)) return false;
            long nowUnix = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
            return nowUnix < expUnix;
        } catch {
            return false;
        }
    }

    public static void Hold(string leaseFile, string pidFile) {
        REASON_CONTEXT rc = new REASON_CONTEXT();
        rc.Version = 0;
        rc.Flags = 1;
        rc.SimpleReasonString = "PC Control Desktop remote session";
        IntPtr h = PowerCreateRequest(ref rc);
        bool reqOk = (h != IntPtr.Zero && h != new IntPtr(-1)) && PowerSetRequest(h, 1);
        if (!reqOk) SetThreadExecutionState(0x80000001u);
        try {
            while (LeaseValid(leaseFile)) {
                Thread.Sleep(400);
            }
        } finally {
            if (!reqOk) SetThreadExecutionState(0x80000000u);
            if (h != IntPtr.Zero && h != new IntPtr(-1)) {
                if (reqOk) PowerClearRequest(h, 1);
                CloseHandle(h);
            }
            try { File.Delete(pidFile); } catch { }
        }
    }
}
""";

        string csB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(holderCs));

        return $@"
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$dir = Join-Path $env:TEMP 'pccontrol-logs'
New-Item -ItemType Directory -Path $dir -Force | Out-Null
$leaseFile = Join-Path $dir 'keepawake.lease'
$pidFile = Join-Path $dir 'keepawake.pid'
$holderScript = Join-Path $dir 'keepawake_holder.ps1'

$nowUnix = [long][Math]::Floor(([DateTime]::UtcNow - [DateTime]'1970-01-01T00:00:00Z').TotalSeconds)
$expUnix = $nowUnix + {safeTtl}
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText($leaseFile, [string]$expUnix, $utf8NoBom)

# Check if a single healthy holder process is already alive
$alivePid = 0
if (Test-Path -LiteralPath $pidFile -PathType Leaf) {{
    try {{
        $rawPid = (Get-Content -LiteralPath $pidFile -Raw -ErrorAction SilentlyContinue).Trim()
        if ($rawPid -match '^\d+$') {{
            $cand = [int]$rawPid
            $gp = Get-Process -Id $cand -ErrorAction SilentlyContinue
            if ($gp -and -not $gp.HasExited -and $gp.ProcessName -ieq 'powershell') {{
                $alivePid = $cand
            }}
        }}
    }} catch {{}}
}}

if ($alivePid -gt 0) {{
    Write-Output ""RENEWED:$alivePid""
}} else {{
    $sq = [string][char]39
    $lEsc = $leaseFile.Replace($sq, $sq + $sq)
    $pEsc = $pidFile.Replace($sq, $sq + $sq)
    $body = @(
        '$ProgressPreference = ''SilentlyContinue'''
        ""`$cs = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{csB64}'))""
        'Add-Type -TypeDefinition $cs'
        ""[PcControlKeepAwakeHolder]::Hold('$lEsc', '$pEsc')""
    ) -join ""`r`n""
    [System.IO.File]::WriteAllText($holderScript, $body + ""`r`n"", $utf8NoBom)

    $q = [string][char]34
    $cmdLine = 'powershell.exe -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File ' + $q + $holderScript + $q
    $res = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{{ CommandLine = $cmdLine }}
    if (-not $res -or $res.ReturnValue -ne 0 -or $res.ProcessId -le 0) {{
        throw ""Failed to start remote Keep-Awake holder (code $($res.ReturnValue)).""
    }}
    [System.IO.File]::WriteAllText($pidFile, [string]$res.ProcessId, $utf8NoBom)
    Start-Sleep -Milliseconds 650
    Write-Output ""STARTED:$($res.ProcessId)""
}}
";
    }

    internal static string BuildReleaseLeaseScript() => """
$ErrorActionPreference = 'Continue'
$ProgressPreference = 'SilentlyContinue'
$dir = Join-Path $env:TEMP 'pccontrol-logs'
$leaseFile = Join-Path $dir 'keepawake.lease'
$pidFile = Join-Path $dir 'keepawake.pid'

$holderPid = 0
if (Test-Path -LiteralPath $pidFile -PathType Leaf) {
    try {
        $rawPid = (Get-Content -LiteralPath $pidFile -Raw -ErrorAction SilentlyContinue).Trim()
        if ($rawPid -match '^\d+$') { $holderPid = [int]$rawPid }
    } catch {}
}

Remove-Item -LiteralPath $leaseFile -Force -ErrorAction SilentlyContinue

if ($holderPid -gt 0) {
    # Wait up to 1.6s for graceful PowerClearRequest exit, then force-stop if still present
    for ($i = 0; $i -lt 8; $i++) {
        $gp = Get-Process -Id $holderPid -ErrorAction SilentlyContinue
        if (-not $gp -or $gp.HasExited) { break }
        Start-Sleep -Milliseconds 200
    }
    $gpLeft = Get-Process -Id $holderPid -ErrorAction SilentlyContinue
    if ($gpLeft -and -not $gpLeft.HasExited) {
        Stop-Process -Id $holderPid -Force -ErrorAction SilentlyContinue
    }
}
Remove-Item -LiteralPath $pidFile -Force -ErrorAction SilentlyContinue
Write-Output 'RELEASED'
""";

    internal static string BuildLinuxAcquireOrRenewLeaseScript(int ttlSeconds = LeaseTtlSeconds)
    {
        int safeTtl = Math.Clamp(ttlSeconds, 30, 600);
        return $@"
set -euo pipefail
dir=""/tmp/pccontrol-logs-${{USER:-$(id -un)}}""
mkdir -p ""$dir""
leaseFile=""$dir/keepawake.lease""
pidFile=""$dir/keepawake.pid""
nowUnix=""$(date +%s)""
expUnix=$((nowUnix + {safeTtl}))
printf '%s\n' ""$expUnix"" > ""$leaseFile""

alivePid=0
if [ -f ""$pidFile"" ]; then
  cand=""$(tr -dc '0-9' < ""$pidFile"" || true)""
  if [ -n ""$cand"" ] && kill -0 ""$cand"" 2>/dev/null; then
    alivePid=""$cand""
  fi
fi

if [ ""$alivePid"" -gt 0 ]; then
  echo ""RENEWED:$alivePid""
else
  setsid systemd-inhibit --what=sleep:idle --who=""PC Control Desktop"" --why=""Remote session active"" --mode=block \
    bash -c 'while [ -f ""$1"" ] && [ ""$(date +%s)"" -lt ""$(cat ""$1"" 2>/dev/null || echo 0)"" ]; do sleep 1; done; rm -f ""$2""' \
    _ ""$leaseFile"" ""$pidFile"" >/dev/null 2>&1 < /dev/null &
  newPid=$!
  sleep 0.4
  if kill -0 ""$newPid"" 2>/dev/null; then
    printf '%s\n' ""$newPid"" > ""$pidFile""
    echo ""STARTED:$newPid""
  else
    rm -f ""$pidFile""
    echo 'systemd-inhibit exited immediately (check polkit permissions)' >&2
    exit 1
  fi
fi
";
    }

    internal static string BuildLinuxReleaseLeaseScript() => """
dir="/tmp/pccontrol-logs-${USER:-$(id -un)}"
leaseFile="$dir/keepawake.lease"
pidFile="$dir/keepawake.pid"
holderPid=""
if [ -f "$pidFile" ]; then
  holderPid="$(tr -dc '0-9' < "$pidFile" || true)"
fi
rm -f "$leaseFile"
if [ -n "$holderPid" ] && kill -0 "$holderPid" 2>/dev/null; then
  kill -TERM -- -"$holderPid" 2>/dev/null || kill -TERM "$holderPid" 2>/dev/null || true
  for _ in 1 2 3 4 5 6; do
    kill -0 "$holderPid" 2>/dev/null || break
    sleep 0.15
  done
  kill -KILL -- -"$holderPid" 2>/dev/null || kill -KILL "$holderPid" 2>/dev/null || true
fi
rm -f "$pidFile"
echo 'RELEASED'
""";

    private static string ResolveLeaseTargetKey(PcProfile profile)
        => profile.UseAgent
            ? $"agent:{profile.HostIp.Trim()}:{profile.EffectiveAgentPort}"
            : profile.EffectiveSshTarget;

    public Task StartAsync(PcProfile profile, string reason)
    {
        if (_disposed) return Task.CompletedTask;
        if (!profile.UseAgent && !profile.IsSshConfigured) return Task.CompletedTask;

        string target = ResolveLeaseTargetKey(profile);
        if (string.IsNullOrWhiteSpace(target)) return Task.CompletedTask;

        lock (_gate)
        {
            if (_runCts is not null && !_runCts.IsCancellationRequested &&
                string.Equals(_activeTarget, target, StringComparison.OrdinalIgnoreCase))
            {
                return Task.CompletedTask;
            }
        }

        return StartInternalAsync(profile, reason);
    }

    private async Task StartInternalAsync(PcProfile profile, string reason)
    {
        await StopAsync(null, releaseRemote: false);

        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_disposed) return;
            cts = new CancellationTokenSource();
            _runCts = cts;
            _activeProfile = profile;
            _activeTarget = ResolveLeaseTargetKey(profile);
            _activeReason = reason;
            SetStateLocked(KeepAwakeState.Connecting, "Acquiring remote sleep lock…", null);
        }

        EmitLog(LogLevel.Info, $"Keep-Awake starting ({reason})…");
        Task loopTask = Task.Run(() => RunLeaseLoopAsync(profile, reason, cts.Token), CancellationToken.None);
        lock (_gate)
        {
            if (ReferenceEquals(_runCts, cts))
                _runTask = loopTask;
        }
    }

    public async Task StopAsync(string? reason = null, bool releaseRemote = true)
    {
        CancellationTokenSource? cts;
        Task? loopTask;
        PcProfile? profileToRelease;
        bool wasActive;

        lock (_gate)
        {
            wasActive = State != KeepAwakeState.Off || _runCts is not null;
            cts = _runCts;
            _runCts = null;
            loopTask = _runTask;
            _runTask = null;
            profileToRelease = _activeProfile;
            _activeProfile = null;
            _activeTarget = string.Empty;
            _activeReason = string.Empty;
            SetStateLocked(KeepAwakeState.Off, "Off", null);
        }

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
        }

        if (loopTask is not null)
        {
            try { await loopTask.WaitAsync(TimeSpan.FromMilliseconds(800)); } catch { }
        }

        if (cts is not null)
            cts.Dispose();

        if (releaseRemote && wasActive && profileToRelease is not null)
        {
            try
            {
                using var relCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                if (profileToRelease.UseAgent)
                {
                    await _agentClient.ReleaseKeepAwakeAsync(profileToRelease, relCts.Token);
                }
                else if (profileToRelease.IsSshConfigured)
                {
                    var os = await new PowerController(_agentClient).ResolveRemoteOsAsync(profileToRelease, relCts.Token);
                    if (os == RemoteOsKind.Linux)
                    {
                        await PowerController.RunRemoteBashAsync(
                            profileToRelease,
                            BuildLinuxReleaseLeaseScript(),
                            8,
                            relCts.Token);
                    }
                    else
                    {
                        await PowerController.RunRemotePowerShellAsync(
                            profileToRelease,
                            BuildReleaseLeaseScript(),
                            8,
                            relCts.Token);
                    }
                }
            }
            catch
            {
                // If PC is already offline/unreachable, remote holder auto-expires within TTL.
            }
        }

        if (wasActive && !string.IsNullOrWhiteSpace(reason))
            EmitLog(LogLevel.Info, reason);
    }

    private async Task RunLeaseLoopAsync(PcProfile profile, string reason, CancellationToken ct)
    {
        if (profile.UseAgent)
        {
            await RunAgentLeaseLoopAsync(profile, reason, ct);
            return;
        }

        var os = await new PowerController(_agentClient).ResolveRemoteOsAsync(profile, ct);
        bool isLinux = os == RemoteOsKind.Linux;
        string acquireScript = isLinux
            ? BuildLinuxAcquireOrRenewLeaseScript(LeaseTtlSeconds)
            : BuildAcquireOrRenewLeaseScript(LeaseTtlSeconds);
        int failures = 0;

        while (!ct.IsCancellationRequested && IsStillCurrentRun(ct))
        {
            var (ok, stdOut, err) = isLinux
                ? await PowerController.RunRemoteBashAsync(profile, acquireScript, 15, ct)
                : await PowerController.RunRemotePowerShellAsync(profile, acquireScript, 15, ct);
            if (ct.IsCancellationRequested || !IsStillCurrentRun(ct)) break;

            if (ok && (stdOut.Contains("STARTED:", StringComparison.Ordinal) || stdOut.Contains("RENEWED:", StringComparison.Ordinal)))
            {
                bool firstAcquire = State != KeepAwakeState.Active;
                failures = 0;
                SetState(KeepAwakeState.Active,
                    isLinux
                        ? "Holding systemd-inhibit sleep lock (no display/GPU wake)"
                        : "Holding SYSTEM power request (no display/GPU wake)",
                    ActiveSince ?? DateTime.Now);
                if (firstAcquire)
                    EmitLog(LogLevel.Success, isLinux
                        ? "Keep-Awake active on remote Linux host (systemd-inhibit)."
                        : "Keep-Awake active on remote PC (PowerRequestSystemRequired).");

                try { await Task.Delay(TimeSpan.FromSeconds(LeaseRenewIntervalSeconds), ct); }
                catch (OperationCanceledException) { break; }
            }
            else
            {
                failures++;
                int retrySec = Math.Min(15, failures * 4);
                SetState(KeepAwakeState.Connecting, $"Retrying lease ({(string.IsNullOrWhiteSpace(err) ? "SSH unavailable" : err)})…", null);
                try { await Task.Delay(TimeSpan.FromSeconds(retrySec), ct); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task RunAgentLeaseLoopAsync(PcProfile profile, string reason, CancellationToken ct)
    {
        bool isLinux = profile.IsLinux;
        int failures = 0;

        while (!ct.IsCancellationRequested && IsStillCurrentRun(ct))
        {
            var res = await _agentClient.AcquireOrRenewKeepAwakeAsync(profile, LeaseTtlSeconds, reason, ct);
            if (ct.IsCancellationRequested || !IsStillCurrentRun(ct)) break;

            if (res.Success && res.Active)
            {
                bool firstAcquire = State != KeepAwakeState.Active;
                failures = 0;
                SetState(KeepAwakeState.Active,
                    isLinux
                        ? "Holding Agent systemd-inhibit lock (no display/GPU wake)"
                        : "Holding Agent SYSTEM power request (no display/GPU wake)",
                    ActiveSince ?? DateTime.Now);
                if (firstAcquire)
                    EmitLog(LogLevel.Success, isLinux
                        ? "Keep-Awake active via PC Control Agent (systemd-inhibit)."
                        : "Keep-Awake active via PC Control Agent (PowerRequestSystemRequired).");

                try { await Task.Delay(TimeSpan.FromSeconds(LeaseRenewIntervalSeconds), ct); }
                catch (OperationCanceledException) { break; }
            }
            else
            {
                failures++;
                int retrySec = Math.Min(15, failures * 4);
                SetState(KeepAwakeState.Connecting,
                    $"Retrying Agent lease ({(string.IsNullOrWhiteSpace(res.Message) ? "Agent unavailable" : res.Message)})…",
                    null);
                try { await Task.Delay(TimeSpan.FromSeconds(retrySec), ct); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    // -------------------------------------------------------------------------
    // 2. Remote Sleep Policy Query (Windows powercfg / Linux logind + WoL + GRUB)
    // -------------------------------------------------------------------------

    public async Task<SleepPolicyQueryResult> QuerySleepPolicyAsync(PcProfile profile, CancellationToken ct)
    {
        if (profile.UseAgent)
            return await _agentClient.QuerySleepPolicyAsync(profile, ct);

        if (await new PowerController(_agentClient).ResolveRemoteOsAsync(profile, ct) == RemoteOsKind.Linux)
        {
            const string bash = """
python3 - <<'PYEOF'
import glob, json, os, re, subprocess

def run(cmd):
    try:
        return subprocess.check_output(cmd, stderr=subprocess.DEVNULL, text=True, timeout=4).strip()
    except Exception:
        return ""

suspend_state = run(["systemctl", "is-enabled", "suspend.target"]).lower()
sleep_masked = suspend_state == "masked"

idle_action = ""
idle_sec = 0
for cfg in ["/etc/systemd/logind.conf"] + sorted(glob.glob("/etc/systemd/logind.conf.d/*.conf")):
    try:
        for line in open(cfg, encoding="utf-8", errors="replace"):
            t = line.strip()
            if not t or t.startswith("#"):
                continue
            if "=" in t:
                k, v = [x.strip() for x in t.split("=", 1)]
                if k == "IdleAction":
                    idle_action = v.lower()
                elif k == "IdleActionSec":
                    m = re.match(r"(\d+)\s*([smh])?", v.lower())
                    if m:
                        n = int(m.group(1))
                        u = m.group(2) or "s"
                        idle_sec = n * (3600 if u == "h" else (60 if u == "m" else 1))
    except OSError:
        pass

if sleep_masked or idle_action == "ignore":
    normal_sec = 0
else:
    normal_sec = idle_sec if idle_sec > 0 else 0

wol_enabled = False
try:
    raw = run(["ip", "-j", "link"])
    ifaces = json.loads(raw) if raw else []
    eths = [i.get("ifname") for i in ifaces if i.get("operstate") == "UP" and i.get("ifname", "").startswith(("en", "eth"))]
    for eth in eths[:2]:
        out = run(["sudo", "-n", "/usr/sbin/ethtool", eth])
        if re.search(r"Wake-on:\s*[^\s]*g", out, re.IGNORECASE):
            wol_enabled = True
            break
except Exception:
    pass

reqs = []
inh = run(["systemd-inhibit", "--list", "--no-legend"])
for line in inh.splitlines():
    if "PC Control Desktop" in line or "sleep" in line.lower():
        reqs.append(line.strip()[:120])

dual_boot = ""
grub_txt = run(["sudo", "-n", "/usr/local/bin/pccontrol-boot-entries"])
if not grub_txt:
    try:
        with open("/boot/grub/grub.cfg", encoding="utf-8", errors="replace") as f:
            grub_txt = "\n".join(l for l in f if l.startswith("menuentry "))
    except OSError:
        grub_txt = ""
for line in grub_txt.splitlines():
    m = re.match(r"^menuentry\s+['\"]([^'\"]+)['\"]", line.strip())
    if m and "windows" in m.group(1).lower():
        dual_boot = m.group(1)
        break

print(json.dumps({
    "activeSchemeName": "systemd-logind",
    "unattendedSleepSeconds": 0,
    "normalSleepSeconds": normal_sec,
    "activeSystemRequests": reqs,
    "isLinux": True,
    "wakeOnLanEnabled": wol_enabled,
    "sleepMasked": sleep_masked,
    "dualBootTargetEntry": dual_boot
}))
PYEOF
""";
            var (lOk, lOut, lErr) = await PowerController.RunRemoteBashAsync(profile, bash, 16, ct);
            if (!lOk)
                return new SleepPolicyQueryResult(false, lErr, null);

            try
            {
                var policy = ParseSleepPolicyJson(lOut);
                return policy is null
                    ? new SleepPolicyQueryResult(false, "Remote Linux host returned an empty sleep policy.", null)
                    : new SleepPolicyQueryResult(true, "Linux sleep & WoL policy refreshed.", policy);
            }
            catch (Exception ex)
            {
                return new SleepPolicyQueryResult(false, $"Could not parse Linux sleep policy: {ex.Message}", null);
            }
        }

        string ps = $@"
$ProgressPreference = 'SilentlyContinue'
$schemeRaw = (& powercfg.exe /getactivescheme 2>$null) -join ""`n""
$schemeName = ''
if ($schemeRaw -match '\(([^)]+)\)') {{ $schemeName = $Matches[1].Trim() }}

$unattendRaw = (& powercfg.exe /qh SCHEME_CURRENT {SubSleepGuid} {UnattendSleepGuid} 2>$null) -join ""`n""
$normalRaw = (& powercfg.exe /qh SCHEME_CURRENT {SubSleepGuid} {StandbyIdleGuid} 2>$null) -join ""`n""
$reqRaw = (& powercfg.exe /requests 2>$null) -join ""`n""

function Parse-AcSec([string]$txt) {{
    if ($txt -match 'Current AC Power Setting Index:\s*0x([0-9a-fA-F]+)') {{
        return [Convert]::ToInt32($Matches[1], 16)
    }}
    return -1
}}

$sysReqs = @()
$inSys = $false
foreach ($line in ($reqRaw -split ""`r?`n"")) {{
    $t = $line.Trim()
    if ($t -match '^(DISPLAY|SYSTEM|AWAYMODE|EXECUTION|PERFBOOST|ACTIVELOCKSCREEN):$') {{
        $inSys = ($t -eq 'SYSTEM:')
        continue
    }}
    if ($inSys -and $t -and $t -ne 'None.') {{
        $sysReqs += $t
    }}
}}

[PSCustomObject]@{{
    activeSchemeName       = $schemeName
    unattendedSleepSeconds = (Parse-AcSec $unattendRaw)
    normalSleepSeconds     = (Parse-AcSec $normalRaw)
    activeSystemRequests   = @($sysReqs)
}} | ConvertTo-Json -Depth 3 -Compress
";

        var (ok, stdOut, err) = await PowerController.RunRemotePowerShellAsync(profile, ps, 16, ct);
        if (!ok)
            return new SleepPolicyQueryResult(false, err, null);

        try
        {
            var policy = ParseSleepPolicyJson(stdOut);
            if (policy is null)
                return new SleepPolicyQueryResult(false, "Remote powercfg returned an empty policy.", null);
            return new SleepPolicyQueryResult(true, "Sleep policy refreshed.", policy);
        }
        catch (Exception ex)
        {
            return new SleepPolicyQueryResult(false, $"Could not parse powercfg policy: {ex.Message}", null);
        }
    }

    public async Task<SleepPolicyQueryResult> SetUnattendedSleepTimeoutAsync(PcProfile profile, int seconds, CancellationToken ct)
    {
        if (seconds is < 0 or > 86400)
            return new SleepPolicyQueryResult(false, "Unattended sleep timeout must be between 0 (Never) and 86400 seconds.", null);

        if (profile.UseAgent)
            return await _agentClient.SetUnattendedSleepAsync(profile, seconds, ct);

        string ps = $@"
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
# Unhide 'System unattended sleep timeout' in Windows Control Panel too for full visibility
& powercfg.exe /attributes {SubSleepGuid} {UnattendSleepGuid} -ATTRIB_HIDE 2>$null | Out-Null
& powercfg.exe /SETACVALUEINDEX SCHEME_CURRENT {SubSleepGuid} {UnattendSleepGuid} {seconds}
if ($LASTEXITCODE -ne 0) {{ throw ""powercfg /SETACVALUEINDEX failed (exit $LASTEXITCODE)"" }}
& powercfg.exe /SETDCVALUEINDEX SCHEME_CURRENT {SubSleepGuid} {UnattendSleepGuid} {seconds} 2>$null | Out-Null
& powercfg.exe /SETACTIVE SCHEME_CURRENT
if ($LASTEXITCODE -ne 0) {{ throw ""powercfg /SETACTIVE failed (exit $LASTEXITCODE)"" }}
Write-Output 'OK'
";

        var (ok, _, err) = await PowerController.RunRemotePowerShellAsync(profile, ps, 16, ct);
        if (!ok)
            return new SleepPolicyQueryResult(false, err, null);

        var verify = await QuerySleepPolicyAsync(profile, ct);
        if (!verify.Success || verify.Policy is null)
            return new SleepPolicyQueryResult(true, $"Set Unattended Sleep timeout to {FormatSleepDuration(seconds)}.", null);

        return new SleepPolicyQueryResult(
            true,
            $"Remote Unattended WoL Sleep timer set to {FormatSleepDuration(verify.Policy.UnattendedSleepSeconds)}.",
            verify.Policy);
    }

    // -------------------------------------------------------------------------
    // 3. Unit-Testable Parsers & Formatters
    // -------------------------------------------------------------------------

    public static int ParsePowerCfgAcSeconds(string rawPowerCfgOutput)
    {
        if (string.IsNullOrWhiteSpace(rawPowerCfgOutput)) return -1;
        Match m = PowerCfgAcIndexRegex().Match(rawPowerCfgOutput);
        if (!m.Success) return -1;
        return int.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.HexNumber, null, out int val)
            ? val
            : -1;
    }

    public static RemoteSleepPolicy? ParseSleepPolicyJson(string rawStdOut)
    {
        var policy = JsonSerializer.Deserialize<RemoteSleepPolicy>(
            PowerController.ExtractJsonObject(rawStdOut), JsonOptions);
        if (policy is not null)
        {
            policy.ActiveSystemRequests ??= [];
            policy.CapturedAt = DateTime.Now;
        }
        return policy;
    }

    public static string FormatSleepDuration(int seconds)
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

    private bool IsStillCurrentRun(CancellationToken ct)
    {
        lock (_gate)
            return _runCts is not null && _runCts.Token == ct && !ct.IsCancellationRequested;
    }

    private void SetState(KeepAwakeState state, string detail, DateTime? since)
    {
        lock (_gate)
            SetStateLocked(state, detail, since);
        StateChanged?.Invoke();
    }

    private void SetStateLocked(KeepAwakeState state, string detail, DateTime? since)
    {
        State = state;
        Detail = detail;
        ActiveSince = since;
    }

    private void EmitLog(LogLevel level, string msg)
        => LogAdded?.Invoke(new LogEntry(DateTime.Now, level, "Power", msg));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _runCts?.Cancel(); } catch { }
        try { _runCts?.Dispose(); } catch { }
    }
}
