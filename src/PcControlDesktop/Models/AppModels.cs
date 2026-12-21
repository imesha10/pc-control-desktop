using System.Text.Json.Serialization;

namespace PcControlDesktop.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AppThemeMode
{
    Auto,
    Dark,
    Midnight,
    Light
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RemoteOsKind
{
    Auto,
    Windows,
    Linux
}

public sealed class PcProfile
{
    public string DisplayName { get; set; } = "Desktop PC";
    public string SshHost { get; set; } = string.Empty;
    public string HostIp { get; set; } = string.Empty;
    public string SshUsername { get; set; } = string.Empty;
    public int SshPort { get; set; } = 22;
    public RemoteOsKind OsKind { get; set; } = RemoteOsKind.Auto;
    public string MacAddress { get; set; } = string.Empty;
    public string BroadcastAddress { get; set; } = string.Empty;
    public int WolPort { get; set; } = 9;
    public int WakeTimeoutSeconds { get; set; } = 60;
    public bool ConfirmShutdown { get; set; } = true;
    public string RemoteDesktopCommand { get; set; } = "mstsc.exe";
    public string RemoteDesktopArgs { get; set; } = "/v:{HostIp}";

    [JsonIgnore]
    public RemoteOsKind RuntimeDetectedOs { get; set; } = RemoteOsKind.Auto;

    [JsonIgnore]
    public RemoteOsKind EffectiveOsKind => OsKind != RemoteOsKind.Auto ? OsKind : RuntimeDetectedOs;

    [JsonIgnore]
    public bool IsLinux => EffectiveOsKind == RemoteOsKind.Linux;

    [JsonIgnore]
    public string EffectiveSshTarget
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(SshHost))
                return SshHost.Trim();
            if (!string.IsNullOrWhiteSpace(SshUsername) && !string.IsNullOrWhiteSpace(HostIp))
                return $"{SshUsername.Trim()}@{HostIp.Trim()}";
            return HostIp.Trim();
        }
    }

    [JsonIgnore]
    public bool IsNetworkConfigured => !string.IsNullOrWhiteSpace(HostIp);

    [JsonIgnore]
    public bool IsWakeConfigured => !string.IsNullOrWhiteSpace(MacAddress)
        && !MacAddress.Replace("-", "").Replace(":", "").Equals("000000000000", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsSshConfigured => !string.IsNullOrWhiteSpace(EffectiveSshTarget);
}

public sealed class ManagedWindowsService
{
    public string ServiceName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Scope { get; set; } = string.Empty; // ""/"system" or "user" (systemd --user)
    public bool PinnedToHome { get; set; } = true;

