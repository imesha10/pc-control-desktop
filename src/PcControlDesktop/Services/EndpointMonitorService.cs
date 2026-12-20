using System.Diagnostics;
using System.Net.Http;
using System.Net.Security;
using System.Text.Json;
using System.Text.RegularExpressions;
using PcControlDesktop.Models;

namespace PcControlDesktop.Services;

/// <summary>
/// Loopback HTTP/HTTPS health & model telemetry prober supporting InferZero, llama.cpp,
/// Ollama, vLLM, OpenAI-compatible servers, and generic HTTP/HTTPS web UIs (including self-signed
/// loopback TLS services such as Sunshine on 127.0.0.1).
/// </summary>
public sealed partial class EndpointMonitorService : IDisposable
{
    private readonly HttpClient _http;
    private readonly HttpClient _httpsLoopback;

    [GeneratedRegex(@"realm=""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex AuthRealmRegex();

    public EndpointMonitorService()
    {
        var httpHandler = new SocketsHttpHandler
        {
            UseProxy = false, // Never route 127.0.0.1 loopback probes through a system/VPN proxy
            PooledConnectionLifetime = TimeSpan.FromSeconds(30),
            ConnectTimeout = TimeSpan.FromSeconds(2)
        };

        var httpsHandler = new SocketsHttpHandler
        {
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromSeconds(30),
            ConnectTimeout = TimeSpan.FromSeconds(2),
            SslOptions = new SslClientAuthenticationOptions
            {
                // Strictly used for 127.0.0.1 loopback SSH tunnel probes (e.g. self-signed web UIs like Sunshine)
                RemoteCertificateValidationCallback = (_, _, _, _) => true
            }
        };

        _http = new HttpClient(httpHandler)
        {
            Timeout = TimeSpan.FromMilliseconds(2200)
        };

        _httpsLoopback = new HttpClient(httpsHandler)
        {
            Timeout = TimeSpan.FromMilliseconds(2200)
        };
    }

    public async Task<EndpointStatus> ProbeAsync(int localPort, CancellationToken ct, bool preferHttps = false)
    {
        EndpointStatus? primary = await TryProbeSchemeAsync(localPort, useHttps: preferHttps, ct);
        if (primary is not null)
            return primary;

        EndpointStatus? fallback = await TryProbeSchemeAsync(localPort, useHttps: !preferHttps, ct);
        if (fallback is not null)
            return fallback;

        return new EndpointStatus
        {
            IsReachable = false,
            IsHealthy = false,
            UseHttps = preferHttps,
            StatusMessage = "Remote service standby"
        };
    }

    private async Task<EndpointStatus?> TryProbeSchemeAsync(int localPort, bool useHttps, CancellationToken ct)
    {
        HttpClient client = useHttps ? _httpsLoopback : _http;
        string scheme = useHttps ? "https" : "http";
        string baseUrl = $"{scheme}://127.0.0.1:{localPort}";
        var sw = Stopwatch.StartNew();

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/health");
            req.Headers.TryAddWithoutValidation("Accept", "text/html, application/json;q=0.9, */*;q=0.8");
            using HttpResponseMessage healthResp = await client.SendAsync(req, ct);
            sw.Stop();
            long latency = sw.ElapsedMilliseconds;
            int statusCode = (int)healthResp.StatusCode;
            string contentType = healthResp.Content.Headers.ContentType?.MediaType ?? string.Empty;

            // Detect plain HTTP sent to an HTTPS port (e.g. 400 "The plain HTTP request was sent to HTTPS port")
            if (!useHttps && statusCode == 400)
            {
                string badBody = await healthResp.Content.ReadAsStringAsync(ct);
                if (badBody.Contains("HTTPS", StringComparison.OrdinalIgnoreCase)
                    || badBody.Contains("TLS", StringComparison.OrdinalIgnoreCase)
                    || badBody.Contains("SSL", StringComparison.OrdinalIgnoreCase))
                {
                    return null; // Trigger HTTPS fallback
                }
            }

            if (statusCode >= 500)
            {
                string healthBody = await healthResp.Content.ReadAsStringAsync(ct);
                string errMsg = TryReadJsonString(healthBody, "message") ?? $"HTTP {statusCode}";
                return new EndpointStatus
                {
                    IsReachable = true,
                    IsHealthy = false,
                    UseHttps = useHttps,
                    StatusMessage = errMsg,
                    LatencyMs = latency
                };
            }

            bool requiresAuth = statusCode is 401 or 403;
            string? authRealm = null;
            if (healthResp.Headers.WwwAuthenticate.Count > 0)
            {
                var m = AuthRealmRegex().Match(healthResp.Headers.WwwAuthenticate.ToString());
                if (m.Success) authRealm = m.Groups[1].Value.Trim();
            }

            string? modelName = null;
            int contextLength = 0;
            int busySlots = 0;
            int totalSlots = 0;
            int totalRequests = 0;
            bool hasVision = false;
            bool hasAudio = false;
            string? serviceName = null;
            bool isXmlApi = contentType.Contains("xml", StringComparison.OrdinalIgnoreCase);

            if (healthResp.IsSuccessStatusCode && !isXmlApi)
            {
                try
                {
                    using HttpResponseMessage propsResp = await client.GetAsync($"{baseUrl}/props", ct);
                    if (propsResp.IsSuccessStatusCode)
                    {
                        string propsBody = await propsResp.Content.ReadAsStringAsync(ct);
                        using JsonDocument doc = JsonDocument.Parse(propsBody);
                        JsonElement root = doc.RootElement;

                        modelName = ReadString(root, "model");
                        serviceName = ReadString(root, "engine");
                        contextLength = ReadInt(root, "n_ctx");

                        if (root.TryGetProperty("xedeek", out JsonElement xed) && xed.ValueKind == JsonValueKind.Object)
                        {
                            modelName ??= ReadString(xed, "model");
                            serviceName ??= "XeDeek";
                            if (contextLength == 0) contextLength = ReadInt(xed, "max_ctx");
                        }

                        if (root.TryGetProperty("modalities", out JsonElement mod) && mod.ValueKind == JsonValueKind.Object)
                        {
                            hasVision = ReadBool(mod, "vision");
                            hasAudio = ReadBool(mod, "audio");
                        }

                        if (root.TryGetProperty("stats", out JsonElement stats) && stats.ValueKind == JsonValueKind.Object)
                        {
                            busySlots = ReadInt(stats, "busy");
                            totalSlots = ReadInt(stats, "slots");
                            totalRequests = ReadInt(stats, "requests");
                        }
                    }
                }
                catch
                {
                    // /props not supported; fall through to /v1/models
                }
            }

            if (string.IsNullOrWhiteSpace(modelName) && !requiresAuth && !isXmlApi)
            {
                try
                {
                    using HttpResponseMessage modelsResp = await client.GetAsync($"{baseUrl}/v1/models", ct);
                    if (modelsResp.IsSuccessStatusCode)
                    {
                        string modelsBody = await modelsResp.Content.ReadAsStringAsync(ct);
                        using JsonDocument doc = JsonDocument.Parse(modelsBody);
                        if (doc.RootElement.TryGetProperty("data", out JsonElement data)
                            && data.ValueKind == JsonValueKind.Array
                            && data.GetArrayLength() > 0)
                        {
                            JsonElement chosen = data[0];
                            foreach (JsonElement item in data.EnumerateArray())
                            {
                                if (ReadBool(item, "loaded"))
                                {
                                    chosen = item;
                                    break;
                                }
                            }
                            modelName = ReadString(chosen, "id") ?? ReadString(chosen, "name");
                            serviceName ??= ReadString(chosen, "owned_by") ?? "OpenAI-Compatible API";
                            if (contextLength == 0)
                                contextLength = ReadInt(chosen, "context_length");
                        }
                    }
                }
                catch
                {
                    // Generic HTTP/HTTPS service
                }
            }

            if (string.IsNullOrWhiteSpace(serviceName))
            {
                if (requiresAuth)
                {
                    string prefix = useHttps ? "HTTPS" : "HTTP";
                    serviceName = !string.IsNullOrWhiteSpace(authRealm)
                        ? $"{prefix} Web UI · Login ({authRealm})"
                        : $"{prefix} Web UI · Login Required";
                }
                else if (isXmlApi)
                {
                    serviceName = useHttps ? "HTTPS XML/API" : "HTTP XML/API";
                }
                else
                {
                    serviceName = useHttps ? "HTTPS Web UI" : "HTTP Service";
                }
            }

            return new EndpointStatus
            {
                IsReachable = true,
                IsHealthy = true,
                UseHttps = useHttps,
                RequiresAuth = requiresAuth,
                StatusMessage = "Ready",
                ModelName = string.IsNullOrWhiteSpace(modelName) ? null : modelName,
                ContextLength = contextLength,
                BusySlots = busySlots,
                TotalSlots = totalSlots,
                TotalRequests = totalRequests,
                LatencyMs = latency,
                HasVision = hasVision,
                HasAudio = hasAudio,
                ServiceName = serviceName
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryReadJsonString(string json, string property)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            return ReadString(doc.RootElement, property);
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadString(JsonElement el, string prop)
        => el.TryGetProperty(prop, out JsonElement val) && val.ValueKind == JsonValueKind.String
            ? val.GetString()
            : null;

    private static int ReadInt(JsonElement el, string prop)
        => el.TryGetProperty(prop, out JsonElement val) && val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out int v)
            ? v
            : 0;

    private static bool ReadBool(JsonElement el, string prop)
        => el.TryGetProperty(prop, out JsonElement val) && val.ValueKind == JsonValueKind.True;

    public void Dispose()
    {
        _http.Dispose();
        _httpsLoopback.Dispose();
    }
}
