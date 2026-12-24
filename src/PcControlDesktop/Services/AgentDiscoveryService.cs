using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using PcControl.Protocol;
using PcControlDesktop.Models;

namespace PcControlDesktop.Services;

/// <summary>
/// Represents a live <c>PcControlAgent</c> instance observed on the local LAN via UDP discovery.
/// </summary>
public sealed class DiscoveredAgent
{
    public static readonly TimeSpan StaleThreshold = TimeSpan.FromSeconds(20);

    public string Key { get; init; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public DiscoveryBeacon Beacon { get; set; } = new();
    public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;

    public bool IsStale => (DateTime.UtcNow - LastSeenUtc) > StaleThreshold;

    public string MachineId => Beacon.MachineId ?? string.Empty;
    public string OsId => Beacon.OsId ?? string.Empty;
    public RemoteOsKind OsKind => PcProfile.ParseOsKind(Beacon.OsKind);
    public string OsVersion => Beacon.OsVersion ?? string.Empty;
    public string Hostname => Beacon.Hostname ?? string.Empty;
    public string DisplayName => !string.IsNullOrWhiteSpace(Beacon.DisplayName)
        ? Beacon.DisplayName
        : (!string.IsNullOrWhiteSpace(Beacon.Hostname) ? Beacon.Hostname : IpAddress);
    public int AgentPort => Beacon.AgentPort is >= 1 and <= 65535
        ? Beacon.AgentPort
        : ProtocolConstants.DefaultAgentPort;
    public string TlsThumbprint => AgentConnectionConfig.NormalizeThumbprint(Beacon.TlsThumbprint);
    public string MacAddress => string.IsNullOrWhiteSpace(Beacon.MacAddress)
        ? string.Empty
        : WakeOnLanMath.FormatMacAddress(Beacon.MacAddress);
    public string BroadcastAddress => Beacon.BroadcastAddress ?? string.Empty;
    public bool PairingActive => Beacon.PairingActive;
    public RemoteOsKind StickyDefaultOs => PcProfile.ParseOsKind(Beacon.StickyDefaultOs);
    public string StickyDefaultLabel => Beacon.StickyDefaultLabel ?? string.Empty;
    public string SshUser => Beacon.SshUser ?? string.Empty;
    public int SshPort => Beacon.SshPort is >= 1 and <= 65535 ? Beacon.SshPort : 22;
}

/// <summary>
/// Passive + active LAN UDP discovery service for <c>PcControlAgent</c> beacons on port 47821.
/// Detects newly booted dual-boot OSes, pairing-window status, sticky UEFI defaults, and IP changes.
/// </summary>
public sealed class AgentDiscoveryService : IDisposable
{
    private static readonly TimeSpan EvictThreshold = TimeSpan.FromSeconds(90);

    private readonly ConcurrentDictionary<string, DiscoveredAgent> _agents = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lifecycleGate = new();
    private readonly string _clientId = $"desktop-{Environment.MachineName}".ToLowerInvariant();

    private CancellationTokenSource? _cts;
    private UdpClient? _listener;
    private Task? _listenTask;
    private Task? _sweepTask;
    private bool _disposed;

    public int DiscoveryPort { get; }

    public bool IsRunning
    {
        get
        {
            lock (_lifecycleGate)
                return _cts is not null && !_cts.IsCancellationRequested;
        }
    }

    /// <summary>
    /// Fires whenever a valid discovery beacon is received from a LAN agent.
    /// </summary>
    public event Action<DiscoveredAgent>? AgentDiscovered;

    /// <summary>
    /// Fires when the set of discovered agents changes (added, IP/state changed, or pruned).
    /// </summary>
    public event Action? AgentsChanged;

    public AgentDiscoveryService(int discoveryPort = ProtocolConstants.DiscoveryUdpPort)
    {
        DiscoveryPort = discoveryPort is >= 1 and <= 65535 ? discoveryPort : ProtocolConstants.DiscoveryUdpPort;
    }

