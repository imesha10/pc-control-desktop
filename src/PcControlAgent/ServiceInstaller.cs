using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using PcControl.Protocol;
using PcControlAgent.Services;

namespace PcControlAgent;

/// <summary>
/// Cross-platform CLI command dispatcher (<c>install</c>, <c>uninstall</c>, <c>pair</c>, <c>status</c>,
/// <c>--session-helper</c>) and zero-NuGet Windows Service Control Manager (SCM) host integration.
/// </summary>
public static class ServiceInstaller
{
    public const string WindowsServiceName = "PcControlAgent";
    public const string WindowsServiceDisplayName = "PC Control Agent";
    public const string WindowsFirewallTcpRule = "PC Control Agent HTTPS (LAN)";
    public const string WindowsFirewallUdpRule = "PC Control Agent Discovery UDP (LAN)";
    public const string LinuxServiceName = "pccontrol-agent.service";
    public const string LinuxServiceUnitPath = "/etc/systemd/system/pccontrol-agent.service";
    public const string LinuxStagedBinaryPath = "/usr/local/bin/pccontrol-agent";

    internal sealed record MigrationResult(bool Migrated, string? SourceDirectory, List<string> CopiedFiles);

    public static bool TryHandleCliCommand(string[] args, out int exitCode)
    {
        exitCode = 0;
        if (args.Length == 0)
            return false;

        string first = args[0].Trim();

        if (first.Equals("--session-helper", StringComparison.OrdinalIgnoreCase))
        {
            string[] helperArgs = args.Length > 1 ? args[1..] : [];
            exitCode = Session1Helper.RunCliHelper(helperArgs);
            return true;
        }

        if (first.Equals("install", StringComparison.OrdinalIgnoreCase))
        {
            exitCode = RunInstallAsync(args[1..]).GetAwaiter().GetResult();
            return true;
        }

        if (first.Equals("uninstall", StringComparison.OrdinalIgnoreCase))
        {
            exitCode = RunUninstallAsync(args[1..]).GetAwaiter().GetResult();
            return true;
        }

        if (first.Equals("pair", StringComparison.OrdinalIgnoreCase))
        {
            exitCode = RunPairAsync(args[1..]).GetAwaiter().GetResult();
            return true;
        }

        if (first.Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            exitCode = RunStatusAsync(args[1..]).GetAwaiter().GetResult();
            return true;
        }

        if (first is "--help" or "-h" or "help")
        {
            PrintHelp();
            exitCode = 0;
            return true;
        }

        return false;
    }

    public static void PrintHelp()
    {
        Console.WriteLine("""
            PC Control Agent v2.0 (Cross-Platform Windows & Linux LAN Agent)

            Usage:
              PcControlAgent [server options]
              PcControlAgent install [--port 47820] [--user <linuxUser>] [--data-dir <path>]
              PcControlAgent uninstall [--data-dir <path>]
              PcControlAgent pair [--data-dir <path>]
              PcControlAgent status [--data-dir <path>]
              PcControlAgent --session-helper <action> [args]

            Server options:
              --port <1-65535>      HTTPS listen port (default: 47820)
              --user <username>     Desktop login user (Linux systemd --user / scripts / SSH)
              --data-dir <path>     Override persistent config/cert directory
              --pair                Open a 5-minute pairing window immediately on startup
              --console             Force interactive console mode on Windows
              --service             Force Windows Service SCM dispatcher mode
            """);
    }

    private static async Task<int> RunInstallAsync(string[] args)
    {
        int? portOverride = TryGetIntOption(args, "--port");
        string? userOverride = TryGetStringOption(args, "--user");
        string? dataDirOverride = TryGetStringOption(args, "--data-dir");

        if (!AgentConfig.IsElevated())
        {
            Console.Error.WriteLine(OperatingSystem.IsWindows()
                ? "Error: 'install' requires an Administrator terminal on Windows."
                : "Error: 'install' requires root privileges on Linux (run with sudo).");
            return 1;
        }

        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            Console.Error.WriteLine("Error: Could not resolve current PcControlAgent executable path.");
            return 1;
        }

        // Stop existing service & any stray interactive agent processes FIRST so:
        //  (a) port 47820 is freed cleanly,
        //  (b) user-mode paired_clients.json / server.pfx files are flushed and unlocked,
        //  (c) staged system executable can be overwritten without file-in-use errors.
        if (OperatingSystem.IsWindows())
        {
            _ = await RunToolAsync("sc.exe", ["stop", WindowsServiceName]);
            await Task.Delay(800);
            int stoppedStray = StopStrayAgentProcesses();
            if (stoppedStray > 0)
            {
                Console.WriteLine($"Stopped {stoppedStray} running non-service PcControlAgent process(es) to free port and files.");
                await Task.Delay(400);
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            _ = await RunToolAsync("systemctl", ["stop", LinuxServiceName]);
            int stoppedStray = StopStrayAgentProcesses();
            if (stoppedStray > 0)
            {
                Console.WriteLine($"Stopped {stoppedStray} running non-service PcControlAgent process(es).");
                await Task.Delay(300);
            }
        }

        // Seamless migration: before generating a new cert/config in the system data directory,
        // carry over existing pairing credentials & TLS cert from a prior non-elevated user run
        // so already-paired desktop clients keep working with zero re-pairing.
        string targetDataDir = AgentConfig.ResolveDataDirectory(dataDirOverride);
        if (string.IsNullOrWhiteSpace(dataDirOverride))
        {
            MigrationResult migration = TryMigrateUserDataDirectory(targetDataDir, GetCandidateUserDataDirectories());
            if (migration.Migrated)
            {
                Console.WriteLine(
                    $"Migrated existing agent credentials/cert ({string.Join(", ", migration.CopiedFiles)}) " +
                    $"from '{migration.SourceDirectory}' to '{targetDataDir}'.");
            }
        }

        AgentConfig config = AgentConfig.LoadOrCreate(dataDirOverride);
        bool changed = false;
        if (portOverride is >= 1 and <= 65535 && config.AgentPort != portOverride.Value)
        {
            config.AgentPort = portOverride.Value;
            changed = true;
        }
        if (!string.IsNullOrWhiteSpace(userOverride))
        {
            config.DesktopUser = userOverride.Trim();
            changed = true;
        }
        if (changed)
            config.Save();

        // Ensure TLS cert & local secret exist before service starts
        using var authBootstrap = new CertAndAuthStore(config);

        bool includeExplicitDataDir = !string.IsNullOrWhiteSpace(dataDirOverride)
            || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(AgentConfig.DataDirEnvVar));

