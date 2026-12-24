using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using PcControl.Protocol;

namespace PcControlAgent;

/// <summary>
/// Persistent configuration and host/network environment resolver for <c>PcControlAgent</c>.
/// </summary>
public sealed class AgentConfig
{
    public const string DataDirEnvVar = "PCCONTROL_DATA_DIR";
    public const string DesktopUserEnvVar = "PCCONTROL_DESKTOP_USER";

    public string MachineId { get; set; } = string.Empty;
    public string OsId { get; set; } = string.Empty;
    public int AgentPort { get; set; } = ProtocolConstants.DefaultAgentPort;
    public int DiscoveryPort { get; set; } = ProtocolConstants.DiscoveryUdpPort;
    public string DesktopUser { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public bool AllowLanOnly { get; set; } = true;
    public int SshPort { get; set; } = 22;

    [JsonIgnore]
    public string DataDirectory { get; private set; } = string.Empty;

    [JsonIgnore]
    public string DataDir => DataDirectory;

    [JsonIgnore]
    public string ConfigFilePath => Path.Combine(DataDirectory, "agent-config.json");

    [JsonIgnore]
    public static string CurrentOsKind =>
        OperatingSystem.IsWindows()
            ? ProtocolConstants.OsWindows
            : (OperatingSystem.IsLinux() ? ProtocolConstants.OsLinux : ProtocolConstants.OsOther);

    [JsonIgnore]
    public static string CurrentOsVersion => RuntimeInformation.OSDescription.Trim();

    public static bool IsElevated()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                var principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }

        if (OperatingSystem.IsLinux())
        {
            try
            {
                return NativePosix.geteuid() == 0;
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    public static string ResolveDataDirectory(string? explicitOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitOverride))
            return Path.GetFullPath(explicitOverride.Trim());

        string? envOverride = Environment.GetEnvironmentVariable(DataDirEnvVar);
        if (!string.IsNullOrWhiteSpace(envOverride))
            return Path.GetFullPath(envOverride.Trim());

        string userFallback = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".local",
            "share",
            "pccontrol-agent");

        if (OperatingSystem.IsWindows())
        {
            if (IsElevated())
            {
                string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
                if (!string.IsNullOrWhiteSpace(programData))
                {
                    string systemDir = Path.Combine(programData, "PcControlAgent");
                    if (TryEnsureWritableDirectory(systemDir))
                        return systemDir;
                }
            }

            return userFallback;
        }

        if (OperatingSystem.IsLinux())
        {
            if (IsElevated())
            {
                const string systemDir = "/var/lib/pccontrol-agent";
                if (TryEnsureWritableDirectory(systemDir))
                    return systemDir;
            }

            return userFallback;
        }

