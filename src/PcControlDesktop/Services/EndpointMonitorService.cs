using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using PcControlDesktop.Models;

namespace PcControlDesktop.Services;

/// <summary>
/// Loopback HTTP health & model telemetry prober supporting InferZero, llama.cpp,
/// Ollama, vLLM, OpenAI-compatible servers, and generic HTTP web apps.
/// </summary>
public sealed class EndpointMonitorService : IDisposable
{
    private readonly HttpClient _http;

    public EndpointMonitorService()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false, // Never route 127.0.0.1 loopback probes through a system/VPN proxy
            PooledConnectionLifetime = TimeSpan.FromSeconds(30),
            ConnectTimeout = TimeSpan.FromSeconds(2)
        };

        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMilliseconds(2600)
        };
    }

    public async Task<EndpointStatus> ProbeAsync(int localPort, CancellationToken ct)
    {
        string baseUrl = $"http://127.0.0.1:{localPort}";
        var sw = Stopwatch.StartNew();

        try
        {
            using HttpResponseMessage healthResp = await _http.GetAsync($"{baseUrl}/health", ct);
            sw.Stop();
            long latency = sw.ElapsedMilliseconds;
            int statusCode = (int)healthResp.StatusCode;

            if (statusCode >= 500)
            {
                string healthBody = await healthResp.Content.ReadAsStringAsync(ct);
                string errMsg = TryReadJsonString(healthBody, "message") ?? $"HTTP {statusCode}";
                return new EndpointStatus
                {
                    IsReachable = true,
                    IsHealthy = false,
                    StatusMessage = errMsg,
                    LatencyMs = latency
                };
            }

            string? modelName = null;
            int contextLength = 0;
            int busySlots = 0;
            int totalSlots = 0;
            int totalRequests = 0;
            bool hasVision = false;
            bool hasAudio = false;
            string? serviceName = null;

            if (healthResp.IsSuccessStatusCode)
            {
                try
                {
                    using HttpResponseMessage propsResp = await _http.GetAsync($"{baseUrl}/props", ct);
                    if (propsResp.IsSuccessStatusCode)
                    {
                        string propsBody = await propsResp.Content.ReadAsStringAsync(ct);
                        using JsonDocument doc = JsonDocument.Parse(propsBody);
                        JsonElement root = doc.RootElement;

                        modelName = ReadString(root, "model");
                        serviceName = ReadString(root, "engine");
                        contextLength = ReadInt(root, "n_ctx");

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

            if (string.IsNullOrWhiteSpace(modelName))
            {
                try
                {
                    using HttpResponseMessage modelsResp = await _http.GetAsync($"{baseUrl}/v1/models", ct);
                    if (modelsResp.IsSuccessStatusCode)
                    {
                        string modelsBody = await modelsResp.Content.ReadAsStringAsync(ct);
                        using JsonDocument doc = JsonDocument.Parse(modelsBody);
                        if (doc.RootElement.TryGetProperty("data", out JsonElement data)
                            && data.ValueKind == JsonValueKind.Array
                            && data.GetArrayLength() > 0)
                        {
                            JsonElement first = data[0];
                            modelName = ReadString(first, "id") ?? ReadString(first, "name");
                            serviceName ??= ReadString(first, "owned_by") ?? "OpenAI-Compatible API";
                            if (contextLength == 0)
                                contextLength = ReadInt(first, "context_length");
                        }
                    }
                }
                catch
                {
                    // Generic HTTP service
                }
            }

            return new EndpointStatus
            {
                IsReachable = true,
                IsHealthy = true,
                StatusMessage = "Ready",
                ModelName = string.IsNullOrWhiteSpace(modelName) ? null : modelName,
                ContextLength = contextLength,
                BusySlots = busySlots,
                TotalSlots = totalSlots,
                TotalRequests = totalRequests,
                LatencyMs = latency,
                HasVision = hasVision,
                HasAudio = hasAudio,
                ServiceName = serviceName ?? "HTTP Service"
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return new EndpointStatus
            {
                IsReachable = false,
                IsHealthy = false,
                StatusMessage = "Remote service standby"
            };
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

    public void Dispose() => _http.Dispose();
}