        if (OperatingSystem.IsWindows())
        {
            string targetExe = GetDefaultWindowsStagedBinaryPath();
            string stagedExePath;
            try
            {
                stagedExePath = StageBinaryForService(exePath, targetExe);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: Failed to install binary to '{targetExe}': {ex.Message}");
                return 1;
            }

            // Restrict ProgramData\PcControlAgent and sensitive files so only SYSTEM and Administrators can read keys/secrets
            _ = await RunToolAsync("icacls.exe", [
                config.DataDirectory,
                "/inheritance:r",
                "/grant", "*S-1-5-18:(OI)(CI)F",
                "/grant", "*S-1-5-32-544:(OI)(CI)F"
            ]);
            await EnforceWindowsSecretFileAclsAsync(config.DataDirectory);

            return await InstallWindowsServiceAsync(stagedExePath, config, authBootstrap.TlsThumbprint, includeExplicitDataDir);
        }

        if (OperatingSystem.IsLinux())
        {
            string targetExe = GetDefaultLinuxStagedBinaryPath(exePath);
            string stagedExePath;
            try
            {
                stagedExePath = StageBinaryForService(exePath, targetExe);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: Failed to install binary to '{targetExe}': {ex.Message}");
                return 1;
            }

            _ = await RunToolAsync("chmod", ["755", "--", stagedExePath]);

            // 0711 allows traverse-only into logs/ for desktop-user scripts while preventing listing DataDirectory;
            // individual secret files (server.pfx, paired_clients.json, local.secret, pair.active) remain 0600.
            _ = await RunToolAsync("chmod", ["711", "--", config.DataDirectory]);
            foreach (string secretName in new[] { "server.pfx", "paired_clients.json", "local.secret", "pair.active" })
            {
                string p = Path.Combine(config.DataDirectory, secretName);
                if (File.Exists(p))
                    CertAndAuthStore.TryRestrictPrivateFile(p);
            }
            string logsDir = Path.Combine(config.DataDirectory, "logs");
            Directory.CreateDirectory(logsDir);
            _ = await RunToolAsync("chmod", ["755", "--", logsDir]);
            return await InstallLinuxSystemdServiceAsync(stagedExePath, config, authBootstrap.TlsThumbprint);
        }

