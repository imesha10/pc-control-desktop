using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using PcControl.Protocol;
using PcControlDesktop.Models;

namespace PcControlDesktop.Services;

public static class ConfigImportExport
{
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private static readonly JsonSerializerOptions PrettyOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private sealed class LegacyWakeSleepConfig
    {
        public string? DisplayName { get; set; }
        public string? SshHost { get; set; }
        public string? HostIp { get; set; }
        public int? SshPort { get; set; }
        public string? MacAddress { get; set; }
        public string? BroadcastAddress { get; set; }
        public int? WolPort { get; set; }
        public int? WakeTimeoutSeconds { get; set; }
        public bool? ConfirmShutdown { get; set; }
        public string? RemoteDesktopCommand { get; set; }
        public string? RemoteDesktopArgs { get; set; }
        public List<LegacyWakeSleepService>? ManagedServices { get; set; }
    }

    private sealed class LegacyWakeSleepService
    {
        public string ServiceName { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
    }

    private sealed class LegacyLoopBridgeConfig
    {
        public string? SshHost { get; set; }
        public int? LocalPort { get; set; }
        public int? RemotePort { get; set; }
        public bool? SyncPorts { get; set; }
        public bool? AutoReconnect { get; set; }
        public bool? AutoConnectOnLaunch { get; set; }
    }

    /// <summary>
    /// Exports config in camelCase JSON compatible with BOTH PC Control Desktop and the Android PC Control app.
    /// </summary>
    public static string ExportUnifiedJson(AppConfig config)
    {
        config.Bridge.EnsureMigrated();

        string androidTheme = config.ThemeMode switch
        {
            AppThemeMode.Dark => "DARK",
            AppThemeMode.Midnight => "AMOLED",
            AppThemeMode.Light => "LIGHT",
            _ => "SYSTEM"
        };

        var payload = new
        {
            profile = new
            {
                displayName = config.Profile.DisplayName,
                sshHost = config.Profile.SshHost,
                hostIp = config.Profile.HostIp,
                sshUsername = string.IsNullOrWhiteSpace(config.Profile.SshUsername)
                    ? config.Profile.SshHost
                    : config.Profile.SshUsername,
                sshPort = config.Profile.SshPort,
                osKind = config.Profile.OsKind.ToString(),
                macAddress = config.Profile.MacAddress,
                broadcastAddress = config.Profile.BroadcastAddress,
                wolPort = config.Profile.WolPort,
                wakeTimeoutSeconds = config.Profile.WakeTimeoutSeconds,
                confirmShutdown = config.Profile.ConfirmShutdown,
                autoRefreshOnOpen = true,
                remoteDesktopCommand = config.Profile.RemoteDesktopCommand,
                remoteDesktopArgs = config.Profile.RemoteDesktopArgs
            },
            windowsServices = config.WindowsServices.Select(w => new
            {
                serviceName = w.ServiceName,
                displayName = w.DisplayName,
                scope = w.Scope,
                pinnedToHome = w.PinnedToHome
            }).ToList(),
            scriptServices = config.ScriptServices.Select(s => new
            {
                id = s.Id,
                displayName = s.DisplayName,
                workingDirectory = s.WorkingDirectory,
                startCommand = s.StartCommand,
                scriptGlob = s.ScriptGlob,
                selectedScript = s.SelectedScript,
                processName = s.ProcessName,
                processCommandMatch = s.ProcessCommandMatch,
                stopCommand = s.StopCommand,
                localHealthUrl = s.LocalHealthUrl,
                localPropsUrl = s.LocalPropsUrl,
                pinnedToHome = s.PinnedToHome,
                optionValues = s.OptionValues is { Count: > 0 } ? s.OptionValues : null,
                detectedOptions = s.DetectedOptions is { Count: > 0 } ? s.DetectedOptions : null
            }).ToList(),
            bridge = new
            {
                sshHost = config.Bridge.SshHost,
                forwards = config.Bridge.Forwards.Select(f => new
                {
                    id = f.Id,
                    name = f.Name,
                    localPort = f.LocalPort,
                    remotePort = f.RemotePort,
                    useHttps = f.UseHttps,
                    enabled = f.Enabled
                }).ToList(),
                autoReconnect = config.Bridge.AutoReconnect,
                autoConnectOnLaunch = config.Bridge.AutoConnectOnLaunch,
                autoConnectOnOnline = config.Bridge.AutoConnectOnOnline
            },
            display = new
            {
                manageSunshine = config.Display.ManageSunshine,
                syncSunshineOutput = config.Display.SyncSunshineOutput,
                suspendShellInServerMode = config.Display.SuspendShellInServerMode,
                trimOverlaysInServerMode = config.Display.TrimOverlaysInServerMode,
                recycleDwmInServerMode = config.Display.RecycleDwmInServerMode,
                preferredVddInstanceId = config.Display.PreferredVddInstanceId
            },
            keepAwake = new
            {
                autoKeepAwakeOnWake = config.KeepAwake.AutoKeepAwakeOnWake,
                autoKeepAwakeWithBridge = config.KeepAwake.AutoKeepAwakeWithBridge,
                unloadVramBeforeLinuxSleep = config.KeepAwake.UnloadVramBeforeLinuxSleep
            },
            autoSwitchDualBoot = config.AutoSwitchDualBoot,
            themeMode = androidTheme
        };

        return JsonSerializer.Serialize(payload, PrettyOptions);
    }

