using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using PcControl.Protocol;
using PcControlDesktop.Models;

namespace PcControlDesktop.Services;

public sealed record AgentHealthCheckResult(
    bool Success,
    long? LatencyMs,
    HealthResponse? Health,
    string? ObservedThumbprint,
    bool ThumbprintMismatch,
    string Error);

public sealed record AgentPairingStatusResult(
    bool Success,
    PairingStatusResponse? Status,
    string? ObservedThumbprint,
    string Error);

public sealed record AgentInfoQueryResult(
    bool Success,
    AgentInfoResponse? Info,
    long? LatencyMs,
    bool Unauthorized,
    bool ThumbprintMismatch,
    string Error);

/// <summary>
/// Pinned TLS 1.3 HTTP + WebSocket client for communicating with paired <c>PcControlAgent</c> instances.
/// Verifies the exact uppercase SHA-256 certificate thumbprint on every authenticated request and WebSocket,
/// and sends <c>Authorization: Bearer &lt;clientId&gt;.&lt;authToken&gt;</c>.
/// </summary>
public sealed class AgentClient : IDisposable
{
    public static AgentClient Shared { get; } = new();

    private readonly ConcurrentDictionary<string, HttpClient> _pinnedClients = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    // -------------------------------------------------------------------------
    // TLS Pinning & Connection Helpers
    // -------------------------------------------------------------------------

    internal static string ComputeCertSha256Thumbprint(X509Certificate? cert)
    {
        if (cert is null) return string.Empty;
        if (cert is X509Certificate2 c2)
            return c2.GetCertHashString(HashAlgorithmName.SHA256).ToUpperInvariant();
        using var copy = new X509Certificate2(cert);
        return copy.GetCertHashString(HashAlgorithmName.SHA256).ToUpperInvariant();
    }

    internal static bool ThumbprintsEqualConstantTime(string actualUpperHex, string expectedUpperHex)
    {
        if (string.IsNullOrEmpty(actualUpperHex) || string.IsNullOrEmpty(expectedUpperHex))
            return false;

        byte[] a = Encoding.ASCII.GetBytes(actualUpperHex);
        byte[] b = Encoding.ASCII.GetBytes(expectedUpperHex);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    internal static Uri BuildAgentUri(string hostIp, int port, string route, string? query = null)
    {
        string safeHost = (hostIp ?? string.Empty).Trim();
        if (safeHost.Contains(':') && !safeHost.StartsWith('['))
            safeHost = $"[{safeHost}]";
        int safePort = port is >= 1 and <= 65535 ? port : ProtocolConstants.DefaultAgentPort;
        string normalizedRoute = route.StartsWith('/') ? route : "/" + route;
        string suffix = string.IsNullOrWhiteSpace(query) ? string.Empty : (query.StartsWith('?') ? query : "?" + query);
        return new Uri($"https://{safeHost}:{safePort}{normalizedRoute}{suffix}", UriKind.Absolute);
    }

    internal static Uri BuildAgentWebSocketUri(PcProfile profile, string route, string? query = null)
    {
        string safeHost = (profile.HostIp ?? string.Empty).Trim();
        if (safeHost.Contains(':') && !safeHost.StartsWith('['))
            safeHost = $"[{safeHost}]";
        int safePort = profile.EffectiveAgentPort;
        string normalizedRoute = route.StartsWith('/') ? route : "/" + route;
        string suffix = string.IsNullOrWhiteSpace(query) ? string.Empty : (query.StartsWith('?') ? query : "?" + query);
        return new Uri($"wss://{safeHost}:{safePort}{normalizedRoute}{suffix}", UriKind.Absolute);
    }

    internal static ClientWebSocket CreatePinnedWebSocket(PcProfile profile)
    {
        if (!profile.IsAgentPaired)
            throw new InvalidOperationException("Host is not paired with PC Control Agent.");

        string expectedThumb = profile.Agent.NormalizedThumbprint;
        if (string.IsNullOrEmpty(expectedThumb))
            throw new InvalidOperationException("Pinned Agent TLS thumbprint is missing.");

        var ws = new ClientWebSocket();
        ws.Options.Proxy = null;
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        ws.Options.SetRequestHeader(
            "Authorization",
            $"{ProtocolConstants.AuthorizationScheme} {profile.Agent.ClientId.Trim()}.{profile.Agent.AuthToken.Trim()}");
        ws.Options.RemoteCertificateValidationCallback = (_, cert, _, _) =>
            ThumbprintsEqualConstantTime(ComputeCertSha256Thumbprint(cert), expectedThumb);
        return ws;
    }

    private HttpClient GetPinnedHttpClient(string hostIp, int port, string expectedThumbprint)
    {
        string normThumb = AgentConnectionConfig.NormalizeThumbprint(expectedThumbprint);
        if (string.IsNullOrEmpty(normThumb))
            throw new InvalidOperationException("Pinned Agent TLS thumbprint is required.");

        string key = $"{hostIp.Trim()}:{port}:{normThumb}";
        return _pinnedClients.GetOrAdd(key, _ =>
        {
            var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                ConnectTimeout = TimeSpan.FromSeconds(4),
                SslOptions = new SslClientAuthenticationOptions
                {
                    EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
                    RemoteCertificateValidationCallback = (_, cert, _, _) =>
                        ThumbprintsEqualConstantTime(ComputeCertSha256Thumbprint(cert), normThumb)
                }
            };

            return new HttpClient(handler)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
        });
    }

