using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using PcControl.Protocol;
using PcControlAgent;
using PcControlDesktop.Models;
using PcControlDesktop.Services;
using Xunit;

namespace PcControlDesktop.Tests;

public sealed class AgentLoopbackIntegrationTests : IAsyncLifetime
{
    private readonly string _tempDir;
    private int _agentPort;
    private AgentConfig _agentConfig = null!;
    private CertAndAuthStore _authStore = null!;
    private WebApplication _app = null!;

    public AgentLoopbackIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"pccontrol-e2e-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public async Task InitializeAsync()
    {
        _agentPort = GetFreeLoopbackPort();
        _agentConfig = AgentConfig.LoadOrCreate(_tempDir);
        _agentConfig.AgentPort = _agentPort;
        _agentConfig.DiscoveryPort = 0;
        _agentConfig.AllowLanOnly = true;
        _agentConfig.DisplayName = "Loopback Test Host";
        _agentConfig.Save();

        _authStore = new CertAndAuthStore(
            _agentConfig,
            timeProvider: null,
            openPairingImmediately: false,
            autoOpenIfUnpaired: false);

        _app = PcControlAgent.Program.BuildWebApplication(
            _agentConfig,
            _authStore,
            enableDiscovery: false,
            bindLoopbackOnly: true);

        await _app.StartAsync();
    }

