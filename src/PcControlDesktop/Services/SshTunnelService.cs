using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using PcControlDesktop.Interop;
using PcControlDesktop.Models;

namespace PcControlDesktop.Services;

/// <summary>
/// Manages multiple independent loopback SSH port-forwarding tunnels simultaneously inside a single
/// Windows Kernel Job Object (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE) so toggling any individual rule
/// never drops other active tunnels, and exiting/crashing leaves zero orphaned ssh.exe processes.
/// </summary>
public sealed partial class SshTunnelService : IDisposable
{
    private readonly ChildProcessJob _job = new();
    private readonly EndpointMonitorService _monitor = new();
    private readonly ConcurrentDictionary<string, TunnelSlot> _slots = new(StringComparer.OrdinalIgnoreCase);

    private volatile bool _isWindowVisible = true;
    private bool _disposed;

    public event Action? StateChanged;
    public event Action<LogEntry>? LogAdded;

    [GeneratedRegex(@"^channel \d+: open failed: connect failed", RegexOptions.IgnoreCase)]
    private static partial Regex BenignForwardRefusedRegex();

    public void SetWindowVisible(bool visible) => _isWindowVisible = visible;

    public IReadOnlyDictionary<string, TunnelRuntimeState> GetSnapshot()
    {
        var dict = new Dictionary<string, TunnelRuntimeState>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in _slots)
            dict[kv.Key] = kv.Value.ToRuntimeState();
        return dict;
    }

    public TunnelRuntimeState? GetRuleState(string ruleId)
        => _slots.TryGetValue(ruleId, out TunnelSlot? slot) ? slot.ToRuntimeState() : null;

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

    public static string BuildOpenCodeSnippet(int localPort, string? detectedModelName, bool useHttps = false)
    {
        string scheme = useHttps ? "https" : "http";
        string modelId = !string.IsNullOrWhiteSpace(detectedModelName) ? detectedModelName : "local-model";
        var snippet = new Dictionary<string, object>
        {
            ["$schema"] = "https://opencode.ai/config.json",
            ["provider"] = new Dictionary<string, object>
            {
                ["pccontrol-bridge"] = new Dictionary<string, object>
                {
                    ["npm"] = "@ai-sdk/openai-compatible",
                    ["name"] = "Local LLM (PC Control SSH Bridge)",
                    ["options"] = new Dictionary<string, object>
                    {
                        ["baseURL"] = $"{scheme}://127.0.0.1:{localPort}/v1",
                        ["apiKey"] = "local"
                    },
                    ["models"] = new Dictionary<string, object>
                    {
                        [modelId] = new Dictionary<string, object>
                        {
                            ["name"] = modelId
                        }
                    }
                }
            }
        };

        return JsonSerializer.Serialize(snippet, new JsonSerializerOptions { WriteIndented = true });
    }

    public static bool ValidateInputs(string host, int localPort, int remotePort, out string error)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            error = "SSH Host cannot be empty.";
            return false;
        }

        if (host.StartsWith('-') || host.IndexOfAny([' ', '\t', '\r', '\n', ';', '&', '|']) >= 0)
        {
            error = "SSH Host contains invalid characters.";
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

    public static string? FindLocalPortConflict(IEnumerable<PortForwardRule> rules, int localPort, string? excludeRuleId = null)
    {
        var clash = rules.FirstOrDefault(r =>
            r.LocalPort == localPort &&
            (excludeRuleId is null || !r.Id.Equals(excludeRuleId, StringComparison.OrdinalIgnoreCase)));
        return clash is null ? null : $"Local port {localPort} is already assigned to '{clash.Name}'.";
    }

    public async Task ConnectRuleAsync(string sshHost, PortForwardRule rule, bool autoReconnect)
    {
        if (_disposed) return;

        TunnelSlot slot = _slots.GetOrAdd(rule.Id, id => new TunnelSlot(id, this));
        await slot.StartAsync(sshHost.Trim(), rule.LocalPort, rule.RemotePort, rule.Name, rule.UseHttps, autoReconnect);
    }

    public async Task DisconnectRuleAsync(string ruleId, string? reason = null)
    {
        if (_slots.TryGetValue(ruleId, out TunnelSlot? slot))
            await slot.StopAsync(emitDisconnected: true, reason: reason);
    }

    public async Task RemoveRuleAsync(string ruleId)
    {
        if (_slots.TryRemove(ruleId, out TunnelSlot? slot))
        {
            await slot.StopAsync(emitDisconnected: false, reason: "Rule removed.");
            slot.Dispose();
            RaiseStateChanged();
        }
    }

    public async Task ConnectAllEnabledAsync(string sshHost, IReadOnlyList<PortForwardRule> rules, bool autoReconnect)
    {
        if (_disposed) return;

        var enabled = rules.Where(r => r.Enabled).ToList();
        if (enabled.Count == 0) return;

        // Ensure unique local ports across enabled rules before launching
        var seenLocal = new HashSet<int>();
        var tasks = new List<Task>();
        foreach (var rule in enabled)
        {
            if (!seenLocal.Add(rule.LocalPort))
            {
                EmitLog(LogLevel.Error, $"Skipped '{rule.Name}': duplicate local port {rule.LocalPort}.");
                continue;
            }
            tasks.Add(ConnectRuleAsync(sshHost, rule, autoReconnect));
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
        if (_slots.TryGetValue(ruleId, out TunnelSlot? slot))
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
        _job.Dispose();
    }

    // -------------------------------------------------------------------------
    // Per-Rule Independent Tunnel Slot
    // -------------------------------------------------------------------------

    private sealed class TunnelSlot(string ruleId, SshTunnelService owner) : IDisposable
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private CancellationTokenSource? _sessionCts;
        private Process? _sshProcess;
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

        private bool _autoReconnect = true;

        public TunnelRuntimeState ToRuntimeState() => new(
            RuleId, Host, LocalPort, RemotePort, State, StatusDetail, ConnectedSince, LastEndpointStatus, LastError);

        public async Task StartAsync(string sshHost, int localPort, int remotePort, string ruleName, bool preferHttps, bool autoReconnect)
        {
            await _gate.WaitAsync();
            try
            {
                await StopInternalAsync(emitDisconnected: false);

                Host = sshHost;
                LocalPort = localPort;
                RemotePort = remotePort;
                RuleName = ruleName;
                PreferHttps = preferHttps;
                _autoReconnect = autoReconnect;
                LastError = null;

                if (!ValidateInputs(sshHost, localPort, remotePort, out string validationError))
                {
                    LastError = validationError;
                    owner.EmitLog(LogLevel.Error, $"[{ruleName}] {validationError}");
                    SetState(BridgeState.Error, validationError, null);
                    return;
                }

                _sessionCts = new CancellationTokenSource();
                CancellationToken ct = _sessionCts.Token;
                _loopTask = Task.Run(() => RunSessionLoopAsync(ct), ct);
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

        private async Task RunSessionLoopAsync(CancellationToken ct)
        {
            int attempt = 0;
            int[] backoffSeconds = [2, 4, 8, 12];

            while (!ct.IsCancellationRequested)
            {
                attempt++;
                bool isRetry = attempt > 1;
                SetState(
                    isRetry ? BridgeState.Reconnecting : BridgeState.Connecting,
                    isRetry ? $"Reconnecting (attempt {attempt})…" : $"Connecting to {Host}…",
                    null);

                if (TcpPortChecker.IsLoopbackPortOccupied(LocalPort))
                {
                    string msg = $"Local port {LocalPort} is already in use.";
                    LastError = msg;
                    owner.EmitLog(LogLevel.Error, $"[{RuleName}] {msg}");
                    SetState(BridgeState.Error, msg, null);
                    return;
                }

                string sshPath = PowerController.ResolveSshExecutable();
                if (!File.Exists(sshPath) && !sshPath.Equals("ssh.exe", StringComparison.OrdinalIgnoreCase))
                {
                    string msg = "Windows OpenSSH client (ssh.exe) not found.";
                    LastError = msg;
                    owner.EmitLog(LogLevel.Error, $"[{RuleName}] {msg}");
                    SetState(BridgeState.Error, msg, null);
                    return;
                }

                var psi = new ProcessStartInfo
                {
                    FileName = sshPath,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    RedirectStandardInput = true
                };

                psi.ArgumentList.Add("-N");
                psi.ArgumentList.Add("-T");
                psi.ArgumentList.Add("-o");
                psi.ArgumentList.Add("RemoteCommand=none");
                psi.ArgumentList.Add("-o");
                psi.ArgumentList.Add("RequestTTY=no");
                psi.ArgumentList.Add("-o");
                psi.ArgumentList.Add("BatchMode=yes");
                psi.ArgumentList.Add("-o");
                psi.ArgumentList.Add("ExitOnForwardFailure=yes");
                psi.ArgumentList.Add("-o");
                psi.ArgumentList.Add("ServerAliveInterval=15");
                psi.ArgumentList.Add("-o");
                psi.ArgumentList.Add("ServerAliveCountMax=3");
                psi.ArgumentList.Add("-o");
                psi.ArgumentList.Add("ConnectTimeout=8");
                psi.ArgumentList.Add("-o");
                psi.ArgumentList.Add("StrictHostKeyChecking=accept-new");
                psi.ArgumentList.Add("-L");
                psi.ArgumentList.Add($"127.0.0.1:{LocalPort}:127.0.0.1:{RemotePort}");
                psi.ArgumentList.Add(Host);

                owner.EmitLog(LogLevel.Info, $"[{RuleName}] ssh -N -T -L 127.0.0.1:{LocalPort}:127.0.0.1:{RemotePort} {Host}");

                string? lastErr = null;
                Process? proc = null;

                try
                {
                    proc = Process.Start(psi);
                    if (proc is null)
                        throw new InvalidOperationException("Failed to start ssh.exe.");

                    _sshProcess = proc;
                    owner._job.TryAddProcess(proc);
                    try { proc.StandardInput.Close(); } catch { }

                    _ = Task.Run(() => ReadStreamLoopAsync(proc.StandardOutput, isError: false, _ => { }, ct), ct);
                    _ = Task.Run(() => ReadStreamLoopAsync(proc.StandardError, isError: true, line =>
                    {
                        if (!BenignForwardRefusedRegex().IsMatch(line))
                        {
                            lastErr = line;
                            owner.EmitLog(LogLevel.Warning, $"[{RuleName}] ssh: {line}");
                        }
                    }, ct), ct);

                    bool bound = false;
                    var deadline = Stopwatch.StartNew();
                    while (!ct.IsCancellationRequested && !proc.HasExited && deadline.Elapsed < TimeSpan.FromSeconds(12))
                    {
                        if (TcpPortChecker.IsProcessListeningOnLoopbackPort(proc.Id, LocalPort))
                        {
                            bound = true;
                            break;
                        }
                        await Task.Delay(150, ct);
                    }

                    if (ct.IsCancellationRequested)
                    {
                        KillProcessSafely(proc);
                        return;
                    }

                    if (!bound)
                    {
                        string reason = !string.IsNullOrWhiteSpace(lastErr)
                            ? lastErr
                            : (proc.HasExited ? $"SSH exited early (code {proc.ExitCode})" : "Timed out binding port forward");

                        KillProcessSafely(proc);
                        owner.EmitLog(LogLevel.Error, $"[{RuleName}] {reason}");

                        if (!_autoReconnect)
                        {
                            LastError = reason;
                            SetState(BridgeState.Error, reason, null);
                            return;
                        }

                        int delay = backoffSeconds[Math.Min(attempt - 1, backoffSeconds.Length - 1)];
                        SetState(BridgeState.Reconnecting, $"{reason} — retrying in {delay}s…", null);
                        await Task.Delay(TimeSpan.FromSeconds(delay), ct);
                        continue;
                    }

                    attempt = 0;
                    ConnectedSince = DateTime.Now;
                    LastError = null;
                    owner.EmitLog(LogLevel.Success, $"[{RuleName}] Active: 127.0.0.1:{LocalPort} → {Host}:127.0.0.1:{RemotePort}");
                    SetState(BridgeState.TunnelOnly, "Tunnel active • Probing service…", null);

                    bool loggedReady = false;
                    while (!ct.IsCancellationRequested && !proc.HasExited)
                    {
                        EndpointStatus status = await owner._monitor.ProbeAsync(LocalPort, ct, PreferHttps);
                        if (proc.HasExited || ct.IsCancellationRequested) break;

                        if (status.IsHealthy && !loggedReady)
                        {
                            loggedReady = true;
                            string label = status.ModelName ?? status.ServiceName ?? "Service";
                            owner.EmitLog(LogLevel.Success, $"[{RuleName}] Ready ({label}, {status.LatencyMs} ms)");
                        }
                        else if (!status.IsHealthy && loggedReady)
                        {
                            loggedReady = false;
                            owner.EmitLog(LogLevel.Info, $"[{RuleName}] Service standby (tunnel still active)");
                        }

                        ApplyProbeResult(status);

                        int pollMs = owner._isWindowVisible ? 4500 : 12000;
                        int elapsed = 0;
                        while (elapsed < pollMs && !ct.IsCancellationRequested && !proc.HasExited)
                        {
                            await Task.Delay(250, ct);
                            elapsed += 250;
                            if (owner._isWindowVisible && elapsed >= 4500) break;
                        }
                    }

                    if (ct.IsCancellationRequested)
                    {
                        KillProcessSafely(proc);
                        return;
                    }

                    ConnectedSince = null;
                    LastEndpointStatus = null;
                    string dropReason = !string.IsNullOrWhiteSpace(lastErr)
                        ? lastErr
                        : $"Tunnel dropped (exit code {proc.ExitCode})";

                    owner.EmitLog(LogLevel.Warning, $"[{RuleName}] {dropReason}");

                    if (!_autoReconnect)
                    {
                        LastError = dropReason;
                        SetState(BridgeState.Error, dropReason, null);
                        return;
                    }

                    attempt = 1;
                    SetState(BridgeState.Reconnecting, "Connection lost — reconnecting in 2s…", null);
                    await Task.Delay(TimeSpan.FromSeconds(2), ct);
                }
                catch (OperationCanceledException)
                {
                    KillProcessSafely(proc);
                    return;
                }
                catch (Exception ex)
                {
                    KillProcessSafely(proc);
                    LastError = ex.Message;
                    owner.EmitLog(LogLevel.Error, $"[{RuleName}] Error: {ex.Message}");

                    if (!_autoReconnect)
                    {
                        SetState(BridgeState.Error, ex.Message, null);
                        return;
                    }

                    int delay = backoffSeconds[Math.Min(Math.Max(attempt - 1, 0), backoffSeconds.Length - 1)];
                    SetState(BridgeState.Reconnecting, $"Error: {ex.Message} — retrying in {delay}s…", null);
                    try { await Task.Delay(TimeSpan.FromSeconds(delay), ct); }
                    catch (OperationCanceledException) { return; }
                }
                finally
                {
                    if (ReferenceEquals(_sshProcess, proc)) _sshProcess = null;
                    proc?.Dispose();
                }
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
                SetState(BridgeState.Ready, summary, status);
            }
            else if (status.IsReachable)
            {
                SetState(BridgeState.TunnelOnly, $"Service warning: {status.StatusMessage}", status);
            }
            else
            {
                SetState(BridgeState.TunnelOnly, $"Listening on 127.0.0.1:{LocalPort} • Standby", status);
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

            KillProcessSafely(_sshProcess);
            _sshProcess = null;

            if (_loopTask is not null)
            {
                try { await _loopTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
                _loopTask = null;
            }

            cts?.Dispose();
            ConnectedSince = null;
            LastEndpointStatus = null;

            if (emitDisconnected)
                SetState(BridgeState.Disconnected, "Disconnected", null);
        }

        private void SetState(BridgeState state, string detail, EndpointStatus? status)
        {
            State = state;
            StatusDetail = detail;
            owner.RaiseStateChanged();
        }

        private static async Task ReadStreamLoopAsync(StreamReader reader, bool isError, Action<string> onLine, CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    string? line = await reader.ReadLineAsync(ct);
                    if (line is null) break;
                    string trimmed = line.Trim();
                    if (trimmed.Length > 0 && isError) onLine(trimmed);
                }
            }
            catch { }
        }

        private static void KillProcessSafely(Process? proc)
        {
            if (proc is null) return;
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(1200);
                }
            }
            catch { }
        }

        public void Dispose()
        {
            try { _sessionCts?.Cancel(); } catch { }
            KillProcessSafely(_sshProcess);
            _sessionCts?.Dispose();
            _gate.Dispose();
        }
    }
}