    /// <summary>
    /// Imports JSON from PC Control Desktop (v1.0 & v1.1+), PC Control (Android), Wake and Sleep Console, or LoopBridge.
    /// </summary>
    public static AppConfig ImportJson(string rawJson, AppConfig current)
    {
        string trimmed = rawJson.Trim();
        if (!trimmed.StartsWith('{'))
            throw new ArgumentException("JSON must start with '{'.");

        using JsonDocument doc = JsonDocument.Parse(trimmed, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        });
        JsonElement root = doc.RootElement;

        // 1. Unified PC Control Desktop or PC Control Android format
        if (HasPropertyCI(root, "profile") || HasPropertyCI(root, "windowsServices") || HasPropertyCI(root, "scriptServices"))
        {
            var result = Clone(current);

            if (TryGetPropertyCI(root, "profile", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.Object)
            {
                var p = JsonSerializer.Deserialize<PcProfile>(pEl.GetRawText(), ReadOptions);
                if (p is not null)
                {
                    if (!string.IsNullOrWhiteSpace(p.DisplayName)) result.Profile.DisplayName = p.DisplayName.Trim();
                    if (!string.IsNullOrWhiteSpace(p.SshHost)) result.Profile.SshHost = p.SshHost.Trim();
                    if (!string.IsNullOrWhiteSpace(p.HostIp)) result.Profile.HostIp = p.HostIp.Trim();
                    if (!string.IsNullOrWhiteSpace(p.SshUsername)) result.Profile.SshUsername = p.SshUsername.Trim();
                    if (p.SshPort is > 0 and <= 65535) result.Profile.SshPort = p.SshPort;
                    result.Profile.OsKind = p.OsKind;
                    if (!string.IsNullOrWhiteSpace(p.MacAddress)) result.Profile.MacAddress = p.MacAddress.Trim();
                    if (!string.IsNullOrWhiteSpace(p.BroadcastAddress)) result.Profile.BroadcastAddress = p.BroadcastAddress.Trim();
                    if (p.WolPort is > 0 and <= 65535) result.Profile.WolPort = p.WolPort;
                    if (p.WakeTimeoutSeconds is >= 10 and <= 300) result.Profile.WakeTimeoutSeconds = p.WakeTimeoutSeconds;
                    result.Profile.ConfirmShutdown = p.ConfirmShutdown;
                    if (!string.IsNullOrWhiteSpace(p.RemoteDesktopCommand)) result.Profile.RemoteDesktopCommand = p.RemoteDesktopCommand.Trim();
                    if (!string.IsNullOrWhiteSpace(p.RemoteDesktopArgs)) result.Profile.RemoteDesktopArgs = p.RemoteDesktopArgs.Trim();
                }
            }

            if (TryGetPropertyCI(root, "windowsServices", out JsonElement wsEl) && wsEl.ValueKind == JsonValueKind.Array)
            {
                var list = JsonSerializer.Deserialize<List<ManagedWindowsService>>(wsEl.GetRawText(), ReadOptions);
                if (list is not null)
                    result.WindowsServices = list.Where(w => !string.IsNullOrWhiteSpace(w.ServiceName)).ToList();
            }

            if (TryGetPropertyCI(root, "scriptServices", out JsonElement ssEl) && ssEl.ValueKind == JsonValueKind.Array)
            {
                var list = JsonSerializer.Deserialize<List<ManagedScriptService>>(ssEl.GetRawText(), ReadOptions);
                if (list is not null)
                {
                    foreach (var s in list)
                    {
                        if (string.IsNullOrWhiteSpace(s.Id))
                            s.Id = $"script-{Guid.NewGuid():N}"[..15];
                        s.OptionValues = s.OptionValues is not null
                            ? new Dictionary<string, string>(s.OptionValues, StringComparer.OrdinalIgnoreCase)
                            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        s.DetectedOptions ??= [];
                    }
                    result.ScriptServices = list.Where(s => !string.IsNullOrWhiteSpace(s.DisplayName)).ToList();
                }
            }

            if (TryGetPropertyCI(root, "bridge", out JsonElement brEl) && brEl.ValueKind == JsonValueKind.Object)
            {
                var br = JsonSerializer.Deserialize<BridgeSettings>(brEl.GetRawText(), ReadOptions);
                if (br is not null)
                {
                    br.EnsureMigrated();
                    if (!string.IsNullOrWhiteSpace(br.SshHost)) result.Bridge.SshHost = br.SshHost.Trim();
                    if (br.Forwards.Count > 0) result.Bridge.Forwards = br.Forwards;
                    result.Bridge.AutoReconnect = br.AutoReconnect;
                    result.Bridge.AutoConnectOnLaunch = br.AutoConnectOnLaunch;
                    result.Bridge.AutoConnectOnOnline = br.AutoConnectOnOnline;
                }
            }

            if (TryGetPropertyCI(root, "autoSwitchDualBoot", out JsonElement asdbEl) &&
                (asdbEl.ValueKind == JsonValueKind.True || asdbEl.ValueKind == JsonValueKind.False))
            {
                result.AutoSwitchDualBoot = asdbEl.GetBoolean();
            }

            if (TryGetPropertyCI(root, "display", out JsonElement dispEl) && dispEl.ValueKind == JsonValueKind.Object)
            {
                var disp = JsonSerializer.Deserialize<DisplaySettings>(dispEl.GetRawText(), ReadOptions);
                if (disp is not null)
                    result.Display = disp;
            }

            if (TryGetPropertyCI(root, "keepAwake", out JsonElement kaEl) && kaEl.ValueKind == JsonValueKind.Object)
            {
                var ka = JsonSerializer.Deserialize<KeepAwakeSettings>(kaEl.GetRawText(), ReadOptions);
                if (ka is not null)
                    result.KeepAwake = ka;
            }

            if (TryGetPropertyCI(root, "themeMode", out JsonElement tmEl) && tmEl.ValueKind == JsonValueKind.String)
                result.ThemeMode = ParseThemeMode(tmEl.GetString(), result.ThemeMode);

            if (string.IsNullOrWhiteSpace(result.Bridge.SshHost) && !string.IsNullOrWhiteSpace(result.Profile.SshHost))
                result.Bridge.SshHost = result.Profile.SshHost;

            result.Bridge.EnsureMigrated();
            return result;
        }

        // 2. Legacy LoopBridge settings.json format
        if (HasPropertyCI(root, "localPort") && HasPropertyCI(root, "remotePort"))
        {
            var lb = JsonSerializer.Deserialize<LegacyLoopBridgeConfig>(trimmed, ReadOptions)
                ?? throw new ArgumentException("Could not parse LoopBridge settings JSON.");
            var result = Clone(current);
            if (!string.IsNullOrWhiteSpace(lb.SshHost))
            {
                result.Bridge.SshHost = lb.SshHost.Trim();
                if (string.IsNullOrWhiteSpace(result.Profile.SshHost))
                    result.Profile.SshHost = lb.SshHost.Trim();
            }

            int lp = lb.LocalPort is >= 1024 and <= 65535 ? lb.LocalPort.Value : 18080;
            int rp = lb.RemotePort is >= 1 and <= 65535 ? lb.RemotePort.Value : lp;
            if (!result.Bridge.Forwards.Any(f => f.LocalPort == lp && f.RemotePort == rp))
            {
                result.Bridge.Forwards.Add(new PortForwardRule
                {
                    Name = $"LoopBridge ({rp})",
                    LocalPort = lp,
                    RemotePort = rp,
                    Enabled = true
                });
            }

            if (lb.AutoReconnect.HasValue) result.Bridge.AutoReconnect = lb.AutoReconnect.Value;
            if (lb.AutoConnectOnLaunch.HasValue) result.Bridge.AutoConnectOnLaunch = lb.AutoConnectOnLaunch.Value;
            result.Bridge.EnsureMigrated();
            return result;
        }

        // 3. Legacy Wake and Sleep Console config.json format
        var legacy = JsonSerializer.Deserialize<LegacyWakeSleepConfig>(trimmed, ReadOptions);
        if (legacy is null || (legacy.HostIp is null && legacy.MacAddress is null && legacy.DisplayName is null && legacy.SshHost is null))
            throw new ArgumentException("Unrecognized JSON config format.");

        var merged = Clone(current);
        if (!string.IsNullOrWhiteSpace(legacy.DisplayName)) merged.Profile.DisplayName = legacy.DisplayName.Trim();
        if (!string.IsNullOrWhiteSpace(legacy.SshHost))
        {
            merged.Profile.SshHost = legacy.SshHost.Trim();
            if (string.IsNullOrWhiteSpace(merged.Bridge.SshHost))
                merged.Bridge.SshHost = legacy.SshHost.Trim();
        }
        if (!string.IsNullOrWhiteSpace(legacy.HostIp)) merged.Profile.HostIp = legacy.HostIp.Trim();
        if (legacy.SshPort is > 0 and <= 65535) merged.Profile.SshPort = legacy.SshPort.Value;
        if (!string.IsNullOrWhiteSpace(legacy.MacAddress)) merged.Profile.MacAddress = legacy.MacAddress.Trim();
        if (!string.IsNullOrWhiteSpace(legacy.BroadcastAddress)) merged.Profile.BroadcastAddress = legacy.BroadcastAddress.Trim();
        if (legacy.WolPort is > 0 and <= 65535) merged.Profile.WolPort = legacy.WolPort.Value;
        if (legacy.WakeTimeoutSeconds is >= 10 and <= 300) merged.Profile.WakeTimeoutSeconds = legacy.WakeTimeoutSeconds.Value;
        if (legacy.ConfirmShutdown.HasValue) merged.Profile.ConfirmShutdown = legacy.ConfirmShutdown.Value;
        if (!string.IsNullOrWhiteSpace(legacy.RemoteDesktopCommand)) merged.Profile.RemoteDesktopCommand = legacy.RemoteDesktopCommand.Trim();
        if (!string.IsNullOrWhiteSpace(legacy.RemoteDesktopArgs)) merged.Profile.RemoteDesktopArgs = legacy.RemoteDesktopArgs.Trim();

        if (legacy.ManagedServices is { Count: > 0 })
        {
            merged.WindowsServices = legacy.ManagedServices
                .Where(s => !string.IsNullOrWhiteSpace(s.ServiceName))
                .Select(s => new ManagedWindowsService
                {
                    ServiceName = s.ServiceName.Trim(),
                    DisplayName = s.DisplayName.Trim(),
                    PinnedToHome = true
                })
                .ToList();
        }

        merged.Bridge.EnsureMigrated();
        return merged;
    }