        return userFallback;
    }

    public static AgentConfig LoadOrCreate(string? dataDirOverride = null)
    {
        string dataDir = ResolveDataDirectory(dataDirOverride);
        Directory.CreateDirectory(dataDir);

        string configPath = Path.Combine(dataDir, "agent-config.json");
        AgentConfig? cfg = null;
        bool dirty = false;

        if (File.Exists(configPath))
        {
            try
            {
                string raw = File.ReadAllText(configPath);
                cfg = JsonSerializer.Deserialize<AgentConfig>(raw, ProtocolJson.Default);
            }
            catch
            {
                cfg = null;
            }
        }

        if (cfg is null)
        {
            cfg = new AgentConfig();
            dirty = true;
        }

        cfg.DataDirectory = dataDir;

        if (string.IsNullOrWhiteSpace(cfg.MachineId))
        {
            cfg.MachineId = DetectHardwareMachineId();
            dirty = true;
        }

        if (string.IsNullOrWhiteSpace(cfg.OsId))
        {
            cfg.OsId = Guid.NewGuid().ToString("D");
            dirty = true;
        }

        if (cfg.AgentPort is < 1 or > 65535)
        {
            cfg.AgentPort = ProtocolConstants.DefaultAgentPort;
            dirty = true;
        }

        if (cfg.DiscoveryPort is < 1 or > 65535)
        {
            cfg.DiscoveryPort = ProtocolConstants.DiscoveryUdpPort;
            dirty = true;
        }

        if (string.IsNullOrWhiteSpace(cfg.DisplayName))
        {
            cfg.DisplayName = Environment.MachineName;
            dirty = true;
        }

        string? envDesktopUser = Environment.GetEnvironmentVariable(DesktopUserEnvVar);
        if (!string.IsNullOrWhiteSpace(envDesktopUser))
        {
            string cleanedEnvUser = envDesktopUser.Trim();
            if (!string.Equals(cfg.DesktopUser, cleanedEnvUser, StringComparison.Ordinal))
            {
                cfg.DesktopUser = cleanedEnvUser;
                dirty = true;
            }
        }
        else if (string.IsNullOrWhiteSpace(cfg.DesktopUser) ||
                 (OperatingSystem.IsLinux() && cfg.DesktopUser.Equals("root", StringComparison.OrdinalIgnoreCase)))
        {
            string detected = DetectDesktopUser();
            if (!string.IsNullOrWhiteSpace(detected))
            {
                cfg.DesktopUser = detected;
                dirty = true;
            }
        }

        int detectedSshPort = DetectConfiguredSshPort();
        if (cfg.SshPort is < 1 or > 65535)
        {
            cfg.SshPort = detectedSshPort;
            dirty = true;
        }
        else if (cfg.SshPort == 22 && detectedSshPort != 22)
        {
            cfg.SshPort = detectedSshPort;
            dirty = true;
        }

        if (dirty || !File.Exists(configPath))
        {
            cfg.Save();
        }

        return cfg;
    }

    public void Save()
    {
        Directory.CreateDirectory(DataDirectory);
        string json = JsonSerializer.Serialize(this, ProtocolJson.Indented);
        string tempPath = ConfigFilePath + $".{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, ConfigFilePath, overwrite: true);
    }

    public string ResolveDesktopUserHome()
    {
        if (OperatingSystem.IsLinux())
        {
            string user = string.IsNullOrWhiteSpace(DesktopUser) ? DetectDesktopUser() : DesktopUser.Trim();
            if (!string.IsNullOrWhiteSpace(user))
            {
                string? passwdHome = LookupLinuxHomeFromPasswd(user);
                if (!string.IsNullOrWhiteSpace(passwdHome))
                    return passwdHome;

                if (user.Equals("root", StringComparison.Ordinal))
                    return "/root";

                string homeCandidate = $"/home/{user}";
                if (Directory.Exists(homeCandidate))
                    return homeCandidate;
            }

            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        if (OperatingSystem.IsWindows())
        {
            string user = string.IsNullOrWhiteSpace(DesktopUser) ? Environment.UserName : DesktopUser.Trim();
            int slash = user.LastIndexOf('\\');
            string leaf = slash >= 0 ? user[(slash + 1)..] : user;

            if (!string.IsNullOrWhiteSpace(leaf) &&
                !leaf.Equals("SYSTEM", StringComparison.OrdinalIgnoreCase) &&
                !leaf.EndsWith('$'))
            {
                string usersRoot = Path.Combine(
                    Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\",
                    "Users",
                    leaf);
                if (Directory.Exists(usersRoot))
                    return usersRoot;
            }

            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(profile))
                return profile;
        }

        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    public string ResolveEffectiveSshUser()
    {
        if (!string.IsNullOrWhiteSpace(DesktopUser) &&
            !DesktopUser.Equals("SYSTEM", StringComparison.OrdinalIgnoreCase) &&
            !DesktopUser.EndsWith('$'))
        {
            int slash = DesktopUser.LastIndexOf('\\');
            return slash >= 0 ? DesktopUser[(slash + 1)..] : DesktopUser.Trim();
        }

        string detected = DetectDesktopUser();
        if (!string.IsNullOrWhiteSpace(detected))
        {
            int slash = detected.LastIndexOf('\\');
            return slash >= 0 ? detected[(slash + 1)..] : detected.Trim();
        }

        return Environment.UserName;
    }

    public static string DetectDesktopUser()
    {
        string? envUser = Environment.GetEnvironmentVariable(DesktopUserEnvVar);
        if (!string.IsNullOrWhiteSpace(envUser))
            return envUser.Trim();

        if (OperatingSystem.IsLinux())
        {
            string? sudoUser = Environment.GetEnvironmentVariable("SUDO_USER");
            if (!string.IsNullOrWhiteSpace(sudoUser) && !sudoUser.Equals("root", StringComparison.Ordinal))
                return sudoUser.Trim();

            string current = Environment.UserName;
            if (!string.IsNullOrWhiteSpace(current) && !current.Equals("root", StringComparison.Ordinal))
                return current.Trim();

            // Check /etc/passwd for the first interactive login user (UID >= 1000 and < 65534)
            try
            {
                if (File.Exists("/etc/passwd"))
                {
                    foreach (string line in File.ReadLines("/etc/passwd"))
                    {
                        string[] parts = line.Split(':');
                        if (parts.Length < 7) continue;
                        if (!int.TryParse(parts[2], out int uid) || uid < 1000 || uid >= 65534) continue;
                        string shell = parts[6].Trim();
                        if (shell.EndsWith("nologin", StringComparison.Ordinal) ||
                            shell.EndsWith("/false", StringComparison.Ordinal))
                            continue;

                        string candidate = parts[0].Trim();
                        if (!string.IsNullOrEmpty(candidate))
                            return candidate;
                    }
                }
            }
            catch
            {
                // Ignore /etc/passwd read errors
            }

            return string.IsNullOrWhiteSpace(current) ? "root" : current;
        }

        if (OperatingSystem.IsWindows())
        {
            string current = Environment.UserName;
            if (!string.IsNullOrWhiteSpace(current) &&
                !current.Equals("SYSTEM", StringComparison.OrdinalIgnoreCase) &&
                !current.EndsWith('$'))
            {
                return current;
            }

            // When running as LocalSystem service, look up the active console session user via WTS
            string? consoleUser = TryGetWindowsActiveConsoleUser();
            if (!string.IsNullOrWhiteSpace(consoleUser))
                return consoleUser;

            // Fallback: pick most recently active real directory under C:\Users
            try
            {
                string usersDir = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\", "Users");
                if (Directory.Exists(usersDir))
                {
                    HashSet<string> systemProfiles = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "Public", "Default", "Default User", "All Users", "defaultuser0"
                    };

                    var best = Directory.EnumerateDirectories(usersDir)
                        .Select(d => new DirectoryInfo(d))
                        .Where(d => !systemProfiles.Contains(d.Name) &&
                                    !d.Attributes.HasFlag(FileAttributes.Hidden) &&
                                    !d.Attributes.HasFlag(FileAttributes.System))
                        .OrderByDescending(d => d.LastWriteTimeUtc)
                        .FirstOrDefault();
                    if (best is not null)
                        return best.Name;
                }
            }
            catch
            {
                // Ignore directory scan errors
            }

            return current;
        }

        return Environment.UserName;
    }

    public static int DetectConfiguredSshPort()
    {
        List<string> paths = OperatingSystem.IsWindows()
            ? [@"C:\ProgramData\ssh\sshd_config"]
            : BuildLinuxSshdConfigPaths();

        foreach (string path in paths)
        {
            if (!File.Exists(path)) continue;
            try
            {
                foreach (string raw in File.ReadLines(path))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith('#')) continue;
                    if (!line.StartsWith("Port", StringComparison.OrdinalIgnoreCase)) continue;
                    string[] parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 &&
                        parts[0].Equals("Port", StringComparison.OrdinalIgnoreCase) &&
                        int.TryParse(parts[1], out int p) &&
                        p is >= 1 and <= 65535)
                    {
                        return p;
                    }
                }
            }
            catch
            {
                // Ignore unreadable config files
            }
        }

        return 22;
    }

    public static List<string> BuildLinuxSshdConfigPaths()
    {
        var paths = new List<string>();
        try
        {
            if (Directory.Exists("/etc/ssh/sshd_config.d"))
            {
                paths.AddRange(Directory.EnumerateFiles("/etc/ssh/sshd_config.d", "*.conf")
                    .OrderBy(p => p, StringComparer.Ordinal));
            }
        }
        catch
        {
            // Ignore
        }
        paths.Add("/etc/ssh/sshd_config");
        return paths;
    }

    public static string? LookupLinuxHomeFromPasswd(string username)
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(username) || !File.Exists("/etc/passwd"))
            return null;

        try
        {
            foreach (string line in File.ReadLines("/etc/passwd"))
            {
                string[] parts = line.Split(':');
                if (parts.Length >= 6 && parts[0].Equals(username, StringComparison.Ordinal))
                    return parts[5].Trim();
            }
        }
        catch
        {
            // Ignore
        }

        return null;
    }

    public static string DetectHardwareMachineId()
    {
        if (OperatingSystem.IsLinux())
        {
            string? dmiUuid = TryReadTextFile("/sys/class/dmi/id/product_uuid");
            if (IsValidHardwareUuid(dmiUuid))
                return dmiUuid!.Trim().ToUpperInvariant();
        }
        else if (OperatingSystem.IsWindows())
        {
            string? smbiosUuid = TryReadWindowsSmbiosUuid();
            if (IsValidHardwareUuid(smbiosUuid))
                return smbiosUuid!;
        }

        // Cross-OS fallback: deterministic hardware ID derived from primary physical MAC
        var net = GetNetworkSnapshot();
        string normMac = DualBootMatcher.NormalizeMac(net.MacAddress);
        if (!string.IsNullOrEmpty(normMac))
            return $"MAC-{normMac}";

        return Guid.NewGuid().ToString("D").ToUpperInvariant();
    }

    public sealed record NetworkSnapshot(
        string PrimaryIp,
        int PrefixLength,
        string BroadcastAddress,
        string MacAddress,
        string AdapterName,
        string AdapterDescription,
        List<string> AllLanIps,
        List<string> BroadcastAddresses);

    public static NetworkSnapshot GetNetworkSnapshot()
    {
        var candidates = new List<(int Priority, string Ip, int Prefix, string Broadcast, string Mac, string Name, string Desc)>();
        var allIps = new List<string>();
        var allBroadcasts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;

                string name = nic.Name ?? string.Empty;
                string desc = nic.Description ?? string.Empty;
                bool isVirtual = IsLikelyVirtualAdapter(name, desc);

                byte[] macBytes = nic.GetPhysicalAddress().GetAddressBytes();
                string formattedMac = macBytes.Length == 6
                    ? string.Join('-', macBytes.Select(b => b.ToString("X2")))
                    : string.Empty;
                if (DualBootMatcher.NormalizeMac(formattedMac).Length == 0)
                    formattedMac = string.Empty;

                IPInterfaceProperties props;
                try
                {
                    props = nic.GetIPProperties();
                }
                catch
                {
                    continue;
                }

                bool hasGateway = props.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.Any.Equals(g.Address));

                foreach (var uni in props.UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork)
                        continue;
                    if (IPAddress.IsLoopback(uni.Address))
                        continue;

                    string ipStr = uni.Address.ToString();
                    if (ipStr.StartsWith("169.254.", StringComparison.Ordinal))
                        continue;

                    int prefix = uni.PrefixLength is >= 1 and <= 32
                        ? uni.PrefixLength
                        : MaskToPrefixLength(uni.IPv4Mask);
                    string bcast = CalculateBroadcast(uni.Address, prefix);

                    if (!allIps.Contains(ipStr, StringComparer.OrdinalIgnoreCase))
                        allIps.Add(ipStr);
                    if (!string.IsNullOrEmpty(bcast))
                        allBroadcasts.Add(bcast);

                    int priority = 100;
                    if (!isVirtual) priority -= 50;
                    if (hasGateway) priority -= 25;
                    if (!string.IsNullOrEmpty(formattedMac)) priority -= 10;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet ||
                        name.StartsWith("en", StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith("eth", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("Ethernet", StringComparison.OrdinalIgnoreCase))
                    {
                        priority -= 10;
                    }
                    else if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                    {
                        priority -= 5;
                    }

                    candidates.Add((priority, ipStr, prefix, bcast, formattedMac, name, desc));
                }
            }
        }
        catch
        {
            // Ignore adapter enumeration failures
        }

        var primary = candidates
            .OrderBy(c => c.Priority)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

        if (allBroadcasts.Count == 0)
            allBroadcasts.Add(IPAddress.Broadcast.ToString());

        return new NetworkSnapshot(
            PrimaryIp: primary.Ip ?? "127.0.0.1",
            PrefixLength: primary.Prefix > 0 ? primary.Prefix : 24,
            BroadcastAddress: !string.IsNullOrEmpty(primary.Broadcast) ? primary.Broadcast : IPAddress.Broadcast.ToString(),
            MacAddress: primary.Mac ?? string.Empty,
            AdapterName: primary.Name ?? string.Empty,
            AdapterDescription: primary.Desc ?? string.Empty,
            AllLanIps: allIps,
            BroadcastAddresses: allBroadcasts.ToList());
    }

    public static string CalculateBroadcast(IPAddress ipv4, int prefixLength)
    {
        byte[] bytes = ipv4.GetAddressBytes();
        if (bytes.Length != 4 || prefixLength is < 0 or > 32)
            return IPAddress.Broadcast.ToString();

        uint ipUint = ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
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

    private static int MaskToPrefixLength(IPAddress? mask)
    {
        if (mask is null || mask.AddressFamily != AddressFamily.InterNetwork)
            return 24;

        byte[] bytes = mask.GetAddressBytes();
        int bits = 0;
        foreach (byte b in bytes)
        {
            bits += System.Numerics.BitOperations.PopCount(b);
        }
        return bits is >= 1 and <= 32 ? bits : 24;
    }

    private static bool IsLikelyVirtualAdapter(string name, string description)
    {
        string n = name.ToLowerInvariant();
        string d = description.ToLowerInvariant();

        if (n.StartsWith("docker") || n.StartsWith("br-") || n.StartsWith("veth") ||
            n.StartsWith("virbr") || n.StartsWith("tun") || n.StartsWith("tap") ||
            n.StartsWith("wg") || n.StartsWith("tailscale") || n.StartsWith("zt") ||
            n.StartsWith("vEthernet", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return d.Contains("hyper-v") ||
               d.Contains("virtual") ||
               d.Contains("vmware") ||
               d.Contains("vbox") ||
               d.Contains("wsl") ||
               d.Contains("loopback") ||
               d.Contains("tap-windows") ||
               d.Contains("tailscale") ||
               d.Contains("zerotier") ||
               d.Contains("wireguard");
    }

    private static bool TryEnsureWritableDirectory(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            string probe = Path.Combine(path, $".write-probe-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? TryReadTextFile(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsValidHardwareUuid(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string trimmed = raw.Trim();
        if (!Guid.TryParse(trimmed, out Guid g)) return false;
        if (g == Guid.Empty) return false;
        string hex = g.ToString("N").ToUpperInvariant();
        if (hex == "FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF") return false;
        if (hex == "03000200040005000006000700080009") return false; // Common unprogrammed motherboard placeholder
        return true;
    }

    private static string? TryReadWindowsSmbiosUuid()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            const uint rsmbSignature = 0x52534D42; // 'RSMB'
            uint size = NativeWindows.GetSystemFirmwareTable(rsmbSignature, 0, IntPtr.Zero, 0);
            if (size < 32 || size > 1_048_576)
                return null;

            byte[] buffer = new byte[size];
            GCHandle handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                uint read = NativeWindows.GetSystemFirmwareTable(rsmbSignature, 0, handle.AddrOfPinnedObject(), size);
                if (read < 32)
                    return null;
            }
            finally
            {
                handle.Free();
            }

            // RawSMBIOSData header is 8 bytes; structures start at offset 8
            int pos = 8;
            while (pos + 4 <= buffer.Length)
            {
                byte type = buffer[pos];
                byte len = buffer[pos + 1];
                if (len < 4 || pos + len > buffer.Length)
                    break;

                if (type == 1 && len >= 24) // Type 1 = System Information, UUID at offset 8..23
                {
                    ReadOnlySpan<byte> uuidBytes = buffer.AsSpan(pos + 8, 16);
                    var guid = new Guid(uuidBytes);
                    string formatted = guid.ToString("D").ToUpperInvariant();
                    if (IsValidHardwareUuid(formatted))
                        return formatted;
                }

                // Skip formatted section + double-null terminated string section
                int next = pos + len;
                while (next + 1 < buffer.Length && !(buffer[next] == 0 && buffer[next + 1] == 0))
                {
                    next++;
                }
                pos = next + 2;
            }
        }
        catch
        {
            // Ignore SMBIOS read failures
        }

        return null;
    }

    private static string? TryGetWindowsActiveConsoleUser()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            uint sessionId = NativeWindows.WTSGetActiveConsoleSessionId();
            if (sessionId == 0xFFFFFFFF)
                return null;

            if (NativeWindows.WTSQuerySessionInformationW(
                    IntPtr.Zero,
                    sessionId,
                    5 /* WTSUserName */,
                    out IntPtr pBuffer,
                    out uint bytesReturned) &&
                pBuffer != IntPtr.Zero)
            {
                try
                {
                    if (bytesReturned > 2)
                    {
                        string? name = Marshal.PtrToStringUni(pBuffer)?.Trim();
                        if (!string.IsNullOrWhiteSpace(name))
                            return name;
                    }
                }
                finally
                {
                    NativeWindows.WTSFreeMemory(pBuffer);
                }
            }
        }
        catch
        {
            // Ignore WTS lookup failure
        }

        return null;
    }

    private static class NativePosix
    {
        [DllImport("libc")]
        internal static extern uint geteuid();
    }

    private static class NativeWindows
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern uint GetSystemFirmwareTable(
            uint firmwareTableProviderSignature,
            uint firmwareTableID,
            IntPtr pFirmwareTableBuffer,
            uint bufferSize);

        [DllImport("kernel32.dll")]
        internal static extern uint WTSGetActiveConsoleSessionId();

        [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern bool WTSQuerySessionInformationW(
            IntPtr hServer,
            uint sessionId,
            int wtsInfoClass,
            out IntPtr ppBuffer,
            out uint pBytesReturned);

        [DllImport("wtsapi32.dll")]
        internal static extern void WTSFreeMemory(IntPtr pMemory);
    }
}
