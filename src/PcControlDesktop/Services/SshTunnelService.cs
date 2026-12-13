using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using PcControlDesktop.Interop;
using PcControlDesktop.Models;

namespace PcControlDesktop.Services;

public sealed partial class SshTunnelService : IDisposable
{
    private readonly ChildProcessJob _job = new();
    private readonly EndpointMonitorService _monitor = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    private CancellationTokenSource? _sessionCts;
    private Process? _sshProcess;
    private Task? _monitorTask;

    private string _activeHost = string.Empty;
    private int _activeLocalPort = 18080;
    private int _activeRemotePort = 18080;
    private bool _autoReconnect = true;
    private volatile bool _isWindowVisible = true;
    private bool _disposed;

    public BridgeState State { get; private set; } = BridgeState.Disconnected;
    public string StatusDetail { get; private set; } = "Encrypted OpenSSH • Ready to connect";
    public string? LastError { get; private set; }
    public DateTime? ConnectedSince { get; private set; }
    public EndpointStatus? LastEndpointStatus { get; private set; }
    public int ActiveLocalPort => _activeLocalPort;
    public int ActiveRemotePort => _activeRemotePort;
    public string ActiveHost => _activeHost;
    public bool IsActive => State is BridgeState.TunnelOnly or BridgeState.Ready;
    public bool IsBusy => State is BridgeState.Connecting or BridgeState.Reconnecting;

    public event Action<BridgeState, string, EndpointStatus?>? StateChanged;
    public event Action<LogEntry>? LogAdded;

    [GeneratedRegex(@"^channel \d+: open failed: connect failed", RegexOptions.IgnoreCase)]
    private static partial Regex BenignForwardRefusedRegex();

    public void SetWindowVisible(bool visible) => _isWindowVisible = visible;