    public static ManagedScriptService InferZeroTemplate() => new()
    {
        Id = $"inferzero-{Guid.NewGuid():N}"[..18],
        DisplayName = "InferZero LLM",
        WorkingDirectory = "~/apps/inferzero",
        StartCommand = "pwsh -NoProfile -ExecutionPolicy Bypass -File \"{script}\"",
        ScriptGlob = "start-*.ps1",
        SelectedScript = "",
        ProcessName = "serverz",
        ProcessCommandMatch = "",
        StopCommand = "",
        LocalHealthUrl = "http://127.0.0.1:18080/health",
        LocalPropsUrl = "http://127.0.0.1:18080/props",
        PinnedToHome = true
    };

    public static ManagedScriptService SillyTavernTemplate() => new()
    {
        Id = $"sillytavern-{Guid.NewGuid():N}"[..20],
        DisplayName = "SillyTavern",
        WorkingDirectory = "~/apps/sillytavern",
        StartCommand = "pwsh -NoProfile -ExecutionPolicy Bypass -File \"./start.ps1\"",
        ScriptGlob = "",
        SelectedScript = "",
        ProcessName = "node",
        ProcessCommandMatch = "SillyTavern",
        StopCommand = "",
        LocalHealthUrl = "http://127.0.0.1:8000",
        LocalPropsUrl = "",
        PinnedToHome = false
    };

