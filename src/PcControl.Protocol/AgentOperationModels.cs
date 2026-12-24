using System.Text;

namespace PcControl.Protocol;

// =============================================================================
// General & Power / Keep-Awake Operation DTOs
// =============================================================================

/// <summary>
/// Standard action result DTO matching <c>PcControlDesktop.Models.CommandResult</c>.
/// </summary>
public sealed class ActionResultDto
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;

    public static ActionResultDto Ok(string message, string detail = "") =>
        new() { Success = true, Message = message, Detail = detail };

    public static ActionResultDto Fail(string message, string detail = "") =>
        new() { Success = false, Message = message, Detail = detail };
}

public sealed class SleepRequestDto
{
    public bool UnloadGpuVram { get; set; } = true;
}

public sealed class KeepAwakeLeaseRequestDto
{
    public int TtlSeconds { get; set; } = ProtocolConstants.DefaultKeepAwakeLeaseSeconds;
    public string Reason { get; set; } = "PC Control Desktop remote session";
}

public sealed class KeepAwakeLeaseResponseDto
{
    public bool Success { get; set; }
    public bool Active { get; set; }
    public string Message { get; set; } = string.Empty;
    public DateTimeOffset? ExpiresAtUtc { get; set; }
    public int TtlSeconds { get; set; }
}

public sealed class UnattendSleepRequestDto
{
    public int Seconds { get; set; }
}

/// <summary>
/// JSON-compatible with <c>PcControlDesktop.Models.RemoteSleepPolicy</c>.
/// </summary>
public sealed class SleepPolicyDto
{
    public string ActiveSchemeName { get; set; } = string.Empty;
    public int UnattendedSleepSeconds { get; set; } = -1;
    public int NormalSleepSeconds { get; set; } = -1;
    public List<string> ActiveSystemRequests { get; set; } = [];
    public bool IsLinux { get; set; }
    public bool WakeOnLanEnabled { get; set; }
    public bool SleepMasked { get; set; }
    public string DualBootTargetEntry { get; set; } = string.Empty;
    public DateTime CapturedAt { get; set; } = DateTime.UtcNow;
}

// =============================================================================
// Display & GPU VRAM DTOs
// =============================================================================

public sealed class DisplayModeRequestDto
{
    /// <summary>
    /// Target mode or display action: <c>"DeskMonitor"</c>, <c>"MoonlightVdd"</c>,
    /// <c>"HeadlessServer"</c>, <c>"MonitorOn"</c>, <c>"MonitorOff"</c>,
    /// <c>"RestartShell"</c>, or <c>"SetBootTarget"</c>.
    /// </summary>
    public string Mode { get; set; } = string.Empty;
    public bool ManageSunshine { get; set; } = true;
    public bool SyncSunshineOutput { get; set; } = true;
    public bool SuspendShellInServerMode { get; set; } = true;
    public bool TrimOverlaysInServerMode { get; set; } = true;
    public bool RecycleDwmInServerMode { get; set; } = true;
    public string PreferredVddInstanceId { get; set; } = string.Empty;
    public bool? HeadlessBoot { get; set; }
}

/// <summary>
/// JSON-compatible with <c>PcControlDesktop.Models.RemoteDisplayOutput</c>.
/// </summary>
public sealed class DisplayOutputDto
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
}

/// <summary>
/// JSON-compatible with <c>PcControlDesktop.Models.RemoteGpuVramProcess</c>.
/// </summary>
public sealed class GpuVramProcessDto
{
    public int Pid { get; set; }
    public string Name { get; set; } = string.Empty;
    public double DedicatedMb { get; set; }
}

/// <summary>
/// JSON-compatible with <c>PcControlDesktop.Models.RemoteDisplaySnapshot</c>.
/// </summary>
public sealed class DisplaySnapshotDto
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
    public List<DisplayOutputDto> ActiveDisplays { get; set; } = [];
    public List<GpuVramProcessDto> TopVramProcesses { get; set; } = [];
    public DateTime CapturedAt { get; set; } = DateTime.UtcNow;
}