    public void Start()
    {
        lock (_lifecycleGate)
        {
            if (_disposed || _cts is not null)
                return;

            var cts = new CancellationTokenSource();
            _cts = cts;

            try
            {
                _listener = CreateSharedListener(DiscoveryPort);
                _listenTask = Task.Run(() => ListenLoopAsync(_listener, cts.Token), CancellationToken.None);
            }
            catch
            {
                // Port 47821 bind failed (e.g. restricted socket policy); active ScanLanAsync still works via ephemeral sockets.
                _listener?.Dispose();
                _listener = null;
            }

            _sweepTask = Task.Run(() => StaleSweepLoopAsync(cts.Token), CancellationToken.None);
        }

        // Kick off an immediate non-blocking LAN scan so already-running agents appear right away
        _ = Task.Run(async () =>
        {
            try
            {
                CancellationToken ct;
                lock (_lifecycleGate) ct = _cts?.Token ?? CancellationToken.None;
                if (!ct.IsCancellationRequested)
                    await ScanLanAsync(ct, waitMs: 700);
            }
            catch { }
        }, CancellationToken.None);
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        UdpClient? listener;

        lock (_lifecycleGate)
        {
            cts = _cts;
            _cts = null;
            listener = _listener;
            _listener = null;
            _listenTask = null;
            _sweepTask = null;
        }

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }

        if (listener is not null)
        {
            try { listener.Close(); } catch { }
            listener.Dispose();
        }
    }

    public IReadOnlyList<DiscoveredAgent> GetDiscoveredAgents(bool includeStale = false)
    {
        var list = _agents.Values
            .Where(a => includeStale || !a.IsStale)
            .OrderByDescending(a => a.PairingActive)
            .ThenBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.IpAddress, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return list;
    }