    public static string BuildOpenCodeSnippet(int localPort, string? detectedModelName)
    {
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
                        ["baseURL"] = $"http://127.0.0.1:{localPort}/v1",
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

    public async Task ConnectAsync(string sshHost, int localPort, int remotePort, bool autoReconnect)
    {
        await _gate.WaitAsync();
        try
        {
            await StopInternalAsync(emitDisconnected: false);

            sshHost = sshHost.Trim();
            if (!ValidateInputs(sshHost, localPort, remotePort, out string validationError))
            {
                LastError = validationError;
                EmitLog(LogLevel.Error, validationError);
                SetState(BridgeState.Error, validationError, null);
                return;
            }

            _activeHost = sshHost;
            _activeLocalPort = localPort;
            _activeRemotePort = remotePort;
            _autoReconnect = autoReconnect;
            LastError = null;

            _sessionCts = new CancellationTokenSource();
            CancellationToken ct = _sessionCts.Token;
            _monitorTask = Task.Run(() => RunSessionLoopAsync(ct), ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DisconnectAsync(string? reason = null)
    {
        await _gate.WaitAsync();
        try
        {
            if (State != BridgeState.Disconnected)
            {
                EmitLog(LogLevel.Info, reason ?? "Disconnecting SSH tunnel...");
            }
            await StopInternalAsync(emitDisconnected: true);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ProbeEndpointNowAsync()
    {
        if (State is not (BridgeState.TunnelOnly or BridgeState.Ready))
            return;

        CancellationToken ct = _sessionCts?.Token ?? CancellationToken.None;
        try
        {
            EndpointStatus status = await _monitor.ProbeAsync(_activeLocalPort, ct);
            ApplyProbeResult(status);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation
        }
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
                isRetry ? $"Reconnecting to {_activeHost} (attempt {attempt})..." : $"Establishing SSH tunnel to {_activeHost}...",
                null);

            if (TcpPortChecker.IsLoopbackPortOccupied(_activeLocalPort))
            {
                string msg = $"Local port {_activeLocalPort} is already in use by another app.";
                LastError = msg;
                EmitLog(LogLevel.Error, msg);
                SetState(BridgeState.Error, msg, null);
                return;
            }

            string sshPath = PowerController.ResolveSshExecutable();
            if (!File.Exists(sshPath) && !sshPath.Equals("ssh.exe", StringComparison.OrdinalIgnoreCase))
            {
                string msg = "Windows OpenSSH client (ssh.exe) was not found.";
                LastError = msg;
                EmitLog(LogLevel.Error, msg);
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
            psi.ArgumentList.Add($"127.0.0.1:{_activeLocalPort}:127.0.0.1:{_activeRemotePort}");
            psi.ArgumentList.Add(_activeHost);

            EmitLog(LogLevel.Info, $"ssh -N -T -L 127.0.0.1:{_activeLocalPort}:127.0.0.1:{_activeRemotePort} {_activeHost}");

            string? lastSshErrorLine = null;
            Process? proc = null;

            try
            {
                proc = Process.Start(psi);
                if (proc is null)
                    throw new InvalidOperationException("Failed to start ssh.exe process.");

                _sshProcess = proc;
                _job.TryAddProcess(proc);

                try { proc.StandardInput.Close(); } catch { }

                _ = Task.Run(() => ReadStreamLoopAsync(proc.StandardOutput, isError: false, _ => { }, ct), ct);
                _ = Task.Run(() => ReadStreamLoopAsync(proc.StandardError, isError: true, line =>
                {
                    if (!BenignForwardRefusedRegex().IsMatch(line))
                    {
                        lastSshErrorLine = line;
                        EmitLog(LogLevel.Warning, $"ssh: {line}");
                    }
                }, ct), ct);

                bool bound = false;
                var bindDeadline = Stopwatch.StartNew();
                while (!ct.IsCancellationRequested && !proc.HasExited && bindDeadline.Elapsed < TimeSpan.FromSeconds(12))
                {
                    if (TcpPortChecker.IsProcessListeningOnLoopbackPort(proc.Id, _activeLocalPort))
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
                    string reason = !string.IsNullOrWhiteSpace(lastSshErrorLine)
                        ? lastSshErrorLine
                        : (proc.HasExited
                            ? $"SSH exited early (code {proc.ExitCode})"
                            : "Timed out waiting for SSH port forward");

                    KillProcessSafely(proc);
                    EmitLog(LogLevel.Error, reason);

                    if (!_autoReconnect)
                    {
                        LastError = reason;
                        SetState(BridgeState.Error, reason, null);
                        return;
                    }

                    int delay = backoffSeconds[Math.Min(attempt - 1, backoffSeconds.Length - 1)];
                    SetState(BridgeState.Reconnecting, $"{reason} — retrying in {delay}s...", null);
                    await Task.Delay(TimeSpan.FromSeconds(delay), ct);
                    continue;
                }

                attempt = 0;
                ConnectedSince = DateTime.Now;
                LastError = null;
                EmitLog(LogLevel.Success, $"Encrypted SSH tunnel active: 127.0.0.1:{_activeLocalPort} → {_activeHost}:127.0.0.1:{_activeRemotePort}");
                SetState(BridgeState.TunnelOnly, "Tunnel active • Checking remote service...", null);

                bool loggedServiceReady = false;
                while (!ct.IsCancellationRequested && !proc.HasExited)
                {
                    EndpointStatus status = await _monitor.ProbeAsync(_activeLocalPort, ct);
                    if (proc.HasExited || ct.IsCancellationRequested) break;

                    if (status.IsHealthy && !loggedServiceReady)
                    {
                        loggedServiceReady = true;
                        string label = status.ModelName ?? status.ServiceName ?? "Remote service";
                        EmitLog(LogLevel.Success, $"Remote service ready ({label}, {status.LatencyMs} ms)");
                    }
                    else if (!status.IsHealthy && loggedServiceReady)
                    {
                        loggedServiceReady = false;
                        EmitLog(LogLevel.Info, "Remote service standby (SSH tunnel still active)");
                    }

                    ApplyProbeResult(status);

                    int pollMs = _isWindowVisible ? 4000 : 12000;
                    int elapsed = 0;
                    while (elapsed < pollMs && !ct.IsCancellationRequested && !proc.HasExited)
                    {
                        await Task.Delay(250, ct);
                        elapsed += 250;
                        if (_isWindowVisible && elapsed >= 4000) break;
                    }
                }

                if (ct.IsCancellationRequested)
                {
                    KillProcessSafely(proc);
                    return;
                }

                ConnectedSince = null;
                LastEndpointStatus = null;
                string dropReason = !string.IsNullOrWhiteSpace(lastSshErrorLine)
                    ? lastSshErrorLine
                    : $"SSH tunnel dropped (exit code {proc.ExitCode})";

                EmitLog(LogLevel.Warning, dropReason);

                if (!_autoReconnect)
                {
                    LastError = dropReason;
                    SetState(BridgeState.Error, dropReason, null);
                    return;
                }

                attempt = 1;
                SetState(BridgeState.Reconnecting, "Connection lost — reconnecting in 2s...", null);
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
                EmitLog(LogLevel.Error, $"Tunnel error: {ex.Message}");

                if (!_autoReconnect)
                {
                    SetState(BridgeState.Error, ex.Message, null);
                    return;
                }

                int delay = backoffSeconds[Math.Min(Math.Max(attempt - 1, 0), backoffSeconds.Length - 1)];
                SetState(BridgeState.Reconnecting, $"Error: {ex.Message} — retrying in {delay}s...", null);
                try { await Task.Delay(TimeSpan.FromSeconds(delay), ct); }
                catch (OperationCanceledException) { return; }
            }
            finally
            {
                if (ReferenceEquals(_sshProcess, proc))
                    _sshProcess = null;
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
                : (status.ServiceName ?? "Service Ready");
            SetState(BridgeState.Ready, $"Connected • {summary}", status);
        }
        else if (status.IsReachable)
        {
            SetState(BridgeState.TunnelOnly, $"Tunnel active • Service warning: {status.StatusMessage}", status);
        }
        else
        {
            SetState(BridgeState.TunnelOnly, $"Tunnel active • Waiting for service on {_activeHost}:{_activeRemotePort}", status);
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

        if (_monitorTask is not null)
        {
            try { await _monitorTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            _monitorTask = null;
        }

        cts?.Dispose();
        ConnectedSince = null;
        LastEndpointStatus = null;

        if (emitDisconnected)
            SetState(BridgeState.Disconnected, "Encrypted OpenSSH • Ready to connect", null);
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
                if (trimmed.Length > 0 && isError)
                    onLine(trimmed);
            }
        }
        catch
        {
            // Stream closed when ssh process exits
        }
    }

    private static void KillProcessSafely(Process? proc)
    {
        if (proc is null) return;
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(1500);
            }
        }
        catch { }
    }

    private void SetState(BridgeState state, string detail, EndpointStatus? status)
    {
        State = state;
        StatusDetail = detail;
        StateChanged?.Invoke(state, detail, status);
    }

    private void EmitLog(LogLevel level, string message)
        => LogAdded?.Invoke(new LogEntry(DateTime.Now, level, "Bridge", message));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _sessionCts?.Cancel(); } catch { }
        KillProcessSafely(_sshProcess);
        _sessionCts?.Dispose();
        _monitor.Dispose();
        _job.Dispose();
        _gate.Dispose();
    }
}
