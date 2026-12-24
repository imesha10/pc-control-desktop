using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Http;

namespace PcControlAgent;

/// <summary>
/// Authenticated bidirectional loopback TCP tunnel over WebSocket (<c>/ws/tunnel?port=&lt;remotePort&gt;</c>).
/// Strictly connects ONLY to <c>127.0.0.1:&lt;remotePort&gt;</c> to prevent SSRF to arbitrary hosts.
/// </summary>
public sealed class TcpTunnelProxy
{
    private const int BufferSize = 32 * 1024;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

    public async Task HandleWebSocketAsync(HttpContext context, CancellationToken ct)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("WebSocket upgrade required.", ct);
            return;
        }

        if (!context.Request.Query.TryGetValue("port", out var portValues) ||
            !int.TryParse(portValues.ToString(), out int remotePort) ||
            remotePort is < 1 or > 65535)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("Query parameter 'port' must be an integer between 1 and 65535.", ct);
            return;
        }

        // Connect strictly to loopback 127.0.0.1 BEFORE accepting WebSocket so failures return clean HTTP 502
        using var tcp = new TcpClient(AddressFamily.InterNetwork)
        {
            NoDelay = true
        };

        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(ConnectTimeout);
            await tcp.ConnectAsync(IPAddress.Loopback, remotePort, connectCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            context.Response.StatusCode = StatusCodes.Status504GatewayTimeout;
            await context.Response.WriteAsync($"Timed out connecting to 127.0.0.1:{remotePort}.", ct);
            return;
        }
        catch (Exception ex)
        {
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
            await context.Response.WriteAsync($"Could not connect to 127.0.0.1:{remotePort}: {ex.Message}", ct);
            return;
        }

        using WebSocket ws = await context.WebSockets.AcceptWebSocketAsync();
        await RelayBidirectionalAsync(ws, tcp, ct);
    }

    internal static async Task RelayBidirectionalAsync(WebSocket ws, TcpClient tcp, CancellationToken ct)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        CancellationToken token = linkedCts.Token;
        NetworkStream netStream = tcp.GetStream();

        Task wsToTcp = PumpWebSocketToTcpAsync(ws, tcp, netStream, token);
        Task tcpToWs = PumpTcpToWebSocketAsync(netStream, ws, token);

        Task first = await Task.WhenAny(wsToTcp, tcpToWs);

        // Give the peer direction a brief moment to drain graceful EOF/close, then cancel
        try
        {
            await Task.WhenAll(wsToTcp, tcpToWs).WaitAsync(TimeSpan.FromMilliseconds(500), ct);
        }
        catch
        {
            await linkedCts.CancelAsync();
            try
            {
                await Task.WhenAll(wsToTcp, tcpToWs);
            }
            catch
            {
                // Ignore cancellation/disconnect exceptions during teardown
            }
        }

        if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            try
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Tunnel closed", closeCts.Token);
            }
            catch
            {
                // Ignore teardown errors
            }
        }
    }

    private static async Task PumpWebSocketToTcpAsync(
        WebSocket ws,
        TcpClient tcp,
        NetworkStream netStream,
        CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                ValueWebSocketReceiveResult result = await ws.ReceiveAsync(buffer.AsMemory(0, BufferSize), ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    try
                    {
                        tcp.Client.Shutdown(SocketShutdown.Send);
                    }
                    catch
                    {
                        // Socket may already be closed
                    }
                    break;
                }

                if (result.Count > 0)
                {
                    await netStream.WriteAsync(buffer.AsMemory(0, result.Count), ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        catch (WebSocketException)
        {
            // Peer aborted
        }
        catch (IOException)
        {
            // TCP peer reset
        }
        catch (SocketException)
        {
            // TCP peer reset
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task PumpTcpToWebSocketAsync(
        NetworkStream netStream,
        WebSocket ws,
        CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                int bytesRead = await netStream.ReadAsync(buffer.AsMemory(0, BufferSize), ct);
                if (bytesRead == 0)
                {
                    if (ws.State == WebSocketState.Open)
                    {
                        await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "EOF", ct);
                    }
                    break;
                }

                await ws.SendAsync(
                    buffer.AsMemory(0, bytesRead),
                    WebSocketMessageType.Binary,
                    endOfMessage: true,
                    ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        catch (WebSocketException)
        {
            // Peer aborted
        }
        catch (IOException)
        {
            // TCP peer closed
        }
        catch (SocketException)
        {
            // TCP peer closed
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