public sealed class DisplayModeResponseDto
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public DisplaySnapshotDto? Snapshot { get; set; }
}

// =============================================================================
// Services, Scripts, Ports, Console, and SSH Operation DTOs
// =============================================================================

/// <summary>
/// Service descriptor matching <c>PcControlDesktop.Models.ManagedWindowsService</c>.
/// </summary>
public sealed class ServiceQueryItemDto
{
    public string ServiceName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Scope { get; set; } = string.Empty; // ""/"system" or "user"
}

public sealed class ServiceStatusRequestDto
{
    public List<ServiceQueryItemDto> Services { get; set; } = [];
}

/// <summary>
/// JSON-compatible with <c>PcControlDesktop.Models.RemoteServiceStatus</c>.
/// </summary>
public sealed class ServiceStatusDto
{
    public string RequestedName { get; set; } = string.Empty;
    public string ActualName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Status { get; set; } = "Unknown";
    public string StartType { get; set; } = "Unknown";
    public string Scope { get; set; } = "system";
    public bool Exists { get; set; }
}

public sealed class ServiceActionRequestDto
{
    public string ServiceName { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty; // "start", "stop", "restart", "enable", "disable"
    public string Scope { get; set; } = string.Empty;  // ""/"system" or "user"
}

public sealed class ServiceStartTypeRequestDto
{
    public string ServiceName { get; set; } = string.Empty;
    public string StartType { get; set; } = string.Empty; // "Automatic", "Manual", "Disabled"
    public string Scope { get; set; } = string.Empty;     // ""/"system" or "user"
}

/// <summary>
/// JSON-compatible with <c>PcControlDesktop.Models.ScriptOptionChoice</c>.
/// </summary>
public sealed class ScriptOptionChoiceDto
{
    public string Value { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
}

/// <summary>
/// JSON-compatible with <c>PcControlDesktop.Models.ScriptOptionDefinition</c>.
/// </summary>
public sealed class ScriptOptionDefinitionDto
{
    public string Name { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string Kind { get; set; } = "Choice"; // "Choice", "Bool", "Text"
    public string DefaultValue { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public bool AllowCustom { get; set; }
    public string ArgTemplate { get; set; } = string.Empty;
    public List<ScriptOptionChoiceDto> Choices { get; set; } = [];
}

/// <summary>
/// JSON-compatible with <c>PcControlDesktop.Models.ManagedScriptService</c>.
/// </summary>
public sealed class ScriptSpecDto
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
    public Dictionary<string, string> OptionValues { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<ScriptOptionDefinitionDto> DetectedOptions { get; set; } = [];
}

public sealed class ScriptStatusRequestDto
{
    public List<ScriptSpecDto> Scripts { get; set; } = [];
}

/// <summary>
/// JSON-compatible with <c>PcControlDesktop.Models.RemoteScriptServiceStatus</c>.
/// </summary>
public sealed class ScriptStatusDto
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
}

public sealed class ScriptStartRequestDto
{
    public ScriptSpecDto Script { get; set; } = new();
    public string? OverrideScriptFile { get; set; }
    public string EffectiveCommand { get; set; } = string.Empty;
    public Dictionary<string, string> LaunchOptions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ScriptStopRequestDto
{
    public ScriptSpecDto Script { get; set; } = new();
}

public sealed class BrowseDirectoryRequestDto
{
    public string Path { get; set; } = "~";
}

/// <summary>
/// JSON-compatible with <c>PcControlDesktop.Models.RemoteFsEntry</c>.
/// </summary>
public sealed class DirectoryEntryDto
{
    public string Name { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public bool IsDirectory { get; set; }
    public string Extension { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string Modified { get; set; } = string.Empty;
}

/// <summary>
/// JSON-compatible with <c>PcControlDesktop.Models.RemoteDirectoryListing</c>.
/// </summary>
public sealed class DirectoryListingDto
{
    public string CurrentPath { get; set; } = string.Empty;
    public string DisplayPath { get; set; } = string.Empty;
    public string ParentPath { get; set; } = string.Empty;
    public string UserHome { get; set; } = string.Empty;
    public List<string> Drives { get; set; } = [];
    public List<DirectoryEntryDto> Entries { get; set; } = [];
}

public sealed class AnalyzeScriptRequestDto
{
    public string Path { get; set; } = string.Empty;
}

/// <summary>
/// JSON-compatible with <c>PcControlDesktop.Models.ScriptAutoDetectResult</c>.
/// </summary>
public sealed class ScriptAutoDetectDto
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
}

/// <summary>
/// JSON-compatible with <c>PcControlDesktop.Models.DiscoveredRunningApp</c>.
/// </summary>
public sealed class RunningAppDto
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

/// <summary>
/// JSON-compatible with <c>PcControlDesktop.Models.DiscoveredRemotePort</c>.
/// </summary>
public sealed class DiscoveredPortDto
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

public sealed class ConsoleResolveRequestDto
{
    public string Key { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string ScriptId { get; set; } = string.Empty;
    public string WindowsServiceName { get; set; } = string.Empty;
    public int? TargetPid { get; set; }
    public string ProcessName { get; set; } = string.Empty;
    public string ProcessCommandMatch { get; set; } = string.Empty;
    public string WorkingDirectory { get; set; } = string.Empty;
}

/// <summary>
/// JSON-compatible with <c>PcControlDesktop.Models.RemoteConsoleSource</c>.
/// </summary>
public sealed class ConsoleSourceDto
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
}

/// <summary>
/// Live frame envelope pushed by <see cref="AgentRoutes.WsConsole"/>.
/// </summary>
public sealed class ConsoleStreamFrameDto
{
    public string Kind { get; set; } = "AppendLine"; // "AppendLine", "ReplaceLastLine", "Chunk", "Clear", "StatusMessage", "Warning", "SourceSwitched", "StreamEnded"
    public string Text { get; set; } = string.Empty;
    public string? NewSourceKind { get; set; }
}

public sealed class RevokeKeyRequestDto
{
    public string KeyBase64 { get; set; } = string.Empty;
    public string FingerprintSha256 { get; set; } = string.Empty;
}

/// <summary>
/// JSON-compatible with <c>PcControlDesktop.Models.RemoteAuthorizedKeyEntry</c>.
/// </summary>
public sealed class AuthorizedKeyEntryDto
{
    public string KeyType { get; set; } = string.Empty;
    public string KeyBase64 { get; set; } = string.Empty;
    public string Comment { get; set; } = string.Empty;
    public string FingerprintSha256 { get; set; } = string.Empty;
    public string RawLine { get; set; } = string.Empty;
    public string SourceFile { get; set; } = string.Empty;
}

/// <summary>
/// JSON-compatible with <c>PcControlDesktop.Models.RemoteSshdInfo</c>, enriched with SSH connection hints.
/// </summary>
public sealed class SshInfoResponseDto
{
    public bool IsAdmin { get; set; }
    public string AuthorizedKeysPath { get; set; } = string.Empty;
    public string PasswordAuthSetting { get; set; } = string.Empty;
    public List<AuthorizedKeyEntryDto> Keys { get; set; } = [];
    public string SshUser { get; set; } = string.Empty;
    public int SshPort { get; set; } = 22;
    public string HostKeyAlias { get; set; } = string.Empty;
    public bool SshServiceRunning { get; set; }
}

// =============================================================================
// Dual-Boot Machine Matching Helper
// =============================================================================

/// <summary>
/// Minimal hardware/network/OS identity used by <see cref="DualBootMatcher"/>.
/// </summary>
public sealed record HostIdentity(
    string? Id,
    string? MachineId,
    string? MacAddress,
    string? HostIp,
    string? OsKind,
    string? OsId = null);

/// <summary>
/// Pure helper for correlating dual-boot host profiles belonging to the same physical machine
/// via hardware <c>MachineId</c>, normalized <c>MacAddress</c>, or shared LAN <c>HostIp</c>.
/// </summary>
public static class DualBootMatcher
{
    /// <summary>
    /// Normalizes a MAC address to 12 uppercase hex digits (no separators), or returns
    /// <see cref="string.Empty"/> if invalid, all-zeros, or broadcast (<c>FFFFFFFFFFFF</c>).
    /// </summary>
    public static string NormalizeMac(string? mac)
    {
        if (string.IsNullOrWhiteSpace(mac))
            return string.Empty;

        Span<char> hex = stackalloc char[12];
        int count = 0;

        foreach (char ch in mac)
        {
            if (ch is '-' or ':' or '.' or ' ' or '\t')
                continue;

            if (!Uri.IsHexDigit(ch))
                return string.Empty;

            if (count >= 12)
                return string.Empty;

            hex[count++] = char.ToUpperInvariant(ch);
        }

        if (count != 12)
            return string.Empty;

        string result = new(hex);
        if (result is "000000000000" or "FFFFFFFFFFFF")
            return string.Empty;

        return result;
    }

