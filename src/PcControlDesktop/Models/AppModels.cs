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

public sealed class PcProfile
{
    public string DisplayName { get; set; } = "Desktop PC";
    public string SshHost { get; set; } = string.Empty;
    public string HostIp { get; set; } = string.Empty;
    public string SshUsername { get; set; } = string.Empty;
    public int SshPort { get; set; } = 22;
    public string MacAddress { get; set; } = string.Empty;
    public string BroadcastAddress { get; set; } = string.Empty;
    public int WolPort { get; set; } = 9;
    public int WakeTimeoutSeconds { get; set; } = 60;
    public bool ConfirmShutdown { get; set; } = true;
    public string RemoteDesktopCommand { get; set; } = "mstsc.exe";
    public string RemoteDesktopArgs { get; set; } = "/v:{HostIp}";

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
    public bool PinnedToHome { get; set; } = true;

    [JsonIgnore]
    public string EffectiveLabel =>
        string.IsNullOrWhiteSpace(DisplayName) ? ServiceName : DisplayName;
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
}

public sealed class BridgeSettings
{
    public string SshHost { get; set; } = string.Empty;
    public int LocalPort { get; set; } = 18080;
    public int RemotePort { get; set; } = 18080;
    public bool SyncPorts { get; set; } = true;
    public bool AutoReconnect { get; set; } = true;
    public bool AutoConnectOnLaunch { get; set; } = false;
    public bool HasShownTrayHint { get; set; } = false;
}

public sealed class AppConfig
{
    public PcProfile Profile { get; set; } = new();
    public AppThemeMode ThemeMode { get; set; } = AppThemeMode.Auto;
    public bool StartWithWindows { get; set; } = false;
    public List<ManagedWindowsService> WindowsServices { get; set; } = DefaultWindowsServices();
    public List<ManagedScriptService> ScriptServices { get; set; } = [];
    public BridgeSettings Bridge { get; set; } = new();

    public static List<ManagedWindowsService> DefaultWindowsServices() =>
    [
        new ManagedWindowsService
        {
            ServiceName = "SunshineService",
            DisplayName = "Sunshine",
            PinnedToHome = true
        }
    ];
}

public enum PcState
{
    NotConfigured,
    Checking,
    Online,
    Booting,
    Offline
}

public sealed record ProbeResult(PcState State, long? LatencyMs = null);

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
    public bool? HealthOk { get; set; }
    public string LoadedModel { get; set; } = string.Empty;
    public int ContextLength { get; set; }
    public string Detail { get; set; } = string.Empty;
    public List<string> DiscoveredScripts { get; set; } = [];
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
    public string? ServiceName { get; init; }
    public DateTime CheckedAt { get; init; } = DateTime.Now;
}

public enum LogLevel
{
    Info,
    Success,
    Warning,
    Error
}

public sealed record LogEntry(DateTime Timestamp, LogLevel Level, string Category, string Message);
