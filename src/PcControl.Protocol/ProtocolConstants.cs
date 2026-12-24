using System.Text.Json;
using System.Text.Json.Serialization;

namespace PcControl.Protocol;

/// <summary>
/// Shared wire-protocol constants for PC Control Desktop and PC Control Agent.
/// </summary>
public static class ProtocolConstants
{
    public const string ProtocolVersion = "2.0";
    public const int DefaultAgentPort = 47820;
    public const int DiscoveryUdpPort = 47821;
    public const string DiscoveryMagic = "PCCONTROL_V2";

    public const string AuthorizationScheme = "Bearer";
    public const int DefaultKeepAwakeLeaseSeconds = 95;
    public const int DefaultPairingWindowSeconds = 300;
    public const int MaxPairingAttempts = 5;
    public const int DiscoveryBeaconIntervalSeconds = 5;

    public const string OsWindows = "Windows";
    public const string OsLinux = "Linux";
    public const string OsOther = "Other";
}

/// <summary>
/// Shared HTTP and WebSocket route constants exposed by <c>PcControlAgent</c>.
/// </summary>
public static class AgentRoutes
{
    public const string Health = "/api/health";
    public const string Info = "/api/info";

    public const string PairStatus = "/api/pair/status";
    public const string PairComplete = "/api/pair/complete";
    public const string LocalPairTrigger = "/api/local/pair-trigger";

    public const string PowerSleep = "/api/power/sleep";
    public const string PowerRestart = "/api/power/restart";
    public const string PowerShutdown = "/api/power/shutdown";
    public const string PowerSleepPolicy = "/api/power/sleep-policy";
    public const string PowerUnattendedSleep = "/api/power/unattended-sleep";

    public const string KeepAwakeLease = "/api/keepawake/lease";
    public const string KeepAwakeRelease = "/api/keepawake/release";

    public const string BootState = "/api/boot/state";
    public const string BootSwitch = "/api/boot/switch";

    public const string DisplaySnapshot = "/api/display/snapshot";
    public const string DisplayMode = "/api/display/mode";

    public const string ServicesStatus = "/api/services/status";
    public const string ServicesList = "/api/services/list";
    public const string ServicesAction = "/api/services/action";
    public const string ServicesStartType = "/api/services/start-type";

    public const string ScriptsStatus = "/api/scripts/status";
    public const string ScriptsStart = "/api/scripts/start";
    public const string ScriptsStop = "/api/scripts/stop";
    public const string ScriptsBrowse = "/api/scripts/browse";
    public const string ScriptsAnalyze = "/api/scripts/analyze";
    public const string ScriptsRunningApps = "/api/scripts/running-apps";

    public const string PortsScan = "/api/ports/scan";
    public const string ConsoleResolve = "/api/console/resolve";

    public const string SshInfo = "/api/ssh/info";
    public const string SshAutoSetup = "/api/ssh/auto-setup";
    public const string SshRevokeKey = "/api/ssh/revoke-key";

    public const string WsVram = "/ws/vram";
    public const string WsConsole = "/ws/console";
    public const string WsTunnel = "/ws/tunnel";
}

/// <summary>
/// Canonical JSON serialization settings shared across Agent and Desktop Client.
/// </summary>
public static class ProtocolJson
{
    public static JsonSerializerOptions Default { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        WriteIndented = false
    };

    public static JsonSerializerOptions Indented { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        WriteIndented = true
    };
}