    /// <summary>
    /// Normalizes an OS kind string to <c>"Windows"</c>, <c>"Linux"</c>, or <see cref="string.Empty"/>.
    /// </summary>
    public static string NormalizeOsKind(string? osKind)
    {
        if (string.IsNullOrWhiteSpace(osKind))
            return string.Empty;

        string t = osKind.Trim();
        if (t.Equals(ProtocolConstants.OsWindows, StringComparison.OrdinalIgnoreCase) ||
            t.StartsWith("Win", StringComparison.OrdinalIgnoreCase))
        {
            return ProtocolConstants.OsWindows;
        }

        if (t.Equals(ProtocolConstants.OsLinux, StringComparison.OrdinalIgnoreCase) ||
            t.Equals("Ubuntu", StringComparison.OrdinalIgnoreCase) ||
            t.Equals("Debian", StringComparison.OrdinalIgnoreCase) ||
            t.Equals("Fedora", StringComparison.OrdinalIgnoreCase))
        {
            return ProtocolConstants.OsLinux;
        }

        return string.Empty;
    }

    /// <summary>
    /// Returns a confidence score for whether two host identities belong to the same physical PC:
    /// <c>3</c> = matching <c>MachineId</c>, <c>2</c> = matching normalized <c>MacAddress</c>,
    /// <c>1</c> = matching <c>HostIp</c> (when MACs do not conflict), <c>0</c> = no match.
    /// </summary>
    public static int GetPhysicalMachineMatchScore(HostIdentity a, HostIdentity b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);