    public DiscoveredAgent? FindByOsId(string? osId, bool includeStale = false)
    {
        if (string.IsNullOrWhiteSpace(osId)) return null;
        string trimmed = osId.Trim();
        return _agents.Values.FirstOrDefault(a =>
            (includeStale || !a.IsStale) &&
            a.OsId.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
    }

    public DiscoveredAgent? FindByThumbprint(string? thumbprint, bool includeStale = false)
    {
        string norm = AgentConnectionConfig.NormalizeThumbprint(thumbprint);
        if (string.IsNullOrEmpty(norm)) return null;
        return _agents.Values.FirstOrDefault(a =>
            (includeStale || !a.IsStale) &&
            a.TlsThumbprint.Equals(norm, StringComparison.OrdinalIgnoreCase));
    }

    public DiscoveredAgent? FindByIp(string? ip, bool includeStale = false)
    {
        if (string.IsNullOrWhiteSpace(ip)) return null;
        string trimmed = ip.Trim();
        return _agents.Values.FirstOrDefault(a =>
            (includeStale || !a.IsStale) &&
            a.IpAddress.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Broadcasts a <see cref="DiscoveryProbePacket"/> across all active local IPv4 subnets
    /// and collects immediate unicast/broadcast <see cref="DiscoveryBeacon"/> replies.
    /// </summary>
    public async Task<IReadOnlyList<DiscoveredAgent>> ScanLanAsync(CancellationToken ct = default, int waitMs = 900)
    {
        if (_disposed)
            return [];

        var probe = new DiscoveryProbePacket
        {
            Magic = ProtocolConstants.DiscoveryMagic,
            Kind = "probe",
            ProtocolVersion = ProtocolConstants.ProtocolVersion,
            ClientId = _clientId,
            ClientName = Environment.MachineName,
            Nonce = Guid.NewGuid().ToString("N")[..12],
            TimestampUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };
        byte[] payload = DiscoveryCodec.SerializeProbe(probe);

        var targets = GetLocalBroadcastTargets();
        if (targets.Count == 0)
            targets.Add((IPAddress.Any, IPAddress.Broadcast));

        int clampedWait = Math.Clamp(waitMs, 150, 5000);
        var probeTasks = new List<Task>(targets.Count);

        foreach (var (localIp, broadcastIp) in targets)
        {
            probeTasks.Add(SendProbeAndCollectRepliesAsync(localIp, broadcastIp, payload, clampedWait, ct));
        }

        // Also send on localhost so a locally running agent on this PC is discovered during testing/dev
        probeTasks.Add(SendProbeAndCollectRepliesAsync(IPAddress.Loopback, IPAddress.Loopback, payload, Math.Min(clampedWait, 400), ct));

        try
        {
            await Task.WhenAll(probeTasks);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Ignore per-interface socket failures
        }

        return GetDiscoveredAgents();
    }

    /// <summary>
    /// Records or updates a beacon manually (used internally by listeners and exposed for unit testing).
    /// </summary>
    public DiscoveredAgent IngestBeacon(string sourceIp, DiscoveryBeacon beacon, DateTime? seenAtUtc = null)
    {
        string ip = (sourceIp ?? string.Empty).Trim();
        DateTime now = seenAtUtc ?? DateTime.UtcNow;
        string key = BuildAgentKey(beacon, ip);

        bool meaningfulChange = false;
        DiscoveredAgent result = _agents.AddOrUpdate(
            key,
            _ =>
            {
                meaningfulChange = true;
                return new DiscoveredAgent
                {
                    Key = key,
                    IpAddress = ip,
                    Beacon = beacon,
                    LastSeenUtc = now
                };
            },
            (_, existing) =>
            {
                bool wasStale = existing.IsStale;
                bool ipChanged = !existing.IpAddress.Equals(ip, StringComparison.OrdinalIgnoreCase);
                bool stateChanged =
                    existing.Beacon.PairingActive != beacon.PairingActive ||
                    existing.Beacon.AgentPort != beacon.AgentPort ||
                    !string.Equals(existing.Beacon.DisplayName, beacon.DisplayName, StringComparison.Ordinal) ||
                    !string.Equals(existing.Beacon.StickyDefaultOs, beacon.StickyDefaultOs, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(existing.Beacon.StickyDefaultLabel, beacon.StickyDefaultLabel, StringComparison.Ordinal) ||
                    !string.Equals(existing.TlsThumbprint, AgentConnectionConfig.NormalizeThumbprint(beacon.TlsThumbprint), StringComparison.OrdinalIgnoreCase);

                if (wasStale || ipChanged || stateChanged)
                    meaningfulChange = true;

                existing.IpAddress = ip;
                existing.Beacon = beacon;
                existing.LastSeenUtc = now;
                return existing;
            });

        try { AgentDiscovered?.Invoke(result); } catch { }
        if (meaningfulChange)
        {
            try { AgentsChanged?.Invoke(); } catch { }
        }

        return result;
    }

    /// <summary>
    /// Auto-updates a paired host workspace's <c>HostIp</c> (and optional MAC / Broadcast / Sticky Boot)
    /// when a discovered beacon matches BOTH its saved <c>OsId</c> AND pinned <c>TlsThumbprint</c>.
    /// Requiring both fields prevents unauthorized LAN IP-redirection spoofing.
    /// </summary>
    public static bool TryReconcilePairedHost(
        AppConfig config,
        DiscoveredAgent agent,
        out HostWorkspace? matchedHost,
        out string? oldIp)
    {
        matchedHost = null;
        oldIp = null;
        if (config is null || agent is null || string.IsNullOrWhiteSpace(agent.IpAddress))
            return false;

        string beaconOsId = agent.OsId.Trim();
        string beaconThumb = agent.TlsThumbprint;
        if (string.IsNullOrEmpty(beaconOsId) || string.IsNullOrEmpty(beaconThumb))
            return false;

        config.EnsureHostsMigrated();

        var host = config.Hosts.FirstOrDefault(h =>
            h.Profile.Agent is { Enabled: true } a &&
            !string.IsNullOrWhiteSpace(a.OsId) &&
            a.OsId.Equals(beaconOsId, StringComparison.OrdinalIgnoreCase) &&
            a.NormalizedThumbprint.Equals(beaconThumb, StringComparison.OrdinalIgnoreCase));

        if (host is null)
            return false;

        matchedHost = host;
        bool changed = false;

        if (!host.Profile.HostIp.Equals(agent.IpAddress, StringComparison.OrdinalIgnoreCase))
        {
            oldIp = host.Profile.HostIp;
            host.Profile.HostIp = agent.IpAddress;
            changed = true;
        }

        if (agent.AgentPort is >= 1 and <= 65535 && host.Profile.Agent.Port != agent.AgentPort)
        {
            host.Profile.Agent.Port = agent.AgentPort;
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(host.Profile.MacAddress) && !string.IsNullOrWhiteSpace(agent.MacAddress))
        {
            host.Profile.MacAddress = agent.MacAddress;
            changed = true;
        }

        if (!string.IsNullOrWhiteSpace(agent.BroadcastAddress) &&
            !host.Profile.BroadcastAddress.Equals(agent.BroadcastAddress, StringComparison.OrdinalIgnoreCase) &&
            oldIp is not null)
        {
            host.Profile.BroadcastAddress = agent.BroadcastAddress;
            changed = true;
        }

        if (!string.IsNullOrWhiteSpace(agent.MachineId) && string.IsNullOrWhiteSpace(host.Profile.Agent.MachineId))
        {
            host.Profile.Agent.MachineId = agent.MachineId;
            changed = true;
        }

        if (agent.StickyDefaultOs != RemoteOsKind.Auto && host.Profile.LastKnownStickyOs != agent.StickyDefaultOs)
        {
            host.Profile.LastKnownStickyOs = agent.StickyDefaultOs;
            changed = true;
        }
        if (!string.IsNullOrWhiteSpace(agent.StickyDefaultLabel) &&
            !string.Equals(host.Profile.LastKnownStickyLabel, agent.StickyDefaultLabel, StringComparison.Ordinal))
        {
            host.Profile.LastKnownStickyLabel = agent.StickyDefaultLabel;
            changed = true;
        }

        if (changed)
        {
            // Keep sticky boot state synced to dual-boot siblings too
            foreach (var sib in config.FindAllSiblingsOnSameMachine(host))
            {
                if (agent.StickyDefaultOs != RemoteOsKind.Auto)
                    sib.Profile.LastKnownStickyOs = agent.StickyDefaultOs;
                if (!string.IsNullOrWhiteSpace(agent.StickyDefaultLabel))
                    sib.Profile.LastKnownStickyLabel = agent.StickyDefaultLabel;
            }
        }

        return changed;
    }

    private async Task ListenLoopAsync(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                UdpReceiveResult result = await udp.ReceiveAsync(ct);
                if (DiscoveryCodec.TryParseBeacon(result.Buffer, out DiscoveryBeacon? beacon) && beacon is not null)
                {
                    IngestBeacon(result.RemoteEndPoint.Address.MapToIPv4().ToString(), beacon);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested) break;
                try { await Task.Delay(250, ct); } catch { break; }
            }
            catch
            {
                if (ct.IsCancellationRequested) break;
            }
        }
    }

    private async Task StaleSweepLoopAsync(CancellationToken ct)
    {
        var previousStaleMap = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            bool changed = false;
            DateTime now = DateTime.UtcNow;

            foreach (var kv in _agents)
            {
                TimeSpan age = now - kv.Value.LastSeenUtc;
                if (age > EvictThreshold)
                {
                    if (_agents.TryRemove(kv.Key, out _))
                    {
                        previousStaleMap.Remove(kv.Key);
                        changed = true;
                    }
                    continue;
                }

                bool stale = age > DiscoveredAgent.StaleThreshold;
                if (!previousStaleMap.TryGetValue(kv.Key, out bool wasStale) || wasStale != stale)
                {
                    previousStaleMap[kv.Key] = stale;
                    if (stale) changed = true;
                }
            }

            if (changed)
            {
                try { AgentsChanged?.Invoke(); } catch { }
            }
        }
    }

    private async Task SendProbeAndCollectRepliesAsync(
        IPAddress localIp,
        IPAddress broadcastIp,
        byte[] payload,
        int waitMs,
        CancellationToken ct)
    {
        try
        {
            using var udp = new UdpClient(new IPEndPoint(localIp, 0));
            udp.EnableBroadcast = true;
            SuppressWindowsUdpConnReset(udp.Client);

            var targetEp = new IPEndPoint(broadcastIp, DiscoveryPort);
            await udp.SendAsync(payload.AsMemory(), targetEp, ct);

            // Also send to 255.255.255.255 if using a directed subnet broadcast
            if (!broadcastIp.Equals(IPAddress.Broadcast) && !broadcastIp.Equals(IPAddress.Loopback))
            {
                try
                {
                    await udp.SendAsync(payload.AsMemory(), new IPEndPoint(IPAddress.Broadcast, DiscoveryPort), ct);
                }
                catch { }
            }

            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            waitCts.CancelAfter(waitMs);

            while (!waitCts.IsCancellationRequested)
            {
                UdpReceiveResult reply = await udp.ReceiveAsync(waitCts.Token);
                if (DiscoveryCodec.TryParseBeacon(reply.Buffer, out DiscoveryBeacon? beacon) && beacon is not null)
                {
                    IngestBeacon(reply.RemoteEndPoint.Address.MapToIPv4().ToString(), beacon);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Normal end of active scan wait window
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Ignore interface-specific UDP send/receive errors
        }
    }

    private static UdpClient CreateSharedListener(int port)
    {
        var udp = new UdpClient();
        udp.ExclusiveAddressUse = false;
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        SuppressWindowsUdpConnReset(udp.Client);
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, port));
        udp.EnableBroadcast = true;
        return udp;
    }

    private static void SuppressWindowsUdpConnReset(Socket socket)
    {
        if (!OperatingSystem.IsWindows())
            return;
        try
        {
            // SIO_UDP_CONNRESET = -1744830452 (prevents ICMP Port Unreachable from tearing down UDP receives)
            const int SioUdpConnReset = -1744830452;
            socket.IOControl((IOControlCode)SioUdpConnReset, [0, 0, 0, 0], null);
        }
        catch { }
    }

    private static string BuildAgentKey(DiscoveryBeacon beacon, string ip)
    {
        if (!string.IsNullOrWhiteSpace(beacon.OsId))
            return $"os:{beacon.OsId.Trim()}";

        string thumb = AgentConnectionConfig.NormalizeThumbprint(beacon.TlsThumbprint);
        if (!string.IsNullOrEmpty(thumb))
            return $"tls:{thumb}";

        return $"ip:{ip}:{beacon.AgentPort}";
    }

    private static List<(IPAddress LocalIp, IPAddress BroadcastIp)> GetLocalBroadcastTargets()
    {
        var list = new List<(IPAddress, IPAddress)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                foreach (UnicastIPAddressInformation unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                        continue;

                    string? bcastStr = WakeOnLanMath.CalculateBroadcastAddress(
                        unicast.Address.ToString(),
                        unicast.PrefixLength);
                    IPAddress bcast = IPAddress.TryParse(bcastStr, out var parsed)
                        ? parsed
                        : IPAddress.Broadcast;

                    string dedupe = $"{unicast.Address}->{bcast}";
                    if (seen.Add(dedupe))
                        list.Add((unicast.Address, bcast));
                }
            }
        }
        catch { }

        return list;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
