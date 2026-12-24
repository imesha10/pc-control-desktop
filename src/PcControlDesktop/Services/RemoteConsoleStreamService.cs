using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PcControlDesktop.Interop;
using PcControlDesktop.Models;

namespace PcControlDesktop.Services;

public enum ConsoleDeltaKind
{
    Append,
    ReplaceLast,
    Clear
}

public sealed record ConsoleDeltaOp(ConsoleDeltaKind Kind, string Text);

public sealed record AnsiSegment(string Text, string? ForegroundHex, bool IsBold, bool IsDim);

public enum ConsoleStreamEventKind
{
    AppendLine,
    ReplaceLastLine,
    Clear,
    StatusMessage,
    Warning,
    SourceSwitched,
    StreamEnded
}

public sealed record ConsoleStreamEvent(ConsoleStreamEventKind Kind, string Text, ConsoleSourceKind? NewSourceKind = null);

public sealed record ConsoleResolveResult(bool Success, string Message, RemoteConsoleSource? Source);

/// <summary>
/// Discovers and live-streams console output for both PC-Control-launched apps and externally-launched
/// apps/services over SSH without ever disturbing or closing the remote process when the popup viewer closes.
///
/// Resolution order (zero hardcoding):
///   1. CapturedLog    — PC Control's %TEMP%\pccontrol-logs\&lt;id&gt;.log (if active for this run or app is stopped)
///   2. RedirectedLog  — Exact StdOut/StdErr DISK file discovered via remote process PEB handle inspection
///   3. LiveConsole    — Read-only Win32 AttachConsole + ReadConsoleOutputCharacterW (conhost &amp; Windows Terminal)
///   4. AppLogFile     — Most recently active .log file in working/app/config/logs/user folders
///   5. ServiceEventLog— Windows Application/System Event Log tail for Windows Services without log files
///   6. Unavailable    — Clear diagnostic explaining why + optional 1-click Restart via PC Control
/// </summary>
public sealed partial class RemoteConsoleStreamService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly AgentClient _agentClient;

    public RemoteConsoleStreamService(AgentClient? agentClient = null)
    {
        _agentClient = agentClient ?? AgentClient.Shared;
    }

    // Strips non-SGR CSI sequences (cursor moves, erase, private modes) and OSC sequences (window title)
    [GeneratedRegex(@"\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)|\x1B\[[0-9;?]*[A-LN-Za-ln-z~]|\x1B[@-Z\\-_]")]
    private static partial Regex NonColorAnsiRegex();

    [GeneratedRegex(@"\x1B\[([0-9;]*)m")]
    private static partial Regex SgrAnsiRegex();

    // -------------------------------------------------------------------------
    // 1. Multi-Tier Console Source Discovery (Single Fast SSH Call)
    // -------------------------------------------------------------------------

    public async Task<ConsoleResolveResult> ResolveConsoleSourceAsync(
        PcProfile profile,
        ConsoleTargetRequest target,
        CancellationToken ct)
    {
        if (profile.UseAgent)
            return await _agentClient.ResolveConsoleAsync(profile, target, ct);

        string safeId = target.ScriptService is not null
            ? RemoteServicesController.SanitizeSafeFileToken(target.ScriptService.Id)
            : string.Empty;
        string procName = !string.IsNullOrWhiteSpace(target.ProcessName)
            ? target.ProcessName.Trim()
            : (target.ScriptService?.ProcessName?.Trim() ?? string.Empty);
        string cmdMatch = !string.IsNullOrWhiteSpace(target.ProcessCommandMatch)
            ? target.ProcessCommandMatch.Trim()
            : (target.ScriptService?.ProcessCommandMatch?.Trim() ?? string.Empty);
        string workDir = !string.IsNullOrWhiteSpace(target.WorkingDirectory)
            ? target.WorkingDirectory.Trim()
            : (target.ScriptService?.WorkingDirectory?.Trim() ?? string.Empty);
        string winSvc = target.WindowsServiceName?.Trim() ?? string.Empty;
        int explicitPid = target.TargetPid ?? 0;

        if (await new PowerController().ResolveRemoteOsAsync(profile, ct) == RemoteOsKind.Linux)
        {
            string py = BuildLinuxResolveSourcePython(safeId, procName, cmdMatch, workDir, winSvc, explicitPid);
            string pyB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(py));
            var (lOk, lOut, lErr) = await PowerController.RunRemoteBashAsync(
                profile, $"python3 -c \"import base64; exec(base64.b64decode('{pyB64}').decode('utf-8'))\"", 18, ct);
            if (!lOk)
                return new ConsoleResolveResult(false, lErr, null);

            try
            {
                var lSrc = ParseConsoleSourceJson(lOut);
                return lSrc is null
                    ? new ConsoleResolveResult(false, "Remote console probe returned an empty response.", null)
                    : new ConsoleResolveResult(true, lSrc.Detail, lSrc);
            }
            catch (Exception ex)
            {
                return new ConsoleResolveResult(false, $"Could not parse remote console info: {ex.Message}", null);
            }
        }

        string ps = BuildResolveSourceScript(safeId, procName, cmdMatch, workDir, winSvc, explicitPid);
        var (ok, stdOut, err) = await PowerController.RunRemotePowerShellAsync(profile, ps, 20, ct);
        if (!ok)
            return new ConsoleResolveResult(false, err, null);

        try
        {
            var src = ParseConsoleSourceJson(stdOut);
            if (src is null)
                return new ConsoleResolveResult(false, "Remote console probe returned an empty response.", null);
            return new ConsoleResolveResult(true, src.Detail, src);
        }
        catch (Exception ex)
        {
            return new ConsoleResolveResult(false, $"Could not parse remote console info: {ex.Message}", null);
        }
    }

    public static RemoteConsoleSource? ParseConsoleSourceJson(string rawStdOut)
        => JsonSerializer.Deserialize<RemoteConsoleSource>(
            PowerController.ExtractJsonObject(rawStdOut), JsonOptions);

    private static string BuildResolveSourceScript(
        string safeId,
        string procName,
        string cmdMatch,
        string workDir,
        string winSvc,
        int explicitPid)
    {
        string safeIdEsc = PowerController.EscapePsSingleQuoted(safeId);
        string procEsc = PowerController.EscapePsSingleQuoted(procName);
        string matchEsc = PowerController.EscapePsSingleQuoted(cmdMatch);
        string dirEsc = PowerController.EscapePsSingleQuoted(workDir);
        string svcEsc = PowerController.EscapePsSingleQuoted(winSvc);

        const string pebInspectorCs = """
using System;
using System.Runtime.InteropServices;
using System.Text;

public static class PcControlPebProbe {
    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_BASIC_INFORMATION {
        public IntPtr Reserved1;
        public IntPtr PebBaseAddress;
        public IntPtr Reserved2_0;
        public IntPtr Reserved2_1;
        public IntPtr UniqueProcessId;
        public IntPtr Reserved3;
    }

    [DllImport("ntdll.dll")]
    static extern int NtQueryInformationProcess(IntPtr hProcess, int infoClass, ref PROCESS_BASIC_INFORMATION pbi, int len, out int retLen);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr baseAddr, byte[] buf, int size, out IntPtr read);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DuplicateHandle(IntPtr hSrcProc, IntPtr hSrc, IntPtr hDstProc, out IntPtr hDst, uint access, bool inherit, uint options);

    [DllImport("kernel32.dll")]
    static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    static extern uint GetFileType(IntPtr hFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetFinalPathNameByHandleW(IntPtr hFile, StringBuilder path, uint cch, uint flags);

    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr h);

    public static string Inspect(int pid) {
        IntPtr hProc = OpenProcess(0x0450, false, pid);
        if (hProc == IntPtr.Zero) return "0||";
        try {
            PROCESS_BASIC_INFORMATION pbi = new PROCESS_BASIC_INFORMATION();
            int retLen;
            if (NtQueryInformationProcess(hProc, 0, ref pbi, Marshal.SizeOf(pbi), out retLen) != 0)
                return "0||";

            byte[] ptrBuf = new byte[8];
            IntPtr bytesRead;
            if (!ReadProcessMemory(hProc, IntPtr.Add(pbi.PebBaseAddress, 0x20), ptrBuf, 8, out bytesRead))
                return "0||";
            IntPtr procParams = (IntPtr)BitConverter.ToInt64(ptrBuf, 0);
            if (procParams == IntPtr.Zero) return "0||";

            byte[] block = new byte[0x40];
            if (!ReadProcessMemory(hProc, procParams, block, block.Length, out bytesRead))
                return "0||";

            long consoleH = BitConverter.ToInt64(block, 0x10);
            IntPtr hOut = (IntPtr)BitConverter.ToInt64(block, 0x28);
            IntPtr hErr = (IntPtr)BitConverter.ToInt64(block, 0x30);

            bool hasConsole = (consoleH != 0 && consoleH != -1 && consoleH != -2 && consoleH != -3);
            string outPath = TryGetDiskPath(hProc, hOut);
            string errPath = TryGetDiskPath(hProc, hErr);
            return (hasConsole ? "1" : "0") + "|" + outPath + "|" + errPath;
        } catch {
            return "0||";
        } finally {
            CloseHandle(hProc);
        }
    }

    static string TryGetDiskPath(IntPtr hProc, IntPtr remoteHandle) {
        if (remoteHandle == IntPtr.Zero || remoteHandle == new IntPtr(-1)) return "";
        IntPtr local;
        if (!DuplicateHandle(hProc, remoteHandle, GetCurrentProcess(), out local, 0, false, 2))
            return "";
        try {
            if (GetFileType(local) != 1) return "";
            StringBuilder sb = new StringBuilder(1024);
            uint len = GetFinalPathNameByHandleW(local, sb, (uint)sb.Capacity, 0);
            if (len == 0) return "";
            string p = sb.ToString();
            if (p.StartsWith(@"\\?\")) p = p.Substring(4);
            if (p.EndsWith(@"\NUL", StringComparison.OrdinalIgnoreCase)) return "";
            return p;
        } finally {
            CloseHandle(local);
        }
    }
}
""";

        string pebCsB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(pebInspectorCs));

        return $@"
