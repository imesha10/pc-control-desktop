using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using PcControl.Protocol;

namespace PcControlAgent.Services;

/// <summary>
/// Cross-platform entry point for Windows Session-0 to Session-1 interactive desktop bridging
/// (CCD display topology, monitor DPMS power, shell/app launch, and read-only AttachConsole streaming).
/// When the agent runs interactively (Session != 0), operations execute directly in-process.
/// When running as a Windows LocalSystem Service (Session 0), spawns this binary with
/// <c>--session-helper</c> inside the active console session via <c>WTSQueryUserToken</c> +
/// <c>CreateProcessAsUserW</c> (or duplicated SYSTEM token for Lock-Screen monitor DPMS).
/// </summary>
public static class Session1Helper
{
    public const string CliFlag = "--session-helper";
    private static readonly ConcurrentDictionary<string, bool> AclConfiguredDirs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Ensures a directory exists and, when running elevated / as LocalSystem on Windows,
    /// grants <c>Authenticated Users</c> (<c>*S-1-5-11</c>) inherited Modify (<c>(OI)(CI)M</c>)
    /// permissions so UAC-filtered Session-1 user tokens launched via <c>WTSQueryUserToken</c>
    /// can write display JSON, script logs, and console stream files without Access Denied.
    /// </summary>
    internal static string EnsureWindowsUserWritableDirectory(string dirPath)
    {
        if (string.IsNullOrWhiteSpace(dirPath))
            return dirPath;

        string fullPath = Path.GetFullPath(dirPath);
        try { Directory.CreateDirectory(fullPath); } catch { }

        if (!OperatingSystem.IsWindows())
            return fullPath;

        if (!IsRunningInSession0() && !AgentConfig.IsElevated())
            return fullPath;

        if (AclConfiguredDirs.ContainsKey(fullPath))
            return fullPath;

        try
        {
            string icacls = PowerAndKeepAwakeService.ResolveWindowsSystemExe("icacls.exe");
            var psi = new ProcessStartInfo
            {
                FileName = icacls,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add(fullPath);
            psi.ArgumentList.Add("/grant");
            psi.ArgumentList.Add("*S-1-5-11:(OI)(CI)M");
            psi.ArgumentList.Add("/T");
            psi.ArgumentList.Add("/Q");

            using var proc = Process.Start(psi);
            if (proc is not null && proc.WaitForExit(5000) && proc.ExitCode == 0)
            {
                AclConfiguredDirs[fullPath] = true;
            }
        }
        catch
        {
            // Best effort; fallback permissions remain intact
        }

        return fullPath;
    }

    internal static string GetWindowsSharedIpcDirectory()
    {
        if (!OperatingSystem.IsWindows())
            return Path.GetTempPath();

        if (IsRunningInSession0() || AgentConfig.IsElevated())
        {
            string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            if (!string.IsNullOrWhiteSpace(programData))
            {
                string ipcDir = Path.Combine(programData, "PcControlAgent", "ipc");
                return EnsureWindowsUserWritableDirectory(ipcDir);
            }
        }

        return Path.GetTempPath();
    }

    /// <summary>
    /// Handles <c>PcControlAgent --session-helper &lt;action&gt; [args...]</c>.
    /// </summary>
    public static int RunCliHelper(string[] args)
    {
        if (!OperatingSystem.IsWindows())
            return 0;

        if (args.Length == 0)
            return 1;

        string action = args[0].Trim().ToLowerInvariant();
        string outFile = string.Empty;
        for (int i = 1; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--out", StringComparison.OrdinalIgnoreCase))
            {
                outFile = args[i + 1];
                break;
            }
        }

        try
        {
            switch (action)
            {
                case "query":
                {
                    var displays = WinCcd.QueryActive();
                    WriteDisplaysOut(displays, outFile);
                    return 0;
                }

                case "isolate-vdd":
                {
                    var act = WinCcd.QueryActive();
                    bool hasPhys = act.Any(d => !d.IsVirtual);
                    bool hasVirt = act.Any(d => d.IsVirtual);
                    if (hasPhys || !hasVirt)
                    {
                        WinCcd.Isolate(wantVirtual: true);
                        Thread.Sleep(700);
                    }
                    WriteDisplaysOut(WinCcd.QueryActive(), outFile);
                    return 0;
                }

                case "isolate-physical":
                {
                    var act = WinCcd.QueryActive();
                    bool hasPhys = act.Any(d => !d.IsVirtual);
                    bool hasVirt = act.Any(d => d.IsVirtual);
                    if (hasVirt || !hasPhys)
                    {
                        WinCcd.Isolate(wantVirtual: false);
                        Thread.Sleep(600);
                    }
                    WinCcd.MonitorPower(turnOn: true);
                    WriteDisplaysOut(WinCcd.QueryActive(), outFile);
                    return 0;
                }

                case "monitor-off":
                    WinCcd.MonitorPower(turnOn: false);
                    return 0;

                case "monitor-on":
                    WinCcd.MonitorPower(turnOn: true);
                    return 0;

                case "console-attach":
                {
                    if (args.Length < 4 ||
                        !int.TryParse(args[1], out int targetPid) ||
                        !int.TryParse(args[2], out int watcherPid))
                    {
                        return 2;
                    }

                    string streamFile = args[3];
                    WinConsoleAttach.StreamToFile(targetPid, watcherPid, streamFile);
                    return 0;
                }

                default:
                    return 2;
            }
        }
        catch
        {
            return 1;
        }
    }

    public static bool IsRunningInSession0()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            using var proc = Process.GetCurrentProcess();
            return proc.SessionId == 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsInteractiveConsoleSessionActive()
    {
        if (OperatingSystem.IsLinux())
            return IsLinuxDisplayManagerActiveQuick();

        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            uint sessId = WinToken.WTSGetActiveConsoleSessionId();
            if (sessId == 0xFFFFFFFFu)
                return false;

            // WTSConnectState = 8; WTSActive = 0
            if (WinToken.WTSQuerySessionInformationW(IntPtr.Zero, sessId, 8, out IntPtr pState, out uint stateBytes) &&
                pState != IntPtr.Zero)
            {
                try
                {
                    if (stateBytes < 4 || Marshal.ReadInt32(pState) != 0)
                        return false;
                }
                finally
                {
                    WinToken.WTSFreeMemory(pState);
                }
            }

            // WTSUserName = 5; ensure a real user is logged in on the active console session
            if (WinToken.WTSQuerySessionInformationW(IntPtr.Zero, sessId, 5, out IntPtr pUser, out uint userBytes) &&
                pUser != IntPtr.Zero)
            {
                try
                {
                    string? user = userBytes > 2 ? Marshal.PtrToStringUni(pUser)?.Trim() : null;
                    return !string.IsNullOrWhiteSpace(user);
                }
                finally
                {
                    WinToken.WTSFreeMemory(pUser);
                }
            }
        }
        catch
        {
            // Ignore WTS query failures
        }

        return false;
    }