    [JsonIgnore]
    public string EffectiveLabel =>
        string.IsNullOrWhiteSpace(DisplayName) ? ServiceName : DisplayName;
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ScriptOptionKind
{
    Choice,
    Bool,
    Text
}

public sealed class ScriptOptionChoice
{
    public string Value { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;

    [JsonIgnore]
    public string EffectiveLabel => string.IsNullOrWhiteSpace(Label) ? Value : Label;
}

public sealed class ScriptOptionDefinition
{
    public string Name { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public ScriptOptionKind Kind { get; set; } = ScriptOptionKind.Choice;
    public string DefaultValue { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public bool AllowCustom { get; set; }
    public string ArgTemplate { get; set; } = string.Empty;
    public List<ScriptOptionChoice> Choices { get; set; } = [];

    [JsonIgnore]
    public string EffectiveLabel => string.IsNullOrWhiteSpace(Label) ? Name : Label;

    public string FormatValueLabel(string? value)
    {
        string raw = (value ?? string.Empty).Trim();
        if (Kind == ScriptOptionKind.Bool)
            return IsTruthy(raw) ? "On" : "Off";

        var match = Choices.FirstOrDefault(c => c.Value.Equals(raw, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
            return match.EffectiveLabel;

        return string.IsNullOrWhiteSpace(raw) ? "(unset)" : raw;
    }

    public static bool IsTruthy(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        return raw.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on";
    }
}

public sealed class ManagedScriptService
{
    public string Id { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string WorkingDirectory { get; set; } = "~";
    public string StartCommand { get; set; } = string.Empty;
    public string ScriptGlob { get; set; } = string.Empty;
    public string SelectedScript { get; set; } = string.Empty;
    public string ProcessName { get; set; } = string.Empty;
    public string ProcessCommandMatch { get; set; } = string.Empty;
    public string StopCommand { get; set; } = string.Empty;
    public string LocalHealthUrl { get; set; } = string.Empty;
    public string LocalPropsUrl { get; set; } = string.Empty;
    public bool PinnedToHome { get; set; } = true;
    public Dictionary<string, string> OptionValues { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<ScriptOptionDefinition> DetectedOptions { get; set; } = [];
}

public sealed class PortForwardRule
{
    public string Id { get; set; } = $"fwd-{Guid.NewGuid():N}"[..12];
    public string Name { get; set; } = "Port Forward";
    public int LocalPort { get; set; } = 18080;
    public int RemotePort { get; set; } = 18080;
    public bool UseHttps { get; set; } = false;
    public bool Enabled { get; set; } = true;

    [JsonIgnore]
    public bool IsRedirected => LocalPort != RemotePort;

    [JsonIgnore]
    public string RouteLabel => LocalPort == RemotePort
        ? $"127.0.0.1:{LocalPort} → :{RemotePort}"
        : $"127.0.0.1:{LocalPort} ⇢ remote:{RemotePort}";

    public string EffectiveScheme(bool runtimeDetectedHttps = false)
        => (UseHttps || runtimeDetectedHttps) ? "https" : "http";

    public string BuildLocalUrl(bool runtimeDetectedHttps = false)
        => $"{EffectiveScheme(runtimeDetectedHttps)}://127.0.0.1:{LocalPort}";
}

public sealed record PortForwardGroup(string GroupName, IReadOnlyList<PortForwardRule> Rules)
{
    public bool IsMultiPort => Rules.Count > 1;
}

public sealed class BridgeSettings
{
    public string SshHost { get; set; } = string.Empty;
    public List<PortForwardRule> Forwards { get; set; } = [];
    public bool AutoReconnect { get; set; } = true;
    public bool AutoConnectOnLaunch { get; set; } = false;
    public bool HasShownTrayHint { get; set; } = false;

    // Legacy single-port fields kept for seamless automatic migration from v1.0 / LoopBridge
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int LocalPort { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int RemotePort { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool? SyncPorts { get; set; }

    public void EnsureMigrated()
    {
        Forwards ??= [];
        if (Forwards.Count == 0)
        {
            int lp = LocalPort is >= 1024 and <= 65535 ? LocalPort : 18080;
            int rp = RemotePort is >= 1 and <= 65535 ? RemotePort : lp;
            Forwards.Add(new PortForwardRule
            {
                Id = "fwd-default",
                Name = lp == 18080 ? "Local LLM API" : $"Port {rp}",
                LocalPort = lp,
                RemotePort = rp,
                Enabled = true
            });
        }

        foreach (var f in Forwards)
        {
            if (string.IsNullOrWhiteSpace(f.Id))
                f.Id = $"fwd-{Guid.NewGuid():N}"[..12];
            if (string.IsNullOrWhiteSpace(f.Name))
                f.Name = $"Port {f.RemotePort}";
            if (f.LocalPort is < 1024 or > 65535) f.LocalPort = 18080;
            if (f.RemotePort is < 1 or > 65535) f.RemotePort = f.LocalPort;
        }

        // Clear legacy single-port fields after migrating into Forwards
        LocalPort = 0;
        RemotePort = 0;
        SyncPorts = null;
    }

    /// <summary>
    /// Groups port forwards sharing the same trimmed app name (case-insensitive) while
    /// preserving the first-seen order of apps and relative order of ports within each group.
    /// </summary>
    public static List<PortForwardGroup> GroupForwardsByAppName(IReadOnlyList<PortForwardRule> forwards)
    {
        var groups = new List<PortForwardGroup>();
        var indexByKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var rule in forwards)
        {
            string displayName = string.IsNullOrWhiteSpace(rule.Name)
                ? $"Port {rule.RemotePort}"
                : rule.Name.Trim();

            if (indexByKey.TryGetValue(displayName, out int idx))
            {
                ((List<PortForwardRule>)groups[idx].Rules).Add(rule);
            }
            else
            {
                indexByKey[displayName] = groups.Count;
                groups.Add(new PortForwardGroup(displayName, new List<PortForwardRule> { rule }));
            }
        }

        return groups;
    }
}

public enum DisplayModePreset
{
    Unknown,
    DeskMonitor,
    MoonlightVdd,
    HeadlessServer,
    Hybrid
}

public sealed class DisplaySettings
{
    public bool ManageSunshine { get; set; } = true;
    public bool SyncSunshineOutput { get; set; } = true;
    public bool SuspendShellInServerMode { get; set; } = true;
    public bool TrimOverlaysInServerMode { get; set; } = true;
    public bool RecycleDwmInServerMode { get; set; } = true;
    public string PreferredVddInstanceId { get; set; } = string.Empty;
}

public sealed class KeepAwakeSettings
{
    public bool AutoKeepAwakeOnWake { get; set; } = true;
    public bool AutoKeepAwakeWithBridge { get; set; } = true;
    public bool UnloadVramBeforeLinuxSleep { get; set; } = true;
}

public enum KeepAwakeState
{
    Off,
    Connecting,
    Active,
    Error
}

public sealed class RemoteSleepPolicy
{
    public string ActiveSchemeName { get; set; } = string.Empty;
    public int UnattendedSleepSeconds { get; set; } = -1;
    public int NormalSleepSeconds { get; set; } = -1;
    public List<string> ActiveSystemRequests { get; set; } = [];
    public bool IsLinux { get; set; }
    public bool WakeOnLanEnabled { get; set; }
    public bool SleepMasked { get; set; }
    public string DualBootTargetEntry { get; set; } = string.Empty;
    public DateTime CapturedAt { get; set; } = DateTime.Now;

    [JsonIgnore]
    public bool IsAggressiveDefault => !IsLinux && UnattendedSleepSeconds is > 0 and <= 180;
}

public sealed class RemoteDisplayOutput
{
    public string GdiName { get; set; } = string.Empty;
    public string FriendlyName { get; set; } = string.Empty;
    public string MonitorDevicePath { get; set; } = string.Empty;
    public string AdapterName { get; set; } = string.Empty;
    public bool IsVirtual { get; set; }
    public bool Active { get; set; }
    public bool Primary { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int RefreshHz { get; set; }

    [JsonIgnore]
    public string DisplayTitle => !string.IsNullOrWhiteSpace(FriendlyName)
        ? FriendlyName
        : (IsVirtual ? "Virtual Display" : "Monitor");

    [JsonIgnore]
    public string ResolutionSummary => Width > 0 && Height > 0
        ? (RefreshHz > 0 ? $"{Width}×{Height} @ {RefreshHz} Hz" : $"{Width}×{Height}")
        : "Active";
}

public sealed class RemoteGpuVramProcess
{
    public int Pid { get; set; }
    public string Name { get; set; } = string.Empty;
    public double DedicatedMb { get; set; }
}

public sealed class RemoteDisplaySnapshot
{
    public string GpuName { get; set; } = string.Empty;
    public string GpuPowerState { get; set; } = string.Empty; // "D0", "D3", etc.
    public double TotalVramMb { get; set; }
    public double UsedDedicatedVramMb { get; set; }
    public double UsedSharedVramMb { get; set; }
    public int? ConsoleDisplayState { get; set; } // 0 = Off, 1 = On, 2 = Dimmed
    public bool IsLinux { get; set; }
    public string DisplayManagerName { get; set; } = string.Empty;
    public bool DisplayManagerRunning { get; set; }
    public string SystemdDefaultTarget { get; set; } = string.Empty;
    public bool VddDetected { get; set; }
    public string VddFriendlyName { get; set; } = string.Empty;
    public string VddInstanceId { get; set; } = string.Empty;
    public bool VddEnabled { get; set; }
    public bool PhysicalMonitorConnected { get; set; }
    public string PhysicalMonitorName { get; set; } = string.Empty;
    public bool ExplorerRunning { get; set; }
    public bool SunshineInstalled { get; set; }
    public bool SunshineRunning { get; set; }
    public string SunshineOutputName { get; set; } = string.Empty;
    public bool InteractiveSessionActive { get; set; }
    public List<RemoteDisplayOutput> ActiveDisplays { get; set; } = [];
    public List<RemoteGpuVramProcess> TopVramProcesses { get; set; } = [];
    public DateTime CapturedAt { get; set; } = DateTime.Now;
}

public sealed class HostWorkspace
{
    public string Id { get; set; } = $"host-{Guid.NewGuid():N}"[..13];
    public PcProfile Profile { get; set; } = new();
    public List<ManagedWindowsService> WindowsServices { get; set; } = [];
    public List<ManagedScriptService> ScriptServices { get; set; } = [];
    public BridgeSettings Bridge { get; set; } = new();
    public DisplaySettings Display { get; set; } = new();
    public KeepAwakeSettings KeepAwake { get; set; } = new();
}

public sealed class AppConfig
{
    public string ActiveHostId { get; set; } = string.Empty;
    public List<HostWorkspace> Hosts { get; set; } = [];

    public PcProfile Profile { get; set; } = new();
    public AppThemeMode ThemeMode { get; set; } = AppThemeMode.Auto;
    public bool StartWithWindows { get; set; } = false;
    public List<ManagedWindowsService> WindowsServices { get; set; } = DefaultWindowsServices();
    public List<ManagedScriptService> ScriptServices { get; set; } = [];
    public BridgeSettings Bridge { get; set; } = new();
    public DisplaySettings Display { get; set; } = new();
    public KeepAwakeSettings KeepAwake { get; set; } = new();

    public static List<ManagedWindowsService> DefaultWindowsServices() =>
    [
        new ManagedWindowsService
        {
            ServiceName = "SunshineService",
            DisplayName = "Sunshine",
            PinnedToHome = true
        }
    ];

    public void EnsureHostsMigrated()
    {
        Hosts ??= [];
        Profile ??= new PcProfile();
        WindowsServices ??= [];
        ScriptServices ??= [];
        Bridge ??= new BridgeSettings();
        Display ??= new DisplaySettings();
        KeepAwake ??= new KeepAwakeSettings();

        if (Hosts.Count == 0)
        {
            string id = string.IsNullOrWhiteSpace(ActiveHostId) ? "host-default" : ActiveHostId.Trim();
            ActiveHostId = id;
            Hosts.Add(new HostWorkspace
            {
                Id = id,
                Profile = Profile,
                WindowsServices = WindowsServices,
                ScriptServices = ScriptServices,
                Bridge = Bridge,
                Display = Display,
                KeepAwake = KeepAwake
            });
            return;
        }

        foreach (var h in Hosts)
        {
            if (string.IsNullOrWhiteSpace(h.Id))
                h.Id = $"host-{Guid.NewGuid():N}"[..13];
            h.Profile ??= new PcProfile();
            h.WindowsServices ??= [];
            h.ScriptServices ??= [];
            h.Bridge ??= new BridgeSettings();
            h.Display ??= new DisplaySettings();
            h.KeepAwake ??= new KeepAwakeSettings();
        }

        var active = Hosts.FirstOrDefault(h => h.Id.Equals(ActiveHostId, StringComparison.OrdinalIgnoreCase))
            ?? Hosts[0];
        ActiveHostId = active.Id;
        LoadWorkspaceIntoTopLevel(active);
    }

    public void SyncActiveHostToCollection()
    {
        EnsureHostsMigrated();
        var active = Hosts.FirstOrDefault(h => h.Id.Equals(ActiveHostId, StringComparison.OrdinalIgnoreCase));
        if (active is null)
        {
            active = new HostWorkspace { Id = string.IsNullOrWhiteSpace(ActiveHostId) ? "host-default" : ActiveHostId };
            Hosts.Add(active);
            ActiveHostId = active.Id;
        }

        active.Profile = Profile;
        active.WindowsServices = WindowsServices;
        active.ScriptServices = ScriptServices;
        active.Bridge = Bridge;
        active.Display = Display;
        active.KeepAwake = KeepAwake;
    }

    public bool SwitchToHost(string hostId)
    {
        SyncActiveHostToCollection();
        var target = Hosts.FirstOrDefault(h => h.Id.Equals(hostId, StringComparison.OrdinalIgnoreCase));
        if (target is null) return false;

        ActiveHostId = target.Id;
        LoadWorkspaceIntoTopLevel(target);
        return true;
    }

    /// <summary>
    /// Switches to an existing workspace matching the SSH alias, or creates a new workspace
    /// (automatically inheriting WoL MAC/Broadcast/Port from any existing host on the same IP
    /// for seamless dual-boot support).
    /// </summary>
    public HostWorkspace AddOrSwitchSshHost(Services.SshConfigService.SshHostEntry entry, RemoteOsKind osHint = RemoteOsKind.Auto)
    {
        SyncActiveHostToCollection();

        var existing = Hosts.FirstOrDefault(h =>
            !string.IsNullOrWhiteSpace(h.Profile.SshHost) &&
            h.Profile.SshHost.Equals(entry.Alias, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            if (osHint != RemoteOsKind.Auto && existing.Profile.OsKind == RemoteOsKind.Auto)
                existing.Profile.OsKind = osHint;
            ActiveHostId = existing.Id;
            LoadWorkspaceIntoTopLevel(existing);
            return existing;
        }

        var profile = new PcProfile
        {
            DisplayName = entry.Alias,
            SshHost = entry.Alias,
            HostIp = entry.HostName ?? string.Empty,
            SshUsername = entry.User ?? string.Empty,
            SshPort = entry.Port is > 0 and <= 65535 ? entry.Port.Value : 22,
            OsKind = osHint
        };

        // Inherit Wake-on-LAN details from a sibling dual-boot host sharing the exact same IP
        if (!string.IsNullOrWhiteSpace(profile.HostIp))
        {
            var sibling = Hosts.FirstOrDefault(h =>
                h.Profile.HostIp.Equals(profile.HostIp, StringComparison.OrdinalIgnoreCase) &&
                h.Profile.IsWakeConfigured);
            if (sibling is not null)
            {
                profile.MacAddress = sibling.Profile.MacAddress;
                profile.BroadcastAddress = sibling.Profile.BroadcastAddress;
                profile.WolPort = sibling.Profile.WolPort;
                profile.WakeTimeoutSeconds = sibling.Profile.WakeTimeoutSeconds;
                profile.ConfirmShutdown = sibling.Profile.ConfirmShutdown;
            }
        }

        var created = new HostWorkspace
        {
            Id = $"host-{Guid.NewGuid():N}"[..13],
            Profile = profile,
            WindowsServices = [],
            ScriptServices = [],
            Bridge = new BridgeSettings
            {
                SshHost = entry.Alias,
                Forwards = [],
                AutoReconnect = true,
                AutoConnectOnLaunch = false
            },
            Display = new DisplaySettings(),
            KeepAwake = new KeepAwakeSettings()
        };

        Hosts.Add(created);
        ActiveHostId = created.Id;
        LoadWorkspaceIntoTopLevel(created);
        return created;
    }

    public HostWorkspace CreateBlankHost(string displayName = "New Host", RemoteOsKind osKind = RemoteOsKind.Auto)
    {
        SyncActiveHostToCollection();
        var created = new HostWorkspace
        {
            Id = $"host-{Guid.NewGuid():N}"[..13],
            Profile = new PcProfile
            {
                DisplayName = displayName,
                OsKind = osKind
            },
            WindowsServices = [],
            ScriptServices = [],
            Bridge = new BridgeSettings
            {
                Forwards = [],
                AutoReconnect = true,
                AutoConnectOnLaunch = false
            },
            Display = new DisplaySettings(),
            KeepAwake = new KeepAwakeSettings()
        };
        Hosts.Add(created);
        ActiveHostId = created.Id;
        LoadWorkspaceIntoTopLevel(created);
        return created;
    }

    public bool RemoveHost(string hostId)
    {
        SyncActiveHostToCollection();
        if (Hosts.Count <= 1) return false;
        int removed = Hosts.RemoveAll(h => h.Id.Equals(hostId, StringComparison.OrdinalIgnoreCase));
        if (removed == 0) return false;
        if (!Hosts.Any(h => h.Id.Equals(ActiveHostId, StringComparison.OrdinalIgnoreCase)))
        {
            ActiveHostId = Hosts[0].Id;
            LoadWorkspaceIntoTopLevel(Hosts[0]);
        }
        return true;
    }

    private void LoadWorkspaceIntoTopLevel(HostWorkspace ws)
    {
        Profile = ws.Profile;
        WindowsServices = ws.WindowsServices;
        ScriptServices = ws.ScriptServices;
        Bridge = ws.Bridge;
        Display = ws.Display;
        KeepAwake = ws.KeepAwake;
    }
}

public enum PcState
{
    NotConfigured,
    Checking,
    Online,
    Booting,
    Offline
}

public sealed record ProbeResult(
    PcState State,
    long? LatencyMs = null,
    RemoteOsKind BannerOs = RemoteOsKind.Auto,
    string SshBanner = "");

public sealed record CommandResult(bool Success, string Message, string Detail = "");

public sealed class RemoteNetworkInfo
{
    public string MacAddress { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public int PrefixLength { get; set; } = 24;
    public string BroadcastAddress { get; set; } = string.Empty;
    public string AdapterName { get; set; } = string.Empty;
    public string AdapterDescription { get; set; } = string.Empty;
    public string ComputerName { get; set; } = string.Empty;
}

public sealed class RemoteServiceStatus
{
    public string RequestedName { get; set; } = string.Empty;
    public string ActualName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Status { get; set; } = "Unknown";
    public string StartType { get; set; } = "Unknown";
    public string Scope { get; set; } = "system"; // "system" or "user" (systemd --user)
    public bool Exists { get; set; }

    [JsonIgnore]
    public bool IsRunning => Status.Equals("Running", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsDisabled => StartType.Equals("Disabled", StringComparison.OrdinalIgnoreCase);
}

public sealed class RemoteScriptServiceStatus
{
    public string Id { get; set; } = string.Empty;
    public bool Running { get; set; }
    public List<int> Pids { get; set; } = [];
    public int ListeningPort { get; set; }
    public bool? HealthOk { get; set; }
    public string LoadedModel { get; set; } = string.Empty;
    public int ContextLength { get; set; }
    public string Detail { get; set; } = string.Empty;
    public List<string> DiscoveredScripts { get; set; } = [];
    public bool ScriptMetadataScanned { get; set; }
    public string ScriptMetadataHeader { get; set; } = string.Empty;
    public Dictionary<string, string> AppliedOptionValues { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonIgnore]
    public List<ScriptOptionDefinition> ParsedOptions { get; set; } = [];
}

public sealed class DiscoveredRemotePort
{
    public int Port { get; set; }
    public string BindAddress { get; set; } = "127.0.0.1";
    public bool LoopbackOnly { get; set; }
    public int Pid { get; set; }
    public string ProcessName { get; set; } = string.Empty;
    public string SuggestedName { get; set; } = string.Empty;
    public string Protocol { get; set; } = "TCP"; // "LLM API", "HTTPS", "HTTP", "TCP"
    public bool UseHttps { get; set; }
    public string Detail { get; set; } = string.Empty;
    public string LoadedModel { get; set; } = string.Empty;
    public string ExecutablePath { get; set; } = string.Empty;
}

public sealed class RemoteFsEntry
{
    public string Name { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public bool IsDirectory { get; set; }
    public string Extension { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string Modified { get; set; } = string.Empty;
}

public sealed class RemoteDirectoryListing
{
    public string CurrentPath { get; set; } = string.Empty;
    public string DisplayPath { get; set; } = string.Empty;
    public string ParentPath { get; set; } = string.Empty;
    public string UserHome { get; set; } = string.Empty;
    public List<string> Drives { get; set; } = [];
    public List<RemoteFsEntry> Entries { get; set; } = [];
}

public sealed class ScriptAutoDetectResult
{
    public string DisplayName { get; set; } = string.Empty;
    public string WorkingDirectory { get; set; } = "~";
    public string StartCommand { get; set; } = string.Empty;
    public string ProcessName { get; set; } = string.Empty;
    public string ProcessCommandMatch { get; set; } = string.Empty;
    public string ScriptGlob { get; set; } = string.Empty;
    public string SelectedScript { get; set; } = string.Empty;
    public int MatchingScriptCount { get; set; }
    public string LocalHealthUrl { get; set; } = string.Empty;
    public string LocalPropsUrl { get; set; } = string.Empty;
    public int DetectedPort { get; set; }
    public string Summary { get; set; } = string.Empty;
    public string ScriptMetadataHeader { get; set; } = string.Empty;

    [JsonIgnore]
    public List<ScriptOptionDefinition> DetectedOptions { get; set; } = [];
}

public sealed class DiscoveredRunningApp
{
    public int Pid { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public string ProcessName { get; set; } = string.Empty;
    public string ProcessCommandMatch { get; set; } = string.Empty;
    public string WorkingDirectory { get; set; } = "~";
    public string StartCommand { get; set; } = string.Empty;
    public string ExecutablePath { get; set; } = string.Empty;
    public int Port { get; set; }
    public string LocalHealthUrl { get; set; } = string.Empty;
    public string LocalPropsUrl { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;
}

public sealed record RemoteAuthorizedKeyEntry(
    string KeyType,
    string KeyBase64,
    string Comment,
    string FingerprintSha256,
    string RawLine,
    string SourceFile);

public sealed record RemoteSshdInfo(
    bool IsAdmin,
    string AuthorizedKeysPath,
    string PasswordAuthSetting,
    List<RemoteAuthorizedKeyEntry> Keys);

public enum BridgeState
{
    Disconnected,
    Connecting,
    Reconnecting,
    TunnelOnly,
    Ready,
    Error
}

public sealed record EndpointStatus
{
    public bool IsReachable { get; init; }
    public bool IsHealthy { get; init; }
    public string StatusMessage { get; init; } = string.Empty;
    public string? ModelName { get; init; }
    public int ContextLength { get; init; }
    public int BusySlots { get; init; }
    public int TotalSlots { get; init; }
    public int TotalRequests { get; init; }
    public long LatencyMs { get; init; }
    public bool HasVision { get; init; }
    public bool HasAudio { get; init; }
    public bool UseHttps { get; init; }
    public bool RequiresAuth { get; init; }
    public string? ServiceName { get; init; }
    public DateTime CheckedAt { get; init; } = DateTime.Now;
}

public sealed record TunnelRuntimeState(
    string RuleId,
    string Host,
    int LocalPort,
    int RemotePort,
    BridgeState State,
    string Detail,
    DateTime? ConnectedSince,
    EndpointStatus? EndpointStatus,
    string? LastError)
{
    public bool IsActive => State is BridgeState.TunnelOnly or BridgeState.Ready;
    public bool IsBusy => State is BridgeState.Connecting or BridgeState.Reconnecting;
}

public enum LogLevel
{
    Info,
    Success,
    Warning,
    Error
}

public sealed record LogEntry(DateTime Timestamp, LogLevel Level, string Category, string Message);

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ConsoleSourceKind
{
    Unavailable,
    CapturedLog,
    RedirectedLog,
    LiveConsole,
    AppLogFile,
    ServiceEventLog
}

public sealed record ConsoleTargetRequest(
    string Key,
    string DisplayName,
    ManagedScriptService? ScriptService = null,
    string? WindowsServiceName = null,
    int? TargetPid = null,
    string ProcessName = "",
    string ProcessCommandMatch = "",
    string WorkingDirectory = "");

public sealed class RemoteConsoleSource
{
    public string SourceKind { get; set; } = "Unavailable";
    public bool IsRunning { get; set; }
    public int TargetPid { get; set; }
    public int TargetSessionId { get; set; }
    public int CurrentSessionId { get; set; }
    public bool InteractiveSessionActive { get; set; }
    public string LogFilePath { get; set; } = string.Empty;
    public string FallbackLogPath { get; set; } = string.Empty;
    public string ServiceName { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;

    [JsonIgnore]
    public ConsoleSourceKind Kind => Enum.TryParse<ConsoleSourceKind>(SourceKind, ignoreCase: true, out var parsed)
        ? parsed
        : ConsoleSourceKind.Unavailable;
}