$ProgressPreference = 'SilentlyContinue'
$ErrorActionPreference = 'Continue'

function Resolve-UserPath([string]$p) {{
    if ([string]::IsNullOrWhiteSpace($p)) {{ return '' }}
    $expanded = [Environment]::ExpandEnvironmentVariables($p.Trim())
    if ($expanded -eq '~') {{ return $env:USERPROFILE }}
    if ($expanded.StartsWith('~/') -or $expanded.StartsWith('~\')) {{
        return Join-Path $env:USERPROFILE $expanded.Substring(2)
    }}
    return $expanded
}}

$safeId = '{safeIdEsc}'
$procName = '{procEsc}'
$cmdMatch = '{matchEsc}'
$workDirRaw = '{dirEsc}'
$winSvcName = '{svcEsc}'
$explicitPid = {explicitPid}

$curSession = (Get-Process -Id $PID).SessionId
$interactiveActive = $false
try {{
    $q = (& quser.exe 2>$null) -join ""`n""
    $interactiveActive = ($q -match 'console' -and $q -match 'Active')
}} catch {{}}

$capturedLog = ''
if ($safeId) {{
    $candCap = Join-Path (Join-Path $env:TEMP 'pccontrol-logs') ""$safeId.log""
    if (Test-Path -LiteralPath $candCap -PathType Leaf) {{ $capturedLog = $candCap }}
}}

$allProcs = @(Get-CimInstance -ClassName Win32_Process -ErrorAction SilentlyContinue)
$procById = @{{}}
foreach ($pr in $allProcs) {{ $procById[[int]$pr.ProcessId] = $pr }}

$matched = @()
$serviceActualName = $winSvcName
$serviceExeDir = ''

if ($winSvcName) {{
    $svc = Get-CimInstance -ClassName Win32_Service -Filter (""Name='"" + ($winSvcName -replace ""'"",""''"") + ""'"") -ErrorAction SilentlyContinue
    if (-not $svc -and $winSvcName -eq 'SunshineService') {{
        $svc = Get-CimInstance -ClassName Win32_Service -Filter ""Name='SunshineSvc'"" -ErrorAction SilentlyContinue
    }}
    if ($svc) {{
        $serviceActualName = [string]$svc.Name
        if ($svc.PathName) {{
            $pn = [string]$svc.PathName
            $exePath = if ($pn -match '^""([^""]+)""') {{ $Matches[1] }} else {{ $pn.Trim().Split(' ')[0] }}
            if ($exePath) {{
                $serviceExeDir = Split-Path -Path $exePath -Parent
            }}
        }}
        if ($svc.ProcessId -gt 0 -and $procById.ContainsKey([int]$svc.ProcessId)) {{
            $matched = @($procById[[int]$svc.ProcessId])
            # Also include direct child processes of service wrapper (e.g. sunshinesvc -> sunshine)
            $kids = @($allProcs | Where-Object {{ [int]$_.ParentProcessId -eq [int]$svc.ProcessId }})
            if ($kids.Count -gt 0) {{ $matched = @($kids) + $matched }}
        }}
    }}
}} elseif ($explicitPid -gt 0 -and $procById.ContainsKey($explicitPid)) {{
    $matched = @($procById[$explicitPid])
}} else {{
    $targetExe = $procName
    if ($targetExe -and -not $targetExe.EndsWith('.exe', [StringComparison]::OrdinalIgnoreCase)) {{ $targetExe = ""$targetExe.exe"" }}
    $matched = @($allProcs | Where-Object {{
        $nameOk = [string]::IsNullOrWhiteSpace($targetExe) -or ($_.Name -ieq $targetExe)
        $cmdOk = [string]::IsNullOrWhiteSpace($cmdMatch) -or ($_.CommandLine -and $_.CommandLine.IndexOf($cmdMatch, [StringComparison]::OrdinalIgnoreCase) -ge 0)
        $nameOk -and $cmdOk
    }})
}}

$isRunning = ($matched.Count -gt 0)
$primaryProc = if ($isRunning) {{ $matched[0] }} else {{ $null }}
$primaryPid = if ($primaryProc) {{ [int]$primaryProc.ProcessId }} else {{ 0 }}
$primarySession = if ($primaryProc) {{ [int]$primaryProc.SessionId }} else {{ 0 }}
$procStartUtc = [DateTime]::MinValue
if ($primaryProc -and $primaryProc.CreationDate) {{
    try {{ $procStartUtc = ([DateTime]$primaryProc.CreationDate).ToUniversalTime() }} catch {{}}
}}

# Inspect PEB StdOut / StdErr & ConsoleHandle on matched PIDs + parent wrapper
$pebDiskLog = ''
$hasConsole = $false
$consolePid = $primaryPid
$consoleSession = $primarySession

if ($isRunning) {{
    try {{
        $cs = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{pebCsB64}'))
        Add-Type -TypeDefinition $cs -ErrorAction SilentlyContinue
        $inspectQueue = New-Object System.Collections.Generic.List[object]
        foreach ($m in $matched) {{ $inspectQueue.Add($m) }}
        foreach ($m in $matched) {{
            $ppid = [int]$m.ParentProcessId
            if ($ppid -gt 4 -and $procById.ContainsKey($ppid)) {{
                $parent = $procById[$ppid]
                if ($parent.Name -match '^(cmd|powershell|pwsh)\.exe$') {{
                    $inspectQueue.Add($parent)
                }}
            }}
        }}
        $checked = @{{}}
        foreach ($item in $inspectQueue) {{
            $id = [int]$item.ProcessId
            if ($checked.ContainsKey($id)) {{ continue }}
            $checked[$id] = $true
            $res = [PcControlPebProbe]::Inspect($id)
            $parts = $res.Split('|')
            if ($parts.Length -ge 3) {{
                $cFlag = ($parts[0] -eq '1')
                $outP = $parts[1]
                $errP = $parts[2]
                if (-not $pebDiskLog -and $outP -and (Test-Path -LiteralPath $outP -PathType Leaf)) {{ $pebDiskLog = $outP }}
                if (-not $pebDiskLog -and $errP -and (Test-Path -LiteralPath $errP -PathType Leaf)) {{ $pebDiskLog = $errP }}
                if (-not $hasConsole -and $cFlag) {{
                    $hasConsole = $true
                    $consolePid = $id
                    $consoleSession = [int]$item.SessionId
                }}
            }}
        }}
    }} catch {{}}
}}

# Generic active .log discovery in working/exe/parent-of-tools + common log subfolders
$candidateDirs = New-Object System.Collections.Generic.List[string]
function Add-SearchDir([string]$d) {{
    if (-not $d) {{ return }}
    if (-not (Test-Path -LiteralPath $d -PathType Container)) {{ return }}
    $full = (Get-Item -LiteralPath $d -ErrorAction SilentlyContinue).FullName
    if (-not $full) {{ return }}
    if ($candidateDirs -notcontains $full) {{ $candidateDirs.Add($full) }}
    $leaf = Split-Path -Path $full -Leaf
    if ($leaf -match '^(tools|bin|scripts|app|x64|Release|Debug|server)$') {{
        $parent = Split-Path -Path $full -Parent
        if ($parent -and (Test-Path -LiteralPath $parent -PathType Container) -and ($candidateDirs -notcontains $parent)) {{
            $candidateDirs.Add($parent)
        }}
    }}
}}

if ($workDirRaw) {{ Add-SearchDir (Resolve-UserPath $workDirRaw) }}
if ($serviceExeDir) {{ Add-SearchDir $serviceExeDir }}
if ($primaryProc -and $primaryProc.ExecutablePath) {{
    $exeDir = Split-Path -Path $primaryProc.ExecutablePath -Parent
    if ($exeDir -and -not $exeDir.StartsWith([Environment]::GetFolderPath('Windows'), [StringComparison]::OrdinalIgnoreCase)) {{
        Add-SearchDir $exeDir
    }}
}}

$discoveredLogs = @()
foreach ($baseDir in $candidateDirs) {{
    $discoveredLogs += @(Get-ChildItem -LiteralPath $baseDir -Filter '*.log' -File -ErrorAction SilentlyContinue)
    foreach ($sub in @('logs','log','config','user','data')) {{
        $sd = Join-Path $baseDir $sub
        if (Test-Path -LiteralPath $sd -PathType Container) {{
            $discoveredLogs += @(Get-ChildItem -LiteralPath $sd -Filter '*.log' -File -ErrorAction SilentlyContinue)
        }}
    }}
}}

$bestAppLog = ''
if ($discoveredLogs.Count -gt 0) {{
    $sortedLogs = @($discoveredLogs | Sort-Object LastWriteTimeUtc -Descending)
    if ($isRunning -and $procStartUtc -gt [DateTime]::MinValue) {{
        $fresh = $sortedLogs | Where-Object {{ $_.LastWriteTimeUtc -ge $procStartUtc.AddMinutes(-2) }} | Select-Object -First 1
        if ($fresh) {{ $bestAppLog = $fresh.FullName }}
    }}
    if (-not $bestAppLog) {{
        $bestAppLog = $sortedLogs[0].FullName
    }}
}}

# Choose best console source tier
$sourceKind = 'Unavailable'
$logPath = ''
$fallbackPath = $bestAppLog
$detail = ''

$capturedIsFreshForRun = $false
if ($capturedLog) {{
    if ($pebDiskLog -and ($pebDiskLog -ieq $capturedLog)) {{
        $capturedIsFreshForRun = $true
    }} elseif ($isRunning -and $procStartUtc -gt [DateTime]::MinValue) {{
        try {{
            $lw = (Get-Item -LiteralPath $capturedLog).LastWriteTimeUtc
            if ($lw -ge $procStartUtc.AddSeconds(-5)) {{ $capturedIsFreshForRun = $true }}
        }} catch {{}}
    }}
}}

if ($isRunning) {{
    if ($capturedIsFreshForRun) {{
        $sourceKind = 'CapturedLog'
        $logPath = $capturedLog
        $detail = ""Live PC Control stdout/stderr stream (PID $primaryPid)""
    }} elseif ($pebDiskLog) {{
        $sourceKind = 'RedirectedLog'
        $logPath = $pebDiskLog
        $detail = ""Auto-detected process stdout/stderr file (PID $primaryPid)""
    }} elseif ($hasConsole -and ($consoleSession -eq $curSession -or ($consoleSession -gt 0 -and $interactiveActive))) {{
        $sourceKind = 'LiveConsole'
        $primaryPid = $consolePid
        $primarySession = $consoleSession
        $detail = ""Attached to live remote console buffer (PID $consolePid · Session $consoleSession)""
    }} elseif ($bestAppLog) {{
        $sourceKind = 'AppLogFile'
        $logPath = $bestAppLog
        $detail = ""Live tailing app log: $(Split-Path -Path $bestAppLog -Leaf)""
    }} elseif ($winSvcName) {{
        $sourceKind = 'ServiceEventLog'
        $detail = ""Windows Event Log stream for $serviceActualName""
    }} else {{
        $sourceKind = 'Unavailable'
        $detail = ""PID $primaryPid is running externally without an interactive console window or log file.""
    }}
}} else {{
    if ($capturedLog) {{
        $sourceKind = 'CapturedLog'
        $logPath = $capturedLog
        $detail = 'Last captured PC Control launcher log (app is stopped — watching for next Start)'
    }} elseif ($bestAppLog) {{
        $sourceKind = 'AppLogFile'
        $logPath = $bestAppLog
        $detail = ""Latest app log (stopped): $(Split-Path -Path $bestAppLog -Leaf)""
    }} elseif ($winSvcName) {{
        $sourceKind = 'ServiceEventLog'
        $detail = ""Recent Windows Event Log entries for $serviceActualName""
    }} else {{
        $sourceKind = 'Unavailable'
        $detail = 'App is currently stopped and no log output has been captured yet.'
    }}
}}

[PSCustomObject]@{{
    sourceKind               = $sourceKind
    isRunning                = $isRunning
    targetPid                = $primaryPid
    targetSessionId          = $primarySession
    currentSessionId         = $curSession
    interactiveSessionActive = $interactiveActive
    logFilePath              = $logPath
    fallbackLogPath          = $fallbackPath
    serviceName              = $serviceActualName
    detail                   = $detail
}} | ConvertTo-Json -Compress
";
    }

    // -------------------------------------------------------------------------
    // 2. Persistent Live Streaming over Dedicated SSH Viewer Process
    // -------------------------------------------------------------------------

    /// <summary>
    /// Runs a live read-only console stream until <paramref name="ct"/> is cancelled.
    /// Cancelling kills ONLY the local ssh.exe viewer (via ChildProcessJob); the remote app/service
    /// is never closed or sent Ctrl+C.
    /// </summary>
    private static string BuildLinuxResolveSourcePython(
        string safeId,
        string procName,
        string cmdMatch,
        string workDir,
        string unitName,
        int explicitPid)
    {
        string cfgJson = JsonSerializer.Serialize(new
        {
            safeId,
            procName,
            cmdMatch,
            workDir,
            unitName,
            explicitPid
        });
        string cfgB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(cfgJson));

        return $@"
import base64, glob, json, os, subprocess

cfg = json.loads(base64.b64decode('{cfgB64}').decode('utf-8'))
safe_id = cfg['safeId']
proc_name = cfg['procName'].strip().lower()
cmd_match = cfg['cmdMatch'].strip().lower()
work_dir_raw = cfg['workDir'].strip()
unit_name = cfg['unitName'].strip()
explicit_pid = int(cfg['explicitPid'] or 0)
user = os.environ.get('USER') or str(os.getuid())
log_dir = f'/tmp/pccontrol-logs-{{user}}'

def resolve_dir(p):
    if not p: return ''
    if p == '~': return os.path.expanduser('~')
    if p.startswith('~/'): return os.path.expanduser(p)
    return os.path.expandvars(p)

if unit_name:
    is_user = unit_name.startswith('user:')
    real_unit = unit_name[5:] if is_user else unit_name
    cmd = ['systemctl'] + (['--user'] if is_user else []) + ['show', real_unit, '-p', 'ActiveState,MainPID', '--value']
    try:
        vals = subprocess.check_output(cmd, stderr=subprocess.DEVNULL, text=True, timeout=4).splitlines()
        active = vals[0].strip() if vals else ''
        pid = int(vals[1].strip()) if len(vals) > 1 and vals[1].strip().isdigit() else 0
    except Exception:
        active, pid = '', 0
    is_running = (active == 'active')
    scope_lbl = 'user ' if is_user else ''
    print(json.dumps({{
        'sourceKind': 'ServiceEventLog',
        'isRunning': is_running,
        'targetPid': pid,
        'targetSessionId': 0,
        'currentSessionId': 0,
        'interactiveSessionActive': False,
        'logFilePath': '',
        'fallbackLogPath': '',
        'serviceName': unit_name,
        'detail': f'Live systemd {{scope_lbl}}journalctl stream for {{real_unit}}'
    }}))
    raise SystemExit(0)

# Locate captured launcher log
cap_log = ''
if safe_id:
    cand = os.path.join(log_dir, f'{{safe_id}}.log')
    if os.path.isfile(cand):
        cap_log = cand

# Match live processes
matched = []
for pdir in glob.glob('/proc/[0-9]*'):
    try:
        pid = int(os.path.basename(pdir))
        comm = open(os.path.join(pdir, 'comm'), encoding='utf-8', errors='replace').read().strip()
        raw_cmd = open(os.path.join(pdir, 'cmdline'), 'rb').read().replace(b'\x00', b' ').decode('utf-8', errors='replace').strip()
        stat_ctime = os.stat(pdir).st_mtime
    except OSError:
        continue
    if explicit_pid > 0:
        if pid == explicit_pid:
            matched.append((pid, comm, raw_cmd, stat_ctime))
            break
    else:
        cl = raw_cmd.lower()
        name_ok = (not proc_name) or (comm.lower() == proc_name) or (proc_name == 'python3' and comm.lower().startswith('python')) or (proc_name == 'python' and comm.lower().startswith('python'))
        cmd_ok = (not cmd_match) or (cmd_match in cl)
        cap_ok = bool(safe_id) and (f'{{safe_id}}.sh' in cl)
        if (name_ok and cmd_ok and (proc_name or cmd_match)) or cap_ok:
            matched.append((pid, comm, raw_cmd, stat_ctime))

is_running = len(matched) > 0
primary_pid = matched[0][0] if is_running else 0
proc_mtime = matched[0][3] if is_running else 0.0

# Inspect /proc/<pid>/fd/1 & fd/2 for redirected regular disk file
redir_log = ''
if is_running:
    for pid, _c, _r, _t in matched:
        for fdn in ('1', '2'):
            try:
                tgt = os.readlink(f'/proc/{{pid}}/fd/{{fdn}}')
                if tgt.startswith('/') and not tgt.startswith(('/dev/', '/proc/', '/sys/')) and os.path.isfile(tgt):
                    redir_log = tgt
                    break
            except OSError:
                pass
        if redir_log:
            break

# Discover latest .log file in working directory / common subfolders
cand_logs = []
wd = resolve_dir(work_dir_raw)
if wd and os.path.isdir(wd):
    for d in [wd] + [os.path.join(wd, s) for s in ('logs', 'log', 'data')]:
        if os.path.isdir(d):
            for fp in glob.glob(os.path.join(d, '*.log')):
                if os.path.isfile(fp):
                    try:
                        cand_logs.append((os.path.getmtime(fp), fp))
                    except OSError:
                        pass
cand_logs.sort(reverse=True)
best_log = cand_logs[0][1] if cand_logs else ''

cap_fresh = False
if cap_log:
    try:
        cap_fresh = (redir_log == cap_log) or (is_running and os.path.getmtime(cap_log) >= proc_mtime - 5.0)
    except OSError:
        cap_fresh = False

if is_running:
    if cap_fresh:
        kind, path, detail = 'CapturedLog', cap_log, f'Live PC Control stdout/stderr stream (PID {{primary_pid}})'
    elif redir_log:
        kind, path, detail = 'RedirectedLog', redir_log, f'Auto-detected process stdout/stderr file (PID {{primary_pid}})'
    elif best_log:
        kind, path, detail = 'AppLogFile', best_log, f'Live tailing app log: {{os.path.basename(best_log)}}'
    else:
        kind, path, detail = 'Unavailable', '', f'PID {{primary_pid}} is running without a captured log file.'
else:
    if cap_log:
        kind, path, detail = 'CapturedLog', cap_log, 'Last captured PC Control launcher log (app is stopped — watching for next Start)'
    elif best_log:
        kind, path, detail = 'AppLogFile', best_log, f'Latest app log (stopped): {{os.path.basename(best_log)}}'
    else:
        kind, path, detail = 'Unavailable', '', 'App is currently stopped and no log output has been captured yet.'

print(json.dumps({{
    'sourceKind': kind,
    'isRunning': is_running,
    'targetPid': primary_pid,
    'targetSessionId': 0,
    'currentSessionId': 0,
    'interactiveSessionActive': False,
    'logFilePath': path,
    'fallbackLogPath': best_log,
    'serviceName': '',
    'detail': detail
}}))
";
    }

    private static string BuildLinuxFileTailStreamPython(string logFilePath, bool isRunning)
    {
        string pathB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(logFilePath));
        double pollSec = isRunning ? 0.15 : 0.4;
        return $@"
import base64, os, sys, time

path = base64.b64decode('{pathB64}').decode('utf-8')
POLL = {pollSec.ToString(System.Globalization.CultureInfo.InvariantCulture)}
MAX_INIT = 131072
offset = 0
initialized = False

def send_frame(code, text):
    b64 = base64.b64encode(text.encode('utf-8', errors='replace')).decode('ascii')
    sys.stdout.write(f'{{code}}:{{b64}}\n')
    sys.stdout.flush()

while True:
    if os.path.isfile(path):
        try:
            with open(path, 'rb') as f:
                f.seek(0, os.SEEK_END)
                length = f.tell()
                if not initialized:
                    initialized = True
                    if length > MAX_INIT:
                        offset = length - MAX_INIT
                        f.seek(offset)
                        while offset < length:
                            ch = f.read(1)
                            offset += 1
                            if ch == b'\n':
                                break
                        send_frame('M', 'Showing last 128 KB — live streaming new output')
                elif length < offset:
                    offset = 0
                    sys.stdout.write('C:\n')
                    sys.stdout.flush()
                    send_frame('M', 'Log file restarted — streaming fresh run')
                if length > offset:
                    f.seek(offset)
                    chunk = f.read(min(16384, length - offset))
                    if chunk:
                        offset += len(chunk)
                        send_frame('K', chunk.decode('utf-8', errors='replace'))
        except OSError:
            pass
    time.sleep(POLL)
";
    }

    private static string BuildLinuxJournalStreamPython(string unitName)
    {
        string unitB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(unitName));
        return $@"
import base64, subprocess, sys

raw_unit = base64.b64decode('{unitB64}').decode('utf-8').strip()
is_user = raw_unit.startswith('user:')
unit = raw_unit[5:] if is_user else raw_unit

def send_frame(code, text):
    b64 = base64.b64encode(text.encode('utf-8', errors='replace')).decode('ascii')
    sys.stdout.write(f'{{code}}:{{b64}}\n')
    sys.stdout.flush()

send_frame('M', f'Streaming journalctl for {{unit}}')
cmd = ['journalctl', '--user', '-u', unit, '-n', '120', '-f', '--no-pager'] if is_user else ['journalctl', '-u', unit, '-n', '120', '-f', '--no-pager']
try:
    proc = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, bufsize=1)
    for line in proc.stdout:
        send_frame('L', line.rstrip('\r\n'))
    proc.wait()
except Exception as exc:
    send_frame('E', str(exc))
";
    }

    public async Task RunStreamAsync(
        PcProfile profile,
        RemoteConsoleSource source,
        Action<ConsoleStreamEvent> onEvent,
        CancellationToken ct)
    {
        if (profile.UseAgent)
        {
            await _agentClient.StreamConsoleAsync(profile, source, onEvent, ct);
            return;
        }

        bool isLinux = await new PowerController(_agentClient).ResolveRemoteOsAsync(profile, ct) == RemoteOsKind.Linux;
        ProcessStartInfo? psi;
        string? stdInLine = null;
        string err;

        if (isLinux)
        {
            string pyScript = source.Kind switch
            {
                ConsoleSourceKind.CapturedLog or ConsoleSourceKind.RedirectedLog or ConsoleSourceKind.AppLogFile
                    => BuildLinuxFileTailStreamPython(source.LogFilePath, source.IsRunning),
                ConsoleSourceKind.ServiceEventLog
                    => BuildLinuxJournalStreamPython(source.ServiceName),
                _ => string.Empty
            };

            if (string.IsNullOrWhiteSpace(pyScript))
            {
                onEvent(new ConsoleStreamEvent(ConsoleStreamEventKind.StreamEnded, source.Detail));
                return;
            }

            (psi, err) = PowerController.CreateStreamingLinuxPythonStartInfo(profile, pyScript);
        }
        else
        {
            string psScript = source.Kind switch
            {
                ConsoleSourceKind.CapturedLog or ConsoleSourceKind.RedirectedLog or ConsoleSourceKind.AppLogFile
                    => BuildFileTailStreamScript(source.LogFilePath, source.IsRunning),
                ConsoleSourceKind.LiveConsole
                    => BuildLiveConsoleAttachStreamScript(source.TargetPid, source.TargetSessionId, source.FallbackLogPath),
                ConsoleSourceKind.ServiceEventLog
                    => BuildServiceEventLogStreamScript(source.ServiceName),
                _ => string.Empty
            };

            if (string.IsNullOrWhiteSpace(psScript))
            {
                onEvent(new ConsoleStreamEvent(ConsoleStreamEventKind.StreamEnded, source.Detail));
                return;
            }

            (psi, stdInLine, err) = PowerController.CreateStreamingPowerShellStartInfo(profile, psScript);
        }

        if (psi is null)
        {
            onEvent(new ConsoleStreamEvent(ConsoleStreamEventKind.Warning, err));
            onEvent(new ConsoleStreamEvent(ConsoleStreamEventKind.StreamEnded, err));
            return;
        }

        using var job = new ChildProcessJob();
        Process? proc = null;
        var chunkSplitter = new ConsoleChunkLineSplitter();
        var stdErrLines = new List<string>();

        try
        {
            proc = Process.Start(psi);
            if (proc is null)
            {
                onEvent(new ConsoleStreamEvent(ConsoleStreamEventKind.Warning, "Could not start ssh.exe."));
                return;
            }
            job.TryAddProcess(proc);

            if (stdInLine is not null)
            {
                try
                {
                    await proc.StandardInput.WriteLineAsync(stdInLine.AsMemory(), ct);
                    await proc.StandardInput.FlushAsync(ct);
                }
                finally
                {
                    try { proc.StandardInput.Close(); } catch { }
                }
            }

            // Read stderr concurrently so SSH never deadlocks on a full stderr pipe
            Task errTask = Task.Run(async () =>
            {
                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        string? errLine = await proc.StandardError.ReadLineAsync(ct);
                        if (errLine is null) break;
                        lock (stdErrLines)
                        {
                            if (stdErrLines.Count < 40) stdErrLines.Add(errLine);
                        }
                    }
                }
                catch { }
            }, CancellationToken.None);

            using var reg = ct.Register(() =>
            {
                try
                {
                    if (!proc.HasExited)
                        proc.Kill(entireProcessTree: true);
                }
                catch { }
            });

            while (!ct.IsCancellationRequested)
            {
                string? frame = await proc.StandardOutput.ReadLineAsync(ct);
                if (frame is null) break;
                DispatchFrame(frame, chunkSplitter, onEvent);
            }

            // Flush any trailing partial chunk line when stream ends normally
            foreach (var op in chunkSplitter.FlushTrailing())
            {
                onEvent(op.Kind == ConsoleDeltaKind.ReplaceLast
                    ? new ConsoleStreamEvent(ConsoleStreamEventKind.ReplaceLastLine, op.Text)
                    : new ConsoleStreamEvent(ConsoleStreamEventKind.AppendLine, op.Text));
            }

            try { await errTask.WaitAsync(TimeSpan.FromMilliseconds(500)); } catch { }

            if (!ct.IsCancellationRequested)
            {
                string errSummary;
                lock (stdErrLines)
                {
                    string rawErr = string.Join("\n", stdErrLines);
                    errSummary = string.IsNullOrWhiteSpace(rawErr)
                        ? string.Empty
                        : PowerController.FormatRemoteError(rawErr);
                }

                if (!string.IsNullOrWhiteSpace(errSummary) && !proc.HasExited || (proc.HasExited && proc.ExitCode != 0 && !string.IsNullOrWhiteSpace(errSummary)))
                {
                    onEvent(new ConsoleStreamEvent(ConsoleStreamEventKind.Warning, errSummary));
                }
                onEvent(new ConsoleStreamEvent(ConsoleStreamEventKind.StreamEnded, "Stream disconnected."));
            }
        }
        catch (OperationCanceledException)
        {
            // User closed popup terminal or clicked Reconnect — normal clean stop!
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                onEvent(new ConsoleStreamEvent(ConsoleStreamEventKind.Warning, $"Stream error: {ex.Message}"));
                onEvent(new ConsoleStreamEvent(ConsoleStreamEventKind.StreamEnded, ex.Message));
            }
        }
        finally
        {
            if (proc is not null)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                proc.Dispose();
            }
        }
    }

    private static void DispatchFrame(
        string frame,
        ConsoleChunkLineSplitter chunkSplitter,
        Action<ConsoleStreamEvent> onEvent)
    {
        if (frame.Length < 2 || frame[1] != ':')
            return;

        char code = frame[0];
        string payload = frame.Length > 2 ? frame[2..] : string.Empty;

        if (code == 'C')
        {
            chunkSplitter.Reset();
            onEvent(new ConsoleStreamEvent(ConsoleStreamEventKind.Clear, string.Empty));
            return;
        }

        string decoded;
        try
        {
            decoded = Encoding.UTF8.GetString(Convert.FromBase64String(payload));
        }
        catch
        {
            return;
        }

        switch (code)
        {
            case 'K':
                foreach (var op in chunkSplitter.PushChunk(decoded))
                {
                    onEvent(op.Kind == ConsoleDeltaKind.ReplaceLast
                        ? new ConsoleStreamEvent(ConsoleStreamEventKind.ReplaceLastLine, op.Text)
                        : new ConsoleStreamEvent(ConsoleStreamEventKind.AppendLine, op.Text));
                }
                break;
            case 'L':
                onEvent(new ConsoleStreamEvent(ConsoleStreamEventKind.AppendLine, decoded));
                break;
            case 'R':
                onEvent(new ConsoleStreamEvent(ConsoleStreamEventKind.ReplaceLastLine, decoded));
                break;
            case 'M':
                onEvent(new ConsoleStreamEvent(ConsoleStreamEventKind.StatusMessage, decoded));
                break;
            case 'E':
                onEvent(new ConsoleStreamEvent(ConsoleStreamEventKind.Warning, decoded));
                break;
            case 'S':
                if (Enum.TryParse<ConsoleSourceKind>(decoded, ignoreCase: true, out var newKind))
                    onEvent(new ConsoleStreamEvent(ConsoleStreamEventKind.SourceSwitched, decoded, newKind));
                break;
        }
    }

    private static string BuildFileTailStreamScript(string logFilePath, bool isRunning)
    {
        string pathEsc = PowerController.EscapePsSingleQuoted(logFilePath);
        int pollMs = isRunning ? 150 : 400;
        return $@"
$ProgressPreference = 'SilentlyContinue'
$ErrorActionPreference = 'Continue'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

function Send-Frame([string]$code, [string]$text) {{
    $b64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($text))
    [Console]::Out.WriteLine(""$($code):$b64"")
    [Console]::Out.Flush()
}}

$path = '{pathEsc}'
$maxInitialBytes = 131072
$offset = [long]0
$initialized = $false

while ($true) {{
    if (Test-Path -LiteralPath $path -PathType Leaf) {{
        try {{
            $fs = [System.IO.FileStream]::new(
                $path,
                [System.IO.FileMode]::Open,
                [System.IO.FileAccess]::Read,
                [System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete)
            try {{
                $len = $fs.Length
                if (-not $initialized) {{
                    $initialized = $true
                    if ($len -gt $maxInitialBytes) {{
                        $offset = $len - $maxInitialBytes
                        $fs.Seek($offset, [System.IO.SeekOrigin]::Begin) | Out-Null
                        # Advance past partial first line cleanly
                        while ($fs.Position -lt $len) {{
                            $b = $fs.ReadByte()
                            if ($b -eq 10) {{ break }}
                        }}
                        $offset = $fs.Position
                        Send-Frame 'M' 'Showing last 128 KB — live streaming new output'
                    }}
                }} elseif ($len -lt $offset) {{
                    # File was recreated or truncated (e.g. user clicked Restart!)
                    $offset = [long]0
                    [Console]::Out.WriteLine('C:')
                    [Console]::Out.Flush()
                    Send-Frame 'M' 'Log file restarted — streaming fresh run'
                }}

                if ($len -gt $offset) {{
                    $fs.Seek($offset, [System.IO.SeekOrigin]::Begin) | Out-Null
                    $toRead = [int][Math]::Min(16384, $len - $offset)
                    $buf = New-Object byte[] $toRead
                    $read = $fs.Read($buf, 0, $toRead)
                    if ($read -gt 0) {{
                        $offset += $read
                        $chunk = [Text.Encoding]::UTF8.GetString($buf, 0, $read)
                        Send-Frame 'K' $chunk
                    }}
                }}
            }} finally {{
                $fs.Dispose()
            }}
        }} catch {{
            # Brief lock during file rotation; retry next tick
        }}
    }}
    Start-Sleep -Milliseconds {pollMs}
}}
";
    }

    private static string BuildLiveConsoleAttachStreamScript(int targetPid, int targetSessionId, string fallbackLogPath)
    {
        string fallbackEsc = PowerController.EscapePsSingleQuoted(fallbackLogPath ?? string.Empty);

        // C# 5.0 read-only AttachConsole streamer.
        // Watches watcherPid (the SSH powershell host) every 220ms: the moment the user closes the popup
        // terminal, watcherPid exits -> this helper calls FreeConsole(), deletes the temp stream file, and
        // exits cleanly without EVER sending Ctrl+C or closing targetPid!
        const string conStreamCs = """
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

public static class PcControlConStream {
    [StructLayout(LayoutKind.Sequential)] public struct COORD { public short X; public short Y; }
    [StructLayout(LayoutKind.Sequential)] public struct SMALL_RECT { public short Left; public short Top; public short Right; public short Bottom; }
    [StructLayout(LayoutKind.Sequential)] public struct CSBI {
        public COORD dwSize;
        public COORD dwCursorPosition;
        public short wAttributes;
        public SMALL_RECT srWindow;
        public COORD dwMaximumWindowSize;
    }

    [DllImport("kernel32.dll", SetLastError = true)] static extern bool FreeConsole();
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool AttachConsole(int dwProcessId);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr GetStdHandle(int nStdHandle);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetConsoleScreenBufferInfo(IntPtr hOut, out CSBI info);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool ReadConsoleOutputCharacterW(IntPtr hOut, char[] buf, uint len, COORD coord, out uint read);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetExitCodeProcess(IntPtr hProc, out uint code);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

    static bool IsPidAlive(int pid) {
        if (pid <= 0) return false;
        IntPtr h = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (h == IntPtr.Zero) return false;
        try {
            uint code;
            return GetExitCodeProcess(h, out code) && code == 259; // STILL_ACTIVE
        } finally {
            CloseHandle(h);
        }
    }

    static string EncodeFrame(string code, string text) {
        return code + ":" + Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
    }

    static string[] ReadBufferLines(IntPtr hOut, out bool ok) {
        CSBI info;
        if (!GetConsoleScreenBufferInfo(hOut, out info)) {
            ok = false;
            return new string[0];
        }
        ok = true;
        int width = info.dwSize.X;
        int height = info.dwSize.Y;
        if (width <= 0 || height <= 0) return new string[0];

        int maxRow = Math.Min((int)info.dwCursorPosition.Y, height - 1);
        int winBottom = Math.Min((int)info.srWindow.Bottom, height - 1);
        int scanEnd = Math.Max(maxRow, winBottom);
        int startRow = Math.Max(0, scanEnd - 1500);
        int rowCount = scanEnd - startRow + 1;

        char[] rowBuf = new char[width];
        string[] raw = new string[rowCount];
        int lastNonEmpty = -1;
        for (int i = 0; i < rowCount; i++) {
            COORD c = new COORD();
            c.X = 0;
            c.Y = (short)(startRow + i);
            uint read;
            if (ReadConsoleOutputCharacterW(hOut, rowBuf, (uint)width, c, out read)) {
                string s = new string(rowBuf, 0, (int)read).TrimEnd();
                raw[i] = s;
                if (s.Length > 0) lastNonEmpty = i;
            } else {
                raw[i] = "";
            }
        }

        int cursorIdx = maxRow - startRow;
        int keep = Math.Max(lastNonEmpty + 1, Math.Min(cursorIdx + 1, rowCount));
        while (keep > 0 && raw[keep - 1].Length == 0 && (keep - 1) > lastNonEmpty) keep--;
        string[] trimmed = new string[keep];
        Array.Copy(raw, 0, trimmed, 0, keep);
        return trimmed;
    }

    static void AppendFrames(string streamFile, List<string> frames) {
        if (frames.Count == 0) return;
        byte[] data = Encoding.UTF8.GetBytes(string.Join("\n", frames.ToArray()) + "\n");
        using (FileStream fs = new FileStream(streamFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) {
            fs.Write(data, 0, data.Length);
            fs.Flush();
        }
    }

    static bool LinesEqualRange(string[] a, int aStart, string[] b, int bStart, int count) {
        for (int i = 0; i < count; i++) {
            if (!string.Equals(a[aStart + i], b[bStart + i], StringComparison.Ordinal)) return false;
        }
        return true;
    }

    static List<string> ComputeFrames(string[] prev, string[] curr) {
        List<string> frames = new List<string>();
        if (curr.Length == 0) return frames;
        if (prev.Length == 0) {
            for (int i = 0; i < curr.Length; i++) frames.Add(EncodeFrame("L", curr[i]));
            return frames;
        }

        // 1. Identical snapshot
        if (prev.Length == curr.Length && LinesEqualRange(prev, 0, curr, 0, prev.Length))
            return frames;

        // 2. Grew downwards or updated last line in-place (conhost & non-scrolling terminal)
        int stablePrefix = prev.Length - 1;
        if (curr.Length >= prev.Length && (stablePrefix == 0 || LinesEqualRange(prev, 0, curr, 0, stablePrefix))) {
            if (!string.Equals(curr[prev.Length - 1], prev[prev.Length - 1], StringComparison.Ordinal))
                frames.Add(EncodeFrame("R", curr[prev.Length - 1]));
            for (int i = prev.Length; i < curr.Length; i++)
                frames.Add(EncodeFrame("L", curr[i]));
            return frames;
        }

        // 3. Viewport scrolled up by k lines (crucial for Windows Terminal ConPTY fixed-height buffer)
        int maxShift = prev.Length - 1;
        int minOverlap = prev.Length >= 4 ? 2 : 1;
        for (int k = 1; k <= maxShift; k++) {
            int prefixLen = prev.Length - 1 - k; // exclude prev's last line in case it was overwritten via \r
            if (prefixLen >= minOverlap && prefixLen <= curr.Length && LinesEqualRange(prev, k, curr, 0, prefixLen)) {
                int oldLastInCurr = prev.Length - 1 - k;
                if (oldLastInCurr >= 0 && oldLastInCurr < curr.Length &&
                    !string.Equals(curr[oldLastInCurr], prev[prev.Length - 1], StringComparison.Ordinal)) {
                    frames.Add(EncodeFrame("R", curr[oldLastInCurr]));
                }
                for (int i = oldLastInCurr + 1; i < curr.Length; i++) {
                    frames.Add(EncodeFrame("L", curr[i]));
                }
                return frames;
            }
        }

        // Also check shift where last line wasn't modified (covers 1-2 line screens)
        for (int k = 1; k <= maxShift; k++) {
            int overlap = prev.Length - k;
            if (overlap >= 1 && overlap <= curr.Length && LinesEqualRange(prev, k, curr, 0, overlap)) {
                for (int i = overlap; i < curr.Length; i++)
                    frames.Add(EncodeFrame("L", curr[i]));
                return frames;
            }
        }

        // 4. Screen cleared (cls) or complete viewport jump
        frames.Add("C:");
        for (int i = 0; i < curr.Length; i++) frames.Add(EncodeFrame("L", curr[i]));
        return frames;
    }

    public static void StreamToFile(int targetPid, int watcherPid, string streamFile) {
        if (watcherPid > 0 && !IsPidAlive(watcherPid)) {
            try { File.Delete(streamFile); } catch { }
            return;
        }
        FreeConsole();
        if (!AttachConsole(targetPid)) {
            int err = Marshal.GetLastWin32Error();
            List<string> fail = new List<string>();
            fail.Add(EncodeFrame("E", "ATTACH_FAILED:" + err));
            AppendFrames(streamFile, fail);
            return;
        }

        try {
            IntPtr hOut = GetStdHandle(-11);
            string[] prev = new string[0];
            int consecutiveReadErrors = 0;

            while (true) {
                if (watcherPid > 0 && !IsPidAlive(watcherPid))
                    break;

                bool ok;
                string[] curr = ReadBufferLines(hOut, out ok);
                if (ok) {
                    consecutiveReadErrors = 0;
                    List<string> frames = ComputeFrames(prev, curr);
                    if (frames.Count > 0) {
                        AppendFrames(streamFile, frames);
                    }
                    prev = curr;
                } else {
                    consecutiveReadErrors++;
                }

                if (!IsPidAlive(targetPid)) {
                    List<string> done = new List<string>();
                    done.Add(EncodeFrame("M", "Remote process exited — captured console output preserved."));
                    AppendFrames(streamFile, done);
                    break;
                }

                if (consecutiveReadErrors > 12) {
                    List<string> errF = new List<string>();
                    errF.Add(EncodeFrame("E", "Console handle closed or became unreadable."));
                    AppendFrames(streamFile, errF);
                    break;
                }

                Thread.Sleep(220);
            }
        } finally {
            FreeConsole();
            if (watcherPid > 0 && !IsPidAlive(watcherPid)) {
                try { File.Delete(streamFile); } catch { }
            }
        }
    }
}
""";

        string csB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(conStreamCs));

        return $@"
$ProgressPreference = 'SilentlyContinue'
$ErrorActionPreference = 'Continue'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

function Send-Frame([string]$code, [string]$text) {{
    $b64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($text))
    [Console]::Out.WriteLine(""$($code):$b64"")
    [Console]::Out.Flush()
}}

$targetPid = {targetPid}
$targetSession = {targetSessionId}
$fallbackLog = '{fallbackEsc}'
$curSession = (Get-Process -Id $PID).SessionId
$watcherPid = $PID

$logDir = Join-Path $env:TEMP 'pccontrol-logs'
New-Item -ItemType Directory -Path $logDir -Force | Out-Null
# Clean up any abandoned temp console stream/helper files older than 5 minutes
Get-ChildItem -LiteralPath $logDir -Filter 'con_*.*' -File -ErrorAction SilentlyContinue |
    Where-Object {{ $_.LastWriteTimeUtc -lt (Get-Date).ToUniversalTime().AddMinutes(-5) }} |
    Remove-Item -Force -ErrorAction SilentlyContinue

$tok = [Guid]::NewGuid().ToString('N').Substring(0, 10)
$streamFile = Join-Path $logDir ""con_$tok.stream""
$helperFile = Join-Path $logDir ""con_$tok.ps1""
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText($streamFile, '', $utf8NoBom)

$sq = [string][char]39
$streamFileEsc = $streamFile.Replace($sq, $sq + $sq)
$helperFileEsc = $helperFile.Replace($sq, $sq + $sq)
$helperScriptBody = @(
    ""`$ErrorActionPreference = 'Continue'""
    ""try {{""
    ""  `$cs = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{csB64}'))""
    ""  Add-Type -TypeDefinition `$cs""
    ""  [PcControlConStream]::StreamToFile($targetPid, $watcherPid, '$streamFileEsc')""
    ""}} catch {{""
    ""  try {{""
    ""    `$msg = 'E:' + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes('Helper error: ' + `$_.Exception.Message)) + [Environment]::NewLine""
    ""    [System.IO.File]::AppendAllText('$streamFileEsc', `$msg, [Text.Encoding]::UTF8)""
    ""  }} catch {{}}""
    ""}} finally {{""
    ""  Remove-Item -LiteralPath '$helperFileEsc' -Force -ErrorAction SilentlyContinue""
    ""  Start-Sleep -Milliseconds 150""
    ""  if (-not (Get-Process -Id $watcherPid -ErrorAction SilentlyContinue)) {{ Remove-Item -LiteralPath '$streamFileEsc' -Force -ErrorAction SilentlyContinue }}""
    ""}}""
) -join ""`r`n""
[System.IO.File]::WriteAllText($helperFile, $helperScriptBody + ""`r`n"", $utf8NoBom)

$q = [string][char]34
$psArgs = '-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File ' + $q + $helperFile + $q

if ($targetSession -eq $curSession) {{
    Start-Process -FilePath 'powershell.exe' -ArgumentList $psArgs -WindowStyle Hidden | Out-Null
}} else {{
    $curUser = [Security.Principal.WindowsIdentity]::GetCurrent().Name
    $taskName = ""PcControlCon_$tok""
    $act = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument $psArgs
    $prin = New-ScheduledTaskPrincipal -UserId $curUser -LogonType Interactive -RunLevel Highest
    $sett = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Hours 0)
    Register-ScheduledTask -TaskName $taskName -Action $act -Principal $prin -Settings $sett -Force | Out-Null
    try {{
        Start-ScheduledTask -TaskName $taskName
        Start-Sleep -Milliseconds 350
    }} finally {{
        Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
    }}
}}

$offset = [long]0
$switchedToFallback = $false
try {{
    while ($true) {{
        if (Test-Path -LiteralPath $streamFile -PathType Leaf) {{
            try {{
                $fs = [System.IO.FileStream]::new(
                    $streamFile,
                    [System.IO.FileMode]::Open,
                    [System.IO.FileAccess]::Read,
                    [System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete)
                try {{
                    if ($fs.Length -gt $offset) {{
                        $fs.Seek($offset, [System.IO.SeekOrigin]::Begin) | Out-Null
                        $sr = New-Object System.IO.StreamReader($fs, [Text.Encoding]::UTF8, $false, 4096, $true)
                        $text = $sr.ReadToEnd()
                        $offset = $fs.Position
                        $sr.Dispose()
                        foreach ($line in ($text -split ""`r?`n"")) {{
                            if ([string]::IsNullOrWhiteSpace($line)) {{ continue }}
                            if ($line.StartsWith('E:') -and $fallbackLog -and (Test-Path -LiteralPath $fallbackLog -PathType Leaf)) {{
                                $switchedToFallback = $true
                                break
                            }}
                            [Console]::Out.WriteLine($line)
                        }}
                        [Console]::Out.Flush()
                    }}
                }} finally {{
                    $fs.Dispose()
                }}
            }} catch {{}}
        }}
        if ($switchedToFallback) {{ break }}
        Start-Sleep -Milliseconds 150
    }}

    if ($switchedToFallback -and $fallbackLog) {{
        Send-Frame 'S' 'AppLogFile'
        Send-Frame 'M' ""Console attach unavailable — switched live to $(Split-Path -Path $fallbackLog -Leaf)""
        $fOffset = [long]0
        $init = $false
        while ($true) {{
            if (Test-Path -LiteralPath $fallbackLog -PathType Leaf) {{
                try {{
                    $fs2 = [System.IO.FileStream]::new($fallbackLog, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete)
                    try {{
                        $len = $fs2.Length
                        if (-not $init) {{
                            $init = $true
                            if ($len -gt 131072) {{
                                $fOffset = $len - 131072
                                $fs2.Seek($fOffset, [System.IO.SeekOrigin]::Begin) | Out-Null
                                while ($fs2.Position -lt $len) {{ if ($fs2.ReadByte() -eq 10) {{ break }} }}
                                $fOffset = $fs2.Position
                            }}
                        }} elseif ($len -lt $fOffset) {{ $fOffset = [long]0 }}
                        if ($len -gt $fOffset) {{
                            $fs2.Seek($fOffset, [System.IO.SeekOrigin]::Begin) | Out-Null
                            $toRead = [int][Math]::Min(65536, $len - $fOffset)
                            $buf = New-Object byte[] $toRead
                            $read = $fs2.Read($buf, 0, $toRead)
                            if ($read -gt 0) {{
                                $fOffset += $read
                                Send-Frame 'K' ([Text.Encoding]::UTF8.GetString($buf, 0, $read))
                            }}
                        }}
                    }} finally {{ $fs2.Dispose() }}
                }} catch {{}}
            }}
            Start-Sleep -Milliseconds 250
        }}
    }}
}} finally {{
    Remove-Item -LiteralPath $streamFile -Force -ErrorAction SilentlyContinue
}}
";
    }

    private static string BuildServiceEventLogStreamScript(string serviceName)
    {
        string svcEsc = PowerController.EscapePsSingleQuoted(serviceName);
        return $@"
$ProgressPreference = 'SilentlyContinue'
$ErrorActionPreference = 'Continue'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

function Send-Frame([string]$code, [string]$text) {{
    $b64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($text))
    [Console]::Out.WriteLine(""$($code):$b64"")
    [Console]::Out.Flush()
}}

$svc = '{svcEsc}'
$shortName = $svc -replace '(Service|Svc)$', ''
$lastRecordId = [long]0
Send-Frame 'M' ""Streaming Windows Event Log entries matching $svc""

while ($true) {{
    try {{
        $events = Get-WinEvent -FilterHashtable @{{ LogName = @('Application','System'); StartTime = (Get-Date).AddDays(-3) }} -MaxEvents 250 -ErrorAction SilentlyContinue |
            Where-Object {{
                ($_.RecordId -gt $lastRecordId) -and (
                    $_.ProviderName -like ""*$shortName*"" -or
                    $_.Message -like ""*$svc*"" -or
                    $_.Message -like ""*$shortName*""
                )
            }} | Sort-Object RecordId

        foreach ($ev in $events) {{
            if ($ev.RecordId -gt $lastRecordId) {{ $lastRecordId = $ev.RecordId }}
            $ts = $ev.TimeCreated.ToString('yyyy-MM-dd HH:mm:ss')
            $lvl = if ($ev.LevelDisplayName) {{ $ev.LevelDisplayName }} else {{ 'Info' }}
            $msg = ([string]$ev.Message -replace ""`r?`n"", ' ').Trim()
            if ($msg.Length -gt 400) {{ $msg = $msg.Substring(0, 397) + '...' }}
            Send-Frame 'L' ""[$ts] [$lvl] $($ev.ProviderName): $msg""
        }}
    }} catch {{}}
    Start-Sleep -Seconds 2
}}
";
    }

    // -------------------------------------------------------------------------
    // 3. Pure Unit-Testable Helpers: ANSI Color Parser, Scroll Diff, Chunk Splitter
    // -------------------------------------------------------------------------

    public static string StripAnsiCodes(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        string s = NonColorAnsiRegex().Replace(text, string.Empty);
        return SgrAnsiRegex().Replace(s, string.Empty);
    }

    public static List<AnsiSegment> ParseAnsiLine(string rawLine)
    {
        var segments = new List<AnsiSegment>();
        if (string.IsNullOrEmpty(rawLine))
            return segments;

        string cleaned = NonColorAnsiRegex().Replace(rawLine, string.Empty);
        string? fgHex = null;
        bool bold = false;
        bool dim = false;
        int pos = 0;

        foreach (Match m in SgrAnsiRegex().Matches(cleaned))
        {
            if (m.Index > pos)
            {
                segments.Add(new AnsiSegment(cleaned[pos..m.Index], fgHex, bold, dim));
            }

            string codeList = m.Groups[1].Value;
            if (string.IsNullOrEmpty(codeList))
            {
                fgHex = null;
                bold = false;
                dim = false;
            }
            else
            {
                string[] nums = codeList.Split(';');
                for (int i = 0; i < nums.Length; i++)
                {
                    if (!int.TryParse(nums[i], out int code)) continue;
                    switch (code)
                    {
                        case 0: fgHex = null; bold = false; dim = false; break;
                        case 1: bold = true; break;
                        case 2: dim = true; break;
                        case 22: bold = false; dim = false; break;
                        case 39: fgHex = null; break;
                        case 30: fgHex = "#64748B"; break; // Black -> readable slate on dark canvas
                        case 31: fgHex = "#F87171"; break; // Red
                        case 32: fgHex = "#34D399"; break; // Green
                        case 33: fgHex = "#FBBF24"; break; // Yellow
                        case 34: fgHex = "#60A5FA"; break; // Blue
                        case 35: fgHex = "#C084FC"; break; // Magenta
                        case 36: fgHex = "#22D3EE"; break; // Cyan
                        case 37: fgHex = "#E2E8F0"; break; // White
                        case 90: fgHex = "#94A3B8"; break; // Bright black / gray
                        case 91: fgHex = "#FB7185"; break; // Bright red
                        case 92: fgHex = "#4ADE80"; break; // Bright green
                        case 93: fgHex = "#FDE047"; break; // Bright yellow
                        case 94: fgHex = "#93C5FD"; break; // Bright blue
                        case 95: fgHex = "#E879F9"; break; // Bright magenta
                        case 96: fgHex = "#67E8F9"; break; // Bright cyan
                        case 97: fgHex = "#F8FAFC"; break; // Bright white
                        case 38 when i + 4 < nums.Length && nums[i + 1] == "2":
                            if (byte.TryParse(nums[i + 2], out byte r) &&
                                byte.TryParse(nums[i + 3], out byte g) &&
                                byte.TryParse(nums[i + 4], out byte b))
                            {
                                fgHex = $"#{r:X2}{g:X2}{b:X2}";
                            }
                            i += 4;
                            break;
                        case 38 when i + 2 < nums.Length && nums[i + 1] == "5":
                            if (int.TryParse(nums[i + 2], out int idx256))
                                fgHex = MapAnsi256Color(idx256);
                            i += 2;
                            break;
                    }
                }
            }

            pos = m.Index + m.Length;
        }

        if (pos < cleaned.Length)
            segments.Add(new AnsiSegment(cleaned[pos..], fgHex, bold, dim));

        return segments;
    }

    private static string MapAnsi256Color(int index)
    {
        if (index is < 0 or > 255) return "#E2E8F0";
        if (index < 16)
        {
            string[] basic =
            [
                "#64748B", "#F87171", "#34D399", "#FBBF24", "#60A5FA", "#C084FC", "#22D3EE", "#E2E8F0",
                "#94A3B8", "#FB7185", "#4ADE80", "#FDE047", "#93C5FD", "#E879F9", "#67E8F9", "#F8FAFC"
            ];
            return basic[index];
        }
        if (index < 232)
        {
            int n = index - 16;
            int r = (n / 36) * 51;
            int g = ((n / 6) % 6) * 51;
            int b = (n % 6) * 51;
            return $"#{r:X2}{g:X2}{b:X2}";
        }
        int gray = Math.Clamp(8 + (index - 232) * 10, 80, 245);
        return $"#{gray:X2}{gray:X2}{gray:X2}";
    }

    /// <summary>
    /// Scroll-aware console screen buffer delta calculator (identical logic to the remote Session 1 helper).
    /// Handles classic conhost growth, fixed-height Windows Terminal ConPTY scroll-up, in-place \r progress bars,
    /// and full screen clears.
    /// </summary>
    public static List<ConsoleDeltaOp> ComputeConsoleDelta(string[] prev, string[] curr)
    {
        var ops = new List<ConsoleDeltaOp>();
        if (curr.Length == 0) return ops;

        if (prev.Length == 0)
        {
            foreach (string line in curr) ops.Add(new ConsoleDeltaOp(ConsoleDeltaKind.Append, line));
            return ops;
        }

        if (prev.Length == curr.Length && LinesEqualRange(prev, 0, curr, 0, prev.Length))
            return ops;

        int stablePrefix = prev.Length - 1;
        if (curr.Length >= prev.Length && (stablePrefix == 0 || LinesEqualRange(prev, 0, curr, 0, stablePrefix)))
        {
            if (!string.Equals(curr[prev.Length - 1], prev[prev.Length - 1], StringComparison.Ordinal))
                ops.Add(new ConsoleDeltaOp(ConsoleDeltaKind.ReplaceLast, curr[prev.Length - 1]));
            for (int i = prev.Length; i < curr.Length; i++)
                ops.Add(new ConsoleDeltaOp(ConsoleDeltaKind.Append, curr[i]));
            return ops;
        }

        int maxShift = prev.Length - 1;
        int minOverlap = prev.Length >= 4 ? 2 : 1;
        for (int k = 1; k <= maxShift; k++)
        {
            int prefixLen = prev.Length - 1 - k;
            if (prefixLen >= minOverlap && prefixLen <= curr.Length && LinesEqualRange(prev, k, curr, 0, prefixLen))
            {
                int oldLastInCurr = prev.Length - 1 - k;
                if (oldLastInCurr >= 0 && oldLastInCurr < curr.Length &&
                    !string.Equals(curr[oldLastInCurr], prev[prev.Length - 1], StringComparison.Ordinal))
                {
                    ops.Add(new ConsoleDeltaOp(ConsoleDeltaKind.ReplaceLast, curr[oldLastInCurr]));
                }
                for (int i = oldLastInCurr + 1; i < curr.Length; i++)
                    ops.Add(new ConsoleDeltaOp(ConsoleDeltaKind.Append, curr[i]));
                return ops;
            }
        }

        for (int k = 1; k <= maxShift; k++)
        {
            int overlap = prev.Length - k;
            if (overlap >= 1 && overlap <= curr.Length && LinesEqualRange(prev, k, curr, 0, overlap))
            {
                for (int i = overlap; i < curr.Length; i++)
                    ops.Add(new ConsoleDeltaOp(ConsoleDeltaKind.Append, curr[i]));
                return ops;
            }
        }

        ops.Add(new ConsoleDeltaOp(ConsoleDeltaKind.Clear, string.Empty));
        foreach (string line in curr) ops.Add(new ConsoleDeltaOp(ConsoleDeltaKind.Append, line));
        return ops;
    }

    private static bool LinesEqualRange(string[] a, int aStart, string[] b, int bStart, int count)
    {
        for (int i = 0; i < count; i++)
        {
            if (!string.Equals(a[aStart + i], b[bStart + i], StringComparison.Ordinal))
                return false;
        }
        return true;
    }
}

/// <summary>
/// Splits streamed raw file-tail UTF-8 chunks into clean Append/ReplaceLast line operations,
/// turning standalone '\r' progress-bar updates (tqdm, ComfyUI, llama.cpp, pip) into smooth in-place
/// line updates instead of flooding the terminal with hundreds of duplicate progress lines.
/// </summary>
public sealed class ConsoleChunkLineSplitter
{
    private readonly StringBuilder _current = new();
    private bool _hasOpenReplaceLine;
    private bool _pendingCr;

    public void Reset()
    {
        _current.Clear();
        _hasOpenReplaceLine = false;
        _pendingCr = false;
    }

    public List<ConsoleDeltaOp> PushChunk(string chunk)
    {
        var ops = new List<ConsoleDeltaOp>();
        if (string.IsNullOrEmpty(chunk)) return ops;

        for (int i = 0; i < chunk.Length; i++)
        {
            char ch = chunk[i];

            if (_pendingCr)
            {
                _pendingCr = false;
                if (ch == '\n')
                {
                    // Complete CRLF line
                    EmitCompletedLine(ops);
                    continue;
                }
                // Standalone CR -> emit/update progress line in-place, then start overwriting it
                EmitOverwriteLine(ops);
            }

            if (ch == '\r')
            {
                _pendingCr = true;
            }
            else if (ch == '\n')
            {
                EmitCompletedLine(ops);
            }
            else
            {
                _current.Append(ch);
            }
        }

        // Flush partial in-flight progress text (e.g. "42%|████  |") immediately so it feels live!
        if (_current.Length > 0 && !_pendingCr)
        {
            string partial = _current.ToString();
            ops.Add(new ConsoleDeltaOp(
                _hasOpenReplaceLine ? ConsoleDeltaKind.ReplaceLast : ConsoleDeltaKind.Append,
                partial));
            _hasOpenReplaceLine = true;
        }
        else if (_pendingCr && _current.Length > 0)
        {
            // Keep _pendingCr true in case next chunk starts with '\n', but show current line right now
            string partial = _current.ToString();
            ops.Add(new ConsoleDeltaOp(
                _hasOpenReplaceLine ? ConsoleDeltaKind.ReplaceLast : ConsoleDeltaKind.Append,
                partial));
            _hasOpenReplaceLine = true;
        }

        return ops;
    }

    public List<ConsoleDeltaOp> FlushTrailing()
    {
        var ops = new List<ConsoleDeltaOp>();
        if (_current.Length > 0 && !_hasOpenReplaceLine)
        {
            ops.Add(new ConsoleDeltaOp(ConsoleDeltaKind.Append, _current.ToString()));
        }
        Reset();
        return ops;
    }

    private void EmitCompletedLine(List<ConsoleDeltaOp> ops)
    {
        string line = _current.ToString();
        _current.Clear();
        ops.Add(new ConsoleDeltaOp(
            _hasOpenReplaceLine ? ConsoleDeltaKind.ReplaceLast : ConsoleDeltaKind.Append,
            line));
        _hasOpenReplaceLine = false;
    }

    private void EmitOverwriteLine(List<ConsoleDeltaOp> ops)
    {
        if (_current.Length > 0)
        {
            string line = _current.ToString();
            _current.Clear();
            ops.Add(new ConsoleDeltaOp(
                _hasOpenReplaceLine ? ConsoleDeltaKind.ReplaceLast : ConsoleDeltaKind.Append,
                line));
            _hasOpenReplaceLine = true;
        }
    }
}