    public static Task<List<DisplayOutputDto>> QueryActiveDisplaysAsync(CancellationToken ct = default)
        => RunDisplayActionAsync("query", wantJson: true, ct);

    public static async Task<List<DisplayOutputDto>> RunDisplayActionAsync(
        string action,
        bool wantJson = true,
        CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows())
            return [];

        string normAction = (action ?? "query").Trim().ToLowerInvariant();

        if (!IsRunningInSession0())
        {
            return await Task.Run(() =>
            {
                switch (normAction)
                {
                    case "isolate-vdd":
                    {
                        var act = WinCcd.QueryActive();
                        if (act.Any(d => !d.IsVirtual) || !act.Any(d => d.IsVirtual))
                        {
                            WinCcd.Isolate(wantVirtual: true);
                            Thread.Sleep(700);
                        }
                        return wantJson ? WinCcd.QueryActive() : [];
                    }
                    case "isolate-physical":
                    {
                        var act = WinCcd.QueryActive();
                        if (act.Any(d => d.IsVirtual) || !act.Any(d => !d.IsVirtual))
                        {
                            WinCcd.Isolate(wantVirtual: false);
                            Thread.Sleep(600);
                        }
                        WinCcd.MonitorPower(turnOn: true);
                        return wantJson ? WinCcd.QueryActive() : [];
                    }
                    case "monitor-off":
                        WinCcd.MonitorPower(turnOn: false);
                        return [];
                    case "monitor-on":
                        WinCcd.MonitorPower(turnOn: true);
                        return [];
                    default:
                        return wantJson ? WinCcd.QueryActive() : [];
                }
            }, ct);
        }

        if (!IsInteractiveConsoleSessionActive())
            return [];

        string? outFile = wantJson
            ? Path.Combine(GetWindowsSharedIpcDirectory(), $"pccontrol_disp_{Guid.NewGuid():N}.json")
            : null;

