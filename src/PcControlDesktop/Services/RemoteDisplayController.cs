using System.Diagnostics;
using System.Text;
using System.Text.Json;
using PcControl.Protocol;
using PcControlDesktop.Models;

namespace PcControlDesktop.Services;

public sealed record DisplayQueryResult(bool Success, string Message, RemoteDisplaySnapshot? Snapshot);

/// <summary>
/// Manages remote Windows 11 display modes (Desk Monitor, Moonlight/VDD Virtual Display,
/// Headless Server with minimal GPU VRAM), Virtual Display Driver (PnP) toggling,
/// Session 1 Win32 CCD display topology, Sunshine output_name syncing, and live GPU VRAM telemetry.
/// </summary>
public sealed class RemoteDisplayController
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly AgentClient _agentClient;

    public RemoteDisplayController(AgentClient? agentClient = null)
    {
        _agentClient = agentClient ?? AgentClient.Shared;
    }

    // Compact Session 1 interactive helper script (base64-embedded into remote PowerShell)
    // Supports actions: query, isolate-vdd, isolate-physical, monitor-off, monitor-on
    private const string Session1DisplayHelperPs = """
param([string]$Action = 'query', [string]$OutFile = '')
$ErrorActionPreference = 'SilentlyContinue'
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

public class DispOut {
    public string GdiName { get; set; }
    public string FriendlyName { get; set; }
    public string MonitorDevicePath { get; set; }
    public string AdapterName { get; set; }
    public bool IsVirtual { get; set; }
    public bool Active { get; set; }
    public bool Primary { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int RefreshHz { get; set; }
}

public static class CcdHelper {
    [StructLayout(LayoutKind.Sequential)] struct LUID { public uint LowPart; public int HighPart; }
    [StructLayout(LayoutKind.Sequential)] struct RATIONAL { public uint Numerator; public uint Denominator; }
    [StructLayout(LayoutKind.Sequential)] struct PATH_SOURCE_INFO { public LUID adapterId; public uint id; public uint modeInfoIdx; public uint statusFlags; }
    [StructLayout(LayoutKind.Sequential)] struct PATH_TARGET_INFO { public LUID adapterId; public uint id; public uint modeInfoIdx; public uint outputTechnology; public uint rotation; public uint scaling; public RATIONAL refreshRate; public uint scanLineOrdering; public int targetAvailable; public uint statusFlags; }
    [StructLayout(LayoutKind.Sequential)] struct PATH_INFO { public PATH_SOURCE_INFO sourceInfo; public PATH_TARGET_INFO targetInfo; public uint flags; }
    [StructLayout(LayoutKind.Sequential)] struct MODE_INFO { public uint infoType; public uint id; public LUID adapterId; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 48)] public byte[] data; }
    [StructLayout(LayoutKind.Sequential)] struct DEVICE_INFO_HEADER { public int type; public uint size; public LUID adapterId; public uint id; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct SOURCE_DEVICE_NAME { public DEVICE_INFO_HEADER header; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string viewGdiDeviceName; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct TARGET_DEVICE_NAME { public DEVICE_INFO_HEADER header; public uint flags; public uint outputTechnology; public ushort edidManufactureId; public ushort edidProductCodeId; public uint connectorInstance; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string monitorFriendlyDeviceName; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string monitorDevicePath; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct ADAPTER_NAME { public DEVICE_INFO_HEADER header; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string adapterDevicePath; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct DEVMODE {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion; public short dmDriverVersion; public short dmSize; public short dmDriverExtra;
        public int dmFields; public int dmPositionX; public int dmPositionY;
        public int dmDisplayOrientation; public int dmDisplayFixedOutput;
        public short dmColor; public short dmDuplex; public short dmYResolution; public short dmTTOption; public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels; public int dmBitsPerPel; public int dmPelsWidth; public int dmPelsHeight;
        public int dmDisplayFlags; public int dmDisplayFrequency;
    }

    const uint QDC_ALL_PATHS = 1;
    const uint QDC_ONLY_ACTIVE_PATHS = 2;
    const uint DISPLAYCONFIG_PATH_ACTIVE = 1;
    const uint MODE_IDX_INVALID = 0xFFFFFFFF;
    const uint SDC_APPLY = 0x00000080;
    const uint SDC_USE_SUPPLIED_DISPLAY_CONFIG = 0x00000020;
    const uint SDC_ALLOW_CHANGES = 0x00000400;
    const uint SDC_SAVE_TO_DATABASE = 0x00000200;

    [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPaths, out uint numModes);
    [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref uint numPaths, [Out] PATH_INFO[] paths, ref uint numModes, [Out] MODE_INFO[] modes, IntPtr currentTopologyId);
    [DllImport("user32.dll")] static extern int SetDisplayConfig(uint numPathArrayElements, [In] PATH_INFO[] pathArray, uint numModeInfoArrayElements, [In] MODE_INFO[] modeInfoArray, uint flags);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref SOURCE_DEVICE_NAME requestPacket);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref TARGET_DEVICE_NAME requestPacket);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref ADAPTER_NAME requestPacket);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplaySettings(string deviceName, int modeNum, ref DEVMODE devMode);
    [DllImport("user32.dll")] static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);
    [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint esFlags);
    [DllImport("user32.dll")] static extern void mouse_event(uint dwFlags, int dx, int dy, uint dwData, UIntPtr dwExtraInfo);

    static bool IsVirtualPath(string friendly, string monPath, string adapterPath) {
        string combined = (friendly ?? "") + " " + (monPath ?? "") + " " + (adapterPath ?? "");
        string u = combined.ToUpperInvariant();
        return u.Contains("MTT1337") || u.Contains("MTTVDD") || u.Contains("VDD") ||
               u.Contains("ROOT#DISPLAY#") || u.Contains("VIRTUAL") ||
               u.Contains("PARSEC") || u.Contains("IDDSAMPLE") || u.Contains("SUDO");
    }

    static string GetSourceGdi(LUID adapterId, uint id) {
        var src = new SOURCE_DEVICE_NAME();
        src.header.type = 1; src.header.size = (uint)Marshal.SizeOf(src); src.header.adapterId = adapterId; src.header.id = id;
        return DisplayConfigGetDeviceInfo(ref src) == 0 ? (src.viewGdiDeviceName ?? "") : "";
    }

    static TARGET_DEVICE_NAME GetTargetInfo(LUID adapterId, uint id) {
        var tgt = new TARGET_DEVICE_NAME();
        tgt.header.type = 2; tgt.header.size = (uint)Marshal.SizeOf(tgt); tgt.header.adapterId = adapterId; tgt.header.id = id;
        DisplayConfigGetDeviceInfo(ref tgt);
        return tgt;
    }

    static string GetAdapterPath(LUID adapterId) {
        var adp = new ADAPTER_NAME();
        adp.header.type = 4; adp.header.size = (uint)Marshal.SizeOf(adp); adp.header.adapterId = adapterId;
        return DisplayConfigGetDeviceInfo(ref adp) == 0 ? (adp.adapterDevicePath ?? "") : "";
    }

    public static List<DispOut> QueryActive() {
        var list = new List<DispOut>();
        uint np, nm;
        if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out np, out nm) != 0 || np == 0) return list;
        var paths = new PATH_INFO[np];
        var modes = new MODE_INFO[nm];
        if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref np, paths, ref nm, modes, IntPtr.Zero) != 0) return list;
        for (int i = 0; i < np; i++) {
            var p = paths[i];
            string gdi = GetSourceGdi(p.sourceInfo.adapterId, p.sourceInfo.id);
            var tgt = GetTargetInfo(p.targetInfo.adapterId, p.targetInfo.id);
            string adp = GetAdapterPath(p.sourceInfo.adapterId);
            var dm = new DEVMODE(); dm.dmSize = (short)Marshal.SizeOf(dm);
            EnumDisplaySettings(gdi, -1, ref dm);
            list.Add(new DispOut {
                GdiName = gdi,
                FriendlyName = tgt.monitorFriendlyDeviceName ?? "",
                MonitorDevicePath = tgt.monitorDevicePath ?? "",
                AdapterName = adp,
                IsVirtual = IsVirtualPath(tgt.monitorFriendlyDeviceName, tgt.monitorDevicePath, adp),
                Active = (p.flags & DISPLAYCONFIG_PATH_ACTIVE) != 0,
                Primary = dm.dmPositionX == 0 && dm.dmPositionY == 0 && dm.dmPelsWidth > 0,
                Width = dm.dmPelsWidth,
                Height = dm.dmPelsHeight,
                RefreshHz = dm.dmDisplayFrequency
            });
        }
        return list;
    }

    public static int Isolate(bool wantVirtual) {
        uint np, nm;
        if (GetDisplayConfigBufferSizes(QDC_ALL_PATHS, out np, out nm) != 0 || np == 0) return -1;
        var paths = new PATH_INFO[np];
        var modes = new MODE_INFO[nm];
        if (QueryDisplayConfig(QDC_ALL_PATHS, ref np, paths, ref nm, modes, IntPtr.Zero) != 0) return -2;

        var selected = new List<PATH_INFO>();
        var usedTargets = new HashSet<string>();
        var usedSources = new HashSet<string>();
        for (int i = 0; i < np; i++) {
            var p = paths[i];
            if (p.targetInfo.targetAvailable == 0) continue;
            var tgt = GetTargetInfo(p.targetInfo.adapterId, p.targetInfo.id);
            string adp = GetAdapterPath(p.sourceInfo.adapterId);
            bool isVirt = IsVirtualPath(tgt.monitorFriendlyDeviceName, tgt.monitorDevicePath, adp);
            if (isVirt != wantVirtual) continue;

            string tKey = p.targetInfo.adapterId.HighPart + ":" + p.targetInfo.adapterId.LowPart + ":" + p.targetInfo.id;
            string sKey = p.sourceInfo.adapterId.HighPart + ":" + p.sourceInfo.adapterId.LowPart + ":" + p.sourceInfo.id;
            if (usedTargets.Contains(tKey) || usedSources.Contains(sKey)) continue;
            usedTargets.Add(tKey);
            usedSources.Add(sKey);

            p.flags |= DISPLAYCONFIG_PATH_ACTIVE;
            p.sourceInfo.modeInfoIdx = MODE_IDX_INVALID;
            p.targetInfo.modeInfoIdx = MODE_IDX_INVALID;
            selected.Add(p);
        }
        if (selected.Count == 0) return -3;
        return SetDisplayConfig((uint)selected.Count, selected.ToArray(), 0, null,
            SDC_APPLY | SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_ALLOW_CHANGES | SDC_SAVE_TO_DATABASE);
    }

    public static void MonitorPower(bool turnOn) {
        IntPtr res;
        if (turnOn) {
            SetThreadExecutionState(0x00000002u | 0x00000001u); // ES_DISPLAY_REQUIRED | ES_SYSTEM_REQUIRED
            SendMessageTimeout((IntPtr)0xFFFF, 0x0112, (IntPtr)0xF170, (IntPtr)(-1), 2, 1200, out res);
            mouse_event(0x0001, 0, 0, 0, UIntPtr.Zero);
        } else {
            SendMessageTimeout((IntPtr)0xFFFF, 0x0112, (IntPtr)0xF170, (IntPtr)2, 2, 1200, out res);
        }
    }
}
'@

switch ($Action) {
    'isolate-vdd' {
        $act = @([CcdHelper]::QueryActive())
        $hasPhys = (@($act | Where-Object { -not $_.IsVirtual })).Count -gt 0
        $hasVirt = (@($act | Where-Object { $_.IsVirtual })).Count -gt 0
        if ($hasPhys -or -not $hasVirt) {
            [void][CcdHelper]::Isolate($true)
            Start-Sleep -Milliseconds 700
        }
    }
    'isolate-physical' {
        $act = @([CcdHelper]::QueryActive())
        $hasPhys = (@($act | Where-Object { -not $_.IsVirtual })).Count -gt 0
        $hasVirt = (@($act | Where-Object { $_.IsVirtual })).Count -gt 0
        if ($hasVirt -or -not $hasPhys) {
            [void][CcdHelper]::Isolate($false)
            Start-Sleep -Milliseconds 600
        }
        [CcdHelper]::MonitorPower($true)
    }
    'monitor-off' {
        [CcdHelper]::MonitorPower($false)
    }
    'monitor-on' {
        [CcdHelper]::MonitorPower($true)
    }
}

if ($OutFile) {
    $res = @([CcdHelper]::QueryActive())
    ConvertTo-Json -InputObject $res -Depth 3 -Compress | Set-Content -Path $OutFile -Encoding UTF8
}
""";

    // Strict C# 5.0 helper run via a one-shot NT AUTHORITY\SYSTEM Scheduled Task to send
    // SC_MONITORPOWER onto Session 1 WinSta0\Winlogon AND WinSta0\Default — works even when
    // Windows is sitting at the Lock / Sign-in screen with no active interactive user session!
    private const string SystemConsoleMonitorPowerPs = """
param([int]$PowerParam = 2)
$ErrorActionPreference = 'SilentlyContinue'
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class PcCtrlSysMonPower {
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFO {
        public int cb; public string lpReserved; public string lpDesktop; public string lpTitle;
        public int dwX; public int dwY; public int dwXSize; public int dwYSize;
        public int dwXCountChars; public int dwYCountChars; public int dwFillAttribute; public int dwFlags;
        public short wShowWindow; public short cbReserved2; public IntPtr lpReserved2;
        public IntPtr hStdInput; public IntPtr hStdOutput; public IntPtr hStdError;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION { public IntPtr hProcess; public IntPtr hThread; public int dwProcessId; public int dwThreadId; }

    [DllImport("kernel32.dll")] static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr hProc, uint access, out IntPtr tok);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool DuplicateTokenEx(IntPtr hExisting, uint access, IntPtr attrs, int impLevel, int tokType, out IntPtr hNew);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool SetTokenInformation(IntPtr hTok, int infoClass, ref uint info, uint len);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessAsUserW(IntPtr hTok, string app, string cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

    static void LaunchOnDesktop(IntPtr primaryTok, string desktop, string cmd) {
        STARTUPINFO si = new STARTUPINFO();
        si.cb = Marshal.SizeOf(si);
        si.lpDesktop = desktop;
        si.dwFlags = 1; // STARTF_USESHOWWINDOW
        si.wShowWindow = 0; // SW_HIDE
        PROCESS_INFORMATION pi;
        if (CreateProcessAsUserW(primaryTok, null, cmd, IntPtr.Zero, IntPtr.Zero, false, 0x08000000u, IntPtr.Zero, null, ref si, out pi)) {
            WaitForSingleObject(pi.hProcess, 3000);
            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
        }
    }

    public static bool Dispatch(int powerParam) {
        uint sess = WTSGetActiveConsoleSessionId();
        if (sess == 0xFFFFFFFFu) sess = 1u;
        IntPtr selfTok = IntPtr.Zero;
        IntPtr dupTok = IntPtr.Zero;
        try {
            if (!OpenProcessToken(GetCurrentProcess(), 0x0002u | 0x0008u | 0x0080u | 0x0001u, out selfTok)) return false;
            if (!DuplicateTokenEx(selfTok, 0x000F01FFu, IntPtr.Zero, 2, 1, out dupTok)) return false;
            if (!SetTokenInformation(dupTok, 12, ref sess, 4)) return false; // TokenSessionId = 12

            string inner = "Add-Type -TypeDefinition 'using System; using System.Runtime.InteropServices; public static class M { " +
                "[DllImport(\"user32.dll\")] public static extern IntPtr SendMessageTimeout(IntPtr h, uint m, IntPtr w, IntPtr l, uint f, uint t, out IntPtr r); " +
                "[DllImport(\"kernel32.dll\")] public static extern uint SetThreadExecutionState(uint f); " +
                "[DllImport(\"user32.dll\")] public static extern void mouse_event(uint f, int x, int y, uint d, UIntPtr e); }'; " +
                (powerParam < 0 ? "[M]::SetThreadExecutionState(0x00000003u) | Out-Null; " : "") +
                "$r=[IntPtr]::Zero; [void][M]::SendMessageTimeout([IntPtr]0xFFFF, 0x0112, [IntPtr]0xF170, [IntPtr](" + powerParam + "), 2, 1200, [ref]$r)" +
                (powerParam < 0 ? "; [M]::mouse_event(1,0,0,0,[UIntPtr]::Zero)" : "");
            string b64 = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(inner));
            string cmd = "powershell.exe -NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand " + b64;
            LaunchOnDesktop(dupTok, @"WinSta0\Winlogon", cmd);
            LaunchOnDesktop(dupTok, @"WinSta0\Default", cmd);
            return true;
        } finally {
            if (dupTok != IntPtr.Zero) CloseHandle(dupTok);
            if (selfTok != IntPtr.Zero) CloseHandle(selfTok);
        }
    }
}
'@
[void][PcCtrlSysMonPower]::Dispatch($PowerParam)
""";

    private static string BuildCommonPsFunctions(string preferredVddInstanceId)
    {
        string innerB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(Session1DisplayHelperPs));
        string sysMonB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(SystemConsoleMonitorPowerPs));
        string prefEsc = PowerController.EscapePsSingleQuoted(preferredVddInstanceId?.Trim() ?? string.Empty);

        return $@"
