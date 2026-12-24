using System.Collections.Concurrent;
using PcControlDesktop.Models;

namespace PcControlDesktop.Services;

/// <summary>
/// Unified loopback bridge router that transparently dispatches port-forwarding rules to
/// <see cref="AgentTunnelService"/> (TLS 1.3 WebSocket) when the active host profile uses Agent mode,
/// or <see cref="SshTunnelService"/> (OpenSSH <c>-L</c>) when using SSH fallback.
/// </summary>
public sealed class BridgeTunnelRouter : IDisposable
{
    private readonly AgentTunnelService _agentTunnel;
    private readonly SshTunnelService _sshTunnel;
    private readonly ConcurrentDictionary<string, HostConnectionMode> _ruleTransport = new(StringComparer.OrdinalIgnoreCase);
    private readonly bool _ownsChildren;
    private bool _disposed;

    public event Action? StateChanged;
    public event Action<LogEntry>? LogAdded;

    public AgentTunnelService AgentTunnel => _agentTunnel;
    public SshTunnelService SshTunnel => _sshTunnel;

    public BridgeTunnelRouter(AgentTunnelService? agentTunnel = null, SshTunnelService? sshTunnel = null)
    {
        _ownsChildren = agentTunnel is null && sshTunnel is null;
        _agentTunnel = agentTunnel ?? new AgentTunnelService();
        _sshTunnel = sshTunnel ?? new SshTunnelService();

        _agentTunnel.StateChanged += OnChildStateChanged;
        _sshTunnel.StateChanged += OnChildStateChanged;
        _agentTunnel.LogAdded += OnChildLogAdded;
        _sshTunnel.LogAdded += OnChildLogAdded;
    }

    public void SetWindowVisible(bool visible)
    {
        _agentTunnel.SetWindowVisible(visible);
        _sshTunnel.SetWindowVisible(visible);
    }

    public bool IsUsingAgentTunnel => _agentTunnel.AnyRunningOrBusy;

    public string ActiveTransportLabel
    {
        get
        {
            bool agent = _agentTunnel.AnyRunningOrBusy;
            bool ssh = _sshTunnel.AnyRunningOrBusy;
            if (agent && ssh) return "Agent TLS 1.3 + OpenSSH";
            if (agent) return "Agent TLS 1.3";
            return "OpenSSH";
        }
    }

    public IReadOnlyDictionary<string, TunnelRuntimeState> GetSnapshot()
    {
        var merged = new Dictionary<string, TunnelRuntimeState>(StringComparer.OrdinalIgnoreCase);

        foreach (var kv in _sshTunnel.GetSnapshot())
            merged[kv.Key] = kv.Value;

        foreach (var kv in _agentTunnel.GetSnapshot())
        {
            if (!merged.TryGetValue(kv.Key, out var existing))
            {
                merged[kv.Key] = kv.Value;
                continue;
            }

            if (_ruleTransport.TryGetValue(kv.Key, out var preferred))
            {
                if (preferred == HostConnectionMode.Agent)
                    merged[kv.Key] = kv.Value;
            }
            else if (kv.Value.IsActive || kv.Value.IsBusy || (!existing.IsActive && !existing.IsBusy))
            {
                merged[kv.Key] = kv.Value;
            }
        }

        return merged;
    }

    public TunnelRuntimeState? GetRuleState(string ruleId)
    {
        if (_ruleTransport.TryGetValue(ruleId, out var mode))
        {
            return mode == HostConnectionMode.Agent
                ? _agentTunnel.GetRuleState(ruleId)
                : _sshTunnel.GetRuleState(ruleId);
        }

        return _agentTunnel.GetRuleState(ruleId) ?? _sshTunnel.GetRuleState(ruleId);
    }

    public int ActiveCount => GetSnapshot().Values.Count(s => s.IsActive);
    public int ReadyCount => GetSnapshot().Values.Count(s => s.State == BridgeState.Ready);
    public int BusyCount => GetSnapshot().Values.Count(s => s.IsBusy);
    public int ErrorCount => GetSnapshot().Values.Count(s => s.State == BridgeState.Error);
    public bool AnyRunningOrBusy => _agentTunnel.AnyRunningOrBusy || _sshTunnel.AnyRunningOrBusy;

    public BridgeState AggregateState
    {
        get
        {
            var values = GetSnapshot().Values;
            if (values.Any(s => s.State == BridgeState.Ready)) return BridgeState.Ready;
            if (values.Any(s => s.State == BridgeState.TunnelOnly)) return BridgeState.TunnelOnly;
            if (values.Any(s => s.IsBusy)) return BridgeState.Connecting;
            if (values.Any(s => s.State == BridgeState.Error)) return BridgeState.Error;
            return BridgeState.Disconnected;
        }
    }

    public TunnelRuntimeState? PrimaryActiveTunnel
        => GetSnapshot().Values
            .OrderBy(s => s.State == BridgeState.Ready ? 0 : (s.State == BridgeState.TunnelOnly ? 1 : 2))
            .ThenBy(s => s.LocalPort)
            .FirstOrDefault(s => s.IsActive);