        string midA = (a.MachineId ?? string.Empty).Trim();
        string midB = (b.MachineId ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(midA) && !string.IsNullOrEmpty(midB) &&
            midA.Equals(midB, StringComparison.OrdinalIgnoreCase))
        {
            return 3;
        }

        string macA = NormalizeMac(a.MacAddress);
        string macB = NormalizeMac(b.MacAddress);
        if (!string.IsNullOrEmpty(macA) && !string.IsNullOrEmpty(macB))
        {
            return macA.Equals(macB, StringComparison.Ordinal) ? 2 : 0;
        }

        string ipA = (a.HostIp ?? string.Empty).Trim();
        string ipB = (b.HostIp ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(ipA) && !string.IsNullOrEmpty(ipB) &&
            ipA.Equals(ipB, StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        return 0;
    }

    public static bool IsSamePhysicalMachine(HostIdentity a, HostIdentity b)
        => GetPhysicalMachineMatchScore(a, b) > 0;

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="a"/> and <paramref name="b"/> represent
    /// distinct OS installations on the same physical machine (e.g. Windows and Linux dual-boot).
    /// </summary>
    public static bool AreDualBootSiblings(HostIdentity a, HostIdentity b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);

        if (!string.IsNullOrWhiteSpace(a.Id) && !string.IsNullOrWhiteSpace(b.Id) &&
            a.Id.Trim().Equals(b.Id.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(a.OsId) && !string.IsNullOrWhiteSpace(b.OsId) &&
            a.OsId.Trim().Equals(b.OsId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!IsSamePhysicalMachine(a, b))
            return false;

        string osA = NormalizeOsKind(a.OsKind);
        string osB = NormalizeOsKind(b.OsKind);
        return !string.IsNullOrEmpty(osA) &&
               !string.IsNullOrEmpty(osB) &&
               !osA.Equals(osB, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Finds the highest-confidence dual-boot sibling (opposite OS on the same physical machine).
    /// </summary>
    public static HostIdentity? FindDualBootSibling(HostIdentity target, IEnumerable<HostIdentity> candidates)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(candidates);

        HostIdentity? best = null;
        int bestScore = 0;

        foreach (var candidate in candidates)
        {
            if (candidate is null || !AreDualBootSiblings(target, candidate))
                continue;

            int score = GetPhysicalMachineMatchScore(target, candidate);
            if (score > bestScore)
            {
                best = candidate;
                bestScore = score;
            }
        }

        return best;
    }

    /// <summary>
    /// Returns all sibling host identities sharing the same physical machine (excluding <paramref name="target"/> itself),
    /// ordered from strongest match (<c>MachineId</c> -> <c>MacAddress</c> -> <c>HostIp</c>) to weakest.
    /// </summary>
    public static List<HostIdentity> FindAllSiblingsOnSameMachine(HostIdentity target, IEnumerable<HostIdentity> candidates)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(candidates);

        return candidates
            .Where(c => c is not null &&
                        (string.IsNullOrWhiteSpace(target.Id) ||
                         string.IsNullOrWhiteSpace(c.Id) ||
                         !target.Id.Trim().Equals(c.Id.Trim(), StringComparison.OrdinalIgnoreCase)))
            .Select(c => (Candidate: c, Score: GetPhysicalMachineMatchScore(target, c)))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .Select(x => x.Candidate)
            .ToList();
    }
}

// =============================================================================
// Safe, Idempotent OpenSSH ~/.ssh/config Host Block Builder
// =============================================================================

/// <summary>
/// Specification for a managed OpenSSH <c>Host</c> entry with dual-boot safe
/// <c>HostKeyAlias</c> and <c>CheckHostIP no</c>.
/// </summary>
public sealed class SshHostBlockSpec
{
    public string Alias { get; set; } = string.Empty;
    public string HostName { get; set; } = string.Empty;
    public string User { get; set; } = string.Empty;
    public int Port { get; set; } = 22;
    public string HostKeyAlias { get; set; } = string.Empty;
    public string IdentityFile { get; set; } = string.Empty;
    public bool CheckHostIp { get; set; } = false;
    public bool IdentitiesOnly { get; set; } = true;
}

/// <summary>
/// Pure, idempotent OpenSSH <c>~/.ssh/config</c> <c>Host</c> block builder and upserter.
/// Guarantees dual-boot hosts sharing an IP use distinct <c>HostKeyAlias</c> values with
/// <c>CheckHostIP no</c> so OpenSSH never triggers false host-key mismatch errors.
/// </summary>
public static class SshConfigBlockBuilder
{
    public const string ManagedMarkerComment = "# Managed by PC Control Desktop";

    /// <summary>
    /// Sanitizes an arbitrary host/alias label into a safe OpenSSH <c>Host</c> / <c>HostKeyAlias</c> token.
    /// </summary>
    public static string SanitizeAlias(string? raw, string fallback = "pc-host")
    {
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;

        var sb = new StringBuilder(raw.Length);
        foreach (char ch in raw.Trim())
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.')
                sb.Append(ch);
            else if (ch is ' ' or '/' or '\\')
                sb.Append('-');
        }

        string cleaned = sb.ToString().Trim('-', '.');
        return string.IsNullOrEmpty(cleaned) ? fallback : cleaned;
    }

    /// <summary>
    /// Builds a dual-boot safe <c>HostKeyAlias</c> such as <c>"workstation-linux"</c> or <c>"workstation-windows"</c>.
    /// </summary>
    public static string BuildDefaultHostKeyAlias(string? hostnameOrAlias, string? osKind)
    {
        string baseName = SanitizeAlias(hostnameOrAlias, "pc-host").ToLowerInvariant();
        string normOs = DualBootMatcher.NormalizeOsKind(osKind).ToLowerInvariant();
        if (string.IsNullOrEmpty(normOs))
            return baseName;

        string suffix = $"-{normOs}";
        return baseName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            ? baseName
            : $"{baseName}{suffix}";
    }

    /// <summary>
    /// Renders the managed OpenSSH <c>Host</c> block lines for <paramref name="spec"/>.
    /// </summary>
    public static List<string> RenderHostBlockLines(SshHostBlockSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);

        string alias = ValidateSingleToken(spec.Alias, nameof(spec.Alias));
        string hostName = ValidateSingleValue(spec.HostName, nameof(spec.HostName));
        string user = string.IsNullOrWhiteSpace(spec.User) ? string.Empty : ValidateSingleValue(spec.User, nameof(spec.User));
        int port = spec.Port is >= 1 and <= 65535 ? spec.Port : 22;
        string hostKeyAlias = string.IsNullOrWhiteSpace(spec.HostKeyAlias)
            ? alias
            : ValidateSingleToken(spec.HostKeyAlias, nameof(spec.HostKeyAlias));
        string identityFile = string.IsNullOrWhiteSpace(spec.IdentityFile)
            ? string.Empty
            : ValidatePathValue(spec.IdentityFile, nameof(spec.IdentityFile));

        var lines = new List<string>
        {
            ManagedMarkerComment,
            $"Host {alias}",
            $"    HostName {hostName}"
        };

        if (!string.IsNullOrEmpty(user))
            lines.Add($"    User {user}");

        lines.Add($"    Port {port}");
        lines.Add($"    HostKeyAlias {hostKeyAlias}");
        lines.Add($"    CheckHostIP {(spec.CheckHostIp ? "yes" : "no")}");

        if (!string.IsNullOrEmpty(identityFile))
        {
            string formattedPath = identityFile.Contains(' ') && !(identityFile.StartsWith('"') && identityFile.EndsWith('"'))
                ? $"\"{identityFile}\""
                : identityFile;
            lines.Add($"    IdentityFile {formattedPath}");
            if (spec.IdentitiesOnly)
                lines.Add("    IdentitiesOnly yes");
        }

        return lines;
    }

