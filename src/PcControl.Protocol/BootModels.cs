namespace PcControl.Protocol;

/// <summary>
/// Represents a single UEFI firmware boot entry (from Linux <c>efibootmgr -v</c>
/// or Windows <c>bcdedit /enum firmware</c>).
/// </summary>
public sealed class UefiBootEntry
{
    public string Id { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string OsKind { get; set; } = ProtocolConstants.OsOther; // "Windows", "Linux", or "Other"
    public string Path { get; set; } = string.Empty;
    public bool IsActive { get; set; }
    public bool IsCurrent { get; set; }
    public bool IsDefault { get; set; }
    public bool IsNext { get; set; }
}

/// <summary>
/// Full UEFI firmware boot state reported by an agent or parsed from SSH fallback commands.
/// </summary>
public sealed class BootStateInfo
{
    public bool IsUefi { get; set; }
    public string CurrentOs { get; set; } = string.Empty; // "Windows" or "Linux"
    public string StickyDefaultOs { get; set; } = string.Empty; // "Windows", "Linux", "Other", or ""
    public string StickyDefaultId { get; set; } = string.Empty;
    public string StickyDefaultLabel { get; set; } = string.Empty;
    public string BootNextId { get; set; } = string.Empty;
    public bool CanModifyBootOrder { get; set; }
    public string SetupHint { get; set; } = string.Empty;
    public List<string> BootOrder { get; set; } = [];
    public List<UefiBootEntry> Entries { get; set; } = [];
}

/// <summary>
/// Request payload for <see cref="AgentRoutes.BootSwitch"/>.
/// </summary>
public sealed class BootSwitchRequest
{
    public string TargetOs { get; set; } = string.Empty; // "Windows" or "Linux"
    public string TargetId { get; set; } = string.Empty; // Optional explicit UEFI ID ("0001" or "{bootmgr}")
    public bool Sticky { get; set; } = true;
    public bool Reboot { get; set; } = true;
}

/// <summary>
/// Response payload for <see cref="AgentRoutes.BootSwitch"/>.
/// </summary>
public sealed class BootSwitchResponse
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public BootStateInfo? BootState { get; set; }
}
