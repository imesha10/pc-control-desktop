using System.Text.Json;

namespace PcControl.Protocol;

/// <summary>
/// UDP broadcast packet sent by a desktop client on <see cref="ProtocolConstants.DiscoveryUdpPort"/>
/// to solicit immediate <see cref="DiscoveryBeacon"/> replies from LAN agents.
/// </summary>
public sealed class DiscoveryProbePacket
{
    public string Magic { get; set; } = ProtocolConstants.DiscoveryMagic;
    public string Kind { get; set; } = "probe";
    public string ProtocolVersion { get; set; } = ProtocolConstants.ProtocolVersion;
    public string ClientId { get; set; } = string.Empty;
    public string ClientName { get; set; } = string.Empty;
    public string Nonce { get; set; } = string.Empty;
    public long TimestampUnix { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
}

/// <summary>
/// UDP broadcast / unicast discovery beacon advertised by a <c>PcControlAgent</c> instance.
/// </summary>
public sealed class DiscoveryBeacon
{
    public string Magic { get; set; } = ProtocolConstants.DiscoveryMagic;
    public string Kind { get; set; } = "beacon";
    public string ProtocolVersion { get; set; } = ProtocolConstants.ProtocolVersion;
    public string MachineId { get; set; } = string.Empty;
    public string MacAddress { get; set; } = string.Empty;
    public string BroadcastAddress { get; set; } = string.Empty;
    public string OsId { get; set; } = string.Empty;
    public string OsKind { get; set; } = string.Empty; // "Windows" or "Linux"
    public string OsVersion { get; set; } = string.Empty;
    public string Hostname { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public int AgentPort { get; set; } = ProtocolConstants.DefaultAgentPort;
    public string TlsThumbprint { get; set; } = string.Empty;
    public bool PairingActive { get; set; }
    public string StickyDefaultOs { get; set; } = string.Empty;
    public string StickyDefaultLabel { get; set; } = string.Empty;
    public string SshUser { get; set; } = string.Empty;
    public int SshPort { get; set; } = 22;
    public long UptimeSeconds { get; set; }
    public long TimestampUnix { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
}

/// <summary>
/// Safe UTF-8 JSON codec for UDP discovery probes and beacons on <see cref="ProtocolConstants.DiscoveryUdpPort"/>.
/// </summary>
public static class DiscoveryCodec
{
    public static byte[] SerializeProbe(DiscoveryProbePacket packet)
        => JsonSerializer.SerializeToUtf8Bytes(packet, ProtocolJson.Default);

    public static byte[] SerializeBeacon(DiscoveryBeacon beacon)
        => JsonSerializer.SerializeToUtf8Bytes(beacon, ProtocolJson.Default);

    public static bool TryParseProbe(ReadOnlySpan<byte> payload, out DiscoveryProbePacket? packet)
    {
        packet = null;
        if (payload.IsEmpty || payload.Length > 8192)
            return false;

        try
        {
            var parsed = JsonSerializer.Deserialize<DiscoveryProbePacket>(payload, ProtocolJson.Default);
            if (parsed is null ||
                !string.Equals(parsed.Magic, ProtocolConstants.DiscoveryMagic, StringComparison.Ordinal) ||
                !string.Equals(parsed.Kind, "probe", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            packet = parsed;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryParseBeacon(ReadOnlySpan<byte> payload, out DiscoveryBeacon? beacon)
    {
        beacon = null;
        if (payload.IsEmpty || payload.Length > 16384)
            return false;

        try
        {
            var parsed = JsonSerializer.Deserialize<DiscoveryBeacon>(payload, ProtocolJson.Default);
            if (parsed is null ||
                !string.Equals(parsed.Magic, ProtocolConstants.DiscoveryMagic, StringComparison.Ordinal))
            {
                return false;
            }

            if (!string.IsNullOrEmpty(parsed.Kind) &&
                !string.Equals(parsed.Kind, "beacon", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(parsed.OsId) &&
                string.IsNullOrWhiteSpace(parsed.MachineId) &&
                string.IsNullOrWhiteSpace(parsed.TlsThumbprint))
            {
                return false;
            }

            beacon = parsed;
            return true;
        }
        catch
        {
            return false;
        }
    }
}