    /// <summary>
    /// Renders the managed OpenSSH <c>Host</c> block as text using <paramref name="newline"/>.
    /// </summary>
    public static string BuildHostBlock(SshHostBlockSpec spec, string newline = "\n")
        => string.Join(newline, RenderHostBlockLines(spec)) + newline;

    /// <summary>
    /// Safely and idempotently upserts a <c>Host</c> block into an existing <c>~/.ssh/config</c> string.
    /// <list type="bullet">
    ///   <item>Updates an existing single-alias <c>Host &lt;alias&gt;</c> block in-place without duplicating comments or blank lines.</item>
    ///   <item>If <c>&lt;alias&gt;</c> appears inside a multi-alias <c>Host a b</c> line, removes only <c>&lt;alias&gt;</c> from the shared line and inserts a dedicated block.</item>
    ///   <item>Inserts brand-new blocks before any catch-all <c>Host *</c> section so explicit settings always take precedence.</item>
    ///   <item>Preserves unrelated blocks, comments, and original line-ending style (<c>\r\n</c> vs <c>\n</c>).</item>
    /// </list>
    /// </summary>
    public static string UpsertHostBlock(string? existingConfigContent, SshHostBlockSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);

        string newline = DetectNewline(existingConfigContent);
        List<string> newBlockLines = RenderHostBlockLines(spec);
        string targetAlias = ValidateSingleToken(spec.Alias, nameof(spec.Alias));

