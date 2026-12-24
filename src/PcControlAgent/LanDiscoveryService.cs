using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PcControl.Protocol;
using PcControlAgent.Services;

namespace PcControlAgent;

/// <summary>
/// UDP LAN discovery responder and periodic beacon broadcaster on port 47821 (<see cref="AgentConfig.DiscoveryPort"/>).
/// Also polls file-based pairing triggers (<c>pair.trigger</c>) so local CLI invocations wake pairing immediately.
/// </summary>
public sealed class LanDiscoveryService : BackgroundService
{
    private static readonly TimeSpan BootStateRefreshInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TriggerPollInterval = TimeSpan.FromMilliseconds(500);

    private readonly AgentConfig _config;
    private readonly CertAndAuthStore _authStore;
    private readonly BootManagerService _bootManager;
    private readonly SshSetupService _sshSetup;
    private readonly ILogger<LanDiscoveryService> _logger;
    private readonly DateTimeOffset _startedAtUtc = DateTimeOffset.UtcNow;

    private DateTimeOffset _lastBootRefreshUtc = DateTimeOffset.MinValue;
    private volatile bool _bootRefreshRequested = true;

    public LanDiscoveryService(
        AgentConfig config,
        CertAndAuthStore authStore,
        BootManagerService bootManager,
        SshSetupService sshSetup,
        ILogger<LanDiscoveryService> logger)
    {
        _config = config;
        _authStore = authStore;
        _bootManager = bootManager;
        _sshSetup = sshSetup;
        _logger = logger;
    }

    public void InvalidateBootCache()
    {
        _bootRefreshRequested = true;
    }