    private static HttpClient CreateEphemeralHttpClient(
        string? expectedThumbprint,
        Action<string>? onObservedThumbprint,
        Action<bool>? onMismatch)
    {
        string normExpected = AgentConnectionConfig.NormalizeThumbprint(expectedThumbprint);
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(3),
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                {
                    string actual = ComputeCertSha256Thumbprint(cert);
                    if (!string.IsNullOrEmpty(actual))
                        onObservedThumbprint?.Invoke(actual);

                    if (string.IsNullOrEmpty(normExpected))
                        return !string.IsNullOrEmpty(actual);

                    bool matched = ThumbprintsEqualConstantTime(actual, normExpected);
                    if (!matched)
                        onMismatch?.Invoke(true);
                    return matched;
                }
            }
        };

        return new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    private static void AttachBearerAuth(HttpRequestMessage request, PcProfile profile)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue(
            ProtocolConstants.AuthorizationScheme,
            $"{profile.Agent.ClientId.Trim()}.{profile.Agent.AuthToken.Trim()}");
    }

    // -------------------------------------------------------------------------
    // Unauthenticated Health & Pairing Endpoints
    // -------------------------------------------------------------------------

    /// <summary>
    /// Calls unauthenticated <c>GET /api/health</c>. When <paramref name="expectedThumbprint"/> is non-empty,
    /// strictly verifies the server's SHA-256 certificate thumbprint. Never sends credentials.
    /// </summary>
    public async Task<AgentHealthCheckResult> GetHealthAsync(
        string hostIp,
        int port,
        string? expectedThumbprint,
        CancellationToken ct,
        int timeoutMs = 1500)
    {
        if (string.IsNullOrWhiteSpace(hostIp))
            return new AgentHealthCheckResult(false, null, null, null, false, "Host IP is required.");

        string? observed = null;
        bool mismatch = false;
        var sw = Stopwatch.StartNew();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(Math.Clamp(timeoutMs, 250, 15000));

        try
        {
            Uri uri = BuildAgentUri(hostIp, port, AgentRoutes.Health);
            using var client = CreateEphemeralHttpClient(expectedThumbprint, t => observed = t, m => mismatch = m);
            using var resp = await client.GetAsync(uri, timeoutCts.Token);
            sw.Stop();

            if (!resp.IsSuccessStatusCode)
            {
                return new AgentHealthCheckResult(
                    false, Math.Max(1, sw.ElapsedMilliseconds), null, observed, mismatch,
                    $"Agent returned HTTP {(int)resp.StatusCode}.");
            }

            string json = await resp.Content.ReadAsStringAsync(timeoutCts.Token);
            var health = JsonSerializer.Deserialize<HealthResponse>(json, ProtocolJson.Default);
            if (health is null)
                return new AgentHealthCheckResult(false, Math.Max(1, sw.ElapsedMilliseconds), null, observed, mismatch, "Empty health response.");

            return new AgentHealthCheckResult(true, Math.Max(1, sw.ElapsedMilliseconds), health, observed, false, string.Empty);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new AgentHealthCheckResult(false, null, null, observed, mismatch, "Agent health check timed out.");
        }
        catch (Exception ex)
        {
            bool tlsMismatch = mismatch || IsTlsAuthenticationFailure(ex);
            string msg = tlsMismatch
                ? "Agent TLS certificate thumbprint did not match the pinned fingerprint."
                : FormatHttpException(ex);
            return new AgentHealthCheckResult(false, null, null, observed, tlsMismatch, msg);
        }
    }

    /// <summary>
    /// Queries unauthenticated <c>GET /api/pair/status</c>. If <paramref name="expectedThumbprint"/> is supplied
    /// (e.g. from a LAN discovery beacon), enforces exact certificate pinning; otherwise returns the observed
    /// SHA-256 certificate thumbprint so the UI can display it for verification prior to pairing.
    /// </summary>
    public async Task<AgentPairingStatusResult> GetPairingStatusAsync(
        string hostIp,
        int port,
        string? expectedThumbprint,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(hostIp))
            return new AgentPairingStatusResult(false, null, null, "Host IP is required.");

        string? observed = null;
        bool mismatch = false;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

        try
        {
            Uri uri = BuildAgentUri(hostIp, port, AgentRoutes.PairStatus);
            using var client = CreateEphemeralHttpClient(expectedThumbprint, t => observed = t, m => mismatch = m);
            using var resp = await client.GetAsync(uri, timeoutCts.Token);
            string body = await resp.Content.ReadAsStringAsync(timeoutCts.Token);

            if (!resp.IsSuccessStatusCode)
            {
                return new AgentPairingStatusResult(
                    false, null, observed,
                    TryExtractErrorMessage(body) ?? $"Agent returned HTTP {(int)resp.StatusCode}.");
            }

            var status = JsonSerializer.Deserialize<PairingStatusResponse>(body, ProtocolJson.Default);
            if (status is null)
                return new AgentPairingStatusResult(false, null, observed, "Agent returned an empty pairing status.");

            if (string.IsNullOrWhiteSpace(status.TlsThumbprint) && !string.IsNullOrWhiteSpace(observed))
                status.TlsThumbprint = observed;

            return new AgentPairingStatusResult(true, status, observed ?? status.TlsThumbprint, string.Empty);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new AgentPairingStatusResult(false, null, observed, "Timed out connecting to PC Control Agent.");
        }
        catch (Exception ex)
        {
            string msg = mismatch
                ? "Agent certificate thumbprint did not match the expected fingerprint."
                : FormatHttpException(ex);
            return new AgentPairingStatusResult(false, null, observed, msg);
        }
    }

    /// <summary>
    /// Completes pairing via <c>POST /api/pair/complete</c> with mandatory strict SHA-256 TLS pinning against
    /// <paramref name="expectedThumbprint"/> (from discovery beacon or verified <see cref="GetPairingStatusAsync"/>).
    /// </summary>
    public async Task<PairingCompleteResponse> CompletePairingAsync(
        string hostIp,
        int port,
        string expectedThumbprint,
        string pairingCode,
        string? clientName = null,
        string? clientId = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(hostIp))
            return new PairingCompleteResponse { Success = false, Message = "Host IP is required." };

        string normThumb = AgentConnectionConfig.NormalizeThumbprint(expectedThumbprint);
        if (string.IsNullOrEmpty(normThumb))
            return new PairingCompleteResponse { Success = false, Message = "Expected TLS thumbprint is required to pair securely." };

        string cleanedCode = (pairingCode ?? string.Empty)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .Trim();
        if (string.IsNullOrWhiteSpace(cleanedCode))
            return new PairingCompleteResponse { Success = false, Message = "Enter the 6-digit pairing code shown on the host." };

        var reqBody = new PairingCompleteRequest
        {
            Code = cleanedCode,
            ClientName = string.IsNullOrWhiteSpace(clientName) ? Environment.MachineName : clientName.Trim(),
            ClientId = string.IsNullOrWhiteSpace(clientId) ? $"desktop-{Guid.NewGuid():N}"[..20] : clientId.Trim()
        };

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

        try
        {
            Uri uri = BuildAgentUri(hostIp, port, AgentRoutes.PairComplete);
            HttpClient client = GetPinnedHttpClient(hostIp, port, normThumb);
            using var content = new StringContent(
                JsonSerializer.Serialize(reqBody, ProtocolJson.Default),
                Encoding.UTF8,
                "application/json");
            using var resp = await client.PostAsync(uri, content, timeoutCts.Token);
            string body = await resp.Content.ReadAsStringAsync(timeoutCts.Token);

            var parsed = TryDeserialize<PairingCompleteResponse>(body);
            if (parsed is not null)
            {
                if (parsed.Success && parsed.AgentInfo is not null && string.IsNullOrWhiteSpace(parsed.AgentInfo.TlsThumbprint))
                    parsed.AgentInfo.TlsThumbprint = normThumb;
                return parsed;
            }

            return new PairingCompleteResponse
            {
                Success = false,
                Message = TryExtractErrorMessage(body) ?? $"Pairing failed (HTTP {(int)resp.StatusCode})."
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new PairingCompleteResponse { Success = false, Message = "Pairing request timed out." };
        }
        catch (Exception ex)
        {
            return new PairingCompleteResponse
            {
                Success = false,
                Message = IsTlsAuthenticationFailure(ex)
                    ? "TLS certificate verification failed — fingerprint mismatch."
                    : FormatHttpException(ex)
            };
        }
    }

    // -------------------------------------------------------------------------
    // Authenticated Status & Identity
    // -------------------------------------------------------------------------

    public async Task<AgentInfoQueryResult> GetInfoAsync(PcProfile profile, CancellationToken ct, int timeoutMs = 4000)
    {
        if (!profile.IsAgentPaired)
            return new AgentInfoQueryResult(false, null, null, false, false, "Host is not paired with PC Control Agent.");

        var sw = Stopwatch.StartNew();
        var (ok, statusCode, body, tlsMismatch, err) = await SendAuthenticatedRawAsync(
            profile, HttpMethod.Get, AgentRoutes.Info, null, timeoutMs, ct);
        sw.Stop();

        if (!ok)
        {
            return new AgentInfoQueryResult(
                false, null, null,
                statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
                tlsMismatch,
                err);
        }

        var info = TryDeserialize<AgentInfoResponse>(body);
        if (info is null)
            return new AgentInfoQueryResult(false, null, Math.Max(1, sw.ElapsedMilliseconds), false, false, "Agent returned an empty info payload.");

        return new AgentInfoQueryResult(true, info, Math.Max(1, sw.ElapsedMilliseconds), false, false, string.Empty);
    }

    public async Task<ProbeResult> CheckStatusAsync(
        PcProfile profile,
        CancellationToken ct,
        int timeoutMs = 1500,
        bool fastOfflineProbe = false)
    {
        if (!profile.IsNetworkConfigured)
            return new ProbeResult(PcState.NotConfigured);

        if (!profile.IsAgentPaired)
            return new ProbeResult(PcState.Offline);

        if (fastOfflineProbe)
        {
            var health = await GetHealthAsync(
                profile.HostIp.Trim(),
                profile.EffectiveAgentPort,
                profile.Agent.NormalizedThumbprint,
                ct,
                Math.Min(timeoutMs, 600));

            if (health.Success && health.Health is not null)
            {
                RemoteOsKind os = PcProfile.ParseOsKind(health.Health.OsKind);
                return new ProbeResult(
                    PcState.Online,
                    health.LatencyMs,
                    os,
                    $"PcControlAgent {health.Health.ProtocolVersion}",
                    ViaAgent: true,
                    AgentOsId: health.Health.OsId ?? string.Empty,
                    AgentMachineId: health.Health.MachineId ?? string.Empty);
            }

            if (health.ThumbprintMismatch)
                return await ProbeUnpinnedOtherOsHealthAsync(profile, ct, Math.Min(timeoutMs, 600));

            return new ProbeResult(PcState.Offline);
        }

        var infoRes = await GetInfoAsync(profile, ct, timeoutMs);
        if (infoRes.Success && infoRes.Info is not null)
        {
            RemoteOsKind os = PcProfile.ParseOsKind(infoRes.Info.OsKind);
            return new ProbeResult(
                PcState.Online,
                infoRes.LatencyMs,
                os,
                $"PcControlAgent {infoRes.Info.AgentVersion}",
                ViaAgent: true,
                BootState: infoRes.Info.BootState,
                AgentOsId: infoRes.Info.OsId ?? string.Empty,
                AgentMachineId: infoRes.Info.MachineId ?? string.Empty);
        }

        // If a dual-boot machine booted into its other OS (different Agent cert on same IP),
        // inspect unauthenticated /api/health (zero credentials sent) so auto-switching still detects it.
        if (infoRes.ThumbprintMismatch)
            return await ProbeUnpinnedOtherOsHealthAsync(profile, ct, timeoutMs);

        return new ProbeResult(PcState.Offline);
    }

    private async Task<ProbeResult> ProbeUnpinnedOtherOsHealthAsync(PcProfile profile, CancellationToken ct, int timeoutMs)
    {
        var unpinned = await GetHealthAsync(
            profile.HostIp.Trim(),
            profile.EffectiveAgentPort,
            expectedThumbprint: null,
            ct,
            Math.Min(timeoutMs, 1000));

        if (unpinned.Success && unpinned.Health is not null)
        {
            RemoteOsKind bootedOs = PcProfile.ParseOsKind(unpinned.Health.OsKind);
            RemoteOsKind expectedOs = profile.EffectiveOsKind;
            bool sameOsId = !string.IsNullOrWhiteSpace(profile.Agent.OsId) &&
                            !string.IsNullOrWhiteSpace(unpinned.Health.OsId) &&
                            profile.Agent.OsId.Equals(unpinned.Health.OsId, StringComparison.OrdinalIgnoreCase);

            // Only report Online on a pinned-TLS mismatch when /api/health proves a distinct dual-boot OS
            // is running on this IP; a regenerated cert or rogue server claiming the same OS stays Offline.
            if (bootedOs != RemoteOsKind.Auto &&
                expectedOs != RemoteOsKind.Auto &&
                bootedOs != expectedOs &&
                !sameOsId)
            {
                return new ProbeResult(
                    PcState.Online,
                    unpinned.LatencyMs,
                    bootedOs,
                    $"PcControlAgent ({unpinned.Health.OsKind})",
                    ViaAgent: true,
                    AgentOsId: unpinned.Health.OsId ?? string.Empty,
                    AgentMachineId: unpinned.Health.MachineId ?? string.Empty);
            }
        }

        return new ProbeResult(PcState.Offline);
    }

    // -------------------------------------------------------------------------
    // UEFI Sticky Boot Control
    // -------------------------------------------------------------------------

    public async Task<BootQueryResult> GetBootStateAsync(PcProfile profile, CancellationToken ct)
    {
        var (ok, _, body, _, err) = await SendAuthenticatedRawAsync(
            profile, HttpMethod.Get, AgentRoutes.BootState, null, 10000, ct);
        if (!ok)
            return new BootQueryResult(false, err, null);

        var boot = TryDeserialize<BootStateInfo>(body);
        if (boot is null)
            return new BootQueryResult(false, "Agent returned an empty boot state.", null);

        boot.BootOrder ??= [];
        boot.Entries ??= [];
        return new BootQueryResult(true, "UEFI boot state refreshed.", boot);
    }

    public async Task<BootSwitchResult> SwitchBootOsAsync(
        PcProfile profile,
        string targetOs,
        string? targetId,
        bool sticky,
        bool reboot,
        CancellationToken ct)
    {
        var req = new BootSwitchRequest
        {
            TargetOs = targetOs ?? string.Empty,
            TargetId = targetId ?? string.Empty,
            Sticky = sticky,
            Reboot = reboot
        };

        var (ok, _, body, _, err) = await SendAuthenticatedRawAsync(
            profile, HttpMethod.Post, AgentRoutes.BootSwitch, req, 15000, ct);

        var parsed = TryDeserialize<BootSwitchResponse>(body);
        if (parsed is not null)
            return new BootSwitchResult(parsed.Success, parsed.Message, parsed.BootState);

        return ok
            ? new BootSwitchResult(true, $"Boot target switched to {targetOs}.", null)
            : new BootSwitchResult(false, err, null);
    }

    // -------------------------------------------------------------------------
    // Power & Keep-Awake
    // -------------------------------------------------------------------------

    public async Task<CommandResult> SleepAsync(PcProfile profile, bool unloadGpuVram, CancellationToken ct)
    {
        var req = new SleepRequestDto { UnloadGpuVram = unloadGpuVram };
        return await SendActionAsync(profile, AgentRoutes.PowerSleep, req, 18000, "Sleep command sent.", ct);
    }

    public Task<CommandResult> RestartAsync(PcProfile profile, CancellationToken ct)
        => SendActionAsync(profile, AgentRoutes.PowerRestart, null, 12000, "Clean restart command sent.", ct);

    public Task<CommandResult> ShutdownAsync(PcProfile profile, CancellationToken ct)
        => SendActionAsync(profile, AgentRoutes.PowerShutdown, null, 12000, "Shutdown command sent.", ct);

    public async Task<KeepAwakeLeaseResponseDto> AcquireOrRenewKeepAwakeAsync(
        PcProfile profile,
        int ttlSeconds,
        string reason,
        CancellationToken ct)
    {
        var req = new KeepAwakeLeaseRequestDto
        {
            TtlSeconds = Math.Clamp(ttlSeconds, 30, 600),
            Reason = string.IsNullOrWhiteSpace(reason) ? "PC Control Desktop remote session" : reason
        };

        var (ok, _, body, _, err) = await SendAuthenticatedRawAsync(
            profile, HttpMethod.Post, AgentRoutes.KeepAwakeLease, req, 8000, ct);

        var parsed = TryDeserialize<KeepAwakeLeaseResponseDto>(body);
        if (parsed is not null)
            return parsed;

        return new KeepAwakeLeaseResponseDto
        {
            Success = ok,
            Active = ok,
            Message = ok ? "Keep-Awake lease renewed." : err,
            TtlSeconds = req.TtlSeconds
        };
    }

    public Task<CommandResult> ReleaseKeepAwakeAsync(PcProfile profile, CancellationToken ct)
        => SendActionAsync(profile, AgentRoutes.KeepAwakeRelease, null, 8000, "Keep-Awake lease released.", ct);

    public async Task<SleepPolicyQueryResult> QuerySleepPolicyAsync(PcProfile profile, CancellationToken ct)
    {
        var (ok, _, body, _, err) = await SendAuthenticatedRawAsync(
            profile, HttpMethod.Get, AgentRoutes.PowerSleepPolicy, null, 12000, ct);
        if (!ok)
            return new SleepPolicyQueryResult(false, err, null);

        var dto = TryDeserialize<SleepPolicyDto>(body);
        if (dto is null)
            return new SleepPolicyQueryResult(false, "Agent returned an empty sleep policy.", null);

        return new SleepPolicyQueryResult(true, "Sleep policy refreshed.", MapSleepPolicy(dto));
    }

    public async Task<SleepPolicyQueryResult> SetUnattendedSleepAsync(PcProfile profile, int seconds, CancellationToken ct)
    {
        var req = new UnattendSleepRequestDto { Seconds = seconds };
        var (ok, _, body, _, err) = await SendAuthenticatedRawAsync(
            profile, HttpMethod.Post, AgentRoutes.PowerUnattendedSleep, req, 14000, ct);
        if (!ok)
            return new SleepPolicyQueryResult(false, err, null);

        // Support either SleepPolicyDto or ActionResultDto response shapes cleanly
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    if (root.TryGetProperty("success", out var succEl) && succEl.ValueKind == JsonValueKind.False)
                    {
                        string msg = root.TryGetProperty("message", out var mEl) ? (mEl.GetString() ?? "Failed to update unattended sleep.") : "Failed to update unattended sleep.";
                        return new SleepPolicyQueryResult(false, msg, null);
                    }

                    if (root.TryGetProperty("unattendedSleepSeconds", out _))
                    {
                        var dto = JsonSerializer.Deserialize<SleepPolicyDto>(body, ProtocolJson.Default);
                        if (dto is not null)
                        {
                            var policy = MapSleepPolicy(dto);
                            return new SleepPolicyQueryResult(
                                true,
                                $"Remote Unattended WoL Sleep timer set to {RemoteKeepAwakeService.FormatSleepDuration(policy.UnattendedSleepSeconds)}.",
                                policy);
                        }
                    }
                }
            }
            catch { }
        }

        var verify = await QuerySleepPolicyAsync(profile, ct);
        if (verify.Success && verify.Policy is not null)
        {
            return new SleepPolicyQueryResult(
                true,
                $"Remote Unattended WoL Sleep timer set to {RemoteKeepAwakeService.FormatSleepDuration(verify.Policy.UnattendedSleepSeconds)}.",
                verify.Policy);
        }

        return new SleepPolicyQueryResult(
            true,
            $"Set Unattended Sleep timeout to {RemoteKeepAwakeService.FormatSleepDuration(seconds)}.",
            null);
    }

    // -------------------------------------------------------------------------
    // Display & Live GPU VRAM Telemetry
    // -------------------------------------------------------------------------

    public async Task<DisplayQueryResult> QueryDisplaySnapshotAsync(
        PcProfile profile,
        DisplaySettings settings,
        bool fast,
        CancellationToken ct)
    {
        var qp = new List<string> { $"fast={(fast ? "true" : "false")}" };
        if (!string.IsNullOrWhiteSpace(settings?.PreferredVddInstanceId))
            qp.Add($"preferredVdd={Uri.EscapeDataString(settings.PreferredVddInstanceId.Trim())}");

        string routeWithQuery = $"{AgentRoutes.DisplaySnapshot}?{string.Join('&', qp)}";
        var (ok, _, body, _, err) = await SendAuthenticatedRawAsync(
            profile, HttpMethod.Get, routeWithQuery, null, fast ? 8000 : 20000, ct);
        if (!ok)
            return new DisplayQueryResult(false, err, null);

        var dto = TryDeserialize<DisplaySnapshotDto>(body);
        if (dto is null)
            return new DisplayQueryResult(false, "Agent returned an empty display snapshot.", null);

        return new DisplayQueryResult(
            true,
            fast ? "Live GPU VRAM updated." : "Display & GPU status refreshed.",
            MapDisplaySnapshot(dto));
    }

    public async Task<DisplayQueryResult> ApplyDisplayModeAsync(
        PcProfile profile,
        DisplayModeRequestDto request,
        CancellationToken ct)
    {
        var (ok, _, body, _, err) = await SendAuthenticatedRawAsync(
            profile, HttpMethod.Post, AgentRoutes.DisplayMode, request, 35000, ct);

        var resp = TryDeserialize<DisplayModeResponseDto>(body);
        if (resp is not null)
        {
            var snap = resp.Snapshot is not null ? MapDisplaySnapshot(resp.Snapshot) : null;
            return new DisplayQueryResult(resp.Success, string.IsNullOrWhiteSpace(resp.Message) ? "Display mode updated." : resp.Message, snap);
        }

        if (!ok)
            return new DisplayQueryResult(false, err, null);

        var act = TryDeserialize<ActionResultDto>(body);
        if (act is not null)
            return new DisplayQueryResult(act.Success, act.Message, null);

        return new DisplayQueryResult(true, "Display mode updated.", null);
    }

    public async Task StreamVramAsync(
        PcProfile profile,
        DisplaySettings settings,
        int intervalMs,
        Func<RemoteDisplaySnapshot?> getBaseline,
        Action<RemoteDisplaySnapshot> onSample,
        CancellationToken ct)
    {
        if (!profile.IsAgentPaired) return;

        int clamped = Math.Clamp(intervalMs, 100, 5000);
        var qp = new List<string> { $"intervalMs={clamped}" };
        if (!string.IsNullOrWhiteSpace(settings?.PreferredVddInstanceId))
            qp.Add($"preferredVdd={Uri.EscapeDataString(settings.PreferredVddInstanceId.Trim())}");

        Uri wsUri = BuildAgentWebSocketUri(profile, AgentRoutes.WsVram, string.Join('&', qp));
        using ClientWebSocket ws = CreatePinnedWebSocket(profile);

        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromSeconds(8));

        try
        {
            await ws.ConnectAsync(wsUri, connectCts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            return;
        }

        byte[] buffer = new byte[32768];
        using var ms = new MemoryStream();

        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                ms.SetLength(0);
                WebSocketReceiveResult res;
                do
                {
                    res = await ws.ReceiveAsync(buffer, ct);
                    if (res.MessageType == WebSocketMessageType.Close)
                        return;
                    if (res.Count > 0)
                        ms.Write(buffer, 0, res.Count);
                } while (!res.EndOfMessage);

                if (res.MessageType != WebSocketMessageType.Text || ms.Length == 0)
                    continue;

                try
                {
                    string json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                    var dto = JsonSerializer.Deserialize<DisplaySnapshotDto>(json, ProtocolJson.Default);
                    if (dto is null) continue;
                    var sample = MapDisplaySnapshot(dto);
                    var baseline = getBaseline();
                    if (baseline is not null)
                        RemoteDisplayController.MergeStaticFields(sample, baseline);
                    onSample(sample);
                }
                catch { }
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        finally
        {
            await CloseWebSocketGracefullyAsync(ws);
        }
    }

    // -------------------------------------------------------------------------
    // Services, Scripts, Directory Browser, Ports
    // -------------------------------------------------------------------------

    public async Task<ServicesQueryResult> GetServicesStatusAsync(
        PcProfile profile,
        IReadOnlyList<ManagedWindowsService> entries,
        CancellationToken ct)
    {
        if (entries.Count == 0)
            return new ServicesQueryResult(true, "No services configured.", []);

        var req = new ServiceStatusRequestDto
        {
            Services = entries.Select(e => new ServiceQueryItemDto
            {
                ServiceName = e.ServiceName.Trim(),
                DisplayName = e.EffectiveLabel,
                Scope = e.Scope ?? string.Empty
            }).ToList()
        };

        var (ok, _, body, _, err) = await SendAuthenticatedRawAsync(
            profile, HttpMethod.Post, AgentRoutes.ServicesStatus, req, 15000, ct);
        if (!ok)
            return new ServicesQueryResult(false, err, []);

        var dtos = TryDeserialize<List<ServiceStatusDto>>(body) ?? [];
        return new ServicesQueryResult(true, "Services refreshed.", dtos.Select(MapServiceStatus).ToList());
    }

    public async Task<ServicesQueryResult> ListAllServicesAsync(PcProfile profile, CancellationToken ct)
    {
        var (ok, _, body, _, err) = await SendAuthenticatedRawAsync(
            profile, HttpMethod.Get, AgentRoutes.ServicesList, null, 20000, ct);
        if (!ok)
            return new ServicesQueryResult(false, err, []);

        var dtos = TryDeserialize<List<ServiceStatusDto>>(body) ?? [];
        var list = dtos.Select(MapServiceStatus).ToList();
        return new ServicesQueryResult(true, $"Found {list.Count} remote service(s).", list);
    }

    public Task<CommandResult> ControlServiceAsync(
        PcProfile profile,
        string serviceName,
        string action,
        string scope,
        CancellationToken ct)
    {
        var req = new ServiceActionRequestDto
        {
            ServiceName = serviceName.Trim(),
            Action = action.Trim().ToLowerInvariant(),
            Scope = scope ?? string.Empty
        };

        return SendActionAsync(profile, AgentRoutes.ServicesAction, req, 25000, $"{serviceName}: {action} completed.", ct);
    }

    public Task<CommandResult> SetServiceStartTypeAsync(
        PcProfile profile,
        string serviceName,
        string startType,
        string scope,
        CancellationToken ct)
    {
        var req = new ServiceStartTypeRequestDto
        {
            ServiceName = serviceName.Trim(),
            StartType = startType.Trim(),
            Scope = scope ?? string.Empty
        };

        return SendActionAsync(profile, AgentRoutes.ServicesStartType, req, 15000, $"{serviceName} startup type set to {startType}.", ct);
    }

    public async Task<ScriptServicesQueryResult> GetScriptStatusesAsync(
        PcProfile profile,
        IReadOnlyList<ManagedScriptService> scripts,
        CancellationToken ct)
    {
        if (scripts.Count == 0)
            return new ScriptServicesQueryResult(true, "No app/script launchers configured.", []);

        var req = new ScriptStatusRequestDto
        {
            Scripts = scripts.Select(MapToScriptSpecDto).ToList()
        };

        var (ok, _, body, _, err) = await SendAuthenticatedRawAsync(
            profile, HttpMethod.Post, AgentRoutes.ScriptsStatus, req, 20000, ct);
        if (!ok)
            return new ScriptServicesQueryResult(false, err, []);

        var dtos = TryDeserialize<List<ScriptStatusDto>>(body) ?? [];
        var mapped = dtos.Select(MapScriptStatus).ToList();
        foreach (var s in mapped)
            s.ParsedOptions = ScriptOptionParser.Parse(s.ScriptMetadataHeader);

        return new ScriptServicesQueryResult(true, "App launchers refreshed.", mapped);
    }

    public Task<CommandResult> StartScriptAsync(
        PcProfile profile,
        ManagedScriptService service,
        string? overrideScriptFile,
        CancellationToken ct)
    {
        var launchOptions = ScriptOptionParser.ResolveLaunchOptions(service);
        string baseCommand = RemoteServicesController.ResolveEffectiveScriptCommand(service, overrideScriptFile);
        string effectiveCommand = ScriptOptionParser.AppendCliOptionArgs(baseCommand, service, isLinux: profile.IsLinux);

        var req = new ScriptStartRequestDto
        {
            Script = MapToScriptSpecDto(service),
            OverrideScriptFile = overrideScriptFile,
            EffectiveCommand = effectiveCommand,
            LaunchOptions = launchOptions
        };

        return SendActionAsync(profile, AgentRoutes.ScriptsStart, req, 25000, $"Started {service.DisplayName}.", ct);
    }

    public Task<CommandResult> StopScriptAsync(
        PcProfile profile,
        ManagedScriptService service,
        CancellationToken ct)
    {
        var req = new ScriptStopRequestDto
        {
            Script = MapToScriptSpecDto(service)
        };

        return SendActionAsync(profile, AgentRoutes.ScriptsStop, req, 28000, $"Stopped {service.DisplayName}.", ct);
    }

    public async Task<RemoteDirectoryResult> BrowseDirectoryAsync(
        PcProfile profile,
        string? path,
        CancellationToken ct)
    {
        var req = new BrowseDirectoryRequestDto
        {
            Path = string.IsNullOrWhiteSpace(path) ? "~" : path.Trim()
        };

        var (ok, _, body, _, err) = await SendAuthenticatedRawAsync(
            profile, HttpMethod.Post, AgentRoutes.ScriptsBrowse, req, 15000, ct);
        if (!ok)
            return new RemoteDirectoryResult(false, err, null);

        var dto = TryDeserialize<DirectoryListingDto>(body);
        if (dto is null)
            return new RemoteDirectoryResult(false, "Agent returned an empty directory listing.", null);

        var listing = new RemoteDirectoryListing
        {
            CurrentPath = dto.CurrentPath ?? string.Empty,
            DisplayPath = dto.DisplayPath ?? string.Empty,
            ParentPath = dto.ParentPath ?? string.Empty,
            UserHome = dto.UserHome ?? string.Empty,
            Drives = dto.Drives ?? [],
            Entries = (dto.Entries ?? []).Select(e => new RemoteFsEntry
            {
                Name = e.Name ?? string.Empty,
                FullPath = e.FullPath ?? string.Empty,
                IsDirectory = e.IsDirectory,
                Extension = e.Extension ?? string.Empty,
                SizeBytes = e.SizeBytes,
                Modified = e.Modified ?? string.Empty
            }).ToList()
        };

        return new RemoteDirectoryResult(true, $"Loaded {listing.Entries.Count} item(s).", listing);
    }

    public async Task<ScriptAnalyzeQueryResult> AnalyzeScriptAsync(
        PcProfile profile,
        string selectedPath,
        CancellationToken ct)
    {
        var req = new AnalyzeScriptRequestDto
        {
            Path = (selectedPath ?? string.Empty).Trim()
        };

        var (ok, _, body, _, err) = await SendAuthenticatedRawAsync(
            profile, HttpMethod.Post, AgentRoutes.ScriptsAnalyze, req, 18000, ct);
        if (!ok)
            return new ScriptAnalyzeQueryResult(false, err, null);

        var dto = TryDeserialize<ScriptAutoDetectDto>(body);
        if (dto is null)
            return new ScriptAnalyzeQueryResult(false, "Auto-detect returned an empty result.", null);

        var result = new ScriptAutoDetectResult
        {
            DisplayName = dto.DisplayName ?? string.Empty,
            WorkingDirectory = dto.WorkingDirectory ?? "~",
            StartCommand = dto.StartCommand ?? string.Empty,
            ProcessName = dto.ProcessName ?? string.Empty,
            ProcessCommandMatch = dto.ProcessCommandMatch ?? string.Empty,
            ScriptGlob = dto.ScriptGlob ?? string.Empty,
            SelectedScript = dto.SelectedScript ?? string.Empty,
            MatchingScriptCount = dto.MatchingScriptCount,
            LocalHealthUrl = dto.LocalHealthUrl ?? string.Empty,
            LocalPropsUrl = dto.LocalPropsUrl ?? string.Empty,
            DetectedPort = dto.DetectedPort,
            Summary = dto.Summary ?? string.Empty,
            ScriptMetadataHeader = dto.ScriptMetadataHeader ?? string.Empty,
            DetectedOptions = ScriptOptionParser.Parse(dto.ScriptMetadataHeader)
        };

        if (result.DetectedOptions.Count > 0)
        {
            string names = string.Join(", ", result.DetectedOptions.Select(o => o.EffectiveLabel));
            string tag = result.DetectedOptions.Count == 1
                ? $"1 option ({names})"
                : $"{result.DetectedOptions.Count} options ({names})";
            result.Summary = string.IsNullOrWhiteSpace(result.Summary)
                ? tag
                : $"{result.Summary} · {tag}";
        }

        return new ScriptAnalyzeQueryResult(
            true,
            string.IsNullOrWhiteSpace(result.Summary) ? "Auto-detected launcher settings." : result.Summary,
            result);
    }

    public async Task<RunningAppsQueryResult> DiscoverRunningAppsAsync(PcProfile profile, CancellationToken ct)
    {
        var (ok, _, body, _, err) = await SendAuthenticatedRawAsync(
            profile, HttpMethod.Get, AgentRoutes.ScriptsRunningApps, null, 18000, ct);
        if (!ok)
            return new RunningAppsQueryResult(false, err, []);

        var dtos = TryDeserialize<List<RunningAppDto>>(body) ?? [];
        var apps = dtos.Select(a => new DiscoveredRunningApp
        {
            Pid = a.Pid,
            DisplayName = a.DisplayName ?? string.Empty,
            ProcessName = a.ProcessName ?? string.Empty,
            ProcessCommandMatch = a.ProcessCommandMatch ?? string.Empty,
            WorkingDirectory = a.WorkingDirectory ?? "~",
            StartCommand = a.StartCommand ?? string.Empty,
            ExecutablePath = a.ExecutablePath ?? string.Empty,
            Port = a.Port,
            LocalHealthUrl = a.LocalHealthUrl ?? string.Empty,
            LocalPropsUrl = a.LocalPropsUrl ?? string.Empty,
            Detail = a.Detail ?? string.Empty
        }).ToList();

        return new RunningAppsQueryResult(true, $"Found {apps.Count} running user app(s).", apps);
    }

    public async Task<PortScanQueryResult> ScanListeningPortsAsync(
        PcProfile profile,
        bool includeHighPorts,
        CancellationToken ct)
    {
        string route = $"{AgentRoutes.PortsScan}?includeHigh={(includeHighPorts ? "true" : "false")}";
        var (ok, _, body, _, err) = await SendAuthenticatedRawAsync(
            profile, HttpMethod.Get, route, null, 22000, ct);
        if (!ok)
            return new PortScanQueryResult(false, err, []);

        var dtos = TryDeserialize<List<DiscoveredPortDto>>(body) ?? [];
        var ports = dtos
            .Where(p => p.Port is >= 1 and <= 65535)
            .Select(p => new DiscoveredRemotePort
            {
                Port = p.Port,
                BindAddress = p.BindAddress ?? "127.0.0.1",
                LoopbackOnly = p.LoopbackOnly,
                Pid = p.Pid,
                ProcessName = p.ProcessName ?? string.Empty,
                SuggestedName = p.SuggestedName ?? string.Empty,
                Protocol = p.Protocol ?? "TCP",
                UseHttps = p.UseHttps || string.Equals(p.Protocol, "HTTPS", StringComparison.OrdinalIgnoreCase),
                Detail = p.Detail ?? string.Empty,
                LoadedModel = p.LoadedModel ?? string.Empty,
                ExecutablePath = p.ExecutablePath ?? string.Empty
            })
            .OrderBy(p => p.Protocol switch { "LLM API" => 0, "HTTPS" => 1, "HTTP" => 2, _ => 3 })
            .ThenBy(p => p.Port)
            .ToList();

        return new PortScanQueryResult(true, $"Discovered {ports.Count} non-system listening port(s).", ports);
    }

    // -------------------------------------------------------------------------
    // Console Resolve & Live WebSocket Stream
    // -------------------------------------------------------------------------

    public async Task<ConsoleResolveResult> ResolveConsoleAsync(
        PcProfile profile,
        ConsoleTargetRequest target,
        CancellationToken ct)
    {
        var req = BuildConsoleResolveRequest(target);
        var (ok, _, body, _, err) = await SendAuthenticatedRawAsync(
            profile, HttpMethod.Post, AgentRoutes.ConsoleResolve, req, 15000, ct);
        if (!ok)
            return new ConsoleResolveResult(false, err, null);

        var dto = TryDeserialize<ConsoleSourceDto>(body);
        if (dto is null)
            return new ConsoleResolveResult(false, "Agent returned an empty console source.", null);

        var source = new RemoteConsoleSource
        {
            SourceKind = dto.SourceKind ?? "Unavailable",
            IsRunning = dto.IsRunning,
            TargetPid = dto.TargetPid,
            TargetSessionId = dto.TargetSessionId,
            CurrentSessionId = dto.CurrentSessionId,
            InteractiveSessionActive = dto.InteractiveSessionActive,
            LogFilePath = dto.LogFilePath ?? string.Empty,
            FallbackLogPath = dto.FallbackLogPath ?? string.Empty,
            ServiceName = dto.ServiceName ?? string.Empty,
            Detail = dto.Detail ?? string.Empty,
            AgentResolveRequest = req
        };

        return new ConsoleResolveResult(true, source.Detail, source);
    }

    public async Task StreamConsoleAsync(
        PcProfile profile,
        RemoteConsoleSource source,
        Action<ConsoleStreamEvent> onEvent,
        CancellationToken ct)
    {
        if (!profile.IsAgentPaired)
        {
            onEvent(new ConsoleStreamEvent(ConsoleStreamEventKind.Warning, "Host is not paired with PC Control Agent."));
            onEvent(new ConsoleStreamEvent(ConsoleStreamEventKind.StreamEnded, "Not paired."));
            return;
        }

        ConsoleResolveRequestDto req = source.AgentResolveRequest ?? new ConsoleResolveRequestDto
        {
            WindowsServiceName = source.ServiceName ?? string.Empty,
            TargetPid = source.TargetPid > 0 ? source.TargetPid : null
        };

        var qp = new List<string>();
        if (!string.IsNullOrWhiteSpace(req.ScriptId))
            qp.Add($"scriptId={Uri.EscapeDataString(req.ScriptId)}");
        if (!string.IsNullOrWhiteSpace(req.WindowsServiceName))
            qp.Add($"serviceName={Uri.EscapeDataString(req.WindowsServiceName)}");
        else if (!string.IsNullOrWhiteSpace(source.ServiceName))
            qp.Add($"serviceName={Uri.EscapeDataString(source.ServiceName)}");
        if (req.TargetPid is > 0)
            qp.Add($"pid={req.TargetPid.Value}");
        else if (source.TargetPid > 0)
            qp.Add($"pid={source.TargetPid}");
        if (!string.IsNullOrWhiteSpace(req.ProcessName))
            qp.Add($"procName={Uri.EscapeDataString(req.ProcessName)}");
        if (!string.IsNullOrWhiteSpace(req.ProcessCommandMatch))
            qp.Add($"cmdMatch={Uri.EscapeDataString(req.ProcessCommandMatch)}");
        if (!string.IsNullOrWhiteSpace(req.WorkingDirectory))
            qp.Add($"workDir={Uri.EscapeDataString(req.WorkingDirectory)}");

        Uri wsUri = BuildAgentWebSocketUri(profile, AgentRoutes.WsConsole, string.Join('&', qp));
        using ClientWebSocket ws = CreatePinnedWebSocket(profile);

        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromSeconds(10));

        try
        {
            await ws.ConnectAsync(wsUri, connectCts.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            onEvent(new ConsoleStreamEvent(ConsoleStreamEventKind.Warning, $"Agent console stream error: {FormatHttpException(ex)}"));
            onEvent(new ConsoleStreamEvent(ConsoleStreamEventKind.StreamEnded, FormatHttpException(ex)));
            return;
        }

        var chunkSplitter = new ConsoleChunkLineSplitter();
        byte[] buffer = new byte[32768];
        using var ms = new MemoryStream();

        try
        {
            // If query params were completely empty, send the resolve request as the initial JSON frame
            if (qp.Count == 0)
            {
                byte[] initBytes = JsonSerializer.SerializeToUtf8Bytes(req, ProtocolJson.Default);
                await ws.SendAsync(initBytes, WebSocketMessageType.Text, endOfMessage: true, ct);
            }

            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                ms.SetLength(0);
                WebSocketReceiveResult res;
                do
                {
                    res = await ws.ReceiveAsync(buffer, ct);
                    if (res.MessageType == WebSocketMessageType.Close)
                    {
                        FlushSplitter(chunkSplitter, onEvent);
                        if (!ct.IsCancellationRequested)
                            onEvent(new ConsoleStreamEvent(ConsoleStreamEventKind.StreamEnded, "Stream disconnected."));
                        return;
                    }
                    if (res.Count > 0)
                        ms.Write(buffer, 0, res.Count);
                } while (!res.EndOfMessage);

                if (res.MessageType != WebSocketMessageType.Text || ms.Length == 0)
                    continue;

                string json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                var frame = TryDeserialize<ConsoleStreamFrameDto>(json);
                if (frame is null) continue;

                switch (frame.Kind?.Trim())
                {
                    case "Chunk":
                        foreach (var op in chunkSplitter.PushChunk(frame.Text ?? string.Empty))
                        {
                            onEvent(op.Kind == ConsoleDeltaKind.ReplaceLast
                                ? new ConsoleStreamEvent(ConsoleStreamEventKind.ReplaceLastLine, op.Text)
                                : new ConsoleStreamEvent(ConsoleStreamEventKind.AppendLine, op.Text));
                        }
                        break;

                    case "AppendLine":
                        onEvent(new ConsoleStreamEvent(ConsoleStreamEventKind.AppendLine, frame.Text ?? string.Empty));
                        break;

                    case "ReplaceLastLine":
                        onEvent(new ConsoleStreamEvent(ConsoleStreamEventKind.ReplaceLastLine, frame.Text ?? string.Empty));
                        break;

                    case "Clear":
                        chunkSplitter.Reset();
                        onEvent(new ConsoleStreamEvent(ConsoleStreamEventKind.Clear, string.Empty));
                        break;

                    case "StatusMessage":
                        onEvent(new ConsoleStreamEvent(ConsoleStreamEventKind.StatusMessage, frame.Text ?? string.Empty));
                        break;

                    case "Warning":
                        onEvent(new ConsoleStreamEvent(ConsoleStreamEventKind.Warning, frame.Text ?? string.Empty));
                        break;

                    case "SourceSwitched":
                        ConsoleSourceKind? newKind = Enum.TryParse<ConsoleSourceKind>(frame.NewSourceKind, ignoreCase: true, out var parsedKind)
                            ? parsedKind
                            : null;
                        onEvent(new ConsoleStreamEvent(ConsoleStreamEventKind.SourceSwitched, frame.Text ?? string.Empty, newKind));
                        break;

                    case "StreamEnded":
                        FlushSplitter(chunkSplitter, onEvent);
                        onEvent(new ConsoleStreamEvent(ConsoleStreamEventKind.StreamEnded, frame.Text ?? "Stream ended."));
                        return;
                }
            }

            FlushSplitter(chunkSplitter, onEvent);
            if (!ct.IsCancellationRequested)
                onEvent(new ConsoleStreamEvent(ConsoleStreamEventKind.StreamEnded, "Stream disconnected."));
        }
        catch (OperationCanceledException)
        {
            // Clean close by caller
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                onEvent(new ConsoleStreamEvent(ConsoleStreamEventKind.Warning, $"Stream error: {FormatHttpException(ex)}"));
                onEvent(new ConsoleStreamEvent(ConsoleStreamEventKind.StreamEnded, ex.Message));
            }
        }
        finally
        {
            await CloseWebSocketGracefullyAsync(ws);
        }
    }

    // -------------------------------------------------------------------------
    // SSH Management & One-Click Local ~/.ssh/config Auto-Setup
    // -------------------------------------------------------------------------

    public async Task<AuthorizedKeysQueryResult> GetSshInfoAsync(PcProfile profile, CancellationToken ct)
    {
        var (ok, _, body, _, err) = await SendAuthenticatedRawAsync(
            profile, HttpMethod.Get, AgentRoutes.SshInfo, null, 14000, ct);
        if (!ok)
            return new AuthorizedKeysQueryResult(false, err, null);

        var dto = TryDeserialize<SshInfoResponseDto>(body);
        if (dto is null)
            return new AuthorizedKeysQueryResult(false, "Agent returned an empty SSH info response.", null);

        var keys = (dto.Keys ?? []).Select(k => new RemoteAuthorizedKeyEntry(
            k.KeyType ?? string.Empty,
            k.KeyBase64 ?? string.Empty,
            k.Comment ?? string.Empty,
            string.IsNullOrWhiteSpace(k.FingerprintSha256)
                ? RemoteServicesController.ComputeSha256Fingerprint(k.KeyBase64 ?? string.Empty)
                : k.FingerprintSha256,
            k.RawLine ?? string.Empty,
            string.IsNullOrWhiteSpace(k.SourceFile) ? dto.AuthorizedKeysPath : k.SourceFile)).ToList();

        var info = new RemoteSshdInfo(
            dto.IsAdmin,
            dto.AuthorizedKeysPath ?? string.Empty,
            string.IsNullOrWhiteSpace(dto.PasswordAuthSetting) ? "Unknown" : dto.PasswordAuthSetting,
            keys);

        return new AuthorizedKeysQueryResult(true, $"Loaded {keys.Count} authorized key(s).", info);
    }

    public async Task<SshAutoSetupResponse> AutoSetupSshAsync(
        PcProfile profile,
        SshAutoSetupRequest request,
        CancellationToken ct)
    {
        var (ok, _, body, _, err) = await SendAuthenticatedRawAsync(
            profile, HttpMethod.Post, AgentRoutes.SshAutoSetup, request, 18000, ct);

        var parsed = TryDeserialize<SshAutoSetupResponse>(body);
        if (parsed is not null)
            return parsed;

        return new SshAutoSetupResponse
        {
            Success = ok,
            Message = ok ? "SSH key installed on remote host." : err
        };
    }

    public Task<CommandResult> RevokeSshKeyAsync(
        PcProfile profile,
        string keyBase64,
        string? fingerprintSha256,
        CancellationToken ct)
    {
        var req = new RevokeKeyRequestDto
        {
            KeyBase64 = (keyBase64 ?? string.Empty).Trim(),
            FingerprintSha256 = (fingerprintSha256 ?? string.Empty).Trim()
        };

        return SendActionAsync(profile, AgentRoutes.SshRevokeKey, req, 15000, "Authorized key revoked.", ct);
    }

    /// <summary>
    /// End-to-end one-click SSH fallback setup over the paired Agent:
    /// 1) Ensures <c>~/.ssh/id_ed25519</c> exists locally (generating it via <c>ssh-keygen</c> if absent),
    /// 2) Deploys <c>id_ed25519.pub</c> to the remote host via <see cref="AutoSetupSshAsync"/>,
    /// 3) Upserts a dual-boot-safe <c>Host</c> block (<c>CheckHostIP no</c> + unique <c>HostKeyAlias</c>)
    ///    into local <c>~/.ssh/config</c>, and updates <paramref name="profile"/>.
    /// </summary>
    public async Task<CommandResult> AutoConfigureLocalSshAsync(
        PcProfile profile,
        string? preferredAlias = null,
        CancellationToken ct = default)
    {
        if (!profile.IsAgentPaired)
            return new CommandResult(false, "Pair with PC Control Agent before running one-click SSH setup.");

        var (keyOk, privPath, pubKey, keyErr) = await EnsureLocalEd25519KeyAsync(ct);
        if (!keyOk)
            return new CommandResult(false, keyErr);

        string alias = SshConfigBlockBuilder.SanitizeAlias(
            !string.IsNullOrWhiteSpace(preferredAlias)
                ? preferredAlias
                : (!string.IsNullOrWhiteSpace(profile.SshHost)
                    ? profile.SshHost
                    : SshConfigBlockBuilder.BuildDefaultHostKeyAlias(profile.DisplayName, profile.EffectiveOsKind.ToString())));

        var setupResp = await AutoSetupSshAsync(profile, new SshAutoSetupRequest
        {
            ClientPublicKey = pubKey,
            KeyComment = $"pc-control@{Environment.MachineName}",
            PreferredAlias = alias
        }, ct);

        if (!setupResp.Success)
            return new CommandResult(false, string.IsNullOrWhiteSpace(setupResp.Message) ? "Remote SSH key installation failed." : setupResp.Message);

        return await AutoConfigureLocalSshAsync(profile, setupResp, privPath, alias);
    }

    /// <summary>
    /// Writes/upserts the local <c>~/.ssh/config</c> block for a completed <see cref="SshAutoSetupResponse"/>
    /// with <c>CheckHostIP no</c> and distinct <c>HostKeyAlias</c>, and updates <paramref name="profile"/>.
    /// </summary>
    public Task<CommandResult> AutoConfigureLocalSshAsync(
        PcProfile profile,
        SshAutoSetupResponse setupResponse,
        string? identityFilePath = null,
        string? preferredAlias = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(setupResponse);

        try
        {
            string sshDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".ssh");
            Directory.CreateDirectory(sshDir);

            string resolvedIdentity = identityFilePath ?? Path.Combine(sshDir, "id_ed25519");
            string portableIdentity = resolvedIdentity.Replace('\\', '/');
            if (!File.Exists(resolvedIdentity))
                portableIdentity = string.Empty;

            string osStr = profile.EffectiveOsKind == RemoteOsKind.Auto ? string.Empty : profile.EffectiveOsKind.ToString();
            string alias = SshConfigBlockBuilder.SanitizeAlias(
                !string.IsNullOrWhiteSpace(preferredAlias)
                    ? preferredAlias
                    : (!string.IsNullOrWhiteSpace(setupResponse.HostKeyAlias)
                        ? setupResponse.HostKeyAlias
                        : (!string.IsNullOrWhiteSpace(profile.SshHost)
                            ? profile.SshHost
                            : SshConfigBlockBuilder.BuildDefaultHostKeyAlias(profile.DisplayName, osStr))));

            string hostKeyAlias = SshConfigBlockBuilder.SanitizeAlias(
                !string.IsNullOrWhiteSpace(setupResponse.HostKeyAlias)
                    ? setupResponse.HostKeyAlias
                    : SshConfigBlockBuilder.BuildDefaultHostKeyAlias(alias, osStr));

            string hostName = !string.IsNullOrWhiteSpace(profile.HostIp)
                ? profile.HostIp.Trim()
                : (setupResponse.SuggestedHostName?.Trim() ?? string.Empty);

            if (string.IsNullOrWhiteSpace(hostName))
                return Task.FromResult(new CommandResult(false, "Host IP address is missing; cannot write ~/.ssh/config."));

            int port = setupResponse.SshPort is >= 1 and <= 65535
                ? setupResponse.SshPort
                : (profile.SshPort is >= 1 and <= 65535 ? profile.SshPort : 22);

            string user = !string.IsNullOrWhiteSpace(setupResponse.SshUser)
                ? setupResponse.SshUser.Trim()
                : profile.SshUsername.Trim();

            var spec = new SshHostBlockSpec
            {
                Alias = alias,
                HostName = hostName,
                User = user,
                Port = port,
                HostKeyAlias = hostKeyAlias,
                IdentityFile = portableIdentity,
                CheckHostIp = false,
                IdentitiesOnly = !string.IsNullOrEmpty(portableIdentity)
            };

            string configPath = Path.Combine(sshDir, "config");
            string existing = File.Exists(configPath) ? File.ReadAllText(configPath) : string.Empty;
            string updated = SshConfigBlockBuilder.UpsertHostBlock(existing, spec);

            string tmp = configPath + ".pccontrol.tmp";
            File.WriteAllText(tmp, updated, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, configPath, overwrite: true);

            profile.SshHost = alias;
            if (!string.IsNullOrWhiteSpace(user))
                profile.SshUsername = user;
            profile.SshPort = port;

            string detail = $"Configured Host '{alias}' ({hostName}:{port}, HostKeyAlias={hostKeyAlias}) in ~/.ssh/config.";
            return Task.FromResult(new CommandResult(true, $"SSH fallback configured as '{alias}'!", detail));
        }
        catch (Exception ex)
        {
            return Task.FromResult(new CommandResult(false, $"Could not update ~/.ssh/config: {ex.Message}"));
        }
    }

    public static async Task<(bool Success, string PrivateKeyPath, string PublicKeyContent, string Message)> EnsureLocalEd25519KeyAsync(
        CancellationToken ct = default)
    {
        try
        {
            string sshDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".ssh");
            Directory.CreateDirectory(sshDir);

            string privPath = Path.Combine(sshDir, "id_ed25519");
            string pubPath = privPath + ".pub";

            if (!File.Exists(privPath) || !File.Exists(pubPath))
            {
                string keygenExe = ResolveSshKeygenExecutable();
                var psi = new ProcessStartInfo
                {
                    FileName = keygenExe,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                psi.ArgumentList.Add("-t");
                psi.ArgumentList.Add("ed25519");
                psi.ArgumentList.Add("-N");
                psi.ArgumentList.Add(string.Empty);
                psi.ArgumentList.Add("-C");
                psi.ArgumentList.Add($"pc-control@{Environment.MachineName}");
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add(privPath);

                using var proc = Process.Start(psi);
                if (proc is null)
                    return (false, string.Empty, string.Empty, "Could not start ssh-keygen to create an SSH key.");

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
                Task<string> errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
                await proc.WaitForExitAsync(timeoutCts.Token);

                if (proc.ExitCode != 0 || !File.Exists(pubPath))
                {
                    string err = (await errTask).Trim();
                    return (false, string.Empty, string.Empty,
                        string.IsNullOrWhiteSpace(err) ? $"ssh-keygen failed (exit code {proc.ExitCode})." : err);
                }
            }

            string pubContent = (await File.ReadAllTextAsync(pubPath, ct)).Trim();
            if (string.IsNullOrWhiteSpace(pubContent))
                return (false, string.Empty, string.Empty, $"Local SSH public key at '{pubPath}' is empty.");

            return (true, privPath, pubContent, "SSH key ready.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, string.Empty, string.Empty, $"Failed to prepare local SSH key: {ex.Message}");
        }
    }

    private static string ResolveSshKeygenExecutable()
    {
        string sys32 = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "OpenSSH",
            "ssh-keygen.exe");
        return File.Exists(sys32) ? sys32 : "ssh-keygen.exe";
    }

    // -------------------------------------------------------------------------
    // Core Authenticated HTTP Transport
    // -------------------------------------------------------------------------

    private async Task<CommandResult> SendActionAsync(
        PcProfile profile,
        string route,
        object? payload,
        int timeoutMs,
        string fallbackSuccess,
        CancellationToken ct)
    {
        var (ok, _, body, _, err) = await SendAuthenticatedRawAsync(
            profile, HttpMethod.Post, route, payload, timeoutMs, ct);

        var dto = TryDeserialize<ActionResultDto>(body);
        if (dto is not null)
        {
            string msg = string.IsNullOrWhiteSpace(dto.Message)
                ? (dto.Success ? fallbackSuccess : err)
                : dto.Message;
            return new CommandResult(dto.Success, msg, dto.Detail ?? string.Empty);
        }

        return ok
            ? new CommandResult(true, fallbackSuccess)
            : new CommandResult(false, err);
    }

    private async Task<(bool Ok, HttpStatusCode StatusCode, string Body, bool TlsMismatch, string Error)> SendAuthenticatedRawAsync(
        PcProfile profile,
        HttpMethod method,
        string route,
        object? payload,
        int timeoutMs,
        CancellationToken ct)
    {
        if (!profile.IsAgentPaired)
            return (false, 0, string.Empty, false, "Host is not paired with PC Control Agent.");

        string host = profile.HostIp.Trim();
        int port = profile.EffectiveAgentPort;
        string thumb = profile.Agent.NormalizedThumbprint;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(Math.Clamp(timeoutMs, 250, 60000));

        try
        {
            HttpClient client = GetPinnedHttpClient(host, port, thumb);
            Uri uri = BuildAgentUri(host, port, route);
            using var req = new HttpRequestMessage(method, uri);
            AttachBearerAuth(req, profile);

            if (payload is not null)
            {
                string json = JsonSerializer.Serialize(payload, ProtocolJson.Default);
                req.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }
            else if (method == HttpMethod.Post)
            {
                req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            }

            using var resp = await client.SendAsync(req, timeoutCts.Token);
            string body = await resp.Content.ReadAsStringAsync(timeoutCts.Token);

            if (resp.IsSuccessStatusCode)
                return (true, resp.StatusCode, body, false, string.Empty);

            string errMsg = resp.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "Agent rejected authentication token — re-pair this host.",
                HttpStatusCode.Forbidden => TryExtractErrorMessage(body) ?? "Access denied by PC Control Agent (LAN-only policy or revoked token).",
                _ => TryExtractErrorMessage(body) ?? $"Agent returned HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase})."
            };
            return (false, resp.StatusCode, body, false, errMsg);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (false, 0, string.Empty, false, "PC Control Agent request timed out.");
        }
        catch (Exception ex)
        {
            bool tlsMismatch = IsTlsAuthenticationFailure(ex);
            string msg = tlsMismatch
                ? "Agent TLS certificate thumbprint mismatch (the host may have booted into another OS or regenerated its certificate)."
                : FormatHttpException(ex);
            return (false, 0, string.Empty, tlsMismatch, msg);
        }
    }

    // -------------------------------------------------------------------------
    // DTO <-> Desktop Model Mapping
    // -------------------------------------------------------------------------

    private static RemoteSleepPolicy MapSleepPolicy(SleepPolicyDto dto) => new()
    {
        ActiveSchemeName = dto.ActiveSchemeName ?? string.Empty,
        UnattendedSleepSeconds = dto.UnattendedSleepSeconds,
        NormalSleepSeconds = dto.NormalSleepSeconds,
        ActiveSystemRequests = dto.ActiveSystemRequests ?? [],
        IsLinux = dto.IsLinux,
        WakeOnLanEnabled = dto.WakeOnLanEnabled,
        SleepMasked = dto.SleepMasked,
        DualBootTargetEntry = dto.DualBootTargetEntry ?? string.Empty,
        CapturedAt = dto.CapturedAt == default ? DateTime.Now : dto.CapturedAt.ToLocalTime()
    };

    private static RemoteDisplaySnapshot MapDisplaySnapshot(DisplaySnapshotDto dto) => new()
    {
        GpuName = dto.GpuName ?? string.Empty,
        GpuPowerState = dto.GpuPowerState ?? string.Empty,
        TotalVramMb = dto.TotalVramMb,
        UsedDedicatedVramMb = dto.UsedDedicatedVramMb,
        UsedSharedVramMb = dto.UsedSharedVramMb,
        ConsoleDisplayState = dto.ConsoleDisplayState,
        IsLinux = dto.IsLinux,
        DisplayManagerName = dto.DisplayManagerName ?? string.Empty,
        DisplayManagerRunning = dto.DisplayManagerRunning,
        SystemdDefaultTarget = dto.SystemdDefaultTarget ?? string.Empty,
        VddDetected = dto.VddDetected,
        VddFriendlyName = dto.VddFriendlyName ?? string.Empty,
        VddInstanceId = dto.VddInstanceId ?? string.Empty,
        VddEnabled = dto.VddEnabled,
        PhysicalMonitorConnected = dto.PhysicalMonitorConnected,
        PhysicalMonitorName = dto.PhysicalMonitorName ?? string.Empty,
        ExplorerRunning = dto.ExplorerRunning,
        SunshineInstalled = dto.SunshineInstalled,
        SunshineRunning = dto.SunshineRunning,
        SunshineOutputName = dto.SunshineOutputName ?? string.Empty,
        InteractiveSessionActive = dto.InteractiveSessionActive,
        ActiveDisplays = (dto.ActiveDisplays ?? []).Select(d => new RemoteDisplayOutput
        {
            GdiName = d.GdiName ?? string.Empty,
            FriendlyName = d.FriendlyName ?? string.Empty,
            MonitorDevicePath = d.MonitorDevicePath ?? string.Empty,
            AdapterName = d.AdapterName ?? string.Empty,
            IsVirtual = d.IsVirtual,
            Active = d.Active,
            Primary = d.Primary,
            Width = d.Width,
            Height = d.Height,
            RefreshHz = d.RefreshHz
        }).ToList(),
        TopVramProcesses = (dto.TopVramProcesses ?? [])
            .Select(p => new RemoteGpuVramProcess
            {
                Pid = p.Pid,
                Name = p.Name ?? string.Empty,
                DedicatedMb = p.DedicatedMb
            })
            .OrderByDescending(p => p.DedicatedMb)
            .ToList(),
        CapturedAt = DateTime.Now
    };

    private static RemoteServiceStatus MapServiceStatus(ServiceStatusDto dto) => new()
    {
        RequestedName = dto.RequestedName ?? string.Empty,
        ActualName = dto.ActualName ?? string.Empty,
        DisplayName = dto.DisplayName ?? string.Empty,
        Status = dto.Status ?? "Unknown",
        StartType = dto.StartType ?? "Unknown",
        Scope = string.IsNullOrWhiteSpace(dto.Scope) ? "system" : dto.Scope,
        Exists = dto.Exists
    };

    private static ScriptSpecDto MapToScriptSpecDto(ManagedScriptService s) => new()
    {
        Id = s.Id ?? string.Empty,
        DisplayName = s.DisplayName ?? string.Empty,
        WorkingDirectory = s.WorkingDirectory ?? "~",
        StartCommand = s.StartCommand ?? string.Empty,
        ScriptGlob = s.ScriptGlob ?? string.Empty,
        SelectedScript = s.SelectedScript ?? string.Empty,
        ProcessName = s.ProcessName ?? string.Empty,
        ProcessCommandMatch = s.ProcessCommandMatch ?? string.Empty,
        StopCommand = s.StopCommand ?? string.Empty,
        LocalHealthUrl = s.LocalHealthUrl ?? string.Empty,
        LocalPropsUrl = s.LocalPropsUrl ?? string.Empty,
        OptionValues = s.OptionValues is not null
            ? new Dictionary<string, string>(s.OptionValues, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
        DetectedOptions = (s.DetectedOptions ?? []).Select(o => new ScriptOptionDefinitionDto
        {
            Name = o.Name,
            Label = o.Label,
            Kind = o.Kind.ToString(),
            DefaultValue = o.DefaultValue,
            Description = o.Description,
            AllowCustom = o.AllowCustom,
            ArgTemplate = o.ArgTemplate,
            Choices = (o.Choices ?? []).Select(c => new ScriptOptionChoiceDto
            {
                Value = c.Value,
                Label = c.Label,
                Description = c.Description
            }).ToList()
        }).ToList()
    };

    private static RemoteScriptServiceStatus MapScriptStatus(ScriptStatusDto dto) => new()
    {
        Id = dto.Id ?? string.Empty,
        Running = dto.Running,
        Pids = dto.Pids ?? [],
        ListeningPort = dto.ListeningPort,
        HealthOk = dto.HealthOk,
        LoadedModel = dto.LoadedModel ?? string.Empty,
        ContextLength = dto.ContextLength,
        Detail = dto.Detail ?? string.Empty,
        DiscoveredScripts = dto.DiscoveredScripts ?? [],
        ScriptMetadataScanned = dto.ScriptMetadataScanned,
        ScriptMetadataHeader = dto.ScriptMetadataHeader ?? string.Empty,
        AppliedOptionValues = dto.AppliedOptionValues is not null
            ? new Dictionary<string, string>(dto.AppliedOptionValues, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    };

    private static ConsoleResolveRequestDto BuildConsoleResolveRequest(ConsoleTargetRequest target) => new()
    {
        Key = target.Key ?? string.Empty,
        DisplayName = target.DisplayName ?? string.Empty,
        ScriptId = target.ScriptService?.Id ?? string.Empty,
        WindowsServiceName = target.WindowsServiceName?.Trim() ?? string.Empty,
        TargetPid = target.TargetPid,
        ProcessName = !string.IsNullOrWhiteSpace(target.ProcessName)
            ? target.ProcessName.Trim()
            : (target.ScriptService?.ProcessName?.Trim() ?? string.Empty),
        ProcessCommandMatch = !string.IsNullOrWhiteSpace(target.ProcessCommandMatch)
            ? target.ProcessCommandMatch.Trim()
            : (target.ScriptService?.ProcessCommandMatch?.Trim() ?? string.Empty),
        WorkingDirectory = !string.IsNullOrWhiteSpace(target.WorkingDirectory)
            ? target.WorkingDirectory.Trim()
            : (target.ScriptService?.WorkingDirectory?.Trim() ?? string.Empty)
    };

    private static void FlushSplitter(ConsoleChunkLineSplitter splitter, Action<ConsoleStreamEvent> onEvent)
    {
        foreach (var op in splitter.FlushTrailing())
        {
            onEvent(op.Kind == ConsoleDeltaKind.ReplaceLast
                ? new ConsoleStreamEvent(ConsoleStreamEventKind.ReplaceLastLine, op.Text)
                : new ConsoleStreamEvent(ConsoleStreamEventKind.AppendLine, op.Text));
        }
    }

    private static async Task CloseWebSocketGracefullyAsync(ClientWebSocket ws)
    {
        try
        {
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var cts = new CancellationTokenSource(500);
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "closed", cts.Token);
            }
        }
        catch { }
    }

    private static T? TryDeserialize<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<T>(json, ProtocolJson.Default);
        }
        catch
        {
            return null;
        }
    }

    private static string? TryExtractErrorMessage(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(m.GetString()))
                    return m.GetString();
                if (doc.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e.GetString()))
                    return e.GetString();
                if (doc.RootElement.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(d.GetString()))
                    return d.GetString();
            }
        }
        catch { }

        string trimmed = body.Trim();
        return trimmed.Length > 200 ? trimmed[..197] + "…" : trimmed;
    }

    private static bool IsTlsAuthenticationFailure(Exception ex)
    {
        Exception? cur = ex;
        while (cur is not null)
        {
            if (cur is AuthenticationException)
                return true;
            cur = cur.InnerException;
        }
        return false;
    }

    private static string FormatHttpException(Exception ex)
    {
        Exception root = ex;
        while (root.InnerException is not null)
            root = root.InnerException;
        return root.Message;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var client in _pinnedClients.Values)
            client.Dispose();
        _pinnedClients.Clear();
    }
}