        if (string.IsNullOrWhiteSpace(existingConfigContent))
            return string.Join(newline, newBlockLines) + newline;

        var lines = SplitLines(existingConfigContent);

        // Locate existing Host block matching targetAlias (case-insensitive)
        int matchedHostLine = -1;
        List<string> matchedAliases = [];

        for (int i = 0; i < lines.Count; i++)
        {
            if (TryParseHostDirective(lines[i], out var aliases) &&
                aliases.Any(a => a.Equals(targetAlias, StringComparison.OrdinalIgnoreCase)))
            {
                matchedHostLine = i;
                matchedAliases = aliases;
                break;
            }
        }

        if (matchedHostLine >= 0)
        {
            if (matchedAliases.Count == 1)
            {
                int replaceStart = matchedHostLine;
                if (replaceStart > 0 &&
                    lines[replaceStart - 1].Trim().Equals(ManagedMarkerComment, StringComparison.OrdinalIgnoreCase))
                {
                    replaceStart--;
                }

                int replaceEnd = FindBlockLastDirectiveLine(lines, matchedHostLine);
                lines.RemoveRange(replaceStart, replaceEnd - replaceStart + 1);
                lines.InsertRange(replaceStart, newBlockLines);
                return JoinNormalized(lines, newline);
            }

            // Multi-alias line: strip only targetAlias from the existing Host header, then insert a dedicated block below
            var remainingAliases = matchedAliases
                .Where(a => !a.Equals(targetAlias, StringComparison.OrdinalIgnoreCase))
                .ToList();
            lines[matchedHostLine] = $"Host {string.Join(' ', remainingAliases)}";
        }