    public static ManagedScriptService CustomScriptTemplate() => new()
    {
        Id = $"script-{Guid.NewGuid():N}"[..15],
        DisplayName = "Custom App",
        WorkingDirectory = "~",
        StartCommand = "pwsh -NoProfile -File \"./start.ps1\"",
        ScriptGlob = "",
        SelectedScript = "",
        ProcessName = "python",
        ProcessCommandMatch = "",
        StopCommand = "",
        LocalHealthUrl = "",
        LocalPropsUrl = "",
        PinnedToHome = false
    };

    public static ManagedScriptService LinuxScriptTemplate() => new()
    {
        Id = $"script-{Guid.NewGuid():N}"[..15],
        DisplayName = "Custom Linux Script",
        WorkingDirectory = "~",
        StartCommand = "bash \"./start.sh\"",
        ScriptGlob = "",
        SelectedScript = "",
        ProcessName = "python3",
        ProcessCommandMatch = "",
        StopCommand = "",
        LocalHealthUrl = "",
        LocalPropsUrl = "",
        PinnedToHome = false
    };

    public static ManagedScriptService XeDeekTemplate() => new()
    {
        Id = $"xedeek-{Guid.NewGuid():N}"[..15],
        DisplayName = "XeDeek Heretic + WebUI",
        WorkingDirectory = "~/apps/xedeek",
        StartCommand = "bash \"start-heretic-webui.sh\"",
        ScriptGlob = "",
        SelectedScript = "",
        ProcessName = "python3",
        ProcessCommandMatch = "webserver.py",
        StopCommand = "",
        LocalHealthUrl = "http://127.0.0.1:8090/health",
        LocalPropsUrl = "http://127.0.0.1:8090/props",
        PinnedToHome = true
    };

