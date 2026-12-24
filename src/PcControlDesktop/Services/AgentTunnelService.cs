using System.Buffers;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using PcControl.Protocol;
using PcControlDesktop.Interop;
using PcControlDesktop.Models;

namespace PcControlDesktop.Services;

/// <summary>
/// Manages encrypted loopback TCP port-forwarding tunnels over a paired <c>PcControlAgent</c>'s
/// pinned TLS 1.3 WebSocket endpoint (<c>/ws/tunnel?port=&lt;remotePort&gt;</c>), exposing the
/// exact same runtime state, health/model probing, and events as <see cref="SshTunnelService"/>.
/// Binds strictly to <c>127.0.0.1</c> locally and forwards strictly to <c>127.0.0.1</c> remotely.
/// </summary>
public sealed class AgentTunnelService : IDisposable
{
    private readonly EndpointMonitorService _monitor = new();
    private readonly AgentClient _agentClient;
    private readonly ConcurrentDictionary<string, AgentTunnelSlot> _slots = new(StringComparer.OrdinalIgnoreCase);

    private volatile bool _isWindowVisible = true;
    private bool _disposed;

    public event Action? StateChanged;
    public event Action<LogEntry>? LogAdded;

    public AgentTunnelService(AgentClient? agentClient = null)
    {
        _agentClient = agentClient ?? AgentClient.Shared;
    }

    public void SetWindowVisible(bool visible) => _isWindowVisible = visible;

