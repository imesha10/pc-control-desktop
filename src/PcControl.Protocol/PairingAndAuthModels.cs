namespace PcControl.Protocol;

/// <summary>
/// Lightweight liveness payload returned by <see cref="AgentRoutes.Health"/>.
/// </summary>
public sealed class HealthResponse
{
    public bool Ok { get; set; } = true;
    public string ProtocolVersion { get; set; } = ProtocolConstants.ProtocolVersion;
    public string MachineId { get; set; } = string.Empty;
    public string OsId { get; set; } = string.Empty;
    public string OsKind { get; set; } = string.Empty;
    public string Hostname { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string TlsThumbprint { get; set; } = string.Empty;
    public bool PairingActive { get; set; }
    public long UptimeSeconds { get; set; }
}

/// <summary>
/// Pairing window status returned by <see cref="AgentRoutes.PairStatus"/>.
/// </summary>
public sealed class PairingStatusResponse
{
    public bool PairingActive { get; set; }
    public DateTimeOffset? ExpiresAtUtc { get; set; }
    public int RemainingSeconds { get; set; }
    public int PairedClientCount { get; set; }
    public bool LockedOut { get; set; }
    public string MachineId { get; set; } = string.Empty;
    public string OsId { get; set; } = string.Empty;
    public string OsKind { get; set; } = string.Empty;
    public string Hostname { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string TlsThumbprint { get; set; } = string.Empty;
    public string ProtocolVersion { get; set; } = ProtocolConstants.ProtocolVersion;
}

/// <summary>
/// Client pairing request submitted to <see cref="AgentRoutes.PairComplete"/>.
/// </summary>
public sealed class PairingCompleteRequest
{
    public string Code { get; set; } = string.Empty;
    public string ClientName { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
}

/// <summary>
/// Agent pairing completion response returned by <see cref="AgentRoutes.PairComplete"/>.
/// </summary>
public sealed class PairingCompleteResponse
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string AuthToken { get; set; } = string.Empty;
    public AgentInfoResponse? AgentInfo { get; set; }
}

/// <summary>
/// Authenticated host identity, networking, capabilities, SSH metadata, and live UEFI boot state
/// returned by <see cref="AgentRoutes.Info"/>.
/// </summary>
public sealed class AgentInfoResponse
{
    public string ProtocolVersion { get; set; } = ProtocolConstants.ProtocolVersion;
    public string AgentVersion { get; set; } = "2.0.0";
    public string MachineId { get; set; } = string.Empty;
    public string OsId { get; set; } = string.Empty;
    public string OsKind { get; set; } = string.Empty; // "Windows" or "Linux"
    public string OsVersion { get; set; } = string.Empty;
    public string Hostname { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public int AgentPort { get; set; } = ProtocolConstants.DefaultAgentPort;
    public string TlsThumbprint { get; set; } = string.Empty;
    public string MacAddress { get; set; } = string.Empty;
    public string PrimaryIp { get; set; } = string.Empty;
    public int PrefixLength { get; set; } = 24;
    public string BroadcastAddress { get; set; } = string.Empty;
    public string AdapterName { get; set; } = string.Empty;
    public string AdapterDescription { get; set; } = string.Empty;
    public List<string> IpAddresses { get; set; } = [];
    public List<string> Capabilities { get; set; } = [];
    public BootStateInfo? BootState { get; set; }
    public string SshUser { get; set; } = string.Empty;
    public int SshPort { get; set; } = 22;
    public string HostKeyAlias { get; set; } = string.Empty;
    public bool InteractiveSessionActive { get; set; }
    public long UptimeSeconds { get; set; }
    public int PairedClientCount { get; set; }
}

/// <summary>
/// One-click SSH key deployment request submitted to <see cref="AgentRoutes.SshAutoSetup"/>.
/// </summary>
public sealed class SshAutoSetupRequest
{
    public string ClientPublicKey { get; set; } = string.Empty;
    public string KeyComment { get; set; } = string.Empty;
    public string PreferredAlias { get; set; } = string.Empty;
}

/// <summary>
/// One-click SSH key deployment response returned by <see cref="AgentRoutes.SshAutoSetup"/>.
/// </summary>
public sealed class SshAutoSetupResponse
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public string SshUser { get; set; } = string.Empty;
    public int SshPort { get; set; } = 22;
    public string HostKeyAlias { get; set; } = string.Empty;
    public string SuggestedHostName { get; set; } = string.Empty;
    public string AuthorizedKeysPath { get; set; } = string.Empty;
    public string PasswordAuthSetting { get; set; } = string.Empty;
    public bool KeyAlreadyPresent { get; set; }
    public bool SshServiceRunning { get; set; }
}