        // Insert new block before the first wildcard catch-all ("Host *"), or at end of file
        int wildcardHostLine = FindFirstCatchAllHostLine(lines);
        if (wildcardHostLine >= 0)
        {
            int insertIdx = wildcardHostLine;
            while (insertIdx > 0 && lines[insertIdx - 1].TrimStart().StartsWith('#'))
                insertIdx--;

            var insertion = new List<string>();
            if (insertIdx > 0 && !string.IsNullOrWhiteSpace(lines[insertIdx - 1]))
                insertion.Add(string.Empty);

            insertion.AddRange(newBlockLines);
            insertion.Add(string.Empty);

            lines.InsertRange(insertIdx, insertion);
            return JoinNormalized(lines, newline);
        }

        // Append cleanly at end of file with a single separating blank line
        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1]))
            lines.RemoveAt(lines.Count - 1);

        if (lines.Count > 0)
            lines.Add(string.Empty);

        lines.AddRange(newBlockLines);
        return JoinNormalized(lines, newline);
    }

    /// <summary>
    /// Removes a managed or unmanaged <c>Host</c> block for <paramref name="alias"/> if present.
    /// </summary>
    public static string RemoveHostBlock(string? existingConfigContent, string alias)
    {
        if (string.IsNullOrWhiteSpace(existingConfigContent) || string.IsNullOrWhiteSpace(alias))
            return existingConfigContent ?? string.Empty;

        string targetAlias = alias.Trim();
        string newline = DetectNewline(existingConfigContent);
        var lines = SplitLines(existingConfigContent);

        for (int i = 0; i < lines.Count; i++)
        {
            if (!TryParseHostDirective(lines[i], out var aliases) ||
                !aliases.Any(a => a.Equals(targetAlias, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (aliases.Count > 1)
            {
                var remaining = aliases.Where(a => !a.Equals(targetAlias, StringComparison.OrdinalIgnoreCase));
                lines[i] = $"Host {string.Join(' ', remaining)}";
                return JoinNormalized(lines, newline);
            }

            int removeStart = i;
            if (removeStart > 0 &&
                lines[removeStart - 1].Trim().Equals(ManagedMarkerComment, StringComparison.OrdinalIgnoreCase))
            {
                removeStart--;
            }

            int removeEnd = FindBlockLastDirectiveLine(lines, i);
            lines.RemoveRange(removeStart, removeEnd - removeStart + 1);

            // Clean up double blank lines around removal point
            while (removeStart < lines.Count && string.IsNullOrWhiteSpace(lines[removeStart]))
                lines.RemoveAt(removeStart);
            while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1]))
                lines.RemoveAt(lines.Count - 1);

            return lines.Count == 0 ? string.Empty : JoinNormalized(lines, newline);
        }

        return existingConfigContent;
    }