    public async Task ConnectRuleAsync(
        PcProfile profile,
        string? sshHostOverride,
        PortForwardRule rule,
        bool autoReconnect)
    {
        if (_disposed) return;

        if (profile.UseAgent)
        {
            await _sshTunnel.DisconnectRuleAsync(rule.Id);
            _ruleTransport[rule.Id] = HostConnectionMode.Agent;
            await _agentTunnel.ConnectRuleAsync(profile, rule, autoReconnect);
        }
        else
        {
            await _agentTunnel.DisconnectRuleAsync(rule.Id);
            _ruleTransport[rule.Id] = HostConnectionMode.Ssh;
            string sshHost = !string.IsNullOrWhiteSpace(sshHostOverride)
                ? sshHostOverride.Trim()
                : profile.EffectiveSshTarget;
            await _sshTunnel.ConnectRuleAsync(sshHost, rule, autoReconnect);
        }
    }

    public async Task ConnectAllEnabledAsync(
        PcProfile profile,
        string? sshHostOverride,
        IReadOnlyList<PortForwardRule> rules,
        bool autoReconnect)
    {
        if (_disposed) return;

        if (profile.UseAgent)
        {
            if (_sshTunnel.AnyRunningOrBusy)
                await _sshTunnel.DisconnectAllAsync();

            foreach (var r in rules.Where(r => r.Enabled))
                _ruleTransport[r.Id] = HostConnectionMode.Agent;

            await _agentTunnel.ConnectAllEnabledAsync(profile, rules, autoReconnect);
        }
        else
        {
            if (_agentTunnel.AnyRunningOrBusy)
                await _agentTunnel.DisconnectAllAsync();

            foreach (var r in rules.Where(r => r.Enabled))
                _ruleTransport[r.Id] = HostConnectionMode.Ssh;

            string sshHost = !string.IsNullOrWhiteSpace(sshHostOverride)
                ? sshHostOverride.Trim()
                : profile.EffectiveSshTarget;
            await _sshTunnel.ConnectAllEnabledAsync(sshHost, rules, autoReconnect);
        }
    }

    public async Task ConnectRuleAsync(string sshHost, PortForwardRule rule, bool autoReconnect)
    {
        if (_disposed) return;
        await _agentTunnel.DisconnectRuleAsync(rule.Id);
        _ruleTransport[rule.Id] = HostConnectionMode.Ssh;
        await _sshTunnel.ConnectRuleAsync(sshHost, rule, autoReconnect);
    }

    public async Task ConnectAllEnabledAsync(string sshHost, IReadOnlyList<PortForwardRule> rules, bool autoReconnect)
    {
        if (_disposed) return;
        if (_agentTunnel.AnyRunningOrBusy)
            await _agentTunnel.DisconnectAllAsync();
        foreach (var r in rules.Where(r => r.Enabled))
            _ruleTransport[r.Id] = HostConnectionMode.Ssh;
        await _sshTunnel.ConnectAllEnabledAsync(sshHost, rules, autoReconnect);
    }

    public async Task DisconnectRuleAsync(string ruleId, string? reason = null)
    {
        await Task.WhenAll(
            _agentTunnel.DisconnectRuleAsync(ruleId, reason),
            _sshTunnel.DisconnectRuleAsync(ruleId, reason));
    }

    public async Task RemoveRuleAsync(string ruleId)
    {
        _ruleTransport.TryRemove(ruleId, out _);
        await Task.WhenAll(
            _agentTunnel.RemoveRuleAsync(ruleId),
            _sshTunnel.RemoveRuleAsync(ruleId));
    }

    public async Task DisconnectAllAsync(string? reason = null)
    {
        bool agentActive = _agentTunnel.AnyRunningOrBusy;
        bool sshActive = _sshTunnel.AnyRunningOrBusy;

        await Task.WhenAll(
            _agentTunnel.DisconnectAllAsync(agentActive ? reason : null),
            _sshTunnel.DisconnectAllAsync(sshActive && !agentActive ? reason : null));
    }

    public Task ProbeRuleNowAsync(string ruleId)
    {
        if (_ruleTransport.TryGetValue(ruleId, out var mode))
            return mode == HostConnectionMode.Agent
                ? _agentTunnel.ProbeRuleNowAsync(ruleId)
                : _sshTunnel.ProbeRuleNowAsync(ruleId);

        return Task.WhenAll(
            _agentTunnel.ProbeRuleNowAsync(ruleId),
            _sshTunnel.ProbeRuleNowAsync(ruleId));
    }

    public Task ProbeAllActiveAsync()
        => Task.WhenAll(
            _agentTunnel.ProbeAllActiveAsync(),
            _sshTunnel.ProbeAllActiveAsync());

    private void OnChildStateChanged() => StateChanged?.Invoke();
    private void OnChildLogAdded(LogEntry entry) => LogAdded?.Invoke(entry);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _agentTunnel.StateChanged -= OnChildStateChanged;
        _sshTunnel.StateChanged -= OnChildStateChanged;
        _agentTunnel.LogAdded -= OnChildLogAdded;
        _sshTunnel.LogAdded -= OnChildLogAdded;

        if (_ownsChildren)
        {
            _agentTunnel.Dispose();
            _sshTunnel.Dispose();
        }
    }
}