        Console.Error.WriteLine($"Error: Service installation is unsupported on {AgentConfig.CurrentOsKind}.");
        return 1;
    }

    private static async Task<int> InstallWindowsServiceAsync(
        string exePath,
        AgentConfig config,
        string thumbprint,
        bool includeExplicitDataDir)
    {
        Console.WriteLine($"Installing Windows Service '{WindowsServiceName}'...");

        string binPath = !includeExplicitDataDir
            ? $"\"{exePath}\" --service"
            : $"\"{exePath}\" --service --data-dir \"{config.DataDirectory}\"";

        var (queryOk, _) = await RunToolAsync("sc.exe", ["query", WindowsServiceName]);
        if (queryOk)
        {
            var (cfgOk, cfgOut) = await RunToolAsync("sc.exe", [
                "config", WindowsServiceName,
                "binPath=", binPath,
                "start=", "auto",
                "obj=", "LocalSystem",
                "DisplayName=", WindowsServiceDisplayName
            ]);
            if (!cfgOk)
            {
                Console.Error.WriteLine($"Failed to update Windows service: {cfgOut}");
                return 1;
            }
        }
        else
        {
            var (createOk, createOut) = await RunToolAsync("sc.exe", [
                "create", WindowsServiceName,
                "binPath=", binPath,
                "start=", "auto",
                "obj=", "LocalSystem",
                "DisplayName=", WindowsServiceDisplayName
            ]);
            if (!createOk)
            {
                Console.Error.WriteLine($"Failed to create Windows service: {createOut}");
                return 1;
            }
        }

        _ = await RunToolAsync("sc.exe", [
            "description", WindowsServiceName,
            "PC Control LAN Agent (pinned TLS, UEFI dual-boot switching, power/display/service control, loopback tunneling)."
        ]);

        _ = await RunToolAsync("sc.exe", [
            "failure", WindowsServiceName,
            "reset=", "86400",
            "actions=", "restart/5000/restart/15000/restart/30000"
        ]);

        // Configure Windows Firewall for Private & Domain LAN profiles only
        _ = await RunToolAsync("netsh.exe", ["advfirewall", "firewall", "delete", "rule", $"name={WindowsFirewallTcpRule}"]);
        _ = await RunToolAsync("netsh.exe", ["advfirewall", "firewall", "delete", "rule", $"name={WindowsFirewallUdpRule}"]);

        var (fwTcpOk, fwTcpOut) = await RunToolAsync("netsh.exe", [
            "advfirewall", "firewall", "add", "rule",
            $"name={WindowsFirewallTcpRule}",
            "dir=in", "action=allow", "protocol=TCP",
            $"localport={config.AgentPort}",
            "profile=private,domain"
        ]);
        var (fwUdpOk, fwUdpOut) = await RunToolAsync("netsh.exe", [
            "advfirewall", "firewall", "add", "rule",
            $"name={WindowsFirewallUdpRule}",
            "dir=in", "action=allow", "protocol=UDP",
            $"localport={config.DiscoveryPort}",
            "profile=private,domain"
        ]);

        if (!fwTcpOk) Console.Error.WriteLine($"Warning: TCP firewall rule error: {fwTcpOut}");
        if (!fwUdpOk) Console.Error.WriteLine($"Warning: UDP firewall rule error: {fwUdpOut}");

        var (startOk, startOut) = await RunToolAsync("sc.exe", ["start", WindowsServiceName]);
        if (!startOk && !startOut.Contains("1056", StringComparison.Ordinal)) // 1056 = already running
        {
            Console.Error.WriteLine($"Warning: Could not start service immediately: {startOut}");
            return 1;
        }

        Console.WriteLine();
        Console.WriteLine($"Installed and started Windows Service '{WindowsServiceName}'.");
        Console.WriteLine($"  Installed Binary : {exePath}");
        Console.WriteLine($"  HTTPS Port       : {config.AgentPort} (Private/Domain Firewall opened)");
        Console.WriteLine($"  Discovery Port   : UDP {config.DiscoveryPort}");
        Console.WriteLine($"  Data Directory   : {config.DataDirectory}");
        Console.WriteLine($"  TLS Thumbprint   : {thumbprint}");
        Console.WriteLine();
        Console.WriteLine($"Next step: run '\"{exePath}\" pair' to display a 6-digit pairing code.");
        return 0;
    }

    private static async Task<int> InstallLinuxSystemdServiceAsync(string exePath, AgentConfig config, string thumbprint)
    {
        Console.WriteLine($"Installing systemd service '{LinuxServiceName}'...");

        string desktopUser = string.IsNullOrWhiteSpace(config.DesktopUser)
            ? AgentConfig.DetectDesktopUser()
            : config.DesktopUser;

        string unitContent = $"""
            [Unit]
            Description=PC Control Agent (Cross-Platform LAN Control Host)
            After=network-online.target
            Wants=network-online.target

            [Service]
            Type=simple
            User=root
            ExecStart="{exePath}"
            Restart=always
            RestartSec=3
            Environment="PCCONTROL_DESKTOP_USER={desktopUser}"
            Environment="PCCONTROL_DATA_DIR={config.DataDirectory}"

            [Install]
            WantedBy=multi-user.target
            """;

        await File.WriteAllTextAsync(LinuxServiceUnitPath, unitContent.Replace("\r\n", "\n") + "\n");

        var (reloadOk, reloadOut) = await RunToolAsync("systemctl", ["daemon-reload"]);
        if (!reloadOk)
        {
            Console.Error.WriteLine($"systemctl daemon-reload failed: {reloadOut}");
            return 1;
        }

        var (enableOk, enableOut) = await RunToolAsync("systemctl", ["enable", LinuxServiceName]);
        if (!enableOk)
        {
            Console.Error.WriteLine($"systemctl enable failed: {enableOut}");
            return 1;
        }

        var (restartOk, restartOut) = await RunToolAsync("systemctl", ["restart", LinuxServiceName]);
        if (!restartOk)
        {
            Console.Error.WriteLine($"systemctl restart failed: {restartOut}");
            return 1;
        }

        // Open UFW ports if UFW is installed and active
        var (ufwOk, ufwOut) = await RunToolAsync("ufw", ["status"]);
        if (ufwOk && ufwOut.Contains("Status: active", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("UFW is active; opening LAN ports...");
            _ = await RunToolAsync("ufw", ["allow", $"{config.AgentPort}/tcp", "comment", "PC Control Agent HTTPS"]);
            _ = await RunToolAsync("ufw", ["allow", $"{config.DiscoveryPort}/udp", "comment", "PC Control Agent Discovery"]);
        }

        Console.WriteLine();
        Console.WriteLine($"Installed and started systemd service '{LinuxServiceName}'.");
        Console.WriteLine($"  Installed Binary : {exePath}");
        Console.WriteLine($"  HTTPS Port       : {config.AgentPort}");
        Console.WriteLine($"  Discovery Port   : UDP {config.DiscoveryPort}");
        Console.WriteLine($"  Desktop User     : {desktopUser}");
        Console.WriteLine($"  Data Directory   : {config.DataDirectory}");
        Console.WriteLine($"  TLS Thumbprint   : {thumbprint}");
        Console.WriteLine();
        Console.WriteLine("Next step: run 'sudo pccontrol-agent pair' to display a 6-digit pairing code.");
        return 0;
    }

    internal static string GetDefaultWindowsStagedBinaryPath()
    {
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (string.IsNullOrWhiteSpace(programFiles))
            programFiles = @"C:\Program Files";
        return Path.Combine(programFiles, "PcControlAgent", "PcControlAgent.exe");
    }

    internal static string GetDefaultLinuxStagedBinaryPath(string sourceExePath)
    {
        string? sourceDir = Path.GetDirectoryName(sourceExePath);
        bool isMultiFile = !string.IsNullOrWhiteSpace(sourceDir) &&
                           File.Exists(Path.Combine(sourceDir, "PcControlAgent.dll"));
        return isMultiFile
            ? "/opt/pccontrol-agent/PcControlAgent"
            : LinuxStagedBinaryPath;
    }

    /// <summary>
    /// Copies the running agent binary (and companion framework-dependent runtime files if not single-file)
    /// into the stable system install path so removing temporary/Downloads files never breaks the service.
    /// </summary>
    internal static string StageBinaryForService(string sourceExePath, string targetExePath)
    {
        string fullSource = Path.GetFullPath(sourceExePath);
        string fullTarget = Path.GetFullPath(targetExePath);
        StringComparison pathCmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (string.Equals(fullSource, fullTarget, pathCmp))
            return fullTarget;

        string? targetDir = Path.GetDirectoryName(fullTarget);
        if (!string.IsNullOrWhiteSpace(targetDir))
            Directory.CreateDirectory(targetDir);

        string? sourceDir = Path.GetDirectoryName(fullSource);
        bool isMultiFile = !string.IsNullOrWhiteSpace(sourceDir) &&
                           File.Exists(Path.Combine(sourceDir, "PcControlAgent.dll"));

        CopyFileAtomicWithRetry(fullSource, fullTarget);

        if (isMultiFile && !string.IsNullOrWhiteSpace(sourceDir) && !string.IsNullOrWhiteSpace(targetDir))
        {
            foreach (string pattern in new[] { "*.dll", "*.deps.json", "*.runtimeconfig.json" })
            {
                foreach (string companion in Directory.EnumerateFiles(sourceDir, pattern))
                {
                    string dest = Path.Combine(targetDir, Path.GetFileName(companion));
                    if (!string.Equals(Path.GetFullPath(companion), Path.GetFullPath(dest), pathCmp))
                        CopyFileAtomicWithRetry(companion, dest);
                }
            }
        }

        if (OperatingSystem.IsLinux())
        {
            try
            {
                File.SetUnixFileMode(
                    fullTarget,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
            catch
            {
                // Fallback chmod is also called by RunInstallAsync
            }
        }

        return fullTarget;
    }

    private static void CopyFileAtomicWithRetry(string sourcePath, string targetPath)
    {
        string tempPath = targetPath + $".{Guid.NewGuid():N}.tmp";
        Exception? lastError = null;

        for (int attempt = 1; attempt <= 6; attempt++)
        {
            try
            {
                File.Copy(sourcePath, tempPath, overwrite: true);
                File.Move(tempPath, targetPath, overwrite: true);
                return;
            }
            catch (IOException ex)
            {
                lastError = ex;
                TryDeleteFileQuiet(tempPath);
                if (attempt < 6)
                    Thread.Sleep(400);
            }
            catch (UnauthorizedAccessException ex)
            {
                lastError = ex;
                TryDeleteFileQuiet(tempPath);
                if (attempt < 6)
                    Thread.Sleep(400);
            }
        }

        throw lastError ?? new IOException($"Failed to stage binary to '{targetPath}'.");
    }

    internal static bool IsAgentProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
            return false;

        string name = processName.Trim();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            name = name[..^4];

        return name.Equals("PcControlAgent", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("PcControlAgent", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("PC-Control-Agent", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("pccontrol-agent", StringComparison.OrdinalIgnoreCase);
    }

    private static int StopStrayAgentProcesses()
    {
        int currentPid = Environment.ProcessId;
        int stopped = 0;

        try
        {
            foreach (Process proc in Process.GetProcesses())
            {
                using (proc)
                {
                    if (proc.Id == currentPid)
                        continue;

                    string procName;
                    try
                    {
                        procName = proc.ProcessName;
                    }
                    catch
                    {
                        continue;
                    }

                    if (!IsAgentProcessName(procName))
                        continue;

                    try
                    {
                        proc.Kill(entireProcessTree: false);
                        proc.WaitForExit(3000);
                        stopped++;
                    }
                    catch
                    {
                        // Process may have exited concurrently or be inaccessible
                    }
                }
            }
        }
        catch
        {
            // Ignore enumeration errors
        }

        return stopped;
    }

    internal static List<string> GetCandidateUserDataDirectories()
    {
        var dirs = new List<string>();

        void AddIfNonEmpty(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            string full = Path.GetFullPath(path);
            if (!dirs.Contains(full, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
                dirs.Add(full);
        }

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
            AddIfNonEmpty(Path.Combine(userProfile, ".local", "share", "pccontrol-agent"));

        if (OperatingSystem.IsWindows())
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
                AddIfNonEmpty(Path.Combine(localAppData, "PcControlAgent"));

            // Also check active console desktop user profile in case UAC elevated under a different admin account
            string desktopUser = AgentConfig.DetectDesktopUser();
            if (!string.IsNullOrWhiteSpace(desktopUser) &&
                !desktopUser.Equals("SYSTEM", StringComparison.OrdinalIgnoreCase) &&
                !desktopUser.EndsWith('$'))
            {
                int slash = desktopUser.LastIndexOf('\\');
                string leaf = slash >= 0 ? desktopUser[(slash + 1)..] : desktopUser;
                string desktopHome = Path.Combine(
                    Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\",
                    "Users",
                    leaf);
                AddIfNonEmpty(Path.Combine(desktopHome, ".local", "share", "pccontrol-agent"));
                AddIfNonEmpty(Path.Combine(desktopHome, "AppData", "Local", "PcControlAgent"));
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            string desktopUser = AgentConfig.DetectDesktopUser();
            if (!string.IsNullOrWhiteSpace(desktopUser) && !desktopUser.Equals("root", StringComparison.Ordinal))
            {
                string? home = AgentConfig.LookupLinuxHomeFromPasswd(desktopUser);
                if (!string.IsNullOrWhiteSpace(home))
                    AddIfNonEmpty(Path.Combine(home, ".local", "share", "pccontrol-agent"));
            }
        }

        return dirs;
    }

    /// <summary>
    /// Migrates existing <c>paired_clients.json</c>, <c>server.pfx</c>, <c>agent-config.json</c> (or legacy <c>agent.json</c>),
    /// and <c>local.secret</c> from a non-elevated user data directory into the system data directory when the system
    /// directory does not yet contain paired clients.
    /// </summary>
    internal static MigrationResult TryMigrateUserDataDirectory(
        string targetDataDir,
        IEnumerable<string> candidateSourceDirs)
    {
        if (string.IsNullOrWhiteSpace(targetDataDir))
            return new MigrationResult(false, null, []);

        string fullTarget = Path.GetFullPath(targetDataDir);
        string targetPairedPath = Path.Combine(fullTarget, "paired_clients.json");
        if (HasPairedClientsFile(targetPairedPath))
            return new MigrationResult(false, null, []);

        StringComparison pathCmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        string? selectedSource = null;
        foreach (string rawCandidate in candidateSourceDirs)
        {
            if (string.IsNullOrWhiteSpace(rawCandidate)) continue;
            string fullCandidate = Path.GetFullPath(rawCandidate);
            if (string.Equals(fullCandidate, fullTarget, pathCmp)) continue;
            if (!Directory.Exists(fullCandidate)) continue;

            if (HasPairedClientsFile(Path.Combine(fullCandidate, "paired_clients.json")))
            {
                selectedSource = fullCandidate;
                break;
            }

            if (selectedSource is null &&
                !File.Exists(Path.Combine(fullTarget, "server.pfx")) &&
                File.Exists(Path.Combine(fullCandidate, "server.pfx")))
            {
                selectedSource = fullCandidate;
            }
        }

        if (selectedSource is null)
            return new MigrationResult(false, null, []);

        Directory.CreateDirectory(fullTarget);
        var copied = new List<string>();

        void CopyIfPresent(string srcFileName, string dstFileName, bool overwrite)
        {
            string src = Path.Combine(selectedSource, srcFileName);
            string dst = Path.Combine(fullTarget, dstFileName);
            if (!File.Exists(src)) return;
            if (!overwrite && File.Exists(dst)) return;
            File.Copy(src, dst, overwrite: true);
            copied.Add(dstFileName);
        }

        bool sourceHasPaired = HasPairedClientsFile(Path.Combine(selectedSource, "paired_clients.json"));
        if (sourceHasPaired)
            CopyIfPresent("paired_clients.json", "paired_clients.json", overwrite: true);

        CopyIfPresent("server.pfx", "server.pfx", overwrite: sourceHasPaired);

        if (File.Exists(Path.Combine(selectedSource, "agent-config.json")))
            CopyIfPresent("agent-config.json", "agent-config.json", overwrite: sourceHasPaired);
        else if (File.Exists(Path.Combine(selectedSource, "agent.json")))
            CopyIfPresent("agent.json", "agent-config.json", overwrite: sourceHasPaired);

        CopyIfPresent("local.secret", "local.secret", overwrite: false);

        return new MigrationResult(copied.Count > 0, selectedSource, copied);
    }

    private static bool HasPairedClientsFile(string path)
    {
        if (!File.Exists(path))
            return false;

        try
        {
            var records = JsonSerializer.Deserialize<List<PairedClientRecord>>(
                File.ReadAllText(path), ProtocolJson.Default);
            return records is { Count: > 0 };
        }
        catch
        {
            return false;
        }
    }

    private static async Task EnforceWindowsSecretFileAclsAsync(string dataDir)
    {
        if (!OperatingSystem.IsWindows())
            return;

        foreach (string fileName in new[] { "server.pfx", "paired_clients.json", "agent-config.json", "local.secret", "pair.active" })
        {
            string path = Path.Combine(dataDir, fileName);
            if (!File.Exists(path)) continue;
            _ = await RunToolAsync("icacls.exe", [
                path,
                "/inheritance:r",
                "/grant", "*S-1-5-18:F",
                "/grant", "*S-1-5-32-544:F"
            ]);
        }
    }

    private static void TryDeleteFileQuiet(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Ignore cleanup errors
        }
    }

    private static async Task<int> RunUninstallAsync(string[] args)
    {
        _ = args;

        if (!AgentConfig.IsElevated())
        {
            Console.Error.WriteLine(OperatingSystem.IsWindows()
                ? "Error: 'uninstall' requires an Administrator terminal on Windows."
                : "Error: 'uninstall' requires root privileges on Linux (run with sudo).");
            return 1;
        }

        if (OperatingSystem.IsWindows())
        {
            Console.WriteLine($"Stopping and removing Windows Service '{WindowsServiceName}'...");
            _ = await RunToolAsync("sc.exe", ["stop", WindowsServiceName]);
            await Task.Delay(800);
            var (delOk, delOut) = await RunToolAsync("sc.exe", ["delete", WindowsServiceName]);
            _ = await RunToolAsync("netsh.exe", ["advfirewall", "firewall", "delete", "rule", $"name={WindowsFirewallTcpRule}"]);
            _ = await RunToolAsync("netsh.exe", ["advfirewall", "firewall", "delete", "rule", $"name={WindowsFirewallUdpRule}"]);

            if (!delOk && !delOut.Contains("1060", StringComparison.Ordinal)) // 1060 = service does not exist
            {
                Console.Error.WriteLine($"Warning: sc delete output: {delOut}");
                return 1;
            }

            Console.WriteLine($"Uninstalled '{WindowsServiceName}' and removed firewall rules.");
            return 0;
        }

        if (OperatingSystem.IsLinux())
        {
            Console.WriteLine($"Stopping and removing systemd service '{LinuxServiceName}'...");
            _ = await RunToolAsync("systemctl", ["disable", "--now", LinuxServiceName]);
            if (File.Exists(LinuxServiceUnitPath))
                File.Delete(LinuxServiceUnitPath);
            _ = await RunToolAsync("systemctl", ["daemon-reload"]);
            Console.WriteLine($"Uninstalled '{LinuxServiceName}'.");
            return 0;
        }

        Console.Error.WriteLine("Uninstall is unsupported on this operating system.");
        return 1;
    }

    private static async Task<int> RunPairAsync(string[] args)
    {
        string? dataDirOverride = TryGetStringOption(args, "--data-dir");
        AgentConfig config = AgentConfig.LoadOrCreate(dataDirOverride);

        string localSecretPath = Path.Combine(config.DataDirectory, "local.secret");
        string certPath = Path.Combine(config.DataDirectory, "server.pfx");
        string triggerPath = Path.Combine(config.DataDirectory, "pair.trigger");
        string activePath = Path.Combine(config.DataDirectory, "pair.active");

        string expectedThumbprint = TryReadLocalCertThumbprint(certPath);
        PairingWindowInfo? windowInfo = null;

        // 1. Primary path: local loopback HTTPS control endpoint authenticated by local.secret
        if (File.Exists(localSecretPath) && !string.IsNullOrEmpty(expectedThumbprint))
        {
            try
            {
                string secret = (await File.ReadAllTextAsync(localSecretPath)).Trim();
                using HttpClient client = CreatePinnedLoopbackClient(expectedThumbprint, TimeSpan.FromSeconds(4));
                using var req = new HttpRequestMessage(
                    HttpMethod.Post,
                    $"https://127.0.0.1:{config.AgentPort}{AgentRoutes.LocalPairTrigger}");
                req.Headers.Add(CertAndAuthStore.LocalSecretHeader, secret);

                using HttpResponseMessage resp = await client.SendAsync(req);
                if (resp.IsSuccessStatusCode)
                {
                    windowInfo = await resp.Content.ReadFromJsonAsync<PairingWindowInfo>(ProtocolJson.Default);
                }
            }
            catch
            {
                // Fall back to file-based trigger below
            }
        }

        // 2. Fallback path: file-based trigger watched by the running agent
        if (windowInfo is null)
        {
            try
            {
                if (File.Exists(activePath))
                    File.Delete(activePath);

                await File.WriteAllTextAsync(triggerPath, DateTimeOffset.UtcNow.ToString("O"));

                var deadline = DateTimeOffset.UtcNow.AddSeconds(3.5);
                while (DateTimeOffset.UtcNow < deadline)
                {
                    await Task.Delay(150);
                    if (File.Exists(activePath))
                    {
                        string raw = await File.ReadAllTextAsync(activePath);
                        windowInfo = JsonSerializer.Deserialize<PairingWindowInfo>(raw, ProtocolJson.Default);
                        if (windowInfo is not null)
                            break;
                    }
                }
            }
            catch
            {
                // Handled below
            }
        }

        if (windowInfo is null)
        {
            Console.Error.WriteLine($"Could not reach a running PcControlAgent on https://127.0.0.1:{config.AgentPort}.");
            Console.Error.WriteLine("Start the agent first (e.g. 'PcControlAgent --pair' or 'PcControlAgent install'), then run 'PcControlAgent pair'.");
            return 1;
        }

        var net = AgentConfig.GetNetworkSnapshot();
        string ipsDisplay = net.AllLanIps.Count > 0 ? string.Join(", ", net.AllLanIps) : net.PrimaryIp;
        int remainingSec = Math.Max(0, (int)Math.Ceiling((windowInfo.ExpiresAtUtc - DateTimeOffset.UtcNow).TotalSeconds));

        Console.WriteLine();
        Console.WriteLine("============================================================");
        Console.WriteLine("  PC CONTROL AGENT — PAIRING WINDOW ACTIVE (SINGLE-USE)");
        Console.WriteLine("============================================================");
        Console.WriteLine($"  Pairing Code    : {windowInfo.FormattedCode}");
        Console.WriteLine($"  Expires In      : {remainingSec / 60}m {remainingSec % 60:D2}s (max {ProtocolConstants.MaxPairingAttempts} attempts)");
        Console.WriteLine($"  Host / OS       : {Environment.MachineName} ({AgentConfig.CurrentOsKind})");
        Console.WriteLine($"  LAN IP(s)       : {ipsDisplay}");
        Console.WriteLine($"  HTTPS Port      : {config.AgentPort}");
        Console.WriteLine($"  TLS Fingerprint : {windowInfo.TlsThumbprint}");
        Console.WriteLine("============================================================");
        Console.WriteLine();
        return 0;
    }

    private static async Task<int> RunStatusAsync(string[] args)
    {
        string? dataDirOverride = TryGetStringOption(args, "--data-dir");
        AgentConfig config = AgentConfig.LoadOrCreate(dataDirOverride);
        string certPath = Path.Combine(config.DataDirectory, "server.pfx");
        string clientsPath = Path.Combine(config.DataDirectory, "paired_clients.json");
        string thumbprint = TryReadLocalCertThumbprint(certPath);

        bool running = false;
        HealthResponse? health = null;
        if (!string.IsNullOrEmpty(thumbprint))
        {
            try
            {
                using HttpClient client = CreatePinnedLoopbackClient(thumbprint, TimeSpan.FromSeconds(2));
                health = await client.GetFromJsonAsync<HealthResponse>(
                    $"https://127.0.0.1:{config.AgentPort}{AgentRoutes.Health}",
                    ProtocolJson.Default);
                running = health?.Ok == true;
            }
            catch
            {
                running = false;
            }
        }

        int pairedCount = 0;
        if (File.Exists(clientsPath))
        {
            try
            {
                var list = JsonSerializer.Deserialize<List<PairedClientRecord>>(
                    await File.ReadAllTextAsync(clientsPath), ProtocolJson.Default);
                pairedCount = list?.Count ?? 0;
            }
            catch
            {
                pairedCount = 0;
            }
        }

        var net = AgentConfig.GetNetworkSnapshot();
        using var power = new PowerAndKeepAwakeService(config);
        var bootMgr = new BootManagerService(power);
        BootStateInfo? boot = null;
        try
        {
            boot = await bootMgr.GetBootStateAsync(forceRefresh: true, CancellationToken.None);
        }
        catch
        {
            boot = null;
        }

        Console.WriteLine("PC Control Agent Status");
        Console.WriteLine("-----------------------");
        Console.WriteLine($"  Running         : {(running ? $"YES (uptime {health!.UptimeSeconds}s)" : "NO (stopped or unreachable)")}");
        Console.WriteLine($"  OS              : {AgentConfig.CurrentOsKind} ({AgentConfig.CurrentOsVersion})");
        Console.WriteLine($"  Hostname        : {Environment.MachineName} (Display: {config.DisplayName})");
        Console.WriteLine($"  MachineId       : {config.MachineId}");
        Console.WriteLine($"  OsId            : {config.OsId}");
        Console.WriteLine($"  Data Directory  : {config.DataDirectory}");
        Console.WriteLine($"  Listen Port     : HTTPS {config.AgentPort} / UDP Discovery {config.DiscoveryPort}");
        Console.WriteLine($"  LAN IP(s)       : {(net.AllLanIps.Count > 0 ? string.Join(", ", net.AllLanIps) : net.PrimaryIp)}");
        Console.WriteLine($"  Primary MAC     : {(string.IsNullOrEmpty(net.MacAddress) ? "(none)" : net.MacAddress)}");
        Console.WriteLine($"  Broadcast IP    : {net.BroadcastAddress}");
        Console.WriteLine($"  TLS Thumbprint  : {(string.IsNullOrEmpty(thumbprint) ? "(not generated yet)" : thumbprint)}");
        Console.WriteLine($"  Paired Clients  : {pairedCount}");
        Console.WriteLine($"  Pairing Window  : {(health?.PairingActive == true ? "ACTIVE" : "OFF")}");
        Console.WriteLine($"  Desktop User    : {config.DesktopUser}");

        if (boot is not null)
        {
            Console.WriteLine();
            Console.WriteLine($"UEFI Boot State (UEFI={boot.IsUefi}, CanModify={boot.CanModifyBootOrder})");
            Console.WriteLine($"  Sticky Default  : {boot.StickyDefaultOs} ({boot.StickyDefaultLabel}) [{boot.StickyDefaultId}]");
            if (boot.Entries.Count > 0)
            {
                foreach (var entry in boot.Entries)
                {
                    string marker = entry.IsDefault ? "*" : " ";
                    string cur = entry.IsCurrent ? " [current]" : string.Empty;
                    Console.WriteLine($"   {marker} {entry.Id}  {entry.OsKind,-7}  {entry.Label}{cur}");
                }
            }
            else if (!string.IsNullOrWhiteSpace(boot.SetupHint))
            {
                Console.WriteLine($"  Hint: {boot.SetupHint}");
            }
        }

        return running ? 0 : 3;
    }

    // =========================================================================
    // Zero-NuGet Windows Service Control Manager (SCM) Lifecycle Integration
    // =========================================================================

    public static bool ShouldRunAsWindowsService(string[] args)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        if (args.Any(a => a.Equals("--console", StringComparison.OrdinalIgnoreCase)))
            return false;

        if (args.Any(a => a.Equals("--service", StringComparison.OrdinalIgnoreCase)))
            return true;

        return !Environment.UserInteractive;
    }

    /// <summary>
    /// Runs <paramref name="app"/> under the Windows Service Control Manager via <c>advapi32.dll</c>.
    /// Returns <see langword="false"/> if the process was not launched by SCM (error 1063), allowing seamless console fallback.
    /// </summary>
    public static bool TryRunAsWindowsService(WebApplication app)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        var host = new WindowsScmHost(app);
        return host.Run();
    }

    private sealed class WindowsScmHost
    {
        private const uint ServiceWin32OwnProcess = 0x00000010;
        private const uint ServiceStopped = 0x00000001;
        private const uint ServiceStartPending = 0x00000002;
        private const uint ServiceStopPending = 0x00000003;
        private const uint ServiceRunning = 0x00000004;
        private const uint ServiceAcceptStop = 0x00000001;
        private const uint ServiceAcceptShutdown = 0x00000004;
        private const uint ServiceControlStop = 0x00000001;
        private const uint ServiceControlInterrogate = 0x00000004;
        private const uint ServiceControlShutdown = 0x00000005;
        private const int ErrorFailedServiceControllerConnect = 1063;
        private const uint NoError = 0;
        private const uint ErrorCallNotImplemented = 120;

        private readonly WebApplication _app;
        private IntPtr _statusHandle;
        private ServiceStatus _status;
        private uint _checkpoint;

        // Keep delegates rooted for the lifetime of the service dispatcher
        private ServiceMainDelegate? _serviceMainDelegate;
        private ServiceCtrlHandlerExDelegate? _ctrlHandlerDelegate;

        public WindowsScmHost(WebApplication app)
        {
            _app = app;
        }

        public bool Run()
        {
            _serviceMainDelegate = ServiceMain;
            _ctrlHandlerDelegate = ControlHandler;

            IntPtr namePtr = Marshal.StringToHGlobalUni(WindowsServiceName);
            try
            {
                var table = new ServiceTableEntry[]
                {
                    new()
                    {
                        ServiceName = namePtr,
                        ServiceProc = Marshal.GetFunctionPointerForDelegate(_serviceMainDelegate)
                    },
                    new()
                    {
                        ServiceName = IntPtr.Zero,
                        ServiceProc = IntPtr.Zero
                    }
                };

                bool ok = StartServiceCtrlDispatcherW(table);
                if (!ok)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == ErrorFailedServiceControllerConnect)
                        return false;
                }
                return true;
            }
            finally
            {
                GC.KeepAlive(_serviceMainDelegate);
                GC.KeepAlive(_ctrlHandlerDelegate);
                Marshal.FreeHGlobal(namePtr);
            }
        }

        private void ServiceMain(uint argc, IntPtr argv)
        {
            _statusHandle = RegisterServiceCtrlHandlerExW(
                WindowsServiceName,
                _ctrlHandlerDelegate!,
                IntPtr.Zero);

            if (_statusHandle == IntPtr.Zero)
                return;

            _status = new ServiceStatus
            {
                ServiceType = ServiceWin32OwnProcess,
                CurrentState = ServiceStartPending,
                ControlsAccepted = 0,
                Win32ExitCode = 0,
                ServiceSpecificExitCode = 0,
                CheckPoint = ++_checkpoint,
                WaitHint = 10_000
            };
            SetServiceStatus(_statusHandle, ref _status);

            try
            {
                _app.StartAsync().GetAwaiter().GetResult();

                _status.CurrentState = ServiceRunning;
                _status.ControlsAccepted = ServiceAcceptStop | ServiceAcceptShutdown;
                _status.CheckPoint = 0;
                _status.WaitHint = 0;
                SetServiceStatus(_statusHandle, ref _status);

                _app.WaitForShutdownAsync().GetAwaiter().GetResult();
            }
            catch
            {
                _status.Win32ExitCode = 1;
            }
            finally
            {
                _status.CurrentState = ServiceStopped;
                _status.ControlsAccepted = 0;
                _status.CheckPoint = 0;
                _status.WaitHint = 0;
                SetServiceStatus(_statusHandle, ref _status);
            }
        }

        private uint ControlHandler(uint control, uint eventType, IntPtr eventData, IntPtr context)
        {
            switch (control)
            {
                case ServiceControlStop:
                case ServiceControlShutdown:
                    _status.CurrentState = ServiceStopPending;
                    _status.ControlsAccepted = 0;
                    _status.CheckPoint = ++_checkpoint;
                    _status.WaitHint = 10_000;
                    SetServiceStatus(_statusHandle, ref _status);
                    _app.Lifetime.StopApplication();
                    return NoError;

                case ServiceControlInterrogate:
                    SetServiceStatus(_statusHandle, ref _status);
                    return NoError;

                default:
                    return ErrorCallNotImplemented;
            }
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void ServiceMainDelegate(uint argc, IntPtr argv);

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate uint ServiceCtrlHandlerExDelegate(uint control, uint eventType, IntPtr eventData, IntPtr context);

        [StructLayout(LayoutKind.Sequential)]
        private struct ServiceTableEntry
        {
            public IntPtr ServiceName;
            public IntPtr ServiceProc;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ServiceStatus
        {
            public uint ServiceType;
            public uint CurrentState;
            public uint ControlsAccepted;
            public uint Win32ExitCode;
            public uint ServiceSpecificExitCode;
            public uint CheckPoint;
            public uint WaitHint;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool StartServiceCtrlDispatcherW([In] ServiceTableEntry[] lpServiceStartTable);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr RegisterServiceCtrlHandlerExW(
            string lpServiceName,
            ServiceCtrlHandlerExDelegate lpHandlerProc,
            IntPtr lpContext);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool SetServiceStatus(IntPtr hServiceStatus, ref ServiceStatus lpServiceStatus);
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static string TryReadLocalCertThumbprint(string pfxPath)
    {
        if (!File.Exists(pfxPath))
            return string.Empty;

        try
        {
            using var cert = X509CertificateLoader.LoadPkcs12FromFile(pfxPath, password: null);
            return CertAndAuthStore.ComputeCertThumbprintSha256(cert);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static HttpClient CreatePinnedLoopbackClient(string expectedThumbprint, TimeSpan timeout)
    {
        var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
            {
                if (cert is null) return false;
                string actual = CertAndAuthStore.ComputeCertThumbprintSha256(cert);
                return actual.Equals(expectedThumbprint, StringComparison.OrdinalIgnoreCase);
            }
        };

        return new HttpClient(handler) { Timeout = timeout };
    }

    internal static string? TryGetStringOption(string[] args, string flagName)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals(flagName, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                return args[i + 1];

            string prefix = flagName + "=";
            if (args[i].StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return args[i][prefix.Length..];
        }
        return null;
    }

    internal static int? TryGetIntOption(string[] args, string flagName)
    {
        string? raw = TryGetStringOption(args, flagName);
        return int.TryParse(raw, out int value) ? value : null;
    }

    private static async Task<(bool Ok, string Output)> RunToolAsync(string fileName, string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (string arg in args)
                psi.ArgumentList.Add(arg);

            using var proc = Process.Start(psi);
            if (proc is null)
                return (false, $"Could not start {fileName}.");

            Task<string> outTask = proc.StandardOutput.ReadToEndAsync();
            Task<string> errTask = proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();

            string combined = ((await outTask) + "\n" + (await errTask)).Trim();
            return (proc.ExitCode == 0, combined);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }
}