    public DiscoveryBeacon BuildBeacon()
    {
        var net = AgentConfig.GetNetworkSnapshot();
        BootStateInfo? boot = _bootManager.GetCachedBootState();
        long uptimeSeconds = Math.Max(0, (long)(DateTimeOffset.UtcNow - _startedAtUtc).TotalSeconds);

        return new DiscoveryBeacon
        {
            Magic = ProtocolConstants.DiscoveryMagic,
            Kind = "beacon",
            ProtocolVersion = ProtocolConstants.ProtocolVersion,
            MachineId = _config.MachineId,
            MacAddress = net.MacAddress,
            BroadcastAddress = net.BroadcastAddress,
            OsId = _config.OsId,
            OsKind = AgentConfig.CurrentOsKind,
            OsVersion = AgentConfig.CurrentOsVersion,
            Hostname = Environment.MachineName,
            DisplayName = _config.DisplayName,
            AgentPort = _config.AgentPort,
            TlsThumbprint = _authStore.TlsThumbprint,
            PairingActive = _authStore.IsPairingActive,
            StickyDefaultOs = boot?.StickyDefaultOs ?? string.Empty,
            StickyDefaultLabel = boot?.StickyDefaultLabel ?? string.Empty,
            SshUser = _sshSetup.GetEffectiveSshUser(),
            SshPort = _sshSetup.GetEffectiveSshPort(),
            UptimeSeconds = uptimeSeconds,
            TimestampUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_config.DiscoveryPort <= 0)
        {
            _logger.LogInformation("LAN UDP discovery disabled (DiscoveryPort={Port}).", _config.DiscoveryPort);
            await RunTriggerPollerOnlyAsync(stoppingToken);
            return;
        }

        // Prime initial boot state cache before first beacon
        await TryRefreshBootStateAsync(force: false, stoppingToken);

        UdpClient? udp = null;
        try
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    // Suppress Winsock WSAECONNRESET (SIO_UDP_CONNRESET) caused by ICMP Port Unreachable
                    socket.IOControl(unchecked((int)0x9800000C), [0], null);
                }
                catch
                {
                    // Best-effort Winsock hardening
                }
            }
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.Bind(new IPEndPoint(IPAddress.Any, _config.DiscoveryPort));
            udp = new UdpClient { Client = socket, EnableBroadcast = true };
            _logger.LogInformation("LAN discovery listening and broadcasting on UDP {Port}.", _config.DiscoveryPort);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not bind UDP discovery port {Port}; continuing with trigger polling only.", _config.DiscoveryPort);
            await RunTriggerPollerOnlyAsync(stoppingToken);
            return;
        }

        using (udp)
        {
            Task listenTask = ListenForProbesAsync(udp, stoppingToken);
            Task broadcastTask = BroadcastAndPollLoopAsync(udp, stoppingToken);
            await Task.WhenAll(listenTask, broadcastTask);
        }
    }

    private async Task ListenForProbesAsync(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                UdpReceiveResult result = await udp.ReceiveAsync(ct);

                if (_config.AllowLanOnly && !CertAndAuthStore.IsAllowedLanAddress(result.RemoteEndPoint.Address))
                    continue;

                if (!DiscoveryCodec.TryParseProbe(result.Buffer, out _))
                    continue;

                byte[] reply = DiscoveryCodec.SerializeBeacon(BuildBeacon());
                await udp.SendAsync(reply, result.RemoteEndPoint, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Transient UDP discovery receive error.");
                try
                {
                    await Task.Delay(250, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private async Task BroadcastAndPollLoopAsync(UdpClient udp, CancellationToken ct)
    {
        DateTimeOffset nextBroadcastUtc = DateTimeOffset.MinValue;
        TimeSpan beaconInterval = TimeSpan.FromSeconds(ProtocolConstants.DiscoveryBeaconIntervalSeconds);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                PairingWindowInfo? triggered = _authStore.PollPairingTriggerFile();
                if (triggered is not null)
                {
                    _logger.LogInformation(
                        "Pairing window opened via trigger file: code {Code} (expires {Expires:HH:mm:ss} UTC).",
                        triggered.FormattedCode,
                        triggered.ExpiresAtUtc);
                    nextBroadcastUtc = DateTimeOffset.MinValue; // Broadcast immediately so clients see PairingActive=true
                }

                DateTimeOffset now = DateTimeOffset.UtcNow;
                if (_bootRefreshRequested || now - _lastBootRefreshUtc >= BootStateRefreshInterval)
                {
                    bool force = _bootRefreshRequested;
                    _bootRefreshRequested = false;
                    await TryRefreshBootStateAsync(force, ct);
                }

                if (now >= nextBroadcastUtc)
                {
                    await SendBroadcastBeaconAsync(udp, ct);
                    nextBroadcastUtc = DateTimeOffset.UtcNow.Add(beaconInterval);
                }

                await Task.Delay(TriggerPollInterval, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Transient error in discovery broadcast loop.");
                try
                {
                    await Task.Delay(1000, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private async Task SendBroadcastBeaconAsync(UdpClient udp, CancellationToken ct)
    {
        var net = AgentConfig.GetNetworkSnapshot();
        byte[] payload = DiscoveryCodec.SerializeBeacon(BuildBeacon());

        foreach (string bcastStr in net.BroadcastAddresses)
        {
            if (!IPAddress.TryParse(bcastStr, out IPAddress? bcastIp))
                continue;

            try
            {
                await udp.SendAsync(payload, new IPEndPoint(bcastIp, _config.DiscoveryPort), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Continue sending to other active subnets
            }
        }
    }

    private async Task RunTriggerPollerOnlyAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                PairingWindowInfo? triggered = _authStore.PollPairingTriggerFile();
                if (triggered is not null)
                {
                    _logger.LogInformation(
                        "Pairing window opened via trigger file: code {Code} (expires {Expires:HH:mm:ss} UTC).",
                        triggered.FormattedCode,
                        triggered.ExpiresAtUtc);
                }
                await Task.Delay(TriggerPollInterval, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // Ignore transient errors
            }
        }
    }

    private async Task TryRefreshBootStateAsync(bool force, CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            await _bootManager.GetBootStateAsync(forceRefresh: force, timeoutCts.Token);
            _lastBootRefreshUtc = DateTimeOffset.UtcNow;
        }
        catch
        {
            _lastBootRefreshUtc = DateTimeOffset.UtcNow;
        }
    }
}