    private static int FindBlockLastDirectiveLine(List<string> lines, int hostLineIndex)
    {
        int nextSection = lines.Count;
        for (int i = hostLineIndex + 1; i < lines.Count; i++)
        {
            if (IsSectionHeader(lines[i]))
            {
                nextSection = i;
                break;
            }
        }

        int lastDirective = hostLineIndex;
        for (int i = nextSection - 1; i > hostLineIndex; i--)
        {
            string trimmed = lines[i].Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
                continue;

            lastDirective = i;
            break;
        }

        return lastDirective;
    }

    private static int FindFirstCatchAllHostLine(List<string> lines)
    {
        for (int i = 0; i < lines.Count; i++)
        {
            if (TryParseHostDirective(lines[i], out var aliases) &&
                aliases.Any(a => a == "*"))
            {
                return i;
            }
        }
        return -1;
    }

    private static bool IsSectionHeader(string rawLine)
    {
        string trimmed = rawLine.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
            return false;

        int sep = trimmed.IndexOfAny([' ', '\t', '=']);
        if (sep <= 0)
            return false;

        string key = trimmed[..sep];
        return key.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
               key.Equals("Match", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParseHostDirective(string rawLine, out List<string> aliases)
    {
        aliases = [];
        string trimmed = rawLine.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
            return false;

        int sep = trimmed.IndexOfAny([' ', '\t', '=']);
        if (sep <= 0)
            return false;

        string key = trimmed[..sep];
        if (!key.Equals("Host", StringComparison.OrdinalIgnoreCase))
            return false;

        string value = trimmed[(sep + 1)..].Trim().TrimStart('=').Trim();
        if (string.IsNullOrEmpty(value))
            return false;

        aliases.AddRange(value.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries));
        return aliases.Count > 0;
    }

    private static string DetectNewline(string? content)
        => content is not null && content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

    private static List<string> SplitLines(string content)
    {
        string normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal);
        if (normalized.EndsWith('\n'))
            normalized = normalized[..^1];
        return [.. normalized.Split('\n')];
    }

    private static string JoinNormalized(List<string> lines, string newline)
    {
        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1]))
            lines.RemoveAt(lines.Count - 1);

        return lines.Count == 0
            ? string.Empty
            : string.Join(newline, lines) + newline;
    }

    private static string ValidateSingleToken(string? raw, string paramName)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new ArgumentException($"{paramName} must not be empty.", paramName);

        string trimmed = raw.Trim();
        if (trimmed.IndexOfAny([' ', '\t', '\r', '\n', '\0', '*', '?', '!', '#']) >= 0)
            throw new ArgumentException($"{paramName} contains invalid characters: '{trimmed}'.", paramName);

        return trimmed;
    }

    private static string ValidateSingleValue(string? raw, string paramName)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new ArgumentException($"{paramName} must not be empty.", paramName);

        string trimmed = raw.Trim();
        if (trimmed.IndexOfAny([' ', '\t', '\r', '\n', '\0', '#']) >= 0)
            throw new ArgumentException($"{paramName} contains invalid characters: '{trimmed}'.", paramName);

        return trimmed;
    }

    private static string ValidatePathValue(string? raw, string paramName)
    {
        string trimmed = (raw ?? string.Empty).Trim();
        if (trimmed.IndexOfAny(['\r', '\n', '\0']) >= 0)
            throw new ArgumentException($"{paramName} contains invalid line break characters.", paramName);

        return trimmed;
    }
}