        try
        {
            string helperArgs = outFile is not null
                ? $"{CliFlag} {normAction} --out \"{outFile}\""
                : $"{CliFlag} {normAction}";

            var (appPath, cmdLine) = BuildSelfCommandLine(helperArgs);
            uint consoleSess = WinToken.WTSGetActiveConsoleSessionId();
            if (consoleSess == 0xFFFFFFFFu)
                return [];

            bool launched = await Task.Run(
                () => LaunchInSessionWithUserToken(
                    consoleSess,
                    appPath,
                    cmdLine,
                    workingDirectory: null,
                    desktop: @"WinSta0\Default",
                    waitMs: wantJson ? 7000 : 3000,
                    out _),
                ct);

            if (!launched || outFile is null || !File.Exists(outFile))
                return [];

            string json = await File.ReadAllTextAsync(outFile, ct);
            if (string.IsNullOrWhiteSpace(json))
                return [];

            return JsonSerializer.Deserialize<List<DisplayOutputDto>>(json, ProtocolJson.Default) ?? [];
        }
        catch
        {
            return [];
        }
        finally
        {
            if (outFile is not null)
            {
                try { File.Delete(outFile); } catch { }
            }
        }
    }

    /// <summary>
    /// Dispatches <c>SC_MONITORPOWER</c> to Session 1 <c>WinSta0\Winlogon</c> AND
    /// <c>WinSta0\Default</c> using a duplicated SYSTEM token so monitor power works even
    /// when Windows is sitting at the Lock / Sign-in Screen with no active user token.
    /// </summary>
    public static async Task<bool> DispatchSystemConsoleMonitorPowerAsync(bool turnOn, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        if (!IsRunningInSession0())
        {
            await Task.Run(() => WinCcd.MonitorPower(turnOn), ct);
            return true;
        }

        return await Task.Run(() =>
        {
            uint sess = WinToken.WTSGetActiveConsoleSessionId();
            if (sess == 0xFFFFFFFFu) sess = 1u;

            IntPtr selfTok = IntPtr.Zero;
            IntPtr dupTok = IntPtr.Zero;
            try
            {
                const uint tokenAccess = 0x0002u | 0x0008u | 0x0080u | 0x0001u; // DUPLICATE | QUERY | ADJUST_SESSIONID | ASSIGN_PRIMARY
                if (!WinToken.OpenProcessToken(WinToken.GetCurrentProcess(), tokenAccess, out selfTok))
                    return false;

                if (!WinToken.DuplicateTokenEx(selfTok, 0x000F01FFu, IntPtr.Zero, 2, 1, out dupTok))
                    return false;

                if (!WinToken.SetTokenInformation(dupTok, 12 /* TokenSessionId */, ref sess, 4))
                    return false;

                string action = turnOn ? "monitor-on" : "monitor-off";
                var (appPath, cmdLine) = BuildSelfCommandLine($"{CliFlag} {action}");

                bool a = CreateProcessWithToken(dupTok, appPath, cmdLine, null, @"WinSta0\Winlogon", useUserEnv: false, waitMs: 3000, out _);
                bool b = CreateProcessWithToken(dupTok, appPath, cmdLine, null, @"WinSta0\Default", useUserEnv: false, waitMs: 3000, out _);
                return a || b;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (dupTok != IntPtr.Zero) WinToken.CloseHandle(dupTok);
                if (selfTok != IntPtr.Zero) WinToken.CloseHandle(selfTok);
            }
        }, ct);
    }

    /// <summary>
    /// Launches an executable (e.g. <c>explorer.exe</c> or a restored desktop overlay) inside
    /// the active interactive console session.
    /// </summary>
    public static async Task<bool> LaunchInConsoleSessionAsync(
        string exePath,
        string arguments = "",
        string? workingDirectory = null,
        CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(exePath))
            return false;

        if (!IsRunningInSession0())
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = arguments ?? string.Empty,
                    WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? string.Empty : workingDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = false
                };
                using var p = Process.Start(psi);
                return p is not null;
            }
            catch
            {
                return false;
            }
        }

        if (!IsInteractiveConsoleSessionActive())
            return false;

        uint consoleSess = WinToken.WTSGetActiveConsoleSessionId();
        if (consoleSess == 0xFFFFFFFFu)
            return false;

        string quotedExe = exePath.Contains(' ') && !exePath.StartsWith('"') ? $"\"{exePath}\"" : exePath;
        string cmdLine = string.IsNullOrWhiteSpace(arguments) ? quotedExe : $"{quotedExe} {arguments}";

        return await Task.Run(
            () => LaunchInSessionWithUserToken(
                consoleSess,
                applicationName: null,
                commandLine: cmdLine,
                workingDirectory: workingDirectory,
                desktop: @"WinSta0\Default",
                waitMs: 0,
                out _),
            ct);
    }

    /// <summary>
    /// Launches a hidden command (e.g. user script wrapper) inside the active console user's session
    /// when running in Session 0 so Python <c>.venv</c> reparse points and GPU/user-profile contexts work cleanly.
    /// </summary>
    internal static bool TryLaunchHiddenCommandInActiveUserSession(
        string commandLine,
        string workingDirectory,
        out int pid)
    {
        pid = 0;
        if (!OperatingSystem.IsWindows() || !IsRunningInSession0() || !IsInteractiveConsoleSessionActive())
            return false;

        uint consoleSess = WinToken.WTSGetActiveConsoleSessionId();
        if (consoleSess == 0xFFFFFFFFu)
            return false;

        return LaunchInSessionWithUserToken(
            consoleSess,
            applicationName: null,
            commandLine: commandLine,
            workingDirectory: workingDirectory,
            desktop: @"WinSta0\Default",
            waitMs: 0,
            out pid);
    }

    /// <summary>
    /// Spawns the read-only <c>console-attach</c> helper in <paramref name="targetSessionId"/>.
    /// </summary>
    internal static bool LaunchConsoleAttachHelper(
        int targetPid,
        int targetSessionId,
        int watcherPid,
        string streamFile)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        string helperArgs = $"{CliFlag} console-attach {targetPid} {watcherPid} \"{streamFile}\"";
        var (appPath, cmdLine) = BuildSelfCommandLine(helperArgs);

        int mySession;
        using (var cur = Process.GetCurrentProcess())
            mySession = cur.SessionId;

        if (targetSessionId == mySession)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = appPath,
                    Arguments = BuildSelfArguments(helperArgs),
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var p = Process.Start(psi);
                return p is not null;
            }
            catch
            {
                return false;
            }
        }

        if (IsRunningInSession0() && targetSessionId > 0)
        {
            return LaunchInSessionWithUserToken(
                (uint)targetSessionId,
                appPath,
                cmdLine,
                workingDirectory: null,
                desktop: @"WinSta0\Default",
                waitMs: 0,
                out _);
        }

        return false;
    }

    internal static (string AppPath, string FullCommandLine) BuildSelfCommandLine(string helperArgs)
    {
        string exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "PcControlAgent.exe";
        string argPart = BuildSelfArguments(helperArgs);
        string quotedExe = exePath.Contains(' ') ? $"\"{exePath}\"" : exePath;
        return (exePath, $"{quotedExe} {argPart}");
    }

    private static string BuildSelfArguments(string helperArgs)
    {
        string exePath = Environment.ProcessPath ?? string.Empty;
        string fileName = Path.GetFileName(exePath);
        if (fileName.Equals("dotnet", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            string[] cmdArgs = Environment.GetCommandLineArgs();
            string entryDll = cmdArgs.Length > 0 && cmdArgs[0].EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && File.Exists(cmdArgs[0])
                ? cmdArgs[0]
                : Path.Combine(AppContext.BaseDirectory, "PcControlAgent.dll");
            if (File.Exists(entryDll))
                return $"\"{entryDll}\" {helperArgs}";
        }

        return helperArgs;
    }

    private static bool LaunchInSessionWithUserToken(
        uint sessionId,
        string? applicationName,
        string commandLine,
        string? workingDirectory,
        string desktop,
        int waitMs,
        out int pid)
    {
        pid = 0;
        IntPtr userTok = IntPtr.Zero;
        IntPtr dupTok = IntPtr.Zero;
        try
        {
            if (!WinToken.WTSQueryUserToken(sessionId, out userTok) || userTok == IntPtr.Zero)
                return false;

            if (!WinToken.DuplicateTokenEx(userTok, 0x000F01FFu, IntPtr.Zero, 2, 1, out dupTok) || dupTok == IntPtr.Zero)
                return false;

            return CreateProcessWithToken(dupTok, applicationName, commandLine, workingDirectory, desktop, useUserEnv: true, waitMs, out pid);
        }
        catch
        {
            return false;
        }
        finally
        {
            if (dupTok != IntPtr.Zero) WinToken.CloseHandle(dupTok);
            if (userTok != IntPtr.Zero) WinToken.CloseHandle(userTok);
        }
    }

    private static bool CreateProcessWithToken(
        IntPtr primaryToken,
        string? applicationName,
        string commandLine,
        string? workingDirectory,
        string desktop,
        bool useUserEnv,
        int waitMs,
        out int pid)
    {
        pid = 0;
        IntPtr envBlock = IntPtr.Zero;
        try
        {
            uint flags = 0x08000000u; // CREATE_NO_WINDOW
            if (useUserEnv && WinToken.CreateEnvironmentBlock(out envBlock, primaryToken, false))
            {
                flags |= 0x00000400u; // CREATE_UNICODE_ENVIRONMENT
            }

            var si = new WinToken.STARTUPINFO
            {
                cb = Marshal.SizeOf<WinToken.STARTUPINFO>(),
                lpDesktop = desktop,
                dwFlags = 1, // STARTF_USESHOWWINDOW
                wShowWindow = 0 // SW_HIDE
            };

            string? dir = string.IsNullOrWhiteSpace(workingDirectory) ? null : workingDirectory;
            if (!WinToken.CreateProcessAsUserW(
                    primaryToken,
                    applicationName,
                    commandLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    false,
                    flags,
                    envBlock,
                    dir,
                    ref si,
                    out var pi))
            {
                return false;
            }

            pid = pi.dwProcessId;
            try
            {
                if (waitMs > 0)
                    WinToken.WaitForSingleObject(pi.hProcess, (uint)waitMs);
            }
            finally
            {
                WinToken.CloseHandle(pi.hThread);
                WinToken.CloseHandle(pi.hProcess);
            }

            return true;
        }
        finally
        {
            if (envBlock != IntPtr.Zero)
                WinToken.DestroyEnvironmentBlock(envBlock);
        }
    }

    private static void WriteDisplaysOut(List<DisplayOutputDto> displays, string outFile)
    {
        string json = JsonSerializer.Serialize(displays, ProtocolJson.Default);
        if (!string.IsNullOrWhiteSpace(outFile))
        {
            File.WriteAllText(outFile, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        else
        {
            Console.Out.WriteLine(json);
        }
    }

    private static bool IsLinuxDisplayManagerActiveQuick()
    {
        foreach (string dm in new[] { "gdm3", "gdm", "sddm", "lightdm" })
        {
            try
            {
                var psi = new ProcessStartInfo("systemctl", $"is-active {dm}")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                using var p = Process.Start(psi);
                if (p is null) continue;
                string output = p.StandardOutput.ReadToEnd().Trim();
                p.WaitForExit(1500);
                if (output.Equals("active", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch
            {
                // Ignore
            }
        }
        return false;
    }

    // -------------------------------------------------------------------------
    // Native Win32 Token / Process / WTS P/Invokes
    // -------------------------------------------------------------------------
    private static class WinToken
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct STARTUPINFO
        {
            public int cb;
            public string? lpReserved;
            public string? lpDesktop;
            public string? lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        [DllImport("kernel32.dll")]
        internal static extern uint WTSGetActiveConsoleSessionId();

        [DllImport("kernel32.dll")]
        internal static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll")]
        internal static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll")]
        internal static extern bool CloseHandle(IntPtr hObject);

        [DllImport("wtsapi32.dll", SetLastError = true)]
        internal static extern bool WTSQueryUserToken(uint sessionId, out IntPtr phToken);

        [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern bool WTSQuerySessionInformationW(
            IntPtr hServer,
            uint sessionId,
            int wtsInfoClass,
            out IntPtr ppBuffer,
            out uint pBytesReturned);

        [DllImport("wtsapi32.dll")]
        internal static extern void WTSFreeMemory(IntPtr pMemory);

        [DllImport("advapi32.dll", SetLastError = true)]
        internal static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        internal static extern bool DuplicateTokenEx(
            IntPtr hExistingToken,
            uint dwDesiredAccess,
            IntPtr lpTokenAttributes,
            int impersonationLevel,
            int tokenType,
            out IntPtr phNewToken);

        [DllImport("advapi32.dll", SetLastError = true)]
        internal static extern bool SetTokenInformation(
            IntPtr tokenHandle,
            int tokenInformationClass,
            ref uint tokenInformation,
            uint tokenInformationLength);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern bool CreateProcessAsUserW(
            IntPtr hToken,
            string? lpApplicationName,
            string lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            bool bInheritHandles,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string? lpCurrentDirectory,
            ref STARTUPINFO lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("userenv.dll", SetLastError = true)]
        internal static extern bool CreateEnvironmentBlock(out IntPtr lpEnvironment, IntPtr hToken, bool bInherit);

        [DllImport("userenv.dll", SetLastError = true)]
        internal static extern bool DestroyEnvironmentBlock(IntPtr lpEnvironment);
    }

    // -------------------------------------------------------------------------
    // Native Win32 CCD Display Topology & Monitor DPMS Power
    // -------------------------------------------------------------------------
    private static class WinCcd
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct LUID { public uint LowPart; public int HighPart; }

        [StructLayout(LayoutKind.Sequential)]
        private struct RATIONAL { public uint Numerator; public uint Denominator; }

        [StructLayout(LayoutKind.Sequential)]
        private struct PATH_SOURCE_INFO { public LUID adapterId; public uint id; public uint modeInfoIdx; public uint statusFlags; }

        [StructLayout(LayoutKind.Sequential)]
        private struct PATH_TARGET_INFO
        {
            public LUID adapterId;
            public uint id;
            public uint modeInfoIdx;
            public uint outputTechnology;
            public uint rotation;
            public uint scaling;
            public RATIONAL refreshRate;
            public uint scanLineOrdering;
            public int targetAvailable;
            public uint statusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PATH_INFO { public PATH_SOURCE_INFO sourceInfo; public PATH_TARGET_INFO targetInfo; public uint flags; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MODE_INFO
        {
            public uint infoType;
            public uint id;
            public LUID adapterId;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 48)]
            public byte[] data;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DEVICE_INFO_HEADER { public int type; public uint size; public LUID adapterId; public uint id; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SOURCE_DEVICE_NAME
        {
            public DEVICE_INFO_HEADER header;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string viewGdiDeviceName;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct TARGET_DEVICE_NAME
        {
            public DEVICE_INFO_HEADER header;
            public uint flags;
            public uint outputTechnology;
            public ushort edidManufactureId;
            public ushort edidProductCodeId;
            public uint connectorInstance;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
            public string monitorFriendlyDeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string monitorDevicePath;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ADAPTER_NAME
        {
            public DEVICE_INFO_HEADER header;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string adapterDevicePath;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DEVMODE
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string dmDeviceName;
            public short dmSpecVersion;
            public short dmDriverVersion;
            public short dmSize;
            public short dmDriverExtra;
            public int dmFields;
            public int dmPositionX;
            public int dmPositionY;
            public int dmDisplayOrientation;
            public int dmDisplayFixedOutput;
            public short dmColor;
            public short dmDuplex;
            public short dmYResolution;
            public short dmTTOption;
            public short dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string dmFormName;
            public short dmLogPixels;
            public int dmBitsPerPel;
            public int dmPelsWidth;
            public int dmPelsHeight;
            public int dmDisplayFlags;
            public int dmDisplayFrequency;
        }

        private const uint QDC_ALL_PATHS = 1;
        private const uint QDC_ONLY_ACTIVE_PATHS = 2;
        private const uint DISPLAYCONFIG_PATH_ACTIVE = 1;
        private const uint MODE_IDX_INVALID = 0xFFFFFFFF;
        private const uint SDC_APPLY = 0x00000080;
        private const uint SDC_USE_SUPPLIED_DISPLAY_CONFIG = 0x00000020;
        private const uint SDC_ALLOW_CHANGES = 0x00000400;
        private const uint SDC_SAVE_TO_DATABASE = 0x00000200;

        [DllImport("user32.dll")]
        private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPaths, out uint numModes);

        [DllImport("user32.dll")]
        private static extern int QueryDisplayConfig(uint flags, ref uint numPaths, [Out] PATH_INFO[] paths, ref uint numModes, [Out] MODE_INFO[] modes, IntPtr currentTopologyId);

        [DllImport("user32.dll")]
        private static extern int SetDisplayConfig(uint numPathArrayElements, [In] PATH_INFO[] pathArray, uint numModeInfoArrayElements, [In] MODE_INFO[]? modeInfoArray, uint flags);

        [DllImport("user32.dll")]
        private static extern int DisplayConfigGetDeviceInfo(ref SOURCE_DEVICE_NAME requestPacket);

        [DllImport("user32.dll")]
        private static extern int DisplayConfigGetDeviceInfo(ref TARGET_DEVICE_NAME requestPacket);

        [DllImport("user32.dll")]
        private static extern int DisplayConfigGetDeviceInfo(ref ADAPTER_NAME requestPacket);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool EnumDisplaySettings(string deviceName, int modeNum, ref DEVMODE devMode);

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

        [DllImport("kernel32.dll")]
        private static extern uint SetThreadExecutionState(uint esFlags);

        [DllImport("user32.dll")]
        private static extern void mouse_event(uint dwFlags, int dx, int dy, uint dwData, UIntPtr dwExtraInfo);

        private static bool IsVirtualPath(string? friendly, string? monPath, string? adapterPath)
        {
            string combined = $"{friendly} {monPath} {adapterPath}".ToUpperInvariant();
            return combined.Contains("MTT1337") || combined.Contains("MTTVDD") || combined.Contains("VDD") ||
                   combined.Contains("ROOT#DISPLAY#") || combined.Contains("VIRTUAL") ||
                   combined.Contains("PARSEC") || combined.Contains("IDDSAMPLE") || combined.Contains("SUDO");
        }

        private static string GetSourceGdi(LUID adapterId, uint id)
        {
            var src = new SOURCE_DEVICE_NAME();
            src.header.type = 1;
            src.header.size = (uint)Marshal.SizeOf<SOURCE_DEVICE_NAME>();
            src.header.adapterId = adapterId;
            src.header.id = id;
            return DisplayConfigGetDeviceInfo(ref src) == 0 ? (src.viewGdiDeviceName ?? string.Empty) : string.Empty;
        }

        private static TARGET_DEVICE_NAME GetTargetInfo(LUID adapterId, uint id)
        {
            var tgt = new TARGET_DEVICE_NAME();
            tgt.header.type = 2;
            tgt.header.size = (uint)Marshal.SizeOf<TARGET_DEVICE_NAME>();
            tgt.header.adapterId = adapterId;
            tgt.header.id = id;
            DisplayConfigGetDeviceInfo(ref tgt);
            return tgt;
        }

        private static string GetAdapterPath(LUID adapterId)
        {
            var adp = new ADAPTER_NAME();
            adp.header.type = 4;
            adp.header.size = (uint)Marshal.SizeOf<ADAPTER_NAME>();
            adp.header.adapterId = adapterId;
            return DisplayConfigGetDeviceInfo(ref adp) == 0 ? (adp.adapterDevicePath ?? string.Empty) : string.Empty;
        }

        internal static List<DisplayOutputDto> QueryActive()
        {
            var list = new List<DisplayOutputDto>();
            if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint np, out uint nm) != 0 || np == 0)
                return list;

            var paths = new PATH_INFO[np];
            var modes = new MODE_INFO[nm];
            if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref np, paths, ref nm, modes, IntPtr.Zero) != 0)
                return list;

            for (int i = 0; i < np; i++)
            {
                var p = paths[i];
                string gdi = GetSourceGdi(p.sourceInfo.adapterId, p.sourceInfo.id);
                var tgt = GetTargetInfo(p.targetInfo.adapterId, p.targetInfo.id);
                string adp = GetAdapterPath(p.sourceInfo.adapterId);
                var dm = new DEVMODE { dmSize = (short)Marshal.SizeOf<DEVMODE>() };
                if (!string.IsNullOrEmpty(gdi))
                    EnumDisplaySettings(gdi, -1, ref dm);

                list.Add(new DisplayOutputDto
                {
                    GdiName = gdi,
                    FriendlyName = tgt.monitorFriendlyDeviceName ?? string.Empty,
                    MonitorDevicePath = tgt.monitorDevicePath ?? string.Empty,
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

        internal static int Isolate(bool wantVirtual)
        {
            if (GetDisplayConfigBufferSizes(QDC_ALL_PATHS, out uint np, out uint nm) != 0 || np == 0)
                return -1;

            var paths = new PATH_INFO[np];
            var modes = new MODE_INFO[nm];
            if (QueryDisplayConfig(QDC_ALL_PATHS, ref np, paths, ref nm, modes, IntPtr.Zero) != 0)
                return -2;

            var selected = new List<PATH_INFO>();
            var usedTargets = new HashSet<string>();
            var usedSources = new HashSet<string>();

            for (int i = 0; i < np; i++)
            {
                var p = paths[i];
                if (p.targetInfo.targetAvailable == 0) continue;

                var tgt = GetTargetInfo(p.targetInfo.adapterId, p.targetInfo.id);
                string adp = GetAdapterPath(p.sourceInfo.adapterId);
                bool isVirt = IsVirtualPath(tgt.monitorFriendlyDeviceName, tgt.monitorDevicePath, adp);
                if (isVirt != wantVirtual) continue;

                string tKey = $"{p.targetInfo.adapterId.HighPart}:{p.targetInfo.adapterId.LowPart}:{p.targetInfo.id}";
                string sKey = $"{p.sourceInfo.adapterId.HighPart}:{p.sourceInfo.adapterId.LowPart}:{p.sourceInfo.id}";
                if (!usedTargets.Add(tKey) || !usedSources.Add(sKey)) continue;

                p.flags |= DISPLAYCONFIG_PATH_ACTIVE;
                p.sourceInfo.modeInfoIdx = MODE_IDX_INVALID;
                p.targetInfo.modeInfoIdx = MODE_IDX_INVALID;
                selected.Add(p);
            }

            if (selected.Count == 0)
                return -3;

            return SetDisplayConfig(
                (uint)selected.Count,
                selected.ToArray(),
                0,
                null,
                SDC_APPLY | SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_ALLOW_CHANGES | SDC_SAVE_TO_DATABASE);
        }

        internal static void MonitorPower(bool turnOn)
        {
            if (turnOn)
            {
                SetThreadExecutionState(0x00000002u | 0x00000001u); // ES_DISPLAY_REQUIRED | ES_SYSTEM_REQUIRED
                SendMessageTimeout((IntPtr)0xFFFF, 0x0112, (IntPtr)0xF170, (IntPtr)(-1), 2, 1200, out _);
                mouse_event(0x0001, 0, 0, 0, UIntPtr.Zero);
            }
            else
            {
                SendMessageTimeout((IntPtr)0xFFFF, 0x0112, (IntPtr)0xF170, (IntPtr)2, 2, 1200, out _);
            }
        }
    }

    // -------------------------------------------------------------------------
    // Native Read-Only AttachConsole Screen Buffer Streamer (Never sends Ctrl+C)
    // -------------------------------------------------------------------------
    private static class WinConsoleAttach
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct COORD { public short X; public short Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct SMALL_RECT { public short Left; public short Top; public short Right; public short Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct CSBI
        {
            public COORD dwSize;
            public COORD dwCursorPosition;
            public short wAttributes;
            public SMALL_RECT srWindow;
            public COORD dwMaximumWindowSize;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FreeConsole();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AttachConsole(int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GetStdHandle(int nStdHandle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetConsoleScreenBufferInfo(IntPtr hOut, out CSBI info);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool ReadConsoleOutputCharacterW(IntPtr hOut, char[] buf, uint len, COORD coord, out uint read);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetExitCodeProcess(IntPtr hProc, out uint code);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr h);

        private static bool IsPidAlive(int pid)
        {
            if (pid <= 0) return false;
            IntPtr h = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
            if (h == IntPtr.Zero) return false;
            try
            {
                return GetExitCodeProcess(h, out uint code) && code == 259; // STILL_ACTIVE
            }
            finally
            {
                CloseHandle(h);
            }
        }

        private static string EncodeFrame(string code, string text)
            => $"{code}:{Convert.ToBase64String(Encoding.UTF8.GetBytes(text))}";

        private static string[] ReadBufferLines(IntPtr hOut, out bool ok)
        {
            if (!GetConsoleScreenBufferInfo(hOut, out var info))
            {
                ok = false;
                return [];
            }

            ok = true;
            int width = info.dwSize.X;
            int height = info.dwSize.Y;
            if (width <= 0 || height <= 0) return [];

            int maxRow = Math.Min((int)info.dwCursorPosition.Y, height - 1);
            int winBottom = Math.Min((int)info.srWindow.Bottom, height - 1);
            int scanEnd = Math.Max(maxRow, winBottom);
            int startRow = Math.Max(0, scanEnd - 1500);
            int rowCount = scanEnd - startRow + 1;

            char[] rowBuf = new char[width];
            string[] raw = new string[rowCount];
            int lastNonEmpty = -1;

            for (int i = 0; i < rowCount; i++)
            {
                var c = new COORD { X = 0, Y = (short)(startRow + i) };
                if (ReadConsoleOutputCharacterW(hOut, rowBuf, (uint)width, c, out uint read))
                {
                    string s = new string(rowBuf, 0, (int)read).TrimEnd();
                    raw[i] = s;
                    if (s.Length > 0) lastNonEmpty = i;
                }
                else
                {
                    raw[i] = string.Empty;
                }
            }

            int cursorIdx = maxRow - startRow;
            int keep = Math.Max(lastNonEmpty + 1, Math.Min(cursorIdx + 1, rowCount));
            while (keep > 0 && raw[keep - 1].Length == 0 && (keep - 1) > lastNonEmpty) keep--;

            string[] trimmed = new string[keep];
            Array.Copy(raw, 0, trimmed, 0, keep);
            return trimmed;
        }

        private static void AppendFrames(string streamFile, List<string> frames)
        {
            if (frames.Count == 0) return;
            byte[] data = Encoding.UTF8.GetBytes(string.Join('\n', frames) + "\n");
            using var fs = new FileStream(streamFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            fs.Write(data, 0, data.Length);
            fs.Flush();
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

        private static List<string> ComputeFrames(string[] prev, string[] curr)
        {
            var frames = new List<string>();
            if (curr.Length == 0) return frames;
            if (prev.Length == 0)
            {
                foreach (string line in curr) frames.Add(EncodeFrame("L", line));
                return frames;
            }

            if (prev.Length == curr.Length && LinesEqualRange(prev, 0, curr, 0, prev.Length))
                return frames;

            int stablePrefix = prev.Length - 1;
            if (curr.Length >= prev.Length && (stablePrefix == 0 || LinesEqualRange(prev, 0, curr, 0, stablePrefix)))
            {
                if (!string.Equals(curr[prev.Length - 1], prev[prev.Length - 1], StringComparison.Ordinal))
                    frames.Add(EncodeFrame("R", curr[prev.Length - 1]));
                for (int i = prev.Length; i < curr.Length; i++)
                    frames.Add(EncodeFrame("L", curr[i]));
                return frames;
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
                        frames.Add(EncodeFrame("R", curr[oldLastInCurr]));
                    }
                    for (int i = oldLastInCurr + 1; i < curr.Length; i++)
                        frames.Add(EncodeFrame("L", curr[i]));
                    return frames;
                }
            }

            for (int k = 1; k <= maxShift; k++)
            {
                int overlap = prev.Length - k;
                if (overlap >= 1 && overlap <= curr.Length && LinesEqualRange(prev, k, curr, 0, overlap))
                {
                    for (int i = overlap; i < curr.Length; i++)
                        frames.Add(EncodeFrame("L", curr[i]));
                    return frames;
                }
            }

            frames.Add("C:");
            foreach (string line in curr) frames.Add(EncodeFrame("L", line));
            return frames;
        }

        internal static void StreamToFile(int targetPid, int watcherPid, string streamFile)
        {
            if (watcherPid > 0 && !IsPidAlive(watcherPid))
            {
                try { File.Delete(streamFile); } catch { }
                return;
            }

            FreeConsole();
            if (!AttachConsole(targetPid))
            {
                int err = Marshal.GetLastWin32Error();
                AppendFrames(streamFile, [EncodeFrame("E", $"ATTACH_FAILED:{err}")]);
                return;
            }

            try
            {
                IntPtr hOut = GetStdHandle(-11);
                string[] prev = [];
                int consecutiveReadErrors = 0;

                while (true)
                {
                    // Stop cleanly if either the watcher PID exited OR the stream file was removed by the agent
                    if ((watcherPid > 0 && !IsPidAlive(watcherPid)) || !File.Exists(streamFile))
                        break;

                    string[] curr = ReadBufferLines(hOut, out bool ok);
                    if (ok)
                    {
                        consecutiveReadErrors = 0;
                        var frames = ComputeFrames(prev, curr);
                        if (frames.Count > 0)
                            AppendFrames(streamFile, frames);
                        prev = curr;
                    }
                    else
                    {
                        consecutiveReadErrors++;
                    }

                    if (!IsPidAlive(targetPid))
                    {
                        AppendFrames(streamFile, [EncodeFrame("M", "Remote process exited — captured console output preserved.")]);
                        break;
                    }

                    if (consecutiveReadErrors > 12)
                    {
                        AppendFrames(streamFile, [EncodeFrame("E", "Console handle closed or became unreadable.")]);
                        break;
                    }

                    Thread.Sleep(220);
                }
            }
            finally
            {
                FreeConsole();
            }
        }
    }
}