    public async Task DisposeAsync()
    {
        try
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
        catch { }

        _authStore.Dispose();

        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private static int GetFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [Fact]
    public async Task EndToEnd_PairingPinnedTlsInfoTunnelAndUnauthorizedRejection()
    {
        using var agentClient = new AgentClient();
        using var ctSource = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        CancellationToken ct = ctSource.Token;

        // 1. Unauthenticated /api/health works and exposes expected identity + TLS thumbprint
        var health = await agentClient.GetHealthAsync("127.0.0.1", _agentPort, expectedThumbprint: null, ct);
        Assert.True(health.Success, health.Error);
        Assert.Equal(_authStore.TlsThumbprint, health.ObservedThumbprint);
        Assert.False(health.Health!.PairingActive);

        // 2. Unauthenticated /api/info MUST be rejected with 401 Unauthorized
        var unauthProfile = new PcProfile
        {
            HostIp = "127.0.0.1",
            OsKind = RemoteOsKind.Windows,
            ConnectionMode = HostConnectionMode.Agent,
            Agent = new AgentConnectionConfig
            {
                Enabled = true,
                Port = _agentPort,
                TlsThumbprint = _authStore.TlsThumbprint,
                ClientId = "unpaired-client",
                AuthToken = "invalid-token"
            }
        };
        var unauthInfo = await agentClient.GetInfoAsync(unauthProfile, ct);
        Assert.False(unauthInfo.Success);
        Assert.True(unauthInfo.Unauthorized);

        // 3. Local pairing trigger without X-Local-Secret MUST be rejected (403); valid secret opens window (200)
        using (var rawHandler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true
        })
        using (var rawHttp = new HttpClient(rawHandler))
        {
            using var forbiddenResp = await rawHttp.PostAsync(
                $"https://127.0.0.1:{_agentPort}{AgentRoutes.LocalPairTrigger}",
                new StringContent("{}", Encoding.UTF8, "application/json"),
                ct);
            Assert.Equal(HttpStatusCode.Forbidden, forbiddenResp.StatusCode);

            using var triggerReq = new HttpRequestMessage(
                HttpMethod.Post,
                $"https://127.0.0.1:{_agentPort}{AgentRoutes.LocalPairTrigger}");
            triggerReq.Headers.Add(CertAndAuthStore.LocalSecretHeader, _authStore.LocalSecret);
            using var okResp = await rawHttp.SendAsync(triggerReq, ct);
            Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
        }

        // 4. GetPairingStatusAsync confirms pairing window is active and reports matching thumbprint
        var pairStatus = await agentClient.GetPairingStatusAsync("127.0.0.1", _agentPort, _authStore.TlsThumbprint, ct);
        Assert.True(pairStatus.Success, pairStatus.Error);
        Assert.True(pairStatus.Status!.PairingActive);

        PairingWindowInfo? activeWindow = _authStore.GetActivePairingWindowInfo();
        Assert.NotNull(activeWindow);

        // 5. Wrong TLS thumbprint MUST be rejected during pairing before sending credentials
        string wrongThumb = new('0', 64);
        var wrongThumbPair = await agentClient.CompletePairingAsync(
            "127.0.0.1", _agentPort, wrongThumb, activeWindow!.FormattedCode, "BadPin", "cli-badpin", ct);
        Assert.False(wrongThumbPair.Success);

        // 6. Wrong 6-digit code MUST be rejected
        string wrongCode = activeWindow.Code == "111111" ? "222222" : "111111";
        var wrongCodePair = await agentClient.CompletePairingAsync(
            "127.0.0.1", _agentPort, _authStore.TlsThumbprint, wrongCode, "WrongCode", "cli-wrong", ct);
        Assert.False(wrongCodePair.Success);

        // 7. Valid code + exact pinned TLS thumbprint succeeds and returns credentials + AgentInfo
        var pairOk = await agentClient.CompletePairingAsync(
            "127.0.0.1", _agentPort, _authStore.TlsThumbprint, activeWindow.FormattedCode, "VerifierClient", "cli-verifier", ct);
        Assert.True(pairOk.Success, pairOk.Message);
        Assert.Equal("cli-verifier", pairOk.ClientId);
        Assert.False(string.IsNullOrWhiteSpace(pairOk.AuthToken));
        Assert.NotNull(pairOk.AgentInfo);
        Assert.Equal(_agentConfig.MachineId, pairOk.AgentInfo!.MachineId);
        Assert.Equal(_agentConfig.OsId, pairOk.AgentInfo.OsId);

        // 8. Replaying the single-use code MUST fail immediately
        var replay = await agentClient.CompletePairingAsync(
            "127.0.0.1", _agentPort, _authStore.TlsThumbprint, activeWindow.Code, "Replay", "cli-replay", ct);
        Assert.False(replay.Success);

        // 9. Build paired profile & verify authenticated /api/info with pinned TLS 1.3
        var pairedProfile = new PcProfile
        {
            DisplayName = "Loopback Test Host",
            HostIp = "127.0.0.1",
            OsKind = PcProfile.ParseOsKind(pairOk.AgentInfo.OsKind),
            ConnectionMode = HostConnectionMode.Agent,
            Agent = new AgentConnectionConfig
            {
                Enabled = true,
                Port = _agentPort,
                MachineId = pairOk.AgentInfo.MachineId,
                OsId = pairOk.AgentInfo.OsId,
                TlsThumbprint = _authStore.TlsThumbprint,
                ClientId = pairOk.ClientId,
                AuthToken = pairOk.AuthToken
            }
        };

        var info = await agentClient.GetInfoAsync(pairedProfile, ct);
        Assert.True(info.Success, info.Error);
        Assert.Equal(_agentConfig.OsId, info.Info!.OsId);
        Assert.Contains("tunnel-ws", info.Info.Capabilities);

        // 10. Wrong pinned thumbprint on SAME OS MUST fail GetInfoAsync (ThumbprintMismatch) AND return Offline on CheckStatusAsync!
        var mismatchedSameOsProfile = new PcProfile
        {
            HostIp = "127.0.0.1",
            OsKind = pairedProfile.OsKind,
            ConnectionMode = HostConnectionMode.Agent,
            Agent = new AgentConnectionConfig
            {
                Enabled = true,
                Port = _agentPort,
                OsId = pairedProfile.Agent.OsId,
                TlsThumbprint = wrongThumb,
                ClientId = pairedProfile.Agent.ClientId,
                AuthToken = pairedProfile.Agent.AuthToken
            }
        };
        var mismatchInfo = await agentClient.GetInfoAsync(mismatchedSameOsProfile, ct);
        Assert.False(mismatchInfo.Success);
        Assert.True(mismatchInfo.ThumbprintMismatch);

        var mismatchStatus = await agentClient.CheckStatusAsync(mismatchedSameOsProfile, ct);
        Assert.Equal(PcState.Offline, mismatchStatus.State);

        // 11. Authenticated Keep-Awake lease + release round-trip
        var leaseRes = await agentClient.AcquireOrRenewKeepAwakeAsync(pairedProfile, 60, "Integration test", ct);
        Assert.True(leaseRes.Success, leaseRes.Message);
        Assert.True(leaseRes.Active);
        var relRes = await agentClient.ReleaseKeepAwakeAsync(pairedProfile, ct);
        Assert.True(relRes.Success, relRes.Message);

        // 12. End-to-end /ws/tunnel loopback TCP forwarding + unauthorized WebSocket rejection
        using var echoListener = new TcpListener(IPAddress.Loopback, 0);
        echoListener.Start();
        int echoPort = ((IPEndPoint)echoListener.LocalEndpoint).Port;

        // Accept multiple concurrent connections because AgentTunnelService also runs background health probes
        using var echoCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task echoServerTask = Task.Run(async () =>
        {
            while (!echoCts.IsCancellationRequested)
            {
                TcpClient accepted;
                try
                {
                    accepted = await echoListener.AcceptTcpClientAsync(echoCts.Token);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(async () =>
                {
                    using (accepted)
                    {
                        try
                        {
                            await using NetworkStream ns = accepted.GetStream();
                            byte[] buf = new byte[4096];
                            int read = await ns.ReadAsync(buf.AsMemory(), echoCts.Token);
                            if (read > 0)
                            {
                                await ns.WriteAsync(buf.AsMemory(0, read), echoCts.Token);
                                await ns.FlushAsync(echoCts.Token);
                            }
                        }
                        catch { }
                    }
                }, CancellationToken.None);
            }
        }, CancellationToken.None);

        // 12a. Unauthenticated WS /ws/tunnel upgrade MUST be rejected
        using (var unauthWs = new ClientWebSocket())
        {
            unauthWs.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
            await Assert.ThrowsAsync<WebSocketException>(() =>
                unauthWs.ConnectAsync(new Uri($"wss://127.0.0.1:{_agentPort}{AgentRoutes.WsTunnel}?port={echoPort}"), ct));
        }

        // 12b. Authenticated AgentTunnelService loopback forwarding delivers exact bytes over TLS 1.3 WebSocket
        int localForwardPort = GetFreeLoopbackPort();
        using var tunnelService = new AgentTunnelService(agentClient);
        var rule = new PortForwardRule
        {
            Id = "e2e-echo",
            Name = "Echo Test",
            LocalPort = localForwardPort,
            RemotePort = echoPort,
            Enabled = true
        };

        await tunnelService.ConnectRuleAsync(pairedProfile, rule, autoReconnect: false);

        // Wait until the local loopback listener is bound and Active
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var st = tunnelService.GetRuleState(rule.Id);
            if (st is not null && st.IsActive)
                break;
            await Task.Delay(50, ct);
        }

        var activeState = tunnelService.GetRuleState(rule.Id);
        Assert.NotNull(activeState);
        Assert.True(activeState!.IsActive, $"Expected tunnel active, got {activeState.State}: {activeState.Detail}");

        // Send TCP bytes through 127.0.0.1:localForwardPort -> AgentTunnelService -> wss://.../ws/tunnel -> 127.0.0.1:echoPort
        using (var clientTcp = new TcpClient())
        {
            await clientTcp.ConnectAsync(IPAddress.Loopback, localForwardPort, ct);
            await using NetworkStream stream = clientTcp.GetStream();

            const string payload = "PING-LOOPBACK-TLS13-TUNNEL-PAYLOAD-OK";
            byte[] tx = Encoding.UTF8.GetBytes(payload);
            await stream.WriteAsync(tx, ct);
            await stream.FlushAsync(ct);

            byte[] rx = new byte[tx.Length];
            int totalRead = 0;
            while (totalRead < rx.Length)
            {
                int n = await stream.ReadAsync(rx.AsMemory(totalRead, rx.Length - totalRead), ct);
                if (n <= 0) break;
                totalRead += n;
            }

            Assert.Equal(payload, Encoding.UTF8.GetString(rx, 0, totalRead));
        }

        await tunnelService.DisconnectAllAsync("Test complete");
        await echoCts.CancelAsync();
        echoListener.Stop();
        try { await echoServerTask.WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
    }
}