$ProgressPreference = 'SilentlyContinue'
$preferredVddId = '{prefEsc}'
$overlayMarkerFile = Join-Path $env:TEMP 'pccontrol_paused_overlays.json'

function Test-InteractiveConsoleSession {{
    try {{
        $q = (& quser.exe 2>$null) -join ""`n""
        return ($q -match 'console' -and $q -match 'Active')
    }} catch {{ return $false }}
}}

function Get-ConsoleDisplayState {{
    try {{
        if (-not ('PcCtrlDispState' -as [type])) {{
            Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class PcCtrlDispState {{
    [StructLayout(LayoutKind.Sequential)]
    struct DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS {{
        public IntPtr Callback;
        public IntPtr Context;
    }}
    [StructLayout(LayoutKind.Sequential)]
    struct POWERBROADCAST_SETTING {{
        public Guid PowerSetting;
        public uint DataLength;
        public uint Data;
    }}
    delegate uint DeviceNotifyCallbackRoutine(IntPtr ctx, uint type, IntPtr setting);

    [DllImport(""powrprof.dll"")]
    static extern uint PowerSettingRegisterNotification(ref Guid settingGuid, uint flags, ref DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS recipient, out IntPtr handle);
    [DllImport(""powrprof.dll"")]
    static extern uint PowerSettingUnregisterNotification(IntPtr handle);

    static int _lastState = -1;
    static DeviceNotifyCallbackRoutine _cb;

    static uint OnNotify(IntPtr ctx, uint type, IntPtr setting) {{
        if (type == 0x8013u && setting != IntPtr.Zero) {{
            POWERBROADCAST_SETTING pbs = (POWERBROADCAST_SETTING)Marshal.PtrToStructure(setting, typeof(POWERBROADCAST_SETTING));
            if (pbs.DataLength >= 4) _lastState = (int)pbs.Data;
        }}
        return 0;
    }}

    public static int Query() {{
        _lastState = -1;
        Guid g = new Guid(""6fe69556-704a-47a0-8f24-c28d936fda47"");
        _cb = new DeviceNotifyCallbackRoutine(OnNotify);
        DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS p = new DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS();
        p.Callback = Marshal.GetFunctionPointerForDelegate(_cb);
        p.Context = IntPtr.Zero;
        IntPtr h = IntPtr.Zero;
        if (PowerSettingRegisterNotification(ref g, 2u, ref p, out h) == 0 && h != IntPtr.Zero) {{
            for (int i = 0; i < 15 && _lastState < 0; i++) System.Threading.Thread.Sleep(20);
            PowerSettingUnregisterNotification(h);
        }}
        return _lastState;
    }}
}}
'@ -ErrorAction SilentlyContinue
        }}
        $val = [PcCtrlDispState]::Query()
        if ($val -ge 0) {{ return [int]$val }}
    }} catch {{}}
    return $null
}}

function Invoke-SystemConsoleMonitorPower([bool]$turnOn) {{
    $paramVal = if ($turnOn) {{ -1 }} else {{ 2 }}
    $tag = [Guid]::NewGuid().ToString('N').Substring(0, 8)
    $helperPs = Join-Path $env:TEMP ""pccontrol_sysmon_$tag.ps1""
    $taskName = ""PcControlSysMon_$tag""
    try {{
        [System.IO.File]::WriteAllBytes($helperPs, [Convert]::FromBase64String('{sysMonB64}'))
        $argStr = ""-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File `""$helperPs`"" -PowerParam $paramVal""
        $actObj = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument $argStr
        $prin   = New-ScheduledTaskPrincipal -UserId 'NT AUTHORITY\SYSTEM' -LogonType ServiceAccount -RunLevel Highest
        $sett   = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
        Register-ScheduledTask -TaskName $taskName -Action $actObj -Principal $prin -Settings $sett -Force | Out-Null
        Start-ScheduledTask -TaskName $taskName
        for ($i = 0; $i -lt 30; $i++) {{
            Start-Sleep -Milliseconds 200
            $info = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
            if (-not $info -or $info.State -ne 'Running') {{ break }}
        }}
    }} catch {{}}
    finally {{
        Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath $helperPs -Force -ErrorAction SilentlyContinue
    }}
}}

function Invoke-Session1DisplayAction([string]$action, [bool]$wantJson = $true) {{
    if (-not (Test-InteractiveConsoleSession)) {{ return @() }}
    $tag = [Guid]::NewGuid().ToString('N').Substring(0, 8)
    $helperPs = Join-Path $env:TEMP ""pccontrol_disp_$tag.ps1""
    $outFile  = if ($wantJson) {{ Join-Path $env:TEMP ""pccontrol_disp_$tag.json"" }} else {{ '' }}
    $taskName = ""PcControlDisp_$tag""
    try {{
        [System.IO.File]::WriteAllBytes($helperPs, [Convert]::FromBase64String('{innerB64}'))
        $curUser = [Security.Principal.WindowsIdentity]::GetCurrent().Name
        $argStr = ""-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File `""$helperPs`"" -Action $action""
        if ($outFile) {{ $argStr += "" -OutFile `""$outFile`"""" }}
        $actObj = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument $argStr
        $prin   = New-ScheduledTaskPrincipal -UserId $curUser -LogonType Interactive -RunLevel Limited
        $sett   = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
        Register-ScheduledTask -TaskName $taskName -Action $actObj -Principal $prin -Settings $sett -Force | Out-Null
        Start-ScheduledTask -TaskName $taskName
        if ($outFile) {{
            for ($i = 0; $i -lt 35; $i++) {{
                Start-Sleep -Milliseconds 180
                if (Test-Path -LiteralPath $outFile) {{ break }}
            }}
            if (Test-Path -LiteralPath $outFile) {{
                $raw = Get-Content -LiteralPath $outFile -Raw -ErrorAction SilentlyContinue
                if (-not [string]::IsNullOrWhiteSpace($raw)) {{
                    $parsed = $raw | ConvertFrom-Json -ErrorAction SilentlyContinue
                    if ($null -ne $parsed) {{ return @($parsed) }}
                }}
            }}
        }} else {{
            Start-Sleep -Milliseconds 700
        }}
    }} catch {{}}
    finally {{
        Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath $helperPs -Force -ErrorAction SilentlyContinue
        if ($outFile) {{ Remove-Item -LiteralPath $outFile -Force -ErrorAction SilentlyContinue }}
    }}
    return @()
}}

function Start-InConsoleSession([string]$exe, [string]$argsStr = '') {{
    if (-not (Test-InteractiveConsoleSession)) {{ return }}
    $tag = [Guid]::NewGuid().ToString('N').Substring(0, 8)
    $taskName = ""PcControlRun_$tag""
    try {{
        $curUser = [Security.Principal.WindowsIdentity]::GetCurrent().Name
        $actObj = if ([string]::IsNullOrWhiteSpace($argsStr)) {{
            New-ScheduledTaskAction -Execute $exe
        }} else {{
            New-ScheduledTaskAction -Execute $exe -Argument $argsStr
        }}
        $prin = New-ScheduledTaskPrincipal -UserId $curUser -LogonType Interactive -RunLevel Limited
        $sett = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
        Register-ScheduledTask -TaskName $taskName -Action $actObj -Principal $prin -Settings $sett -Force | Out-Null
        Start-ScheduledTask -TaskName $taskName
        Start-Sleep -Milliseconds 900
    }} catch {{}}
    finally {{
        Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
    }}
}}

function Find-VddDevice {{
    $all = @(Get-PnpDevice -Class Display -ErrorAction SilentlyContinue)
    if (-not [string]::IsNullOrWhiteSpace($preferredVddId)) {{
        $exact = $all | Where-Object {{ $_.InstanceId -ieq $preferredVddId }} | Select-Object -First 1
        if ($exact) {{ return $exact }}
    }}
    $match = $all | Where-Object {{
        $_.InstanceId -match '^ROOT\\(DISPLAY|MTTVDD|IDD|PARSEC|SUDO)' -or
        $_.FriendlyName -match 'Virtual Display|VDD|Indirect Display|IddSample|Parsec Virtual|Apollo|SudoMaker|Amyuni' -or
        $_.Manufacturer -match 'MikeTheTech|Parsec|Amyuni|SudoMaker'
    }} | Select-Object -First 1
    return $match
}}

function Get-PrimaryGpuInfo {{
    $gpuName = ''
    $totalMb = 0.0
    try {{
        $keys = Get-ItemProperty 'HKLM:\SYSTEM\ControlSet001\Control\Class\{{4d36e968-e325-11ce-bfc1-08002be10318}}\0*' -ErrorAction SilentlyContinue
        foreach ($k in $keys) {{
            $desc = [string]$k.DriverDesc
            $matchId = [string]$k.MatchingDeviceId
            if (-not $desc -or $matchId -match 'root\\|basicdisplay' -or $desc -match 'Virtual Display|Basic Display') {{ continue }}
            $qw = $k.'HardwareInformation.qwMemorySize'
            $mb = if ($qw) {{ [Math]::Round([uint64]$qw / 1MB, 0) }} else {{ 0.0 }}
            if ($mb -gt $totalMb -or (-not $gpuName)) {{
                $gpuName = $desc.Trim()
                if ($mb -gt $totalMb) {{ $totalMb = $mb }}
            }}
        }}
    }} catch {{}}
    if (-not $gpuName) {{
        $vc = Get-CimInstance Win32_VideoController -ErrorAction SilentlyContinue | Where-Object {{
            $_.Name -notmatch 'Virtual Display|Basic Display'
        }} | Select-Object -First 1
        if ($vc) {{
            $gpuName = [string]$vc.Name
            if ($totalMb -le 0 -and $vc.AdapterRAM) {{ $totalMb = [Math]::Round([uint64]$vc.AdapterRAM / 1MB, 0) }}
        }}
    }}
    return @{{ Name = $gpuName; TotalMb = $totalMb }}
}}

function Get-SunshineConfPath {{
    foreach ($p in @('C:\Program Files\Sunshine\config\sunshine.conf', ""$env:ProgramFiles\Sunshine\config\sunshine.conf"")) {{
        if (Test-Path -LiteralPath $p) {{ return $p }}
    }}
    return ''
}}

function Get-SunshineOutputName {{
    $cp = Get-SunshineConfPath
    if (-not $cp) {{ return '' }}
    $line = Get-Content -LiteralPath $cp -ErrorAction SilentlyContinue | Where-Object {{ $_ -match '^\s*output_name\s*=' }} | Select-Object -First 1
    if ($line -and $line -match '^\s*output_name\s*=\s*(.+)$') {{ return $Matches[1].Trim() }}
    return ''
}}

function Sync-SunshineOutputName([string]$gdiName) {{
    if ([string]::IsNullOrWhiteSpace($gdiName)) {{ return $false }}
    $cp = Get-SunshineConfPath
    if (-not $cp) {{ return $false }}
    $lines = @(Get-Content -LiteralPath $cp -ErrorAction SilentlyContinue)
    $changed = $false
    $found = $false
    for ($i = 0; $i -lt $lines.Count; $i++) {{
        if ($lines[$i] -match '^\s*output_name\s*=\s*(.*)$') {{
            $found = $true
            $cur = $Matches[1].Trim()
            if ($cur -ine $gdiName) {{
                $lines[$i] = ""output_name = $gdiName""
                $changed = $true
            }}
            break
        }}
    }}
    if (-not $found) {{
        $lines += ""output_name = $gdiName""
        $changed = $true
    }}
    if ($changed) {{
        $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
        [System.IO.File]::WriteAllLines($cp, [string[]]$lines, $utf8NoBom)
    }}
    return $changed
}}

function Get-PrimaryGpuPowerState([object[]]$displayDevices = $null) {{
    try {{
        $devs = if ($null -ne $displayDevices) {{ $displayDevices }} else {{ @(Get-PnpDevice -Class Display -Status OK -ErrorAction SilentlyContinue) }}
        $pciGpu = $devs | Where-Object {{ $_.Status -eq 'OK' -and $_.InstanceId -like 'PCI\VEN_*' }} | Select-Object -First 1
        if (-not $pciGpu) {{ return '' }}
        $prop = Get-PnpDeviceProperty -InstanceId $pciGpu.InstanceId -KeyName 'DEVPKEY_Device_PowerData' -ErrorAction SilentlyContinue
        if ($prop -and $prop.Data -and $prop.Data.Length -ge 8) {{
            $st = [int][BitConverter]::ToUInt32($prop.Data, 4)
            switch ($st) {{
                1 {{ return 'D0' }}
                2 {{ return 'D1' }}
                3 {{ return 'D2' }}
                4 {{ return 'D3' }}
            }}
        }}
    }} catch {{}}
    return ''
}}

function Build-DisplaySnapshotObject([object[]]$activeDisplaysOverride = $null) {{
    $gpu = Get-PrimaryGpuInfo
    $allDispDevs = @(Get-PnpDevice -Class Display -ErrorAction SilentlyContinue)
    $gpuPower = Get-PrimaryGpuPowerState $allDispDevs
    $consoleDispState = Get-ConsoleDisplayState
    $usedDed = 0.0
    $usedShr = 0.0
    $topProcs = @()
    # Short-circuit BEFORE Get-Counter whenever GPU is in D3 sleep so polling can never wake D3 -> D0!
    if ($gpuPower -ne 'D3') {{
        try {{
            $allSamples = (Get-Counter '\GPU Adapter Memory(*)\Dedicated Usage', '\GPU Adapter Memory(*)\Shared Usage', '\GPU Process Memory(*)\Dedicated Usage' -ErrorAction Stop).CounterSamples
            $byPid = @{{}}
            foreach ($s in $allSamples) {{
                if ($s.CookedValue -le 0) {{ continue }}
                if ($s.Path -like '*\gpu adapter memory(*)\dedicated usage') {{
                    $usedDed += ([double]$s.CookedValue / 1MB)
                }} elseif ($s.Path -like '*\gpu adapter memory(*)\shared usage') {{
                    $usedShr += ([double]$s.CookedValue / 1MB)
                }} elseif ($s.Path -like '*\gpu process memory(*)\dedicated usage' -and $s.InstanceName -match 'pid_(\d+)_') {{
                    $p = [int]$Matches[1]
                    if (-not $byPid.ContainsKey($p)) {{ $byPid[$p] = 0L }}
                    $byPid[$p] += [long]$s.CookedValue
                }}
            }}
            if ($byPid.Count -gt 0) {{
                $procMap = @{{}}
                Get-Process -ErrorAction SilentlyContinue | ForEach-Object {{ $procMap[$_.Id] = $_.ProcessName }}
                $topProcs = @($byPid.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 10 | ForEach-Object {{
                    $mb = [Math]::Round($_.Value / 1MB, 1)
                    if ($mb -ge 0.1) {{
                        [PSCustomObject]@{{
                            pid         = [int]$_.Key
                            name        = if ($procMap.ContainsKey($_.Key)) {{ $procMap[$_.Key] }} else {{ ""PID $($_.Key)"" }}
                            dedicatedMb = $mb
                        }}
                    }}
                }})
            }}
        }} catch {{}}
    }}

    $vdd = Find-VddDevice
    $vddDetected = ($null -ne $vdd)
    $vddEnabled = ($vddDetected -and $vdd.Status -eq 'OK')

    $physMon = Get-PnpDevice -Class Monitor -ErrorAction SilentlyContinue | Where-Object {{
        $_.Status -eq 'OK' -and $_.InstanceId -notmatch 'MTT1337|VDD|IDD|PARSEC|SUDO' -and $_.FriendlyName -notmatch 'VDD|Virtual'
    }} | Select-Object -First 1

    $sunSvc = Get-Service -Name 'SunshineService' -ErrorAction SilentlyContinue
    $sunInstalled = ($null -ne $sunSvc)
    $sunRunning = ($sunInstalled -and $sunSvc.Status -eq 'Running')
    $explorerRunning = (@(Get-Process -Name 'explorer' -ErrorAction SilentlyContinue)).Count -gt 0
    $interactive = Test-InteractiveConsoleSession

    # Never spawn a Session 1 display query if the GPU is in D3 sleep or clearly headless (avoids waking D3 -> D0!)
    $skipSessionProbe = ($gpuPower -eq 'D3') -or (-not $vddEnabled -and $null -eq $physMon -and -not $explorerRunning)
    $activeDisplays = if ($null -ne $activeDisplaysOverride) {{
        @($activeDisplaysOverride)
    }} elseif ($interactive -and -not $skipSessionProbe) {{
        @(Invoke-Session1DisplayAction 'query' $true)
    }} else {{
        @()
    }}

    return [PSCustomObject]@{{
        gpuName                  = $gpu.Name
        gpuPowerState            = $gpuPower
        totalVramMb              = [Math]::Round($gpu.TotalMb, 0)
        usedDedicatedVramMb      = [Math]::Round($usedDed, 1)
        usedSharedVramMb         = [Math]::Round($usedShr, 1)
        consoleDisplayState      = $consoleDispState
        vddDetected              = $vddDetected
        vddFriendlyName          = if ($vddDetected) {{ [string]$vdd.FriendlyName }} else {{ '' }}
        vddInstanceId            = if ($vddDetected) {{ [string]$vdd.InstanceId }} else {{ '' }}
        vddEnabled               = $vddEnabled
        physicalMonitorConnected = ($null -ne $physMon) -or ((@($activeDisplays | Where-Object {{ -not $_.IsVirtual }})).Count -gt 0)
        physicalMonitorName      = if ($physMon) {{ [string]$physMon.FriendlyName }} else {{ '' }}
        explorerRunning          = $explorerRunning
        sunshineInstalled        = $sunInstalled
        sunshineRunning          = $sunRunning
        sunshineOutputName       = Get-SunshineOutputName
        interactiveSessionActive = $interactive
        activeDisplays           = @($activeDisplays)
        topVramProcesses         = @($topProcs)
    }}
}}
";
    }

    // -------------------------------------------------------------------------
    // Linux / Ubuntu Display (gdm3 / sddm / lightdm) & GPU VRAM (sysfs / fdinfo)
    // -------------------------------------------------------------------------

    internal static string BuildLinuxDisplaySnapshotPython(bool fastOnly)
    {
        string fastFlag = fastOnly ? "True" : "False";
        return $@"
import glob, json, os, re, subprocess

FAST_ONLY = {fastFlag}

def read_text(path):
    try:
        with open(path, 'r', encoding='utf-8', errors='replace') as f:
            return f.read().strip()
    except OSError:
        return ''

def run(cmd, timeout=3):
    try:
        return subprocess.check_output(cmd, stderr=subprocess.DEVNULL, text=True, timeout=timeout).strip()
    except Exception:
        return ''

def parse_size_bytes(val):
    m = re.match(r'^\s*(\d+(?:\.\d+)?)\s*(B|KiB|KB|MiB|MB|GiB|GB)?\s*$', val, re.IGNORECASE)
    if not m:
        return 0
    num = float(m.group(1))
    unit = (m.group(2) or 'B').lower()
    if unit in ('kib', 'kb'): return int(num * 1024)
    if unit in ('mib', 'mb'): return int(num * 1048576)
    if unit in ('gib', 'gb'): return int(num * 1073741824)
    return int(num)

def get_total_vram_mb(dev_path):
    mt = read_text(os.path.join(dev_path, 'mem_info_vram_total'))
    if mt.isdigit() and int(mt) > 0:
        return round(int(mt) / 1048576.0, 0)
    res_text = read_text(os.path.join(dev_path, 'resource'))
    best = 0
    for line in res_text.splitlines():
        parts = line.split()
        if len(parts) < 3: continue
        try:
            start, end, flags = int(parts[0], 16), int(parts[1], 16), int(parts[2], 16)
        except ValueError:
            continue
        if end <= start: continue
        size = end - start + 1
        if not (flags & 0x0100) and (flags & 0x2000) and size >= 536870912 and size > best:
            best = size
    return round(best / 1048576.0, 0) if best > 0 else 0.0

def get_primary_card():
    cards = sorted(c for c in glob.glob('/sys/class/drm/card[0-9]*') if '-' not in os.path.basename(c))
    chosen = None
    for card in cards:
        dev = os.path.join(card, 'device')
        if not os.path.isdir(dev): continue
        vendor = read_text(os.path.join(dev, 'vendor')).lower()
        if vendor in ('0x8086', '0x10de', '0x1002'):
            chosen = (card, dev, vendor)
            if vendor != '0x8086' or get_total_vram_mb(dev) >= 1024:
                break
    return chosen

gpu_stat = None
if os.path.exists('/usr/local/bin/pccontrol-gpu-stat'):
    out = run(['sudo', '-n', '/usr/local/bin/pccontrol-gpu-stat'], timeout=3)
    if out.startswith('{{'):
        try:
            gpu_stat = json.loads(out)
        except Exception:
            gpu_stat = None

card_info = get_primary_card()
gpu_name = ''
gpu_power = ''
total_mb = 0.0
used_ded = 0.0
used_shr = 0.0
top_procs = []

if gpu_stat is not None:
    gpu_power = gpu_stat.get('gpuPowerState', '')
    total_mb = float(gpu_stat.get('totalVramMb', 0.0) or 0.0)
    used_ded = float(gpu_stat.get('usedDedicatedVramMb', 0.0) or 0.0)
    used_shr = float(gpu_stat.get('usedSharedVramMb', 0.0) or 0.0)
    top_procs = gpu_stat.get('topVramProcesses', []) or []
elif card_info is not None:
    _card, dev_path, vendor = card_info
    total_mb = get_total_vram_mb(dev_path)
    rt = read_text(os.path.join(dev_path, 'power', 'runtime_status')).lower()
    ps = read_text(os.path.join(dev_path, 'power_state')).upper()
    if rt == 'suspended' or ps.startswith('D3'):
        gpu_power = 'D3'
    else:
        gpu_power = 'D0' if ps == 'D0' else (ps or 'D0')
        pdev = os.path.basename(os.path.realpath(dev_path))
        clients = {{}}
        for fp in glob.glob('/proc/[0-9]*/fdinfo/*'):
            try:
                t = open(fp, encoding='utf-8', errors='replace').read()
            except OSError:
                continue
            if 'drm-driver:' not in t: continue
            kv = dict((l.split(':', 1)[0].strip(), l.split(':', 1)[1].strip()) for l in t.splitlines() if l.startswith('drm-') and ':' in l)
            if kv.get('drm-pdev') and kv.get('drm-pdev') != pdev: continue
            cid = kv.get('drm-client-id', '')
            if not cid: continue
            pid = int(fp.split('/')[2])
            vb = 0
            for vk in ('drm-resident-vram0', 'drm-resident-local0', 'drm-resident-vram', 'drm-memory-vram'):
                if vk in kv:
                    vb = parse_size_bytes(kv[vk]); break
            gb = 0
            for gk in ('drm-resident-gtt', 'drm-memory-gtt'):
                if gk in kv:
                    gb = parse_size_bytes(kv[gk]); break
            key = (kv.get('drm-pdev') or pdev, cid)
            comm = read_text(f'/proc/{{pid}}/comm') or f'PID {{pid}}'
            if key not in clients or pid > clients[key]['pid']:
                clients[key] = {{'pid': pid, 'name': comm, 'vram': vb, 'gtt': gb}}
        by_pid = {{}}
        tb = tg = 0
        for c in clients.values():
            tb += c['vram']; tg += c['gtt']
            if c['vram'] > 0:
                by_pid.setdefault(c['pid'], {{'pid': c['pid'], 'name': c['name'], 'bytes': 0}})['bytes'] += c['vram']
        mu = read_text(os.path.join(dev_path, 'mem_info_vram_used'))
        if mu.isdigit() and int(mu) > tb: tb = int(mu)
        used_ded = round(tb / 1048576.0, 1)
        used_shr = round(tg / 1048576.0, 1)
        top_procs = [{{'pid': v['pid'], 'name': v['name'], 'dedicatedMb': round(v['bytes'] / 1048576.0, 1)}} for v in sorted(by_pid.values(), key=lambda x: x['bytes'], reverse=True)[:10] if v['bytes'] >= 104857]

# Display Manager status
dm_name = ''
dm_running = False
for cand in ('gdm3', 'gdm', 'sddm', 'lightdm'):
    st = run(['systemctl', 'is-active', cand])
    if st == 'active':
        dm_name, dm_running = cand, True
        break
    if not dm_name:
        lf = run(['systemctl', 'list-unit-files', f'{{cand}}.service', '--no-legend'])
        if lf.startswith(f'{{cand}}.service'):
            dm_name = cand

# Sunshine status
sun_installed = False
sun_running = False
for scope_args in ([], ['--user']):
    lf = run(['systemctl'] + scope_args + ['list-unit-files', 'sunshine.service', '--no-legend'])
    if 'sunshine.service' in lf:
        sun_installed = True
        if run(['systemctl'] + scope_args + ['is-active', 'sunshine.service']) == 'active':
            sun_running = True
            break

payload = {{
    'isLinux': True,
    'gpuPowerState': gpu_power,
    'totalVramMb': total_mb,
    'usedDedicatedVramMb': used_ded,
    'usedSharedVramMb': used_shr,
    'displayManagerName': dm_name or 'gdm3',
    'displayManagerRunning': dm_running,
    'explorerRunning': dm_running,
    'vddDetected': False,
    'vddEnabled': False,
    'sunshineInstalled': sun_installed,
    'sunshineRunning': sun_running,
    'topVramProcesses': top_procs
}}

if not FAST_ONLY:
    if card_info is not None:
        _c, dev_path, _v = card_info
        bdf = os.path.basename(os.path.realpath(dev_path))
        lp = run(['lspci', '-s', bdf])
        if ':' in lp:
            desc = lp.split(':', 2)[-1].strip()
            desc = re.sub(r'\s*\(rev [^)]+\)\s*$', '', desc)
            if 'DG2 [Arc A770]' in desc:
                desc = 'Intel(R) Arc(TM) A770 Graphics'
            gpu_name = desc
    if not gpu_name:
        nvs = run(['nvidia-smi', '--query-gpu=name', '--format=csv,noheader'])
        if nvs: gpu_name = nvs.splitlines()[0].strip()

    default_target = run(['systemctl', 'get-default'])
    active_displays = []
    phys_conn = False
    phys_name = ''
    disp_state = 0
    if card_info is not None:
        card_base = os.path.basename(card_info[0])
        for conn in sorted(glob.glob(f'/sys/class/drm/{{card_base}}-*')):
            cname = os.path.basename(conn)
            status = read_text(os.path.join(conn, 'status'))
            enabled = read_text(os.path.join(conn, 'enabled'))
            dpms = read_text(os.path.join(conn, 'dpms'))
            short = cname.replace(card_base + '-', '')
            if status == 'connected':
                phys_conn = True
                if not phys_name: phys_name = short
            if dpms.lower() == 'on' and enabled == 'enabled':
                disp_state = 1
            if enabled == 'enabled' or (dm_running and status == 'connected'):
                mode = read_text(os.path.join(conn, 'modes')).splitlines()
                w = h = 0
                if mode:
                    mm = re.match(r'(\d+)x(\d+)', mode[0])
                    if mm: w, h = int(mm.group(1)), int(mm.group(2))
                active_displays.append({{
                    'gdiName': short,
                    'friendlyName': f'{{short}} (DRM)',
                    'isVirtual': False,
                    'active': enabled == 'enabled',
                    'primary': len(active_displays) == 0,
                    'width': w,
                    'height': h,
                    'refreshHz': 0
                }})
    payload.update({{
        'gpuName': gpu_name or 'Linux GPU',
        'systemdDefaultTarget': default_target,
        'physicalMonitorConnected': phys_conn,
        'physicalMonitorName': phys_name,
        'consoleDisplayState': disp_state if card_info is not None else None,
        'interactiveSessionActive': dm_running,
        'activeDisplays': active_displays
    }})

print(json.dumps(payload))
";
    }

    internal static string BuildLinuxGpuVramStreamPython(int intervalMs)
    {
        int clamped = Math.Clamp(intervalMs, 100, 5000);
        return $@"
import glob, json, os, re, subprocess, sys, threading, time

INTERVAL = {clamped} / 1000.0
stop_flag = False
last_ping = time.monotonic()

def reader():
    global stop_flag, last_ping
    try:
        for line in sys.stdin:
            if line.strip().lower() == 'q':
                stop_flag = True
                break
            last_ping = time.monotonic()
    except Exception:
        stop_flag = True

threading.Thread(target=reader, daemon=True).start()

def read_text(p):
    try:
        with open(p, 'r', encoding='utf-8', errors='replace') as f:
            return f.read().strip()
    except OSError:
        return ''

def run(cmd):
    try:
        return subprocess.check_output(cmd, stderr=subprocess.DEVNULL, text=True, timeout=2).strip()
    except Exception:
        return ''

def get_card_dev():
    for c in sorted(glob.glob('/sys/class/drm/card[0-9]*')):
        if '-' in os.path.basename(c): continue
        d = os.path.join(c, 'device')
        if read_text(os.path.join(d, 'vendor')).lower() in ('0x8086', '0x10de', '0x1002'):
            return d
    return None

dev_path = get_card_dev()
has_helper = os.path.exists('/usr/local/bin/pccontrol-gpu-stat')
dm_name = 'gdm3'
dm_running = False
sun_installed = False
sun_running = False
last_meta = 0.0

while not stop_flag:
    now = time.monotonic()
    if now - last_ping > 14.0:
        break
    t0 = now

    if last_meta == 0.0 or (now - last_meta) >= 2.0:
        dm_running = False
        for cand in ('gdm3', 'gdm', 'sddm', 'lightdm'):
            if run(['systemctl', 'is-active', cand]) == 'active':
                dm_name, dm_running = cand, True
                break
        sun_running = False
        if sun_installed:
            sun_running = run(['systemctl', '--user', 'is-active', 'sunshine.service']) == 'active' or run(['systemctl', 'is-active', 'sunshine.service']) == 'active'
        last_meta = now

    gpu_power = ''
    ded_mb = 0.0
    shr_mb = 0.0
    procs = []
    # Check PCI PM sysfs FIRST — never call helper/fdinfo while suspended in D3!
    if dev_path:
        rt = read_text(os.path.join(dev_path, 'power', 'runtime_status')).lower()
        ps = read_text(os.path.join(dev_path, 'power_state')).upper()
        if rt == 'suspended' or ps.startswith('D3'):
            gpu_power = 'D3'
        else:
            gpu_power = 'D0' if ps == 'D0' else (ps or 'D0')
            if has_helper:
                out = run(['sudo', '-n', '/usr/local/bin/pccontrol-gpu-stat'])
                if out.startswith('{{'):
                    try:
                        d = json.loads(out)
                        gpu_power = d.get('gpuPowerState', gpu_power)
                        ded_mb = float(d.get('usedDedicatedVramMb', 0.0) or 0.0)
                        shr_mb = float(d.get('usedSharedVramMb', 0.0) or 0.0)
                        procs = d.get('topVramProcesses', []) or []
                    except Exception:
                        pass

    frame = {{
        'isLinux': True,
        'gpuPowerState': gpu_power,
        'usedDedicatedVramMb': ded_mb,
        'usedSharedVramMb': shr_mb,
        'displayManagerName': dm_name,
        'displayManagerRunning': dm_running,
        'explorerRunning': dm_running,
        'vddDetected': False,
        'vddEnabled': False,
        'sunshineInstalled': sun_installed,
        'sunshineRunning': sun_running,
        'topVramProcesses': procs
    }}
    sys.stdout.write('VRAM:' + json.dumps(frame) + '\n')
    sys.stdout.flush()

    remain = INTERVAL - (time.monotonic() - t0)
    while remain > 0 and not stop_flag:
        step = min(0.05, remain)
        time.sleep(step)
        remain -= step
";
    }

    public async Task<DisplayQueryResult> QueryDisplaySnapshotAsync(
        PcProfile profile,
        DisplaySettings settings,
        CancellationToken ct)
    {
        if (profile.UseAgent)
            return await _agentClient.QueryDisplaySnapshotAsync(profile, settings, fast: false, ct);

        if (await new PowerController(_agentClient).ResolveRemoteOsAsync(profile, ct) == RemoteOsKind.Linux)
        {
            string py = BuildLinuxDisplaySnapshotPython(fastOnly: false);
            string pyB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(py));
            var (lOk, lOut, lErr) = await PowerController.RunRemoteBashAsync(
                profile, $"python3 -c \"import base64; exec(base64.b64decode('{pyB64}').decode('utf-8'))\"", 20, ct);
            if (!lOk)
                return new DisplayQueryResult(false, lErr, null);

            try
            {
                var snap = ParseDisplaySnapshotJson(lOut);
                return snap is null
                    ? new DisplayQueryResult(false, "Empty Linux display status response.", null)
                    : new DisplayQueryResult(true, "Display & GPU status refreshed.", snap);
            }
            catch (Exception ex)
            {
                return new DisplayQueryResult(false, $"Could not parse Linux display status: {ex.Message}", null);
            }
        }

        string ps = BuildCommonPsFunctions(settings.PreferredVddInstanceId) + @"
$snap = Build-DisplaySnapshotObject
ConvertTo-Json -InputObject $snap -Depth 5 -Compress
";
        var (ok, stdOut, err) = await PowerController.RunRemotePowerShellAsync(profile, ps, 28, ct);
        if (!ok)
            return new DisplayQueryResult(false, err, null);

        try
        {
            var snap = ParseDisplaySnapshotJson(stdOut);
            return snap is null
                ? new DisplayQueryResult(false, "Empty display status response.", null)
                : new DisplayQueryResult(true, "Display & GPU status refreshed.", snap);
        }
        catch (Exception ex)
        {
            return new DisplayQueryResult(false, $"Could not parse display status: {ex.Message}", null);
        }
    }

    /// <summary>
    /// Fast lightweight GPU VRAM & process telemetry query (~0.4s, zero Session 1 tasks,
    /// zero C# compilation, never wakes sleeping monitors) designed for 5-second live polling.
    /// </summary>
    public async Task<DisplayQueryResult> QueryGpuVramFastAsync(
        PcProfile profile,
        DisplaySettings settings,
        RemoteDisplaySnapshot? previous,
        CancellationToken ct)
    {
        if (profile.UseAgent)
        {
            var agentRes = await _agentClient.QueryDisplaySnapshotAsync(profile, settings, fast: true, ct);
            if (agentRes.Success && agentRes.Snapshot is not null && previous is not null)
                MergeStaticFields(agentRes.Snapshot, previous);
            return agentRes;
        }

        if (await new PowerController(_agentClient).ResolveRemoteOsAsync(profile, ct) == RemoteOsKind.Linux)
        {
            string py = BuildLinuxDisplaySnapshotPython(fastOnly: true);
            string pyB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(py));
            var (lOk, lOut, lErr) = await PowerController.RunRemoteBashAsync(
                profile, $"python3 -c \"import base64; exec(base64.b64decode('{pyB64}').decode('utf-8'))\"", 10, ct);
            if (!lOk)
                return new DisplayQueryResult(false, lErr, null);

            try
            {
                var fast = ParseDisplaySnapshotJson(lOut);
                if (fast is null)
                    return new DisplayQueryResult(false, "Empty VRAM response.", null);
                if (previous is not null)
                    MergeStaticFields(fast, previous);
                return new DisplayQueryResult(true, "Live GPU VRAM updated.", fast);
            }
            catch (Exception ex)
            {
                return new DisplayQueryResult(false, $"Could not parse live VRAM: {ex.Message}", null);
            }
        }

        string prefEsc = PowerController.EscapePsSingleQuoted(settings.PreferredVddInstanceId?.Trim() ?? string.Empty);
        string ps = $@"
$ProgressPreference = 'SilentlyContinue'
$prefVdd = '{prefEsc}'
$vdd = $null
$allDisp = @(Get-PnpDevice -Class Display -ErrorAction SilentlyContinue)
if (-not [string]::IsNullOrWhiteSpace($prefVdd)) {{
    $vdd = $allDisp | Where-Object {{ $_.InstanceId -ieq $prefVdd }} | Select-Object -First 1
}}
if (-not $vdd) {{
    $vdd = $allDisp | Where-Object {{
        $_.InstanceId -match '^ROOT\\(DISPLAY|MTTVDD|IDD|PARSEC|SUDO)' -or
        $_.FriendlyName -match 'Virtual Display|VDD|Indirect Display|IddSample|Parsec Virtual|Apollo|SudoMaker|Amyuni' -or
        $_.Manufacturer -match 'MikeTheTech|Parsec|Amyuni|SudoMaker'
    }} | Select-Object -First 1
}}

$pciGpu = $allDisp | Where-Object {{ $_.Status -eq 'OK' -and $_.InstanceId -like 'PCI\VEN_*' }} | Select-Object -First 1
$gpuPower = ''
if ($pciGpu) {{
    try {{
        $prop = Get-PnpDeviceProperty -InstanceId $pciGpu.InstanceId -KeyName 'DEVPKEY_Device_PowerData' -ErrorAction SilentlyContinue
        if ($prop -and $prop.Data -and $prop.Data.Length -ge 8) {{
            $st = [int][BitConverter]::ToUInt32($prop.Data, 4)
            switch ($st) {{ 1 {{ $gpuPower = 'D0' }}; 2 {{ $gpuPower = 'D1' }}; 3 {{ $gpuPower = 'D2' }}; 4 {{ $gpuPower = 'D3' }} }}
        }}
    }} catch {{}}
}}

$usedDed = 0.0
$usedShr = 0.0
$topProcs = @()
# Short-circuit BEFORE Get-Counter when GPU is in D3 sleep!
if ($gpuPower -ne 'D3') {{
    try {{
        $allSamples = (Get-Counter '\GPU Adapter Memory(*)\Dedicated Usage', '\GPU Adapter Memory(*)\Shared Usage', '\GPU Process Memory(*)\Dedicated Usage' -ErrorAction Stop).CounterSamples
        $byPid = @{{}}
        foreach ($s in $allSamples) {{
            if ($s.CookedValue -le 0) {{ continue }}
            if ($s.Path -like '*\gpu adapter memory(*)\dedicated usage') {{
                $usedDed += ([double]$s.CookedValue / 1MB)
            }} elseif ($s.Path -like '*\gpu adapter memory(*)\shared usage') {{
                $usedShr += ([double]$s.CookedValue / 1MB)
            }} elseif ($s.Path -like '*\gpu process memory(*)\dedicated usage' -and $s.InstanceName -match 'pid_(\d+)_') {{
                $p = [int]$Matches[1]
                if (-not $byPid.ContainsKey($p)) {{ $byPid[$p] = 0L }}
                $byPid[$p] += [long]$s.CookedValue
            }}
        }}
        if ($byPid.Count -gt 0) {{
            $procMap = @{{}}
            Get-Process -ErrorAction SilentlyContinue | ForEach-Object {{ $procMap[$_.Id] = $_.ProcessName }}
            $topProcs = @($byPid.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 10 | ForEach-Object {{
                $mb = [Math]::Round($_.Value / 1MB, 1)
                if ($mb -ge 0.1) {{
                    [PSCustomObject]@{{
                        pid         = [int]$_.Key
                        name        = if ($procMap.ContainsKey($_.Key)) {{ $procMap[$_.Key] }} else {{ ""PID $($_.Key)"" }}
                        dedicatedMb = $mb
                    }}
                }}
            }})
        }}
    }} catch {{}}
}}

$sunSvc = Get-Service -Name 'SunshineService' -ErrorAction SilentlyContinue
$expRunning = (@(Get-Process -Name 'explorer' -ErrorAction SilentlyContinue)).Count -gt 0

[PSCustomObject]@{{
    gpuPowerState       = $gpuPower
    usedDedicatedVramMb = [Math]::Round($usedDed, 1)
    usedSharedVramMb    = [Math]::Round($usedShr, 1)
    vddDetected         = ($null -ne $vdd)
    vddFriendlyName     = if ($vdd) {{ [string]$vdd.FriendlyName }} else {{ '' }}
    vddInstanceId       = if ($vdd) {{ [string]$vdd.InstanceId }} else {{ '' }}
    vddEnabled          = ($null -ne $vdd -and $vdd.Status -eq 'OK')
    explorerRunning     = $expRunning
    sunshineInstalled   = ($null -ne $sunSvc)
    sunshineRunning     = ($null -ne $sunSvc -and $sunSvc.Status -eq 'Running')
    topVramProcesses    = @($topProcs)
}} | ConvertTo-Json -Depth 4 -Compress
";

        var (ok, stdOut, err) = await PowerController.RunRemotePowerShellAsync(profile, ps, 10, ct);
        if (!ok)
            return new DisplayQueryResult(false, err, null);

        try
        {
            var fast = ParseDisplaySnapshotJson(stdOut);
            if (fast is null)
                return new DisplayQueryResult(false, "Empty VRAM response.", null);

            if (previous is not null)
                MergeStaticFields(fast, previous);

            return new DisplayQueryResult(true, "Live GPU VRAM updated.", fast);
        }
        catch (Exception ex)
        {
            return new DisplayQueryResult(false, $"Could not parse live VRAM: {ex.Message}", null);
        }
    }

    internal static void MergeStaticFields(RemoteDisplaySnapshot fast, RemoteDisplaySnapshot previous)
    {
        fast.GpuName = previous.GpuName;
        fast.TotalVramMb = previous.TotalVramMb;
        fast.IsLinux = previous.IsLinux || fast.IsLinux;
        if (string.IsNullOrWhiteSpace(fast.DisplayManagerName)) fast.DisplayManagerName = previous.DisplayManagerName;
        if (string.IsNullOrWhiteSpace(fast.SystemdDefaultTarget)) fast.SystemdDefaultTarget = previous.SystemdDefaultTarget;
        fast.ConsoleDisplayState ??= previous.ConsoleDisplayState;
        fast.PhysicalMonitorConnected = previous.PhysicalMonitorConnected;
        fast.PhysicalMonitorName = previous.PhysicalMonitorName;
        fast.SunshineOutputName = previous.SunshineOutputName;
        fast.InteractiveSessionActive = previous.InteractiveSessionActive;
        // Keep active displays list unless we know VDD was turned off and shell suspended
        fast.ActiveDisplays = (!fast.VddEnabled && !fast.ExplorerRunning)
            ? []
            : previous.ActiveDisplays.Where(d => !d.IsVirtual || fast.VddEnabled).ToList();
    }

    /// <summary>
    /// Opens a single persistent SSH session streaming native Win32 PDH GPU VRAM &amp;
    /// CfgMgr32 D0/D3 power-state samples at up to 10 Hz (100 ms) with &lt; 1 ms per-sample overhead,
    /// zero GPU D3 wakeups, and an automatic 14-second heartbeat watchdog so no remote process can orphan.
    /// </summary>
    internal static string BuildGpuVramStreamScript(string preferredVddInstanceId, int intervalMs)
    {
        int clampedInterval = Math.Clamp(intervalMs, 100, 5000);
        string prefEsc = PowerController.EscapePsSingleQuoted(preferredVddInstanceId?.Trim() ?? string.Empty);

        return $@"
$ProgressPreference = 'SilentlyContinue'
$ErrorActionPreference = 'SilentlyContinue'
$prefVdd = '{prefEsc}'
$allDisp = @(Get-PnpDevice -Class Display -ErrorAction SilentlyContinue)
$vdd = $null
if (-not [string]::IsNullOrWhiteSpace($prefVdd)) {{
    $vdd = $allDisp | Where-Object {{ $_.InstanceId -ieq $prefVdd }} | Select-Object -First 1
}}
if (-not $vdd) {{
    $vdd = $allDisp | Where-Object {{
        $_.InstanceId -match '^ROOT\\(DISPLAY|MTTVDD|IDD|PARSEC|SUDO)' -or
        $_.FriendlyName -match 'Virtual Display|VDD|Indirect Display|IddSample|Parsec Virtual|Apollo|SudoMaker|Amyuni' -or
        $_.Manufacturer -match 'MikeTheTech|Parsec|Amyuni|SudoMaker'
    }} | Select-Object -First 1
}}
$pciGpu = $allDisp | Where-Object {{ $_.Status -eq 'OK' -and $_.InstanceId -like 'PCI\VEN_*' }} | Select-Object -First 1
$pciId = if ($pciGpu) {{ [string]$pciGpu.InstanceId }} else {{ '' }}
$vddId = if ($vdd) {{ [string]$vdd.InstanceId }} else {{ '' }}
$vddName = if ($vdd) {{ [string]$vdd.FriendlyName }} else {{ '' }}
$sunSvc = Get-Service -Name 'SunshineService' -ErrorAction SilentlyContinue
$sunInstalled = ($null -ne $sunSvc)

$src = @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using System.Threading;

public static class PcCtrlVramStream {{
    [DllImport(""pdh.dll"", CharSet=CharSet.Unicode)] static extern uint PdhOpenQuery(string ds, IntPtr ud, out IntPtr q);
    [DllImport(""pdh.dll"", CharSet=CharSet.Unicode)] static extern uint PdhAddEnglishCounter(IntPtr q, string path, IntPtr ud, out IntPtr c);
    [DllImport(""pdh.dll"")] static extern uint PdhCollectQueryData(IntPtr q);
    [DllImport(""pdh.dll"", CharSet=CharSet.Unicode)] static extern uint PdhGetFormattedCounterArray(IntPtr c, uint fmt, ref uint bufSize, ref uint count, IntPtr buf);
    [DllImport(""pdh.dll"")] static extern uint PdhCloseQuery(IntPtr q);

    [DllImport(""cfgmgr32.dll"", CharSet=CharSet.Unicode)] static extern uint CM_Locate_DevNodeW(out uint dn, string devId, uint flags);
    [DllImport(""cfgmgr32.dll"", CharSet=CharSet.Unicode)] static extern uint CM_Get_DevNode_PropertyW(uint dn, ref DEVPROPKEY key, out uint propType, byte[] buf, ref uint bufLen, uint flags);
    [DllImport(""cfgmgr32.dll"")] static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint dn, uint flags);

    [StructLayout(LayoutKind.Sequential)] struct PDH_FMT_COUNTERVALUE {{ public uint CStatus; public long LargeValue; }}
    [StructLayout(LayoutKind.Sequential)] struct PDH_FMT_COUNTERVALUE_ITEM {{ public IntPtr szName; public PDH_FMT_COUNTERVALUE FmtValue; }}
    [StructLayout(LayoutKind.Sequential)] struct DEVPROPKEY {{ public Guid fmtid; public uint pid; }}

    static readonly DEVPROPKEY DEVPKEY_Device_PowerData = new DEVPROPKEY {{
        fmtid = new Guid(""A45C254E-DF1C-4EFD-8020-67D146A850E0""),
        pid = 32
    }};

    static volatile bool _stop = false;
    static long _lastPingTicks = 0;

    static string EscapeJson(string s) {{
        if (string.IsNullOrEmpty(s)) return """";
        var sb = new StringBuilder(s.Length + 8);
        for (int i = 0; i < s.Length; i++) {{
            char ch = s[i];
            if (ch == '\\') sb.Append(""\\\\"");
            else if (ch == '""') sb.Append(""\\\"""");
            else if (ch == '\r') sb.Append(""\\r"");
            else if (ch == '\n') sb.Append(""\\n"");
            else if (ch == '\t') sb.Append(""\\t"");
            else if (ch >= 32) sb.Append(ch);
        }}
        return sb.ToString();
    }}

    static string ReadGpuPower(string pciId) {{
        if (string.IsNullOrEmpty(pciId)) return """";
        uint dn;
        if (CM_Locate_DevNodeW(out dn, pciId, 0) != 0) return """";
        DEVPROPKEY k = DEVPKEY_Device_PowerData;
        uint pt;
        uint len = 128;
        byte[] buf = new byte[128];
        if (CM_Get_DevNode_PropertyW(dn, ref k, out pt, buf, ref len, 0) == 0 && len >= 8) {{
            int st = (int)BitConverter.ToUInt32(buf, 4);
            if (st == 1) return ""D0"";
            if (st == 2) return ""D1"";
            if (st == 3) return ""D2"";
            if (st == 4) return ""D3"";
        }}
        return """";
    }}

    static bool IsDevStarted(string instId) {{
        if (string.IsNullOrEmpty(instId)) return false;
        uint dn;
        if (CM_Locate_DevNodeW(out dn, instId, 0) != 0) return false;
        uint st, prob;
        if (CM_Get_DevNode_Status(out st, out prob, dn, 0) != 0) return false;
        return (st & 0x00000008u) != 0 && prob == 0;
    }}

    static double ReadSumMb(IntPtr counter) {{
        if (counter == IntPtr.Zero) return 0.0;
        uint bs = 0, cnt = 0;
        PdhGetFormattedCounterArray(counter, 0x00000400u, ref bs, ref cnt, IntPtr.Zero);
        if (bs == 0 || cnt == 0) return 0.0;
        IntPtr mem = Marshal.AllocHGlobal((int)bs);
        try {{
            if (PdhGetFormattedCounterArray(counter, 0x00000400u, ref bs, ref cnt, mem) != 0) return 0.0;
            int sz = Marshal.SizeOf(typeof(PDH_FMT_COUNTERVALUE_ITEM));
            long sum = 0;
            for (int i = 0; i < cnt; i++) {{
                PDH_FMT_COUNTERVALUE_ITEM it = (PDH_FMT_COUNTERVALUE_ITEM)Marshal.PtrToStructure(
                    IntPtr.Add(mem, i * sz), typeof(PDH_FMT_COUNTERVALUE_ITEM));
                if (it.FmtValue.CStatus == 0 && it.FmtValue.LargeValue > 0) sum += it.FmtValue.LargeValue;
            }}
            return sum / 1048576.0;
        }} finally {{
            Marshal.FreeHGlobal(mem);
        }}
    }}

    static void ReadProcBytes(IntPtr counter, Dictionary<int, long> byPid) {{
        byPid.Clear();
        if (counter == IntPtr.Zero) return;
        uint bs = 0, cnt = 0;
        PdhGetFormattedCounterArray(counter, 0x00000400u, ref bs, ref cnt, IntPtr.Zero);
        if (bs == 0 || cnt == 0) return;
        IntPtr mem = Marshal.AllocHGlobal((int)bs);
        try {{
            if (PdhGetFormattedCounterArray(counter, 0x00000400u, ref bs, ref cnt, mem) != 0) return;
            int sz = Marshal.SizeOf(typeof(PDH_FMT_COUNTERVALUE_ITEM));
            for (int i = 0; i < cnt; i++) {{
                PDH_FMT_COUNTERVALUE_ITEM it = (PDH_FMT_COUNTERVALUE_ITEM)Marshal.PtrToStructure(
                    IntPtr.Add(mem, i * sz), typeof(PDH_FMT_COUNTERVALUE_ITEM));
                if (it.FmtValue.CStatus != 0 || it.FmtValue.LargeValue <= 0 || it.szName == IntPtr.Zero) continue;
                string name = Marshal.PtrToStringUni(it.szName);
                if (string.IsNullOrEmpty(name)) continue;
                int idx = name.IndexOf(""pid_"", StringComparison.OrdinalIgnoreCase);
                if (idx < 0) continue;
                int start = idx + 4;
                int end = start;
                while (end < name.Length && name[end] >= '0' && name[end] <= '9') end++;
                if (end <= start) continue;
                int pid;
                if (int.TryParse(name.Substring(start, end - start), out pid)) {{
                    long cur;
                    if (byPid.TryGetValue(pid, out cur)) byPid[pid] = cur + it.FmtValue.LargeValue;
                    else byPid[pid] = it.FmtValue.LargeValue;
                }}
            }}
        }} finally {{
            Marshal.FreeHGlobal(mem);
        }}
    }}

    static void RefreshProcNames(Dictionary<int, string> map, out bool explorerRunning) {{
        map.Clear();
        explorerRunning = false;
        Process[] procs = Process.GetProcesses();
        for (int i = 0; i < procs.Length; i++) {{
            try {{
                string pn = procs[i].ProcessName;
                map[procs[i].Id] = pn;
                if (!explorerRunning && string.Equals(pn, ""explorer"", StringComparison.OrdinalIgnoreCase))
                    explorerRunning = true;
            }} catch {{ }}
            finally {{
                try {{ procs[i].Dispose(); }} catch {{ }}
            }}
        }}
    }}

    static bool QuerySunshineRunning(bool installed) {{
        if (!installed) return false;
        try {{
            using (var sc = new ServiceController(""SunshineService"")) {{
                return sc.Status == ServiceControllerStatus.Running;
            }}
        }} catch {{
            return false;
        }}
    }}

    public static void Run(int intervalMs, string pciId, string vddId, string vddName, bool sunInstalled) {{
        _stop = false;
        Interlocked.Exchange(ref _lastPingTicks, Stopwatch.GetTimestamp());
        long watchdogTicks = Stopwatch.Frequency * 14L;

        Thread reader = new Thread(delegate() {{
            try {{
                while (!_stop) {{
                    string line = Console.In.ReadLine();
                    if (line == null || string.Equals(line.Trim(), ""q"", StringComparison.OrdinalIgnoreCase)) {{
                        _stop = true;
                        break;
                    }}
                    Interlocked.Exchange(ref _lastPingTicks, Stopwatch.GetTimestamp());
                }}
            }} catch {{
                _stop = true;
            }}
        }});
        reader.IsBackground = true;
        reader.Start();

        IntPtr q = IntPtr.Zero, cDed = IntPtr.Zero, cShr = IntPtr.Zero, cProc = IntPtr.Zero;
        if (PdhOpenQuery(null, IntPtr.Zero, out q) != 0) return;
        PdhAddEnglishCounter(q, @""\GPU Adapter Memory(*)\Dedicated Usage"", IntPtr.Zero, out cDed);
        PdhAddEnglishCounter(q, @""\GPU Adapter Memory(*)\Shared Usage"", IntPtr.Zero, out cShr);
        PdhAddEnglishCounter(q, @""\GPU Process Memory(*)\Dedicated Usage"", IntPtr.Zero, out cProc);

        var procNames = new Dictionary<int, string>();
        var byPid = new Dictionary<int, long>();
        bool explorerRunning = false;
        bool vddDetected = !string.IsNullOrEmpty(vddId);
        bool vddEnabled = false;
        bool sunRunning = false;
        string gpuPower = """";
        string escVddName = EscapeJson(vddName);
        string escVddId = EscapeJson(vddId);

        var metaSw = Stopwatch.StartNew();
        bool firstMeta = true;
        var tickSw = new Stopwatch();
        var sb = new StringBuilder(1024);

        try {{
            while (!_stop) {{
                long now = Stopwatch.GetTimestamp();
                if (now - Interlocked.Read(ref _lastPingTicks) > watchdogTicks) break;

                tickSw.Restart();

                if (firstMeta || metaSw.ElapsedMilliseconds >= 2000) {{
                    RefreshProcNames(procNames, out explorerRunning);
                    gpuPower = ReadGpuPower(pciId);
                    vddEnabled = vddDetected && IsDevStarted(vddId);
                    sunRunning = QuerySunshineRunning(sunInstalled);
                    metaSw.Restart();
                    firstMeta = false;
                }} else {{
                    gpuPower = ReadGpuPower(pciId);
                }}

                double usedDed = 0.0;
                double usedShr = 0.0;
                byPid.Clear();
                // D3 short-circuit: never call PdhCollectQueryData while GPU is asleep in D3!
                if (!string.Equals(gpuPower, ""D3"", StringComparison.OrdinalIgnoreCase)) {{
                    if (PdhCollectQueryData(q) == 0) {{
                        usedDed = ReadSumMb(cDed);
                        usedShr = ReadSumMb(cShr);
                        ReadProcBytes(cProc, byPid);
                    }}
                }}

                // If an unknown PID appeared between 2s metadata refreshes, resolve it immediately
                bool missingPid = false;
                foreach (KeyValuePair<int, long> kv in byPid) {{
                    if (!procNames.ContainsKey(kv.Key)) {{ missingPid = true; break; }}
                }}
                if (missingPid) RefreshProcNames(procNames, out explorerRunning);

                var ranked = new List<KeyValuePair<int, long>>(byPid);
                ranked.Sort(delegate(KeyValuePair<int, long> a, KeyValuePair<int, long> b) {{
                    return b.Value.CompareTo(a.Value);
                }});

                sb.Length = 0;
                sb.Append(""VRAM:{{\""gpuPowerState\"":\""""); sb.Append(EscapeJson(gpuPower));
                sb.Append(""\"",\""usedDedicatedVramMb\"":""); sb.Append(Math.Round(usedDed, 1).ToString(""0.0"", CultureInfo.InvariantCulture));
                sb.Append("",\""usedSharedVramMb\"":""); sb.Append(Math.Round(usedShr, 1).ToString(""0.0"", CultureInfo.InvariantCulture));
                sb.Append("",\""vddDetected\"":""); sb.Append(vddDetected ? ""true"" : ""false"");
                sb.Append("",\""vddFriendlyName\"":\""""); sb.Append(escVddName);
                sb.Append(""\"",\""vddInstanceId\"":\""""); sb.Append(escVddId);
                sb.Append(""\"",\""vddEnabled\"":""); sb.Append(vddEnabled ? ""true"" : ""false"");
                sb.Append("",\""explorerRunning\"":""); sb.Append(explorerRunning ? ""true"" : ""false"");
                sb.Append("",\""sunshineInstalled\"":""); sb.Append(sunInstalled ? ""true"" : ""false"");
                sb.Append("",\""sunshineRunning\"":""); sb.Append(sunRunning ? ""true"" : ""false"");
                sb.Append("",\""topVramProcesses\"":["");

                int emitted = 0;
                for (int i = 0; i < ranked.Count && emitted < 10; i++) {{
                    double mb = Math.Round(ranked[i].Value / 1048576.0, 1);
                    if (mb < 0.1) continue;
                    if (emitted > 0) sb.Append(',');
                    int pid = ranked[i].Key;
                    string pname;
                    if (!procNames.TryGetValue(pid, out pname)) pname = ""PID "" + pid.ToString(CultureInfo.InvariantCulture);
                    sb.Append(""{{\""pid\"":""); sb.Append(pid.ToString(CultureInfo.InvariantCulture));
                    sb.Append("",\""name\"":\""""); sb.Append(EscapeJson(pname));
                    sb.Append(""\"",\""dedicatedMb\"":""); sb.Append(mb.ToString(""0.0"", CultureInfo.InvariantCulture));
                    sb.Append('}}');
                    emitted++;
                }}
                sb.Append(""]}}"");

                Console.Out.WriteLine(sb.ToString());
                Console.Out.Flush();

                int remain = intervalMs - (int)tickSw.ElapsedMilliseconds;
                while (remain > 0 && !_stop) {{
                    int step = remain > 50 ? 50 : remain;
                    Thread.Sleep(step);
                    remain -= step;
                }}
            }}
        }} finally {{
            PdhCloseQuery(q);
        }}
    }}
}}
'@

Add-Type -TypeDefinition $src -ReferencedAssemblies 'System.ServiceProcess' -Language CSharp
[PcCtrlVramStream]::Run({clampedInterval}, $pciId, $vddId, $vddName, $sunInstalled)
";
    }

    public async Task StreamGpuVramLiveAsync(
        PcProfile profile,
        DisplaySettings settings,
        int intervalMs,
        Func<RemoteDisplaySnapshot?> getBaseline,
        Action<RemoteDisplaySnapshot> onSample,
        CancellationToken ct)
    {
        if (profile.UseAgent)
        {
            await _agentClient.StreamVramAsync(profile, settings, intervalMs, getBaseline, onSample, ct);
            return;
        }

        string target = profile.EffectiveSshTarget;
        if (string.IsNullOrWhiteSpace(target)) return;

        bool isLinux = await new PowerController(_agentClient).ResolveRemoteOsAsync(profile, ct) == RemoteOsKind.Linux;
        if (isLinux)
        {
            await StreamLinuxGpuVramLiveAsync(profile, intervalMs, getBaseline, onSample, ct);
            return;
        }

        string remotePs = BuildGpuVramStreamScript(settings.PreferredVddInstanceId, intervalMs);
        string payloadB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(remotePs));
        const string remoteLoader = "powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"$b=[Console]::In.ReadLine(); if($b){Invoke-Expression ([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b)))}\"";

        var psi = new ProcessStartInfo
        {
            FileName = PowerController.ResolveSshExecutable(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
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

        if (string.IsNullOrWhiteSpace(profile.SshHost) && profile.SshPort is > 0 and not 22)
        {
            psi.ArgumentList.Add("-p");
            psi.ArgumentList.Add(profile.SshPort.ToString());
        }

        psi.ArgumentList.Add(target);
        psi.ArgumentList.Add(remoteLoader);

        using var proc = Process.Start(psi);
        if (proc is null) return;

        using var stopReg = ct.Register(() =>
        {
            try
            {
                proc.StandardInput.WriteLine("q");
                proc.StandardInput.Flush();
                proc.StandardInput.Close();
            }
            catch { }
        });

        try
        {
            await proc.StandardInput.WriteLineAsync(payloadB64.AsMemory(), ct);
            await proc.StandardInput.FlushAsync(ct);

            // Background stderr drain + 4-second keepalive heartbeat so the remote watchdog stays alive
            _ = Task.Run(async () =>
            {
                try { await proc.StandardError.ReadToEndAsync(ct); } catch { }
            }, CancellationToken.None);

            using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task heartbeatTask = Task.Run(async () =>
            {
                try
                {
                    while (!heartbeatCts.Token.IsCancellationRequested)
                    {
                        await Task.Delay(4000, heartbeatCts.Token);
                        await proc.StandardInput.WriteLineAsync("p".AsMemory(), heartbeatCts.Token);
                        await proc.StandardInput.FlushAsync(heartbeatCts.Token);
                    }
                }
                catch { }
            }, CancellationToken.None);

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    string? line = await proc.StandardOutput.ReadLineAsync(ct);
                    if (line is null) break;
                    if (!line.StartsWith("VRAM:", StringComparison.Ordinal)) continue;

                    try
                    {
                        var fast = ParseDisplaySnapshotJson(line[5..]);
                        if (fast is null) continue;
                        var baseline = getBaseline();
                        if (baseline is not null)
                            MergeStaticFields(fast, baseline);
                        onSample(fast);
                    }
                    catch { }
                }
            }
            finally
            {
                heartbeatCts.Cancel();
                try { await heartbeatTask; } catch { }
            }
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            try
            {
                proc.StandardInput.WriteLine("q");
                proc.StandardInput.Flush();
                proc.StandardInput.Close();
            }
            catch { }

            try
            {
                if (!proc.HasExited)
                {
                    using var graceCts = new CancellationTokenSource(600);
                    try { await proc.WaitForExitAsync(graceCts.Token); } catch { }
                }
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch { }
        }
    }

    private async Task StreamLinuxGpuVramLiveAsync(
        PcProfile profile,
        int intervalMs,
        Func<RemoteDisplaySnapshot?> getBaseline,
        Action<RemoteDisplaySnapshot> onSample,
        CancellationToken ct)
    {
        string py = BuildLinuxGpuVramStreamPython(intervalMs);
        var (psi, _) = PowerController.CreateStreamingLinuxPythonStartInfo(profile, py);
        if (psi is null) return;

        using var proc = Process.Start(psi);
        if (proc is null) return;

        using var stopReg = ct.Register(() =>
        {
            try
            {
                proc.StandardInput.WriteLine("q");
                proc.StandardInput.Flush();
                proc.StandardInput.Close();
            }
            catch { }
        });

        try
        {
            _ = Task.Run(async () =>
            {
                try { await proc.StandardError.ReadToEndAsync(ct); } catch { }
            }, CancellationToken.None);

            using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task heartbeatTask = Task.Run(async () =>
            {
                try
                {
                    while (!heartbeatCts.Token.IsCancellationRequested)
                    {
                        await Task.Delay(4000, heartbeatCts.Token);
                        await proc.StandardInput.WriteLineAsync("p".AsMemory(), heartbeatCts.Token);
                        await proc.StandardInput.FlushAsync(heartbeatCts.Token);
                    }
                }
                catch { }
            }, CancellationToken.None);

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    string? line = await proc.StandardOutput.ReadLineAsync(ct);
                    if (line is null) break;
                    if (!line.StartsWith("VRAM:", StringComparison.Ordinal)) continue;
                    try
                    {
                        var fast = ParseDisplaySnapshotJson(line[5..]);
                        if (fast is null) continue;
                        var baseline = getBaseline();
                        if (baseline is not null)
                            MergeStaticFields(fast, baseline);
                        onSample(fast);
                    }
                    catch { }
                }
            }
            finally
            {
                heartbeatCts.Cancel();
                try { await heartbeatTask; } catch { }
            }
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            try
            {
                proc.StandardInput.WriteLine("q");
                proc.StandardInput.Flush();
                proc.StandardInput.Close();
            }
            catch { }
            try
            {
                if (!proc.HasExited)
                {
                    using var graceCts = new CancellationTokenSource(600);
                    try { await proc.WaitForExitAsync(graceCts.Token); } catch { }
                }
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch { }
        }
    }

    public async Task<CommandResult> SetLinuxBootTargetAsync(PcProfile profile, bool headlessBoot, CancellationToken ct)
    {
        if (profile.UseAgent)
        {
            var res = await _agentClient.ApplyDisplayModeAsync(profile, new DisplayModeRequestDto
            {
                Mode = "SetBootTarget",
                HeadlessBoot = headlessBoot
            }, ct);
            return new CommandResult(res.Success, res.Message);
        }

        string target = headlessBoot ? "multi-user.target" : "graphical.target";
        string script = $"set -euo pipefail; sudo -n /usr/bin/systemctl set-default {target}; echo 'Default boot target set to {target}.'";
        return await PowerController.RunRemoteBashOutcomeAsync(profile, script, 14, $"Default boot target set to {target}.", ct);
    }

    public async Task<DisplayQueryResult> SwitchDisplayModeAsync(
        PcProfile profile,
        DisplayModePreset targetMode,
        DisplaySettings settings,
        CancellationToken ct)
    {
        if (profile.UseAgent)
        {
            var req = new DisplayModeRequestDto
            {
                Mode = targetMode.ToString(),
                ManageSunshine = settings.ManageSunshine,
                SyncSunshineOutput = settings.SyncSunshineOutput,
                SuspendShellInServerMode = settings.SuspendShellInServerMode,
                TrimOverlaysInServerMode = settings.TrimOverlaysInServerMode,
                RecycleDwmInServerMode = settings.RecycleDwmInServerMode,
                PreferredVddInstanceId = settings.PreferredVddInstanceId ?? string.Empty
            };
            return await _agentClient.ApplyDisplayModeAsync(profile, req, ct);
        }

        if (await new PowerController(_agentClient).ResolveRemoteOsAsync(profile, ct) == RemoteOsKind.Linux)
        {
            string modeKey = targetMode switch
            {
                DisplayModePreset.DeskMonitor => "desk",
                DisplayModePreset.MoonlightVdd => "moonlight",
                DisplayModePreset.HeadlessServer => "headless",
                _ => throw new ArgumentOutOfRangeException(nameof(targetMode), targetMode, "Unsupported display mode preset.")
            };
            string manageSunFlag = settings.ManageSunshine ? "1" : "0";
            string script = $@"
set -euo pipefail
dm=''
for c in gdm3 gdm sddm lightdm; do
  if systemctl list-unit-files ""$c.service"" --no-legend 2>/dev/null | grep -q ""^$c.service""; then
    dm=""$c""
    break
  fi
done
[ -z ""$dm"" ] && dm='gdm3'

has_sun=0
sun_user=0
if systemctl --user list-unit-files sunshine.service --no-legend 2>/dev/null | grep -q 'sunshine.service'; then
  has_sun=1; sun_user=1
elif systemctl list-unit-files sunshine.service --no-legend 2>/dev/null | grep -q 'sunshine.service'; then
  has_sun=1; sun_user=0
fi

stop_sun() {{
  if [ ""{manageSunFlag}"" = '1' ] && [ ""$has_sun"" = '1' ]; then
    if [ ""$sun_user"" = '1' ]; then systemctl --user stop sunshine.service 2>/dev/null || true
    else sudo -n /usr/bin/systemctl stop sunshine.service 2>/dev/null || true; fi
  fi
}}

case '{modeKey}' in
  headless)
    stop_sun
    sudo -n /usr/bin/systemctl stop ""$dm""
    sleep 1.5
    ;;
  desk)
    stop_sun
    sudo -n /usr/bin/systemctl start ""$dm""
    sleep 2.5
    ;;
  moonlight)
    sudo -n /usr/bin/systemctl start ""$dm""
    if [ ""$has_sun"" = '1' ]; then
      if [ ""$sun_user"" = '1' ]; then systemctl --user start sunshine.service
      else sudo -n /usr/bin/systemctl start sunshine.service; fi
    else
      echo 'ERR_NO_SUNSHINE:Sunshine is not installed on this Linux host.' >&2
      exit 2
    fi
    sleep 2.0
    ;;
esac
";
            var (lOk, _, lErr) = await PowerController.RunRemoteBashAsync(profile, script, 28, ct);
            if (!lOk)
                return new DisplayQueryResult(false, lErr.Replace("ERR_NO_SUNSHINE:", "", StringComparison.Ordinal), null);

            var fresh = await QueryDisplaySnapshotAsync(profile, settings, ct);
            if (!fresh.Success || fresh.Snapshot is null)
                return fresh;

            string lMsg = targetMode switch
            {
                DisplayModePreset.DeskMonitor => $"Switched to Desktop mode ({fresh.Snapshot.DisplayManagerName} active).",
                DisplayModePreset.MoonlightVdd => "Switched to Desktop + Sunshine streaming mode.",
                DisplayModePreset.HeadlessServer => $"Switched to Headless Server mode ({fresh.Snapshot.DisplayManagerName} stopped, {FormatVram(fresh.Snapshot.UsedDedicatedVramMb)} VRAM).",
                _ => "Display mode updated."
            };
            return new DisplayQueryResult(true, lMsg, fresh.Snapshot);
        }

        string manageSun = settings.ManageSunshine ? "$true" : "$false";
        string syncSun = settings.SyncSunshineOutput ? "$true" : "$false";
        string suspendShell = settings.SuspendShellInServerMode ? "$true" : "$false";
        string trimOverlays = settings.TrimOverlaysInServerMode ? "$true" : "$false";
        string recycleDwm = settings.RecycleDwmInServerMode ? "$true" : "$false";

        string modeBody = targetMode switch
        {
            DisplayModePreset.DeskMonitor => $@"
$manageSun = {manageSun}
if ($manageSun) {{
    $sun = Get-Service -Name 'SunshineService' -ErrorAction SilentlyContinue
    if ($sun -and $sun.Status -ne 'Stopped') {{
        Stop-Service -Name 'SunshineService' -Force -ErrorAction SilentlyContinue
    }}
}}
$vdd = Find-VddDevice
if ($vdd -and $vdd.Status -eq 'OK') {{
    Disable-PnpDevice -InstanceId $vdd.InstanceId -Confirm:$false -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 1200
}}
if ((@(Get-Process -Name 'explorer' -ErrorAction SilentlyContinue)).Count -eq 0) {{
    Start-InConsoleSession 'explorer.exe'
    Start-Sleep -Milliseconds 1500
}}
if (Test-Path -LiteralPath $overlayMarkerFile) {{
    try {{
        $saved = @(Get-Content -LiteralPath $overlayMarkerFile -Raw | ConvertFrom-Json)
        foreach ($exePath in $saved) {{
            if ($exePath -and (Test-Path -LiteralPath $exePath)) {{
                Start-InConsoleSession $exePath
            }}
        }}
    }} catch {{}}
    Remove-Item -LiteralPath $overlayMarkerFile -Force -ErrorAction SilentlyContinue
}}
$active = Invoke-Session1DisplayAction 'isolate-physical' $true
Start-Sleep -Milliseconds 800
$snap = Build-DisplaySnapshotObject $active
ConvertTo-Json -InputObject $snap -Depth 5 -Compress
",

            DisplayModePreset.MoonlightVdd => $@"
$manageSun = {manageSun}
$syncSun = {syncSun}
$vdd = Find-VddDevice
if (-not $vdd) {{
    throw 'No Virtual Display Driver (VDD) was found on the remote PC.'
}}
$vddWasDisabled = ($vdd.Status -ne 'OK')
if ($vddWasDisabled) {{
    Enable-PnpDevice -InstanceId $vdd.InstanceId -Confirm:$false -ErrorAction Stop
    Start-Sleep -Seconds 2
}}
if ((@(Get-Process -Name 'explorer' -ErrorAction SilentlyContinue)).Count -eq 0) {{
    Start-InConsoleSession 'explorer.exe'
    Start-Sleep -Milliseconds 1800
}}
if (Test-Path -LiteralPath $overlayMarkerFile) {{
    try {{
        $saved = @(Get-Content -LiteralPath $overlayMarkerFile -Raw | ConvertFrom-Json)
        foreach ($exePath in $saved) {{
            if ($exePath -and (Test-Path -LiteralPath $exePath)) {{
                Start-InConsoleSession $exePath
            }}
        }}
    }} catch {{}}
    Remove-Item -LiteralPath $overlayMarkerFile -Force -ErrorAction SilentlyContinue
}}
$active = @(Invoke-Session1DisplayAction 'isolate-vdd' $true)
$vddOut = $active | Where-Object {{ $_.IsVirtual -and $_.GdiName }} | Select-Object -First 1
if (-not $vddOut) {{
    Start-Sleep -Milliseconds 1500
    $active = @(Invoke-Session1DisplayAction 'isolate-vdd' $true)
    $vddOut = $active | Where-Object {{ $_.IsVirtual -and $_.GdiName }} | Select-Object -First 1
}}
$sunChanged = $false
if ($syncSun -and $vddOut -and $vddOut.GdiName) {{
    $sunChanged = Sync-SunshineOutputName ([string]$vddOut.GdiName)
}}
if ($manageSun) {{
    $sun = Get-Service -Name 'SunshineService' -ErrorAction SilentlyContinue
    if ($sun) {{
        if ($sun.StartType -eq 'Disabled') {{
            Set-Service -Name 'SunshineService' -StartupType Manual -ErrorAction SilentlyContinue
        }}
        if ($sun.Status -eq 'Running' -and ($vddWasDisabled -or $sunChanged)) {{
            Restart-Service -Name 'SunshineService' -Force -ErrorAction SilentlyContinue
        }} elseif ($sun.Status -ne 'Running') {{
            Start-Service -Name 'SunshineService' -ErrorAction SilentlyContinue
        }}
    }}
}}
Start-Sleep -Milliseconds 1000
$snap = Build-DisplaySnapshotObject $active
ConvertTo-Json -InputObject $snap -Depth 5 -Compress
",

            DisplayModePreset.HeadlessServer => $@"
$manageSun = {manageSun}
$suspendShell = {suspendShell}
$trimOverlays = {trimOverlays}
$recycleDwm = {recycleDwm}

if ($manageSun) {{
    $sun = Get-Service -Name 'SunshineService' -ErrorAction SilentlyContinue
    if ($sun -and $sun.Status -ne 'Stopped') {{
        Stop-Service -Name 'SunshineService' -Force -ErrorAction SilentlyContinue
    }}
}}
$vdd = Find-VddDevice
if ($vdd -and $vdd.Status -eq 'OK') {{
    Disable-PnpDevice -InstanceId $vdd.InstanceId -Confirm:$false -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 1200
}}

if ($trimOverlays) {{
    $restoreExes = @()
    $pt = Get-Process -Name 'PowerToys' -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($pt -and $pt.Path) {{ $restoreExes += $pt.Path }}
    if ($restoreExes.Count -gt 0) {{
        ConvertTo-Json -InputObject @($restoreExes) -Compress | Set-Content -LiteralPath $overlayMarkerFile -Encoding UTF8
    }}
    Get-Process -ErrorAction SilentlyContinue | Where-Object {{
        $_.ProcessName -eq 'PowerToys' -or
        $_.ProcessName -like 'PowerToys.*' -or
        $_.ProcessName -eq 'IntelGraphicsSoftware.Overlay' -or
        $_.ProcessName -eq 'NVIDIA Overlay'
    }} | Stop-Process -Force -ErrorAction SilentlyContinue
}}

if ($suspendShell) {{
    & taskkill.exe /F /IM explorer.exe 2>&1 | Out-Null
    foreach ($sh in @('StartMenuExperienceHost','ShellExperienceHost','LockApp','ApplicationFrameHost','PhoneExperienceHost','SearchHost','TextInputHost','ShellHost')) {{
        Stop-Process -Name $sh -Force -ErrorAction SilentlyContinue
    }}
    Start-Sleep -Milliseconds 900
    if ($recycleDwm) {{
        Stop-Process -Name 'dwm' -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 1800
        # Stop any ShellHost respawned during headless DWM restart
        Stop-Process -Name 'ShellHost' -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 500
    }}
}} else {{
    Start-Sleep -Milliseconds 600
}}

# Power off monitor AFTER shell suspension & DWM recycle so DWM respawn never wakes GPU back to D0!
# Dispatch via SYSTEM -> Session 1 (WinSta0\Winlogon & WinSta0\Default) so it works at Lock Screen too.
Invoke-SystemConsoleMonitorPower $false
if (Test-InteractiveConsoleSession) {{
    [void](Invoke-Session1DisplayAction 'monitor-off' $false)
}}
Start-Sleep -Milliseconds 400

$snap = Build-DisplaySnapshotObject @()
ConvertTo-Json -InputObject $snap -Depth 5 -Compress
",

            _ => throw new ArgumentOutOfRangeException(nameof(targetMode), targetMode, "Unsupported display mode preset.")
        };

        string ps = BuildCommonPsFunctions(settings.PreferredVddInstanceId) + modeBody;
        var (ok, stdOut, err) = await PowerController.RunRemotePowerShellAsync(profile, ps, 35, ct);
        if (!ok)
            return new DisplayQueryResult(false, err, null);

        try
        {
            var snap = ParseDisplaySnapshotJson(stdOut);
            if (snap is null)
                return new DisplayQueryResult(false, "Mode switch returned empty status.", null);

            string msg = targetMode switch
            {
                DisplayModePreset.DeskMonitor => "Switched to Desk Monitor mode (VDD disabled, desktop ready).",
                DisplayModePreset.MoonlightVdd => string.IsNullOrWhiteSpace(snap.SunshineOutputName)
                    ? "Switched to Moonlight / Virtual Display mode."
                    : $"Switched to Moonlight / VDD mode (Sunshine synced to {snap.SunshineOutputName}).",
                DisplayModePreset.HeadlessServer => $"Switched to Headless Server mode ({FormatVram(snap.UsedDedicatedVramMb)} VRAM used).",
                _ => "Display mode updated."
            };
            return new DisplayQueryResult(true, msg, snap);
        }
        catch (Exception ex)
        {
            return new DisplayQueryResult(false, $"Mode ran, but status parse failed: {ex.Message}", null);
        }
    }

    public async Task<CommandResult> SendMonitorPowerAsync(PcProfile profile, bool turnOn, CancellationToken ct)
    {
        if (profile.UseAgent)
        {
            var res = await _agentClient.ApplyDisplayModeAsync(profile, new DisplayModeRequestDto
            {
                Mode = turnOn ? "MonitorOn" : "MonitorOff"
            }, ct);
            return new CommandResult(res.Success, res.Message);
        }

        if (await new PowerController(_agentClient).ResolveRemoteOsAsync(profile, ct) == RemoteOsKind.Linux)
        {
            string act = turnOn ? "start" : "stop";
            string script = $@"
set -euo pipefail
dm=''
for c in gdm3 gdm sddm lightdm; do
  if systemctl list-unit-files ""$c.service"" --no-legend 2>/dev/null | grep -q ""^$c.service""; then
    dm=""$c""
    break
  fi
done
if [ -z ""$dm"" ]; then
  echo 'No display manager found on this Linux host.' >&2
  exit 1
fi
sudo -n /usr/bin/systemctl {act} ""$dm""
echo ""{(turnOn ? "Started" : "Stopped")} $dm.""
";
            return await PowerController.RunRemoteBashOutcomeAsync(profile, script, 18,
                turnOn ? "Started display manager (GNOME/GUI)." : "Stopped display manager (headless).", ct);
        }

        string action = turnOn ? "monitor-on" : "monitor-off";
        string onBool = turnOn ? "$true" : "$false";
        string ps = BuildCommonPsFunctions(string.Empty) + $@"
Invoke-SystemConsoleMonitorPower {onBool}
if (Test-InteractiveConsoleSession) {{
    [void](Invoke-Session1DisplayAction '{action}' $false)
}}
Write-Output 'OK'
";
        return await PowerController.RunRemotePowerShellOutcomeAsync(
            profile, ps, 20,
            turnOn ? "Sent wake signal to physical monitor." : "Powered off physical monitor (DPMS standby).",
            ct);
    }

    public async Task<CommandResult> RestartExplorerAsync(PcProfile profile, CancellationToken ct)
    {
        if (profile.UseAgent)
        {
            var res = await _agentClient.ApplyDisplayModeAsync(profile, new DisplayModeRequestDto
            {
                Mode = "RestartShell"
            }, ct);
            return new CommandResult(res.Success, res.Message);
        }

        if (await new PowerController(_agentClient).ResolveRemoteOsAsync(profile, ct) == RemoteOsKind.Linux)
        {
            const string script = """
set -euo pipefail
dm=''
for c in gdm3 gdm sddm lightdm; do
  if systemctl list-unit-files "$c.service" --no-legend 2>/dev/null | grep -q "^$c.service"; then
    dm="$c"
    break
  fi
done
[ -z "$dm" ] && dm='gdm3'
sudo -n /usr/bin/systemctl restart "$dm"
echo "Restarted $dm desktop session."
""";
            return await PowerController.RunRemoteBashOutcomeAsync(profile, script, 20, "Restarted desktop session.", ct);
        }

        string ps = BuildCommonPsFunctions(string.Empty) + @"
if ((@(Get-Process -Name 'explorer' -ErrorAction SilentlyContinue)).Count -gt 0) {
    & taskkill.exe /F /IM explorer.exe 2>&1 | Out-Null
    Start-Sleep -Milliseconds 600
}
Start-InConsoleSession 'explorer.exe'
Start-Sleep -Milliseconds 1200
Write-Output 'OK'
";
        return await PowerController.RunRemotePowerShellOutcomeAsync(
            profile, ps, 20, "Desktop shell (explorer.exe) started in console session.", ct);
    }

    public static RemoteDisplaySnapshot? ParseDisplaySnapshotJson(string rawStdOut)
    {
        string json = PowerController.ExtractJsonObject(rawStdOut);
        var snap = JsonSerializer.Deserialize<RemoteDisplaySnapshot>(json, JsonOptions);
        if (snap is null) return null;

        snap.ActiveDisplays ??= [];
        snap.TopVramProcesses ??= [];
        snap.TopVramProcesses = snap.TopVramProcesses
            .OrderByDescending(p => p.DedicatedMb)
            .ToList();
        snap.CapturedAt = DateTime.Now;
        return snap;
    }

    public static DisplayModePreset InferDisplayMode(RemoteDisplaySnapshot? snap)
    {
        if (snap is null) return DisplayModePreset.Unknown;

        if (snap.IsLinux)
        {
            if (!snap.DisplayManagerRunning)
                return DisplayModePreset.HeadlessServer;
            if (snap.SunshineRunning)
                return DisplayModePreset.MoonlightVdd;
            return DisplayModePreset.DeskMonitor;
        }

        bool hasVirtualActive = snap.ActiveDisplays.Any(d => d.IsVirtual);
        bool hasPhysicalActive = snap.ActiveDisplays.Any(d => !d.IsVirtual);

        // Headless server: VDD off AND either explorer suspended OR zero active displays & no sunshine
        if (!snap.VddEnabled && (!snap.ExplorerRunning || (snap.ActiveDisplays.Count == 0 && !snap.PhysicalMonitorConnected && !snap.SunshineRunning)))
            return DisplayModePreset.HeadlessServer;

        // Moonlight / VDD: VDD enabled and no physical display active alongside it
        if (snap.VddEnabled && !hasPhysicalActive)
            return DisplayModePreset.MoonlightVdd;

        // Hybrid: both virtual and physical displays active simultaneously
        if (snap.VddEnabled && hasPhysicalActive)
            return DisplayModePreset.Hybrid;

        // Desk Monitor: VDD off, desktop shell running, physical monitor active or ready
        if (!snap.VddEnabled && snap.ExplorerRunning)
            return DisplayModePreset.DeskMonitor;

        return hasVirtualActive ? DisplayModePreset.MoonlightVdd : DisplayModePreset.Unknown;
    }

    public static string FormatVram(double mb)
    {
        if (mb >= 1024.0)
            return $"{mb / 1024.0:F2} GB";
        return $"{Math.Round(mb, 1):0.#} MB";
    }
}