    private static AppThemeMode ParseThemeMode(string? raw, AppThemeMode fallback) => raw?.Trim().ToUpperInvariant() switch
    {
        "DARK" => AppThemeMode.Dark,
        "AMOLED" or "MIDNIGHT" => AppThemeMode.Midnight,
        "LIGHT" => AppThemeMode.Light,
        "SYSTEM" or "AUTO" => AppThemeMode.Auto,
        _ => fallback
    };

    private static bool HasPropertyCI(JsonElement obj, string name) => TryGetPropertyCI(obj, name, out _);

    private static bool TryGetPropertyCI(JsonElement obj, string name, out JsonElement value)
    {
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static AppConfig Clone(AppConfig source)
    {
        string json = JsonSerializer.Serialize(source);
        return JsonSerializer.Deserialize<AppConfig>(json) ?? new AppConfig();
    }
}

public sealed class ConfigService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public string ConfigPath { get; }

    public ConfigService(string? overridePath = null)
    {
        ConfigPath = overridePath ?? ResolveConfigPath();
    }

    public AppConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                string raw = File.ReadAllText(ConfigPath);
                AppConfig? parsed = JsonSerializer.Deserialize<AppConfig>(raw, JsonOptions);
                if (parsed is not null)
                {
                    Normalize(parsed);
                    return parsed;
                }
            }
        }
        catch
        {
            // Fall back to fresh default config
        }

        var fresh = new AppConfig();
        AutoSeedFromSshConfig(fresh);
        Normalize(fresh);
        return fresh;
    }

    public void Save(AppConfig config)
    {
        config.SyncActiveHostToCollection();
        Normalize(config);
        string? dir = Path.GetDirectoryName(ConfigPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        string json = JsonSerializer.Serialize(config, JsonOptions);
        string tmp = ConfigPath + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, ConfigPath, overwrite: true);
    }

    private static void Normalize(AppConfig config)
    {
        config.EnsureHostsMigrated();
        if (config.Bridge.Forwards is { Count: > 0 } || config.Bridge.LocalPort > 0 || config.Bridge.RemotePort > 0)
            config.Bridge.EnsureMigrated();
        else
            config.Bridge.Forwards ??= [];

        foreach (var h in config.Hosts)
        {
            h.Profile ??= new PcProfile();
            h.WindowsServices ??= [];
            h.ScriptServices ??= [];
            foreach (var sc in h.ScriptServices)
            {
                sc.OptionValues = sc.OptionValues is not null
                    ? new Dictionary<string, string>(sc.OptionValues, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                sc.DetectedOptions ??= [];
            }
            h.Bridge ??= new BridgeSettings();
            if (h.Bridge.Forwards is { Count: > 0 } || h.Bridge.LocalPort > 0 || h.Bridge.RemotePort > 0)
                h.Bridge.EnsureMigrated();
            else
                h.Bridge.Forwards ??= [];
            h.Display ??= new DisplaySettings();
            h.KeepAwake ??= new KeepAwakeSettings();
            h.Profile.Agent ??= new AgentConnectionConfig();
            if (h.Profile.Agent.Port is <= 0 or > 65535) h.Profile.Agent.Port = ProtocolConstants.DefaultAgentPort;
            if (!string.IsNullOrWhiteSpace(h.Profile.Agent.TlsThumbprint))
                h.Profile.Agent.TlsThumbprint = AgentConnectionConfig.NormalizeThumbprint(h.Profile.Agent.TlsThumbprint);
            if (h.Profile.SshPort is <= 0 or > 65535) h.Profile.SshPort = 22;
            if (h.Profile.WolPort is <= 0 or > 65535) h.Profile.WolPort = 9;
            if (h.Profile.WakeTimeoutSeconds is < 10 or > 300) h.Profile.WakeTimeoutSeconds = 60;
        }

        config.Profile.Agent ??= new AgentConnectionConfig();
        if (config.Profile.Agent.Port is <= 0 or > 65535) config.Profile.Agent.Port = ProtocolConstants.DefaultAgentPort;
        if (!string.IsNullOrWhiteSpace(config.Profile.Agent.TlsThumbprint))
            config.Profile.Agent.TlsThumbprint = AgentConnectionConfig.NormalizeThumbprint(config.Profile.Agent.TlsThumbprint);
        if (config.Profile.SshPort is <= 0 or > 65535) config.Profile.SshPort = 22;
        if (config.Profile.WolPort is <= 0 or > 65535) config.Profile.WolPort = 9;
        if (config.Profile.WakeTimeoutSeconds is < 10 or > 300) config.Profile.WakeTimeoutSeconds = 60;
    }

    private static void AutoSeedFromSshConfig(AppConfig config)
    {
        var hosts = SshConfigService.DiscoverHosts();
        var first = hosts.FirstOrDefault();
        if (first is null) return;

        config.Profile.SshHost = first.Alias;
        if (!string.IsNullOrWhiteSpace(first.HostName))
            config.Profile.HostIp = first.HostName;
        if (!string.IsNullOrWhiteSpace(first.User))
            config.Profile.SshUsername = first.User;
        if (first.Port is > 0 and <= 65535)
            config.Profile.SshPort = first.Port.Value;
        config.Bridge.SshHost = first.Alias;
    }

    private static string ResolveConfigPath()
    {
        string portableCandidate = Path.Combine(AppContext.BaseDirectory, "config.json");
        if (File.Exists(portableCandidate))
            return portableCandidate;

        string appDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PcControlDesktop");
        Directory.CreateDirectory(appDir);
        return Path.Combine(appDir, "config.json");
    }
}
