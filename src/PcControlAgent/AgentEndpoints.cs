using System.Net;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using PcControl.Protocol;
using PcControlAgent.Services;

namespace PcControlAgent;

/// <summary>
/// Configures security middleware (LAN-only IP guard + Bearer token auth + loopback local CLI control)
/// and maps every HTTP and WebSocket route defined in <see cref="AgentRoutes"/>.
/// </summary>
public static class AgentEndpoints
{
    private static readonly DateTimeOffset ProcessStartedUtc = DateTimeOffset.UtcNow;

    private static readonly HashSet<string> PublicRoutes = new(StringComparer.OrdinalIgnoreCase)
    {
        AgentRoutes.Health,
        AgentRoutes.PairStatus,
        AgentRoutes.PairComplete
    };

    public static void ConfigurePipelineAndRoutes(WebApplication app)
    {
        var config = app.Services.GetRequiredService<AgentConfig>();
        var authStore = app.Services.GetRequiredService<CertAndAuthStore>();

        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(25)
        });

        // 1. LAN-only source IP enforcement
        app.Use(async (ctx, next) =>
        {
            if (config.AllowLanOnly && !CertAndAuthStore.IsAllowedLanAddress(ctx.Connection.RemoteIpAddress))
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                await ctx.Response.WriteAsJsonAsync(
                    ActionResultDto.Fail("Forbidden: PcControlAgent accepts LAN connections only."),
                    ProtocolJson.Default,
                    ctx.RequestAborted);
                return;
            }

            await next();
        });

        // 2. Authentication & local loopback trigger guard
        app.Use(async (ctx, next) =>
        {
            string path = ctx.Request.Path.Value ?? string.Empty;

            if (PublicRoutes.Contains(path))
            {
                await next();
                return;
            }

            if (path.Equals(AgentRoutes.LocalPairTrigger, StringComparison.OrdinalIgnoreCase))
            {
                IPAddress? remoteIp = ctx.Connection.RemoteIpAddress;
                IPAddress? normalizedIp = remoteIp is not null && remoteIp.IsIPv4MappedToIPv6
                    ? remoteIp.MapToIPv4()
                    : remoteIp;

                bool isLoopback = normalizedIp is not null && IPAddress.IsLoopback(normalizedIp);
                string providedSecret = ctx.Request.Headers[CertAndAuthStore.LocalSecretHeader].ToString();

                if (!isLoopback || !authStore.ValidateLocalSecret(providedSecret))
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await ctx.Response.WriteAsJsonAsync(
                        ActionResultDto.Fail("Forbidden: local pairing trigger requires loopback and valid local secret."),
                        ProtocolJson.Default,
                        ctx.RequestAborted);
                    return;
                }

                await next();
                return;
            }

            if (!authStore.TryAuthenticateHttpRequest(ctx, out _))
            {
                ctx.Response.Headers.WWWAuthenticate = ProtocolConstants.AuthorizationScheme;
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await ctx.Response.WriteAsJsonAsync(
                    ActionResultDto.Fail("Unauthorized: valid Bearer token required."),
                    ProtocolJson.Default,
                    ctx.RequestAborted);
                return;
            }

            await next();
        });

        // =====================================================================
        // Public Health & Pairing Routes
        // =====================================================================

        app.MapGet(AgentRoutes.Health, (AgentConfig cfg, CertAndAuthStore auth) =>
        {
            return Results.Json(new HealthResponse
            {
                Ok = true,
                ProtocolVersion = ProtocolConstants.ProtocolVersion,
                MachineId = cfg.MachineId,
                OsId = cfg.OsId,
                OsKind = AgentConfig.CurrentOsKind,
                Hostname = Environment.MachineName,
                DisplayName = cfg.DisplayName,
                TlsThumbprint = auth.TlsThumbprint,
                PairingActive = auth.IsPairingActive,
                UptimeSeconds = GetUptimeSeconds()
            }, ProtocolJson.Default);
        });

        app.MapGet(AgentRoutes.PairStatus, (CertAndAuthStore auth) =>
            Results.Json(auth.GetPairingStatus(), ProtocolJson.Default));

        app.MapPost(AgentRoutes.PairComplete, async (
            PairingCompleteRequest request,
            AgentConfig cfg,
            CertAndAuthStore auth,
            BootManagerService boot,
            SshSetupService ssh,
            CancellationToken ct) =>
        {
            bool paired = auth.TryCompletePairing(
                request,
                out PairedClientRecord? record,
                out string token,
                out string message);

            if (!paired || record is null)
            {
                int statusCode = auth.GetPairingStatus().LockedOut || !auth.IsPairingActive
                    ? StatusCodes.Status403Forbidden
                    : StatusCodes.Status401Unauthorized;

                return Results.Json(new PairingCompleteResponse
                {
                    Success = false,
                    Message = message
                }, ProtocolJson.Default, statusCode: statusCode);
            }

            AgentInfoResponse info = await BuildAgentInfoAsync(cfg, auth, boot, ssh, ct);
            return Results.Json(new PairingCompleteResponse
            {
                Success = true,
                Message = message,
                ClientId = record.ClientId,
                AuthToken = token,
                AgentInfo = info
            }, ProtocolJson.Default);
        });

        app.MapPost(AgentRoutes.LocalPairTrigger, (CertAndAuthStore auth) =>
        {
            PairingWindowInfo window = auth.StartPairingWindow();
            return Results.Json(window, ProtocolJson.Default);
        });

        // =====================================================================
        // Authenticated Host Info
        // =====================================================================

        app.MapGet(AgentRoutes.Info, async (
            AgentConfig cfg,
            CertAndAuthStore auth,
            BootManagerService boot,
            SshSetupService ssh,
            CancellationToken ct) =>
        {
            AgentInfoResponse info = await BuildAgentInfoAsync(cfg, auth, boot, ssh, ct);
            return Results.Json(info, ProtocolJson.Default);
        });

        // =====================================================================
        // Power & Keep-Awake
        // =====================================================================

        app.MapPost(AgentRoutes.PowerSleep, async (
            HttpContext ctx,
            PowerAndKeepAwakeService power,
            CancellationToken ct) =>
        {
            var req = await ReadOptionalJsonAsync<SleepRequestDto>(ctx, ct);
            return Results.Json(await power.SleepAsync(req, ct), ProtocolJson.Default);
        });

        app.MapPost(AgentRoutes.PowerRestart, async (
            PowerAndKeepAwakeService power,
            CancellationToken ct) =>
            Results.Json(await power.RestartAsync(ct), ProtocolJson.Default));

        app.MapPost(AgentRoutes.PowerShutdown, async (
            PowerAndKeepAwakeService power,
            CancellationToken ct) =>
            Results.Json(await power.ShutdownAsync(ct), ProtocolJson.Default));

        app.MapGet(AgentRoutes.PowerSleepPolicy, async (
            PowerAndKeepAwakeService power,
            CancellationToken ct) =>
            Results.Json(await power.QuerySleepPolicyAsync(ct), ProtocolJson.Default));

        app.MapPost(AgentRoutes.PowerUnattendedSleep, async (
            UnattendSleepRequestDto req,
            PowerAndKeepAwakeService power,
            CancellationToken ct) =>
        {
            var (success, message, policy) = await power.SetUnattendedSleepAsync(req, ct);
            return Results.Json(new
            {
                success,
                message,
                detail = string.Empty,
                policy
            }, ProtocolJson.Default);
        });

        app.MapPost(AgentRoutes.KeepAwakeLease, async (
            HttpContext ctx,
            PowerAndKeepAwakeService power,
            CancellationToken ct) =>
        {
            var req = await ReadOptionalJsonAsync<KeepAwakeLeaseRequestDto>(ctx, ct);
            return Results.Json(await power.AcquireOrRenewKeepAwakeAsync(req, ct), ProtocolJson.Default);
        });

        app.MapPost(AgentRoutes.KeepAwakeRelease, async (
            PowerAndKeepAwakeService power,
            CancellationToken ct) =>
            Results.Json(await power.ReleaseKeepAwakeAsync(ct), ProtocolJson.Default));

        // =====================================================================
        // UEFI Boot Manager (Sticky Dual-Boot Switching)
        // =====================================================================

        app.MapGet(AgentRoutes.BootState, async (
            HttpContext ctx,
            BootManagerService boot,
            CancellationToken ct) =>
        {
            bool force = TryReadBoolQuery(ctx.Request.Query, "force")
                || TryReadBoolQuery(ctx.Request.Query, "refresh");
            return Results.Json(await boot.GetBootStateAsync(force, ct), ProtocolJson.Default);
        });

        app.MapPost(AgentRoutes.BootSwitch, async (
            BootSwitchRequest req,
            BootManagerService boot,
            IServiceProvider sp,
            CancellationToken ct) =>
        {
            BootSwitchResponse result = await boot.SwitchBootOsAsync(req, ct);
            sp.GetService<LanDiscoveryService>()?.InvalidateBootCache();
            return Results.Json(result, ProtocolJson.Default);
        });

        // =====================================================================
        // Display & GPU VRAM
        // =====================================================================

        app.MapGet(AgentRoutes.DisplaySnapshot, async (
            HttpContext ctx,
            DisplayAndVramService display,
            CancellationToken ct) =>
        {
            string? preferredVdd = ctx.Request.Query["preferredVdd"].FirstOrDefault();
            bool fastOnly = TryReadBoolQuery(ctx.Request.Query, "fast")
                || TryReadBoolQuery(ctx.Request.Query, "fastOnly");
            return Results.Json(await display.GetSnapshotAsync(preferredVdd, fastOnly, ct), ProtocolJson.Default);
        });

        app.MapPost(AgentRoutes.DisplayMode, async (
            DisplayModeRequestDto req,
            DisplayAndVramService display,
            CancellationToken ct) =>
            Results.Json(await display.ApplyDisplayModeAsync(req, ct), ProtocolJson.Default));

        // =====================================================================
        // Native OS Services & Managed Scripts
        // =====================================================================

        app.MapPost(AgentRoutes.ServicesStatus, async (
            ServiceStatusRequestDto req,
            ServicesAndScriptsService svc,
            CancellationToken ct) =>
            Results.Json(await svc.GetServicesStatusAsync(req, ct), ProtocolJson.Default));

        app.MapGet(AgentRoutes.ServicesList, async (
            ServicesAndScriptsService svc,
            CancellationToken ct) =>
            Results.Json(await svc.ListAllServicesAsync(ct), ProtocolJson.Default));

        app.MapPost(AgentRoutes.ServicesAction, async (
            ServiceActionRequestDto req,
            ServicesAndScriptsService svc,
            CancellationToken ct) =>
            Results.Json(await svc.ControlServiceAsync(req, ct), ProtocolJson.Default));

        app.MapPost(AgentRoutes.ServicesStartType, async (
            ServiceStartTypeRequestDto req,
            ServicesAndScriptsService svc,
            CancellationToken ct) =>
            Results.Json(await svc.SetServiceStartTypeAsync(req, ct), ProtocolJson.Default));

        app.MapPost(AgentRoutes.ScriptsStatus, async (
            ScriptStatusRequestDto req,
            ServicesAndScriptsService svc,
            CancellationToken ct) =>
            Results.Json(await svc.GetScriptStatusesAsync(req, ct), ProtocolJson.Default));

        app.MapPost(AgentRoutes.ScriptsStart, async (
            ScriptStartRequestDto req,
            ServicesAndScriptsService svc,
            CancellationToken ct) =>
            Results.Json(await svc.StartScriptAsync(req, ct), ProtocolJson.Default));

        app.MapPost(AgentRoutes.ScriptsStop, async (
            ScriptStopRequestDto req,
            ServicesAndScriptsService svc,
            CancellationToken ct) =>
            Results.Json(await svc.StopScriptAsync(req, ct), ProtocolJson.Default));

        app.MapPost(AgentRoutes.ScriptsBrowse, async (
            BrowseDirectoryRequestDto req,
            ServicesAndScriptsService svc,
            CancellationToken ct) =>
            Results.Json(await svc.BrowseDirectoryAsync(req, ct), ProtocolJson.Default));

        app.MapPost(AgentRoutes.ScriptsAnalyze, async (
            AnalyzeScriptRequestDto req,
            ServicesAndScriptsService svc,
            CancellationToken ct) =>
        {
            try
            {
                return Results.Json(await svc.AnalyzeScriptAsync(req, ct), ProtocolJson.Default);
            }
            catch (FileNotFoundException ex)
            {
                return Results.Json(
                    ActionResultDto.Fail(ex.Message),
                    ProtocolJson.Default,
                    statusCode: StatusCodes.Status404NotFound);
            }
            catch (DirectoryNotFoundException ex)
            {
                return Results.Json(
                    ActionResultDto.Fail(ex.Message),
                    ProtocolJson.Default,
                    statusCode: StatusCodes.Status404NotFound);
            }
            catch (ArgumentException ex)
            {
                return Results.Json(
                    ActionResultDto.Fail(ex.Message),
                    ProtocolJson.Default,
                    statusCode: StatusCodes.Status400BadRequest);
            }
        });

        app.MapGet(AgentRoutes.ScriptsRunningApps, async (
            ServicesAndScriptsService svc,
            CancellationToken ct) =>
            Results.Json(await svc.DiscoverRunningAppsAsync(ct), ProtocolJson.Default));

        app.MapGet(AgentRoutes.PortsScan, async (
            HttpContext ctx,
            ServicesAndScriptsService svc,
            CancellationToken ct) =>
        {
            bool includeHigh = TryReadBoolQuery(ctx.Request.Query, "includeHigh")
                || TryReadBoolQuery(ctx.Request.Query, "includeHighPorts");
            return Results.Json(await svc.ScanListeningPortsAsync(includeHigh, ct), ProtocolJson.Default);
        });

        app.MapPost(AgentRoutes.ConsoleResolve, async (
            ConsoleResolveRequestDto req,
            ServicesAndScriptsService svc,
            CancellationToken ct) =>
            Results.Json(await svc.ResolveConsoleAsync(req, ct), ProtocolJson.Default));

        // =====================================================================
        // SSH Info, One-Click Auto-Setup & Revocation
        // =====================================================================

        app.MapGet(AgentRoutes.SshInfo, async (SshSetupService ssh, CancellationToken ct) =>
            Results.Json(await ssh.GetSshInfoAsync(ct), ProtocolJson.Default));

        app.MapPost(AgentRoutes.SshAutoSetup, async (
            SshAutoSetupRequest req,
            SshSetupService ssh,
            CancellationToken ct) =>
            Results.Json(await ssh.AutoSetupSshAsync(req, ct), ProtocolJson.Default));

        app.MapPost(AgentRoutes.SshRevokeKey, async (
            RevokeKeyRequestDto req,
            SshSetupService ssh,
            CancellationToken ct) =>
            Results.Json(await ssh.RevokeKeyAsync(req, ct), ProtocolJson.Default));

        // =====================================================================
        // WebSocket Endpoints (VRAM Live Stream, Console Stream, TCP Tunnel)
        // =====================================================================

        app.Map(AgentRoutes.WsVram, async (
            HttpContext ctx,
            DisplayAndVramService display,
            CancellationToken ct) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsync("WebSocket upgrade required.", ct);
                return;
            }

            int intervalMs = 1000;
            if (int.TryParse(ctx.Request.Query["intervalMs"].FirstOrDefault(), out int parsedInterval))
                intervalMs = Math.Clamp(parsedInterval, 100, 10_000);

            string? preferredVdd = ctx.Request.Query["preferredVdd"].FirstOrDefault();

            using WebSocket ws = await ctx.WebSockets.AcceptWebSocketAsync();
            await display.StreamVramAsync(ws, intervalMs, preferredVdd, ct);
        });

        app.Map(AgentRoutes.WsConsole, async (
            HttpContext ctx,
            ServicesAndScriptsService svc,
            CancellationToken ct) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsync("WebSocket upgrade required.", ct);
                return;
            }

            var q = ctx.Request.Query;
            int? targetPid = int.TryParse(
                q["pid"].FirstOrDefault() ?? q["targetPid"].FirstOrDefault(),
                out int parsedPid) && parsedPid > 0
                ? parsedPid
                : null;

            var resolveReq = new ConsoleResolveRequestDto
            {
                Key = q["key"].FirstOrDefault() ?? string.Empty,
                DisplayName = q["displayName"].FirstOrDefault() ?? string.Empty,
                ScriptId = q["scriptId"].FirstOrDefault() ?? string.Empty,
                WindowsServiceName = q["serviceName"].FirstOrDefault()
                    ?? q["windowsServiceName"].FirstOrDefault()
                    ?? string.Empty,
                TargetPid = targetPid,
                ProcessName = q["procName"].FirstOrDefault()
                    ?? q["processName"].FirstOrDefault()
                    ?? string.Empty,
                ProcessCommandMatch = q["cmdMatch"].FirstOrDefault()
                    ?? q["processCommandMatch"].FirstOrDefault()
                    ?? string.Empty,
                WorkingDirectory = q["workDir"].FirstOrDefault()
                    ?? q["workingDirectory"].FirstOrDefault()
                    ?? string.Empty
            };

            using WebSocket ws = await ctx.WebSockets.AcceptWebSocketAsync();
            await svc.StreamConsoleAsync(ws, resolveReq, ct);
        });

        app.Map(AgentRoutes.WsTunnel, async (
            HttpContext ctx,
            TcpTunnelProxy tunnel,
            CancellationToken ct) =>
        {
            await tunnel.HandleWebSocketAsync(ctx, ct);
        });
    }

    internal static async Task<AgentInfoResponse> BuildAgentInfoAsync(
        AgentConfig cfg,
        CertAndAuthStore auth,
        BootManagerService boot,
        SshSetupService ssh,
        CancellationToken ct)
    {
        var net = AgentConfig.GetNetworkSnapshot();
        BootStateInfo? bootState = null;
        try
        {
            using var bootCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bootCts.CancelAfter(TimeSpan.FromSeconds(5));
            bootState = await boot.GetBootStateAsync(forceRefresh: false, bootCts.Token);
        }
        catch
        {
            bootState = boot.GetCachedBootState();
        }

        return new AgentInfoResponse
        {
            ProtocolVersion = ProtocolConstants.ProtocolVersion,
            AgentVersion = "2.0.0",
            MachineId = cfg.MachineId,
            OsId = cfg.OsId,
            OsKind = AgentConfig.CurrentOsKind,
            OsVersion = AgentConfig.CurrentOsVersion,
            Hostname = Environment.MachineName,
            DisplayName = cfg.DisplayName,
            AgentPort = cfg.AgentPort,
            TlsThumbprint = auth.TlsThumbprint,
            MacAddress = net.MacAddress,
            PrimaryIp = net.PrimaryIp,
            PrefixLength = net.PrefixLength,
            BroadcastAddress = net.BroadcastAddress,
            AdapterName = net.AdapterName,
            AdapterDescription = net.AdapterDescription,
            IpAddresses = net.AllLanIps,
            Capabilities =
            [
                "power",
                "keepawake",
                "boot",
                "display",
                "vram-ws",
                "services",
                "scripts",
                "ports",
                "console-ws",
                "tunnel-ws",
                "ssh-setup",
                "lan-discovery"
            ],
            BootState = bootState,
            SshUser = ssh.GetEffectiveSshUser(),
            SshPort = ssh.GetEffectiveSshPort(),
            HostKeyAlias = ssh.GetHostKeyAlias(),
            InteractiveSessionActive = Session1Helper.IsInteractiveConsoleSessionActive(),
            UptimeSeconds = GetUptimeSeconds(),
            PairedClientCount = auth.PairedClientCount
        };
    }

    private static long GetUptimeSeconds()
        => Math.Max(0, (long)(DateTimeOffset.UtcNow - ProcessStartedUtc).TotalSeconds);

    private static bool TryReadBoolQuery(IQueryCollection query, string key)
    {
        string? raw = query[key].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(raw)) return false;
        return raw.Equals("1", StringComparison.OrdinalIgnoreCase) ||
               raw.Equals("true", StringComparison.OrdinalIgnoreCase) ||
               raw.Equals("yes", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<T> ReadOptionalJsonAsync<T>(HttpContext ctx, CancellationToken ct) where T : new()
    {
        if (ctx.Request.ContentLength is 0)
            return new T();

        try
        {
            if (!ctx.Request.HasJsonContentType() && ctx.Request.ContentLength is null)
                return new T();

            var parsed = await System.Text.Json.JsonSerializer.DeserializeAsync<T>(
                ctx.Request.Body,
                ProtocolJson.Default,
                ct);
            return parsed ?? new T();
        }
        catch
        {
            return new T();
        }
    }
}