    public IReadOnlyDictionary<string, TunnelRuntimeState> GetSnapshot()
    {
        var dict = new Dictionary<string, TunnelRuntimeState>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in _slots)
            dict[kv.Key] = kv.Value.ToRuntimeState();
        return dict;
    }

    public TunnelRuntimeState? GetRuleState(string ruleId)
        => _slots.TryGetValue(ruleId, out AgentTunnelSlot? slot) ? slot.ToRuntimeState() : null;

    public int ActiveCount => _slots.Values.Count(s => s.State is BridgeState.TunnelOnly or BridgeState.Ready);
    public int ReadyCount => _slots.Values.Count(s => s.State == BridgeState.Ready);
    public int BusyCount => _slots.Values.Count(s => s.State is BridgeState.Connecting or BridgeState.Reconnecting);
    public int ErrorCount => _slots.Values.Count(s => s.State == BridgeState.Error);
    public bool AnyRunningOrBusy => ActiveCount > 0 || BusyCount > 0;

    public BridgeState AggregateState
    {
        get
        {
            if (ReadyCount > 0) return BridgeState.Ready;
            if (ActiveCount > 0) return BridgeState.TunnelOnly;
            if (BusyCount > 0) return BridgeState.Connecting;
            if (ErrorCount > 0) return BridgeState.Error;
            return BridgeState.Disconnected;
        }
    }

    public TunnelRuntimeState? PrimaryActiveTunnel
        => _slots.Values
            .OrderBy(s => s.State == BridgeState.Ready ? 0 : (s.State == BridgeState.TunnelOnly ? 1 : 2))
            .ThenBy(s => s.LocalPort)
            .FirstOrDefault(s => s.State is BridgeState.Ready or BridgeState.TunnelOnly)
            ?.ToRuntimeState();

    public static bool ValidateInputs(PcProfile profile, int localPort, int remotePort, out string error)
    {
        if (profile is null || !profile.IsAgentPaired)
        {
            error = "Host is not paired with PC Control Agent.";
            return false;
        }

        if (localPort is < 1024 or > 65535)
        {
            error = "Local port must be between 1024 and 65535.";
            return false;
        }

        if (remotePort is < 1 or > 65535)
        {
            error = "Remote port must be between 1 and 65535.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    public async Task ConnectRuleAsync(PcProfile profile, PortForwardRule rule, bool autoReconnect)
    {
        if (_disposed) return;

        AgentTunnelSlot slot = _slots.GetOrAdd(rule.Id, id => new AgentTunnelSlot(id, this));
        await slot.StartAsync(profile, rule.LocalPort, rule.RemotePort, rule.Name, rule.UseHttps, autoReconnect);
    }

    public async Task DisconnectRuleAsync(string ruleId, string? reason = null)
    {
        if (_slots.TryGetValue(ruleId, out AgentTunnelSlot? slot))
            await slot.StopAsync(emitDisconnected: true, reason: reason);
    }

    public async Task RemoveRuleAsync(string ruleId)
    {
        if (_slots.TryRemove(ruleId, out AgentTunnelSlot? slot))
        {
            await slot.StopAsync(emitDisconnected: false, reason: "Rule removed.");
            slot.Dispose();
            RaiseStateChanged();
        }
    }

    public async Task ConnectAllEnabledAsync(PcProfile profile, IReadOnlyList<PortForwardRule> rules, bool autoReconnect)
    {
        if (_disposed) return;

        var enabled = rules.Where(r => r.Enabled).ToList();
        if (enabled.Count == 0) return;

        var seenLocal = new HashSet<int>();
        var tasks = new List<Task>();
        foreach (var rule in enabled)
        {
            if (!seenLocal.Add(rule.LocalPort))
            {
                EmitLog(LogLevel.Error, $"Skipped '{rule.Name}': duplicate local port {rule.LocalPort}.");
                continue;
            }
            tasks.Add(ConnectRuleAsync(profile, rule, autoReconnect));
        }

        await Task.WhenAll(tasks);
    }

    public async Task DisconnectAllAsync(string? reason = null)
    {
        var slots = _slots.Values.ToList();
        if (slots.Count == 0) return;

        if (!string.IsNullOrWhiteSpace(reason) && AnyRunningOrBusy)
            EmitLog(LogLevel.Info, reason);

        await Task.WhenAll(slots.Select(s => s.StopAsync(emitDisconnected: true, reason: null)));
        RaiseStateChanged();
    }

    public async Task ProbeRuleNowAsync(string ruleId)
    {
        if (_slots.TryGetValue(ruleId, out AgentTunnelSlot? slot))
            await slot.ProbeNowAsync();
    }

    public async Task ProbeAllActiveAsync()
    {
        var active = _slots.Values.Where(s => s.State is BridgeState.TunnelOnly or BridgeState.Ready).ToList();
        if (active.Count == 0) return;
        await Task.WhenAll(active.Select(s => s.ProbeNowAsync()));
    }

    private void RaiseStateChanged() => StateChanged?.Invoke();
    private void EmitLog(LogLevel level, string message) => LogAdded?.Invoke(new LogEntry(DateTime.Now, level, "Bridge", message));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var slot in _slots.Values)
            slot.Dispose();
        _slots.Clear();
        _monitor.Dispose();
    }

    // -------------------------------------------------------------------------
    // Per-Rule Loopback TCP <-> Agent TLS WebSocket Tunnel Slot
    // -------------------------------------------------------------------------

    private sealed class AgentTunnelSlot(string ruleId, AgentTunnelService owner) : IDisposable
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly ConcurrentDictionary<int, TcpClient> _activeClients = new();
        private int _nextConnId;

        private CancellationTokenSource? _sessionCts;
        private TcpListener? _listener;
        private Task? _loopTask;

        public string RuleId { get; } = ruleId;
        public string Host { get; private set; } = string.Empty;
        public string RuleName { get; private set; } = string.Empty;
        public int LocalPort { get; private set; }
        public int RemotePort { get; private set; }
        public bool PreferHttps { get; private set; }
        public BridgeState State { get; private set; } = BridgeState.Disconnected;
        public string StatusDetail { get; private set; } = "Disconnected";
        public DateTime? ConnectedSince { get; private set; }
        public EndpointStatus? LastEndpointStatus { get; private set; }
        public string? LastError { get; private set; }

        private PcProfile? _profile;
        private bool _autoReconnect = true;

        public TunnelRuntimeState ToRuntimeState() => new(
            RuleId, Host, LocalPort, RemotePort, State, StatusDetail, ConnectedSince, LastEndpointStatus, LastError);

        public async Task StartAsync(
            PcProfile profile,
            int localPort,
            int remotePort,
            string ruleName,
            bool preferHttps,
            bool autoReconnect)
        {
            await _gate.WaitAsync();
            try
            {
                await StopInternalAsync(emitDisconnected: false);

                _profile = profile;
                Host = $"agent:{profile.HostIp.Trim()}:{profile.EffectiveAgentPort}";
                LocalPort = localPort;
                RemotePort = remotePort;
                RuleName = ruleName;
                PreferHttps = preferHttps;
                _autoReconnect = autoReconnect;
                LastError = null;

                if (!ValidateInputs(profile, localPort, remotePort, out string validationError))
                {
                    LastError = validationError;
                    owner.EmitLog(LogLevel.Error, $"[{ruleName}] {validationError}");
                    SetState(BridgeState.Error, validationError);
                    return;
                }

                _sessionCts = new CancellationTokenSource();
                CancellationToken ct = _sessionCts.Token;
                _loopTask = Task.Run(() => RunSessionLoopAsync(profile, ct), CancellationToken.None);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task StopAsync(bool emitDisconnected, string? reason)
        {
            await _gate.WaitAsync();
            try
            {
                if (!string.IsNullOrWhiteSpace(reason) && State != BridgeState.Disconnected)
                    owner.EmitLog(LogLevel.Info, $"[{RuleName}] {reason}");
                await StopInternalAsync(emitDisconnected);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task ProbeNowAsync()
        {
            if (State is not (BridgeState.TunnelOnly or BridgeState.Ready)) return;
            CancellationToken ct = _sessionCts?.Token ?? CancellationToken.None;
            try
            {
                EndpointStatus status = await owner._monitor.ProbeAsync(LocalPort, ct, PreferHttps);
                ApplyProbeResult(status);
            }
            catch (OperationCanceledException) { }
        }

        private async Task RunSessionLoopAsync(PcProfile profile, CancellationToken ct)
        {
            int attempt = 0;
            int[] backoffSeconds = [2, 4, 8, 12];

            while (!ct.IsCancellationRequested)
            {
                attempt++;
                bool isRetry = attempt > 1;
                SetState(
                    isRetry ? BridgeState.Reconnecting : BridgeState.Connecting,
                    isRetry ? $"Reconnecting Agent tunnel (attempt {attempt})…" : $"Connecting to Agent on {profile.HostIp}…");

                if (TcpPortChecker.IsLoopbackPortOccupied(LocalPort))
                {
                    string msg = $"Local port {LocalPort} is already in use.";
                    LastError = msg;
                    owner.EmitLog(LogLevel.Error, $"[{RuleName}] {msg}");
                    SetState(BridgeState.Error, msg);
                    return;
                }

                // Verify Agent reachability + pinned TLS + Bearer auth before binding the local port
                var infoRes = await owner._agentClient.GetInfoAsync(profile, ct, timeoutMs: 5000);
                if (ct.IsCancellationRequested)
                    return;

                if (!infoRes.Success)
                {
                    string reason = string.IsNullOrWhiteSpace(infoRes.Error) ? "PC Control Agent unreachable" : infoRes.Error;
                    owner.EmitLog(LogLevel.Error, $"[{RuleName}] {reason}");

                    if (!_autoReconnect || infoRes.Unauthorized || infoRes.ThumbprintMismatch)
                    {
                        LastError = reason;
                        SetState(BridgeState.Error, reason);
                        return;
                    }

                    int delay = backoffSeconds[Math.Min(attempt - 1, backoffSeconds.Length - 1)];
                    SetState(BridgeState.Reconnecting, $"{reason} — retrying in {delay}s…");
                    try { await Task.Delay(TimeSpan.FromSeconds(delay), ct); }
                    catch (OperationCanceledException) { return; }
                    continue;
                }

                TcpListener? listener = null;
                CancellationTokenSource? acceptCts = null;

                try
                {
                    listener = new TcpListener(IPAddress.Loopback, LocalPort);
                    listener.Server.ExclusiveAddressUse = true;
                    listener.Start();
                    _listener = listener;

                    acceptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    Task acceptTask = Task.Run(() => AcceptLoopAsync(listener, profile, acceptCts.Token), CancellationToken.None);

                    attempt = 0;
                    ConnectedSince = DateTime.Now;
                    LastError = null;
                    owner.EmitLog(LogLevel.Success,
                        $"[{RuleName}] Active (Agent TLS 1.3): 127.0.0.1:{LocalPort} → {profile.HostIp}:127.0.0.1:{RemotePort}");
                    SetState(BridgeState.TunnelOnly, "Agent tunnel active • Probing service…");

                    bool loggedReady = false;
                    int standbyTicksSinceAgentPing = 0;
                    string? dropReason = null;

                    while (!ct.IsCancellationRequested && !acceptTask.IsCompleted)
                    {
                        EndpointStatus status = await owner._monitor.ProbeAsync(LocalPort, ct, PreferHttps);
                        if (ct.IsCancellationRequested || acceptTask.IsCompleted) break;

                        if (status.IsHealthy)
                        {
                            standbyTicksSinceAgentPing = 0;
                            if (!loggedReady)
                            {
                                loggedReady = true;
                                string label = status.ModelName ?? status.ServiceName ?? "Service";
                                owner.EmitLog(LogLevel.Success, $"[{RuleName}] Ready ({label}, {status.LatencyMs} ms)");
                            }
                        }
                        else
                        {
                            if (loggedReady)
                            {
                                loggedReady = false;
                                owner.EmitLog(LogLevel.Info, $"[{RuleName}] Service standby (Agent tunnel still active)");
                            }

                            standbyTicksSinceAgentPing++;
                            if (standbyTicksSinceAgentPing >= 3)
                            {
                                standbyTicksSinceAgentPing = 0;
                                var health = await owner._agentClient.GetHealthAsync(
                                    profile.HostIp.Trim(),
                                    profile.EffectiveAgentPort,
                                    profile.Agent.NormalizedThumbprint,
                                    ct,
                                    timeoutMs: 2500);
                                if (!health.Success)
                                {
                                    dropReason = string.IsNullOrWhiteSpace(health.Error)
                                        ? "Agent connection lost"
                                        : health.Error;
                                    break;
                                }
                            }
                        }

                        ApplyProbeResult(status);

                        int pollMs = owner._isWindowVisible ? 4500 : 12000;
                        int elapsed = 0;
                        while (elapsed < pollMs && !ct.IsCancellationRequested && !acceptTask.IsCompleted)
                        {
                            await Task.Delay(250, ct);
                            elapsed += 250;
                            if (owner._isWindowVisible && elapsed >= 4500) break;
                        }
                    }

                    acceptCts.Cancel();
                    StopListenerAndClients(listener);
                    try { await acceptTask.WaitAsync(TimeSpan.FromMilliseconds(800)); } catch { }

                    if (ct.IsCancellationRequested)
                        return;

                    ConnectedSince = null;
                    LastEndpointStatus = null;
                    dropReason ??= "Agent tunnel listener stopped";
                    owner.EmitLog(LogLevel.Warning, $"[{RuleName}] {dropReason}");

                    if (!_autoReconnect)
                    {
                        LastError = dropReason;
                        SetState(BridgeState.Error, dropReason);
                        return;
                    }

                    attempt = 1;
                    SetState(BridgeState.Reconnecting, "Agent connection lost — reconnecting in 2s…");
                    await Task.Delay(TimeSpan.FromSeconds(2), ct);
                }
                catch (OperationCanceledException)
                {
                    StopListenerAndClients(listener);
                    return;
                }
                catch (Exception ex)
                {
                    StopListenerAndClients(listener);
                    LastError = ex.Message;
                    owner.EmitLog(LogLevel.Error, $"[{RuleName}] Agent tunnel error: {ex.Message}");

                    if (!_autoReconnect)
                    {
                        SetState(BridgeState.Error, ex.Message);
                        return;
                    }

                    int delay = backoffSeconds[Math.Min(Math.Max(attempt - 1, 0), backoffSeconds.Length - 1)];
                    SetState(BridgeState.Reconnecting, $"Error: {ex.Message} — retrying in {delay}s…");
                    try { await Task.Delay(TimeSpan.FromSeconds(delay), ct); }
                    catch (OperationCanceledException) { return; }
                }
                finally
                {
                    acceptCts?.Dispose();
                    if (ReferenceEquals(_listener, listener))
                        _listener = null;
                }
            }
        }

        private async Task AcceptLoopAsync(TcpListener listener, PcProfile profile, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(ct);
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
                    break;
                }

                int connId = Interlocked.Increment(ref _nextConnId);
                _activeClients[connId] = client;
                _ = Task.Run(() => ProxyTcpClientOverWebSocketAsync(connId, client, profile, ct), CancellationToken.None);
            }
        }

        private async Task ProxyTcpClientOverWebSocketAsync(
            int connId,
            TcpClient tcpClient,
            PcProfile profile,
            CancellationToken ct)
        {
            ClientWebSocket? ws = null;
            using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            try
            {
                tcpClient.NoDelay = true;
                ws = AgentClient.CreatePinnedWebSocket(profile);
                Uri wsUri = AgentClient.BuildAgentWebSocketUri(profile, AgentRoutes.WsTunnel, $"port={RemotePort}");

                using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(connCts.Token);
                connectTimeout.CancelAfter(TimeSpan.FromSeconds(6));
                await ws.ConnectAsync(wsUri, connectTimeout.Token);

                NetworkStream netStream = tcpClient.GetStream();

                Task tcpToWs = PumpTcpToWebSocketAsync(netStream, ws, connCts.Token);
                Task wsToTcp = PumpWebSocketToTcpAsync(ws, netStream, connCts.Token);

                await Task.WhenAny(tcpToWs, wsToTcp);
                connCts.Cancel();

                try { await Task.WhenAll(tcpToWs, wsToTcp).WaitAsync(TimeSpan.FromMilliseconds(500)); } catch { }
            }
            catch
            {
                // Individual stream disconnect or remote port refused -> close local socket cleanly
            }
            finally
            {
                _activeClients.TryRemove(connId, out _);

                if (ws is not null)
                {
                    try
                    {
                        if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                        {
                            using var closeCts = new CancellationTokenSource(300);
                            await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "eof", closeCts.Token);
                        }
                    }
                    catch { }
                    ws.Dispose();
                }

                try { tcpClient.Close(); } catch { }
                tcpClient.Dispose();
            }
        }

        private static async Task PumpTcpToWebSocketAsync(NetworkStream stream, ClientWebSocket ws, CancellationToken ct)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(32768);
            try
            {
                while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
                    if (read <= 0)
                        break;

                    await ws.SendAsync(buffer.AsMemory(0, read), WebSocketMessageType.Binary, endOfMessage: true, ct);
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (SocketException) { }
            catch (WebSocketException) { }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private static async Task PumpWebSocketToTcpAsync(ClientWebSocket ws, NetworkStream stream, CancellationToken ct)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(32768);
            try
            {
                while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    ValueWebSocketReceiveResult result = await ws.ReceiveAsync(buffer.AsMemory(), ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                        break;

                    if (result.Count > 0)
                        await stream.WriteAsync(buffer.AsMemory(0, result.Count), ct);
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (SocketException) { }
            catch (WebSocketException) { }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private void ApplyProbeResult(EndpointStatus status)
        {
            LastEndpointStatus = status;
            if (status.IsHealthy)
            {
                string summary = !string.IsNullOrWhiteSpace(status.ModelName)
                    ? status.ModelName
                    : (status.ServiceName ?? "Ready");
                SetState(BridgeState.Ready, summary);
            }
            else if (status.IsReachable)
            {
                SetState(BridgeState.TunnelOnly, $"Service warning: {status.StatusMessage}");
            }
            else
            {
                SetState(BridgeState.TunnelOnly, $"Listening on 127.0.0.1:{LocalPort} • Standby");
            }
        }

        private void StopListenerAndClients(TcpListener? listener)
        {
            if (listener is not null)
            {
                try { listener.Stop(); } catch { }
            }

            foreach (var kv in _activeClients)
            {
                if (_activeClients.TryRemove(kv.Key, out var client))
                {
                    try { client.Close(); } catch { }
                    try { client.Dispose(); } catch { }
                }
            }
        }

        private async Task StopInternalAsync(bool emitDisconnected)
        {
            CancellationTokenSource? cts = _sessionCts;
            _sessionCts = null;
            if (cts is not null)
            {
                try { await cts.CancelAsync(); } catch { }
            }

            StopListenerAndClients(_listener);
            _listener = null;

            if (_loopTask is not null)
            {
                try { await _loopTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
                _loopTask = null;
            }

            cts?.Dispose();
            ConnectedSince = null;
            LastEndpointStatus = null;

            if (emitDisconnected)
                SetState(BridgeState.Disconnected, "Disconnected");
        }

        private void SetState(BridgeState state, string detail)
        {
            State = state;
            StatusDetail = detail;
            owner.RaiseStateChanged();
        }

        public void Dispose()
        {
            try { _sessionCts?.Cancel(); } catch { }
            StopListenerAndClients(_listener);
            _sessionCts?.Dispose();
            _gate.Dispose();
        }
    }
}
