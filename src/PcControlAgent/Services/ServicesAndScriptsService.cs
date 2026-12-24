using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using PcControl.Protocol;

namespace PcControlAgent.Services;

/// <summary>
/// Native cross-platform Windows/systemd service management, managed script launcher with
/// in-memory ring-buffered stdout/stderr capture + log file tee, directory browser,
/// script auto-analyzer, running app discovery, listening port scanner, and WebSocket live console streaming.
/// </summary>
public sealed partial class ServicesAndScriptsService : IDisposable
{
    private static readonly HttpClient LocalProbeHttp = CreateLoopbackProbeHttpClient();

    private static readonly HashSet<int> WindowsInfraPorts = [22, 135, 139, 445, 3389, 5040, 5354, 5357, 7680];
    private static readonly HashSet<int> LinuxInfraPorts = [22, 53, 631, 5353];
    private static readonly HashSet<string> GenericRuntimes = new(StringComparer.OrdinalIgnoreCase)
    {
        "node", "python", "python3", "pythonw", "pwsh", "powershell",
        "java", "javaw", "dotnet", "bun", "deno", "ruby", "uvicorn", "gunicorn", "php", "cmd", "bash", "sh"
    };

    private readonly AgentConfig _config;
    private readonly string _logsDir;
    private readonly ConcurrentDictionary<string, ScriptRuntimeSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    [GeneratedRegex(@"^[A-Za-z0-9._\-:$@ ]{1,128}$")]
    private static partial Regex SafeServiceNameRegex();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,63}$")]
    private static partial Regex ValidOptionNameRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_.\-/:={}\s]+$")]
    private static partial Regex SafeArgTemplateRegex();

    [GeneratedRegex(@"[^A-Za-z0-9._\-]")]
    private static partial Regex UnsafeFileTokenRegex();

    [GeneratedRegex(@"""([^""]+\.(?:sh|bash|zsh|ps1|bat|cmd|py|js|mjs|cjs))""|'([^']+\.(?:sh|bash|zsh|ps1|bat|cmd|py|js|mjs|cjs))'|([^\s""'=]+\.(?:sh|bash|zsh|ps1|bat|cmd|py|js|mjs|cjs))", RegexOptions.IgnoreCase)]
    private static partial Regex ScriptFileTokenRegex();

    [GeneratedRegex(@"pid=(\d+)")]
    private static partial Regex SsPidRegex();

    [GeneratedRegex(@"<title[^>]*>([^<]+)</title>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlTitleRegex();

    [GeneratedRegex(@"realm=""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex AuthRealmRegex();

    public ServicesAndScriptsService(AgentConfig config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _logsDir = Path.Combine(_config.DataDir, "logs");
        try
        {
            Directory.CreateDirectory(_logsDir);
            if (OperatingSystem.IsWindows())
                Session1Helper.EnsureWindowsUserWritableDirectory(_logsDir);
        }
        catch { }
    }

    // =========================================================================
    // 1. OS Services (Windows SCM / Linux systemd system & --user)
    // =========================================================================

    public async Task<List<ServiceStatusDto>> GetServicesStatusAsync(
        ServiceStatusRequestDto request,
        CancellationToken ct = default)
    {
        if (request?.Services is null || request.Services.Count == 0)
            return [];

        if (OperatingSystem.IsLinux())
            return await GetLinuxServicesStatusAsync(request.Services, ct);

        if (OperatingSystem.IsWindows())
        {
            return await Task.Run(() =>
            {
                var list = new List<ServiceStatusDto>(request.Services.Count);
                foreach (var item in request.Services)
                {
                    ct.ThrowIfCancellationRequested();
                    string name = (item.ServiceName ?? string.Empty).Trim();
                    if (string.IsNullOrEmpty(name)) continue;
                    list.Add(WinScmHelper.QuerySingleService(name));
                }
                return list;
            }, ct);
        }

        return [];
    }

    public async Task<List<ServiceStatusDto>> ListAllServicesAsync(CancellationToken ct = default)
    {
        if (OperatingSystem.IsLinux())
            return await ListAllLinuxServicesAsync(ct);

        if (OperatingSystem.IsWindows())
            return await Task.Run(WinScmHelper.EnumerateAllServices, ct);

        return [];
    }

    public async Task<ActionResultDto> ControlServiceAsync(
        ServiceActionRequestDto request,
        CancellationToken ct = default)
    {
        if (request is null || !IsSafeServiceName(request.ServiceName))
            return ActionResultDto.Fail($"Invalid service name: '{request?.ServiceName}'.");

        string action = (request.Action ?? string.Empty).Trim().ToLowerInvariant();
        if (action is not ("start" or "stop" or "restart" or "enable" or "disable"))
            return ActionResultDto.Fail($"Unsupported service action '{request.Action}'.");

        if (OperatingSystem.IsLinux())
            return await ControlLinuxServiceAsync(request.ServiceName.Trim(), request.Scope, action, ct);

        if (OperatingSystem.IsWindows())
            return await Task.Run(() => WinScmHelper.ControlService(request.ServiceName.Trim(), action, ct), ct);

        return ActionResultDto.Fail("Service control is not supported on this OS.");
    }

    public async Task<ActionResultDto> SetServiceStartTypeAsync(
        ServiceStartTypeRequestDto request,
        CancellationToken ct = default)
    {
        if (request is null || !IsSafeServiceName(request.ServiceName))
            return ActionResultDto.Fail($"Invalid service name: '{request?.ServiceName}'.");

        string startType = (request.StartType ?? string.Empty).Trim();
        if (!startType.Equals("Automatic", StringComparison.OrdinalIgnoreCase) &&
            !startType.Equals("Manual", StringComparison.OrdinalIgnoreCase) &&
            !startType.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
        {
            return ActionResultDto.Fail($"Unsupported start type '{request.StartType}'. Use Automatic, Manual, or Disabled.");
        }

        if (OperatingSystem.IsLinux())
            return await SetLinuxServiceStartTypeAsync(request.ServiceName.Trim(), request.Scope, startType, ct);

        if (OperatingSystem.IsWindows())
            return await Task.Run(() => WinScmHelper.SetStartType(request.ServiceName.Trim(), startType), ct);

        return ActionResultDto.Fail("Service start-type control is not supported on this OS.");
    }

    private async Task<List<ServiceStatusDto>> GetLinuxServicesStatusAsync(
        IReadOnlyList<ServiceQueryItemDto> items,
        CancellationToken ct)
    {
        var results = new List<ServiceStatusDto>(items.Count);
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            string req = (item.ServiceName ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(req)) continue;

            bool isUser = req.StartsWith("user:", StringComparison.OrdinalIgnoreCase) ||
                          (item.Scope ?? string.Empty).Equals("user", StringComparison.OrdinalIgnoreCase);
            string unit = req.StartsWith("user:", StringComparison.OrdinalIgnoreCase) ? req[5..] : req;
            string unitQ = (!unit.EndsWith(".service", StringComparison.OrdinalIgnoreCase) && !unit.Contains('.'))
                ? unit + ".service"
                : unit;

            var (_, outText, _) = await RunLinuxSystemctlAsync(
                isUser,
                ["show", unitQ, "-p", "LoadState,ActiveState,UnitFileState,Description,Id", "--no-pager"],
                6,
                ct);

            var kv = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string line in outText.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = line.IndexOf('=');
                if (eq > 0)
                    kv[line[..eq].Trim()] = line[(eq + 1)..].Trim();
            }

            string loadState = kv.GetValueOrDefault("LoadState", "not-found");
            string activeState = kv.GetValueOrDefault("ActiveState", "inactive");
            string unitFileState = kv.GetValueOrDefault("UnitFileState", "static");
            bool exists = !loadState.Equals("not-found", StringComparison.OrdinalIgnoreCase);

            string status = !exists ? "NotFound" : MapSystemdActiveState(activeState);
            string startType = MapSystemdUnitFileState(unitFileState);
            string idVal = kv.GetValueOrDefault("Id", unitQ);
            string actual = isUser ? $"user:{idVal}" : idVal;
            string desc = kv.TryGetValue("Description", out string? d) && !string.IsNullOrWhiteSpace(d)
                ? d
                : (!string.IsNullOrWhiteSpace(item.DisplayName) ? item.DisplayName : unit);

            results.Add(new ServiceStatusDto
            {
                RequestedName = req,
                ActualName = exists ? actual : req,
                DisplayName = desc,
                Status = status,
                StartType = startType,
                Scope = isUser ? "user" : "system",
                Exists = exists
            });
        }

        return results;
    }

    private async Task<List<ServiceStatusDto>> ListAllLinuxServicesAsync(CancellationToken ct)
    {
        var results = new List<ServiceStatusDto>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        async Task CollectAsync(bool isUser)
        {
            string prefix = isUser ? "user:" : string.Empty;
            string scope = isUser ? "user" : "system";

            var activeMap = new Dictionary<string, string>(StringComparer.Ordinal);
            var descMap = new Dictionary<string, string>(StringComparer.Ordinal);

            var (_, unitsOut, _) = await RunLinuxSystemctlAsync(
                isUser,
                ["list-units", "--type=service", "--all", "--no-pager", "--no-legend", "--plain"],
                8,
                ct);

            foreach (string line in unitsOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] parts = line.Split([' ', '\t'], 5, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 4)
                {
                    string uid = parts[0].Trim();
                    activeMap[uid] = parts[2].Trim();
                    descMap[uid] = parts.Length >= 5 ? parts[4].Trim() : uid;
                }
            }

            var (_, filesOut, _) = await RunLinuxSystemctlAsync(
                isUser,
                ["list-unit-files", "--type=service", "--no-pager", "--no-legend"],
                8,
                ct);

            foreach (string line in filesOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2) continue;
                string uid = parts[0].Trim();
                if (uid.EndsWith("@.service", StringComparison.Ordinal)) continue;

                string ufState = parts[1].Trim();
                string req = prefix + uid;
                if (!seen.Add(req)) continue;

                string active = activeMap.GetValueOrDefault(uid, "inactive");
                string cleanName = descMap.TryGetValue(uid, out string? desc) && !string.IsNullOrWhiteSpace(desc)
                    ? desc
                    : uid.Replace(".service", string.Empty, StringComparison.OrdinalIgnoreCase);

                results.Add(new ServiceStatusDto
                {
                    RequestedName = req,
                    ActualName = req,
                    DisplayName = isUser && !cleanName.StartsWith("[user]", StringComparison.OrdinalIgnoreCase)
                        ? $"[user] {cleanName}"
                        : cleanName,
                    Status = MapSystemdActiveState(active),
                    StartType = MapSystemdUnitFileState(ufState),
                    Scope = scope,
                    Exists = true
                });
            }
        }

        await CollectAsync(isUser: true);
        await CollectAsync(isUser: false);

        return results
            .OrderBy(r => r.Scope == "user" ? 0 : 1)
            .ThenBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task<ActionResultDto> ControlLinuxServiceAsync(string rawName, string? scope, string action, CancellationToken ct)
    {
        bool isUser = rawName.StartsWith("user:", StringComparison.OrdinalIgnoreCase) ||
                      (scope ?? string.Empty).Equals("user", StringComparison.OrdinalIgnoreCase);
        string unit = rawName.StartsWith("user:", StringComparison.OrdinalIgnoreCase) ? rawName[5..] : rawName;

        (bool ok, string stdOut, string stdErr) result;
        switch (action)
        {
            case "enable":
                result = await RunLinuxSystemctlAsync(isUser, ["enable", "--now", unit], 20, ct);
                if (!result.ok)
                    result = await RunLinuxSystemctlAsync(isUser, ["start", unit], 20, ct);
                return result.ok
                    ? ActionResultDto.Ok($"{unit} enabled and running.")
                    : ActionResultDto.Fail(FirstNonEmpty(result.stdErr, result.stdOut, $"Failed to enable {unit}."));

            case "disable":
                result = await RunLinuxSystemctlAsync(isUser, ["disable", "--now", unit], 20, ct);
                if (!result.ok)
                    result = await RunLinuxSystemctlAsync(isUser, ["stop", unit], 20, ct);
                return result.ok
                    ? ActionResultDto.Ok($"{unit} stopped and disabled.")
                    : ActionResultDto.Fail(FirstNonEmpty(result.stdErr, result.stdOut, $"Failed to disable {unit}."));

            case "start":
                result = await RunLinuxSystemctlAsync(isUser, ["start", unit], 20, ct);
                return result.ok
                    ? ActionResultDto.Ok($"{unit} started.")
                    : ActionResultDto.Fail(FirstNonEmpty(result.stdErr, result.stdOut, $"Failed to start {unit}."));

            case "stop":
                result = await RunLinuxSystemctlAsync(isUser, ["stop", unit], 20, ct);
                return result.ok
                    ? ActionResultDto.Ok($"{unit} stopped.")
                    : ActionResultDto.Fail(FirstNonEmpty(result.stdErr, result.stdOut, $"Failed to stop {unit}."));

            default: // restart
                result = await RunLinuxSystemctlAsync(isUser, ["restart", unit], 22, ct);
                return result.ok
                    ? ActionResultDto.Ok($"{unit} restarted.")
                    : ActionResultDto.Fail(FirstNonEmpty(result.stdErr, result.stdOut, $"Failed to restart {unit}."));
        }
    }

    private async Task<ActionResultDto> SetLinuxServiceStartTypeAsync(string rawName, string? scope, string startType, CancellationToken ct)
    {
        bool isUser = rawName.StartsWith("user:", StringComparison.OrdinalIgnoreCase) ||
                      (scope ?? string.Empty).Equals("user", StringComparison.OrdinalIgnoreCase);
        string unit = rawName.StartsWith("user:", StringComparison.OrdinalIgnoreCase) ? rawName[5..] : rawName;

        string subCmd = startType.Equals("Automatic", StringComparison.OrdinalIgnoreCase) ? "enable" : "disable";
        var (ok, stdOut, stdErr) = await RunLinuxSystemctlAsync(isUser, [subCmd, unit], 15, ct);
        return ok
            ? ActionResultDto.Ok($"{unit} start type set to {startType}.")
            : ActionResultDto.Fail(FirstNonEmpty(stdErr, stdOut, $"Failed to set start type for {unit}."));
    }

    private Task<(bool Ok, string StdOut, string StdErr)> RunLinuxSystemctlAsync(
        bool isUser,
        IEnumerable<string> args,
        int timeoutSeconds,
        CancellationToken ct)
    {
        if (isUser)
        {
            var fullArgs = new List<string> { "--user" };
            fullArgs.AddRange(args);
            return PowerAndKeepAwakeService.RunAsLinuxDesktopUserAsync(_config, "systemctl", fullArgs, timeoutSeconds, ct);
        }

        if (AgentConfig.IsElevated())
            return PowerAndKeepAwakeService.RunCommandAsync("/usr/bin/systemctl", args, timeoutSeconds, ct);

        var sudoArgs = new List<string> { "-n", "/usr/bin/systemctl" };
        sudoArgs.AddRange(args);
        return PowerAndKeepAwakeService.RunCommandAsync("sudo", sudoArgs, timeoutSeconds, ct);
    }

    private static string MapSystemdActiveState(string active) => active.ToLowerInvariant() switch
    {
        "active" => "Running",
        "failed" => "Failed",
        "activating" or "reloading" => "Starting",
        "deactivating" => "Stopping",
        _ => "Stopped"
    };

    private static string MapSystemdUnitFileState(string state) => state.ToLowerInvariant() switch
    {
        "enabled" or "enabled-runtime" => "Automatic",
        "disabled" or "masked" or "masked-runtime" => "Disabled",
        "static" or "indirect" or "alias" => "Manual",
        _ => "Unknown"
    };

    // =========================================================================
    // 2. Managed Scripts (Status, Start with Ring Buffer, Stop Process Tree)
    // =========================================================================

    public async Task<List<ScriptStatusDto>> GetScriptStatusesAsync(
        ScriptStatusRequestDto request,
        CancellationToken ct = default)
    {
        if (request?.Scripts is null || request.Scripts.Count == 0)
            return [];

        var procs = EnumerateProcesses();
        var listeners = await EnumerateListeningPortsAsync(ct);

        var childrenByPpid = new Dictionary<int, List<int>>();
        foreach (var p in procs)
        {
            if (!childrenByPpid.TryGetValue(p.ParentPid, out var list))
            {
                list = [];
                childrenByPpid[p.ParentPid] = list;
            }
            list.Add(p.Pid);
        }

        var listenByPid = new Dictionary<int, int>();
        foreach (var l in listeners)
        {
            if (l.Pid <= 0 || l.Port >= 49152) continue;
            if (!listenByPid.TryGetValue(l.Pid, out int existing) || l.Port < existing)
                listenByPid[l.Pid] = l.Port;
        }

        var results = new List<ScriptStatusDto>(request.Scripts.Count);
        foreach (var spec in request.Scripts)
        {
            ct.ThrowIfCancellationRequested();
            string safeId = SanitizeSafeFileToken(spec.Id);
            string effCmd = ResolveEffectiveScriptCommand(spec, overrideScriptFile: null);
            string? scriptPath = ExtractScriptFilePath(spec.WorkingDirectory, effCmd);

            var matchedPids = MatchScriptPids(spec, safeId, procs);
            if (_sessions.TryGetValue(safeId, out var activeSess) && activeSess.IsAlive && activeSess.RootPid > 0)
            {
                if (!matchedPids.Contains(activeSess.RootPid))
                    matchedPids.Add(activeSess.RootPid);
            }

            matchedPids.Sort();
            bool running = matchedPids.Count > 0;

            // Walk process tree from matched PIDs to find listening port (e.g. wrapper -> python/server child)
            int listenPort = FindLowestListeningPortInTree(matchedPids, childrenByPpid, listenByPid);

            bool? healthOk = null;
            string loadedModel = string.Empty;
            int ctxLen = 0;
            string detail = string.Empty;

            string healthUrl = !string.IsNullOrWhiteSpace(spec.LocalHealthUrl)
                ? spec.LocalHealthUrl.Trim()
                : (listenPort > 0 ? $"http://127.0.0.1:{listenPort}" : string.Empty);

            if (running && !string.IsNullOrWhiteSpace(healthUrl))
            {
                var (ok, statusCode, body) = await ProbeUrlAsync(healthUrl, 2000, ct);
                if (ok && statusCode > 0 && statusCode < 500)
                {
                    healthOk = true;
                    try
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                            doc.RootElement.TryGetProperty("status", out var stProp))
                        {
                            detail = $"Health: {stProp}";
                        }
                    }
                    catch { }
                }
                else
                {
                    healthOk = false;
                    detail = "Process running (warming up)";
                }
            }

            if (running && !string.IsNullOrWhiteSpace(spec.LocalPropsUrl))
            {
                var (ok, statusCode, body) = await ProbeUrlAsync(spec.LocalPropsUrl.Trim(), 2000, ct);
                if (ok && statusCode == 200 && !string.IsNullOrWhiteSpace(body))
                {
                    ParseLlmPropsJson(body, out loadedModel, out _, out ctxLen);
                }
            }

            // Glob script discovery
            var discovered = new List<string>();
            if (!string.IsNullOrWhiteSpace(spec.ScriptGlob))
            {
                string dir = ResolveUserPath(spec.WorkingDirectory);
                if (Directory.Exists(dir))
                {
                    try
                    {
                        discovered = Directory.EnumerateFiles(dir, spec.ScriptGlob.Trim(), SearchOption.TopDirectoryOnly)
                            .Select(Path.GetFileName)
                            .Where(n => !string.IsNullOrWhiteSpace(n))
                            .Cast<string>()
                            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                            .ToList();
                    }
                    catch { }
                }
            }

            // Scan @pccontrol metadata header (first 200 lines / 16 KB)
            bool metaScanned = false;
            string metaHeader = string.Empty;
            if (!string.IsNullOrWhiteSpace(scriptPath))
            {
                string resolvedScript = ResolveUserPath(scriptPath);
                if (File.Exists(resolvedScript))
                {
                    metaScanned = true;
                    metaHeader = ReadScriptMetadataHeader(resolvedScript);
                }
            }

            // Applied options from running session or persisted .opts.json
            var appliedOpts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (running)
            {
                if (_sessions.TryGetValue(safeId, out var sess) && sess.AppliedOptions.Count > 0)
                {
                    foreach (var kv in sess.AppliedOptions)
                        appliedOpts[kv.Key] = kv.Value;
                }
                else
                {
                    string optsPath = Path.Combine(_logsDir, $"{safeId}.opts.json");
                    if (File.Exists(optsPath))
                    {
                        try
                        {
                            var loaded = JsonSerializer.Deserialize<Dictionary<string, string>>(
                                await File.ReadAllTextAsync(optsPath, ct), ProtocolJson.Default);
                            if (loaded is not null)
                            {
                                foreach (var kv in loaded)
                                    appliedOpts[kv.Key] = kv.Value;
                            }
                        }
                        catch { }
                    }
                }
            }

            results.Add(new ScriptStatusDto
            {
                Id = spec.Id,
                Running = running,
                Pids = matchedPids,
                ListeningPort = listenPort,
                HealthOk = healthOk,
                LoadedModel = loadedModel,
                ContextLength = ctxLen,
                Detail = detail,
                DiscoveredScripts = discovered,
                ScriptMetadataScanned = metaScanned,
                ScriptMetadataHeader = metaHeader,
                AppliedOptionValues = appliedOpts
            });
        }

        return results;
    }

    public async Task<ActionResultDto> StartScriptAsync(
        ScriptStartRequestDto request,
        CancellationToken ct = default)
    {
        if (request?.Script is null)
            return ActionResultDto.Fail("Missing script start specification.");

        var spec = request.Script;
        string safeId = SanitizeSafeFileToken(spec.Id);
        string workDir = ResolveUserPath(spec.WorkingDirectory);
        if (!Directory.Exists(workDir))
            return ActionResultDto.Fail($"Working directory not found: {workDir}");

        var launchOptions = ResolveLaunchOptions(spec, request.LaunchOptions);
        string effectiveCmd = !string.IsNullOrWhiteSpace(request.EffectiveCommand)
            ? request.EffectiveCommand.Trim()
            : AppendCliOptionArgs(ResolveEffectiveScriptCommand(spec, request.OverrideScriptFile), spec, launchOptions, OperatingSystem.IsLinux());

        if (string.IsNullOrWhiteSpace(effectiveCmd))
            return ActionResultDto.Fail($"No start command configured for '{spec.DisplayName}'.");

        Directory.CreateDirectory(_logsDir);
        string logFile = Path.Combine(_logsDir, $"{safeId}.log");
        string optsFile = Path.Combine(_logsDir, $"{safeId}.opts.json");

        try { File.Delete(logFile); } catch { }
        if (launchOptions.Count > 0)
        {
            await File.WriteAllTextAsync(optsFile, JsonSerializer.Serialize(launchOptions, ProtocolJson.Default),
                new UTF8Encoding(false), ct);
        }
        else
        {
            try { File.Delete(optsFile); } catch { }
        }

        // Reuse or create live ring buffer so any open /ws/console viewers immediately get a Clear + fresh run
        var session = _sessions.GetOrAdd(safeId, _ => new ScriptRuntimeSession(safeId, logFile));
        session.ResetForNewRun(logFile, launchOptions);

        string displayLabel = string.IsNullOrWhiteSpace(spec.DisplayName) ? safeId : spec.DisplayName;

        if (OperatingSystem.IsLinux())
        {
            return await StartLinuxScriptAsync(session, safeId, displayLabel, workDir, effectiveCmd, launchOptions, ct);
        }

        if (OperatingSystem.IsWindows())
        {
            return await StartWindowsScriptAsync(session, safeId, displayLabel, workDir, effectiveCmd, launchOptions, ct);
        }

        return ActionResultDto.Fail("Script execution is not supported on this OS.");
    }

    private async Task<ActionResultDto> StartLinuxScriptAsync(
        ScriptRuntimeSession session,
        string safeId,
        string displayLabel,
        string workDir,
        string effectiveCmd,
        Dictionary<string, string> launchOptions,
        CancellationToken ct)
    {
        var userId = PowerAndKeepAwakeService.ResolveLinuxDesktopUserIdentity(_config);
        string wrapSh = Path.Combine(_logsDir, $"{safeId}.sh");
        string pidFile = Path.Combine(_logsDir, $"{safeId}.pid");

        var sb = new StringBuilder();
        sb.AppendLine("#!/usr/bin/env bash");
        sb.AppendLine("export PATH=\"$HOME/.local/bin:$HOME/.cargo/bin:$PATH\"");
        sb.AppendLine("export PYTHONUNBUFFERED=1");
        sb.AppendLine("export PYTHONIOENCODING=utf-8");
        foreach (var kv in launchOptions)
        {
            if (!IsValidOptionName(kv.Key)) continue;
            string safeVal = SanitizeOptionValue(kv.Value).Replace("'", "'\"'\"'", StringComparison.Ordinal);
            sb.Append("export ").Append(kv.Key).Append("='").Append(safeVal).Append("'\n");
        }
        sb.Append("cd '").Append(workDir.Replace("'", "'\"'\"'", StringComparison.Ordinal)).Append("'\n");
        sb.Append("exec ").Append(effectiveCmd).Append('\n');

        await File.WriteAllTextAsync(wrapSh, sb.ToString(), new UTF8Encoding(false), ct);
        await PowerAndKeepAwakeService.RunCommandAsync("chmod", ["755", wrapSh], 4, ct);

        bool switchUser = AgentConfig.IsElevated() &&
                          !string.IsNullOrWhiteSpace(userId.User) &&
                          !userId.User.Equals("root", StringComparison.Ordinal);

        string? runuser = switchUser
            ? PowerAndKeepAwakeService.FindExecutableOnLinux("runuser", "/usr/sbin/runuser", "/sbin/runuser")
            : null;

        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = workDir
        };

        if (switchUser && !string.IsNullOrWhiteSpace(runuser))
        {
            psi.FileName = runuser;
            psi.ArgumentList.Add("-u");
            psi.ArgumentList.Add(userId.User);
            psi.ArgumentList.Add("--");
            psi.ArgumentList.Add("env");
            psi.ArgumentList.Add($"HOME={userId.Home}");
            psi.ArgumentList.Add($"USER={userId.User}");
            psi.ArgumentList.Add($"XDG_RUNTIME_DIR={userId.XdgRuntimeDir}");
            psi.ArgumentList.Add($"DBUS_SESSION_BUS_ADDRESS={userId.DbusAddress}");
            psi.ArgumentList.Add("setsid");
            psi.ArgumentList.Add("bash");
            psi.ArgumentList.Add(wrapSh);
        }
        else
        {
            psi.FileName = "setsid";
            psi.ArgumentList.Add("bash");
            psi.ArgumentList.Add(wrapSh);
            psi.Environment["HOME"] = userId.Home;
            psi.Environment["USER"] = userId.User;
            psi.Environment["XDG_RUNTIME_DIR"] = userId.XdgRuntimeDir;
            psi.Environment["DBUS_SESSION_BUS_ADDRESS"] = userId.DbusAddress;
        }

        try
        {
            var proc = Process.Start(psi);
            if (proc is null)
                return ActionResultDto.Fail($"Could not start process for {displayLabel}.");

            await File.WriteAllTextAsync(pidFile, proc.Id.ToString(CultureInfo.InvariantCulture) + "\n", new UTF8Encoding(false), ct);
            session.AttachManagedProcess(proc);

            await Task.Delay(500, ct);
            return ActionResultDto.Ok($"Started {displayLabel} (PID {proc.Id}).");
        }
        catch (Exception ex)
        {
            return ActionResultDto.Fail($"Failed to start {displayLabel}: {ex.Message}");
        }
    }

    private async Task<ActionResultDto> StartWindowsScriptAsync(
        ScriptRuntimeSession session,
        string safeId,
        string displayLabel,
        string workDir,
        string effectiveCmd,
        Dictionary<string, string> launchOptions,
        CancellationToken ct)
    {
        string wrapCmd = Path.Combine(_logsDir, $"{safeId}.cmd");
        var lines = new List<string>
        {
            "@echo off",
            "set \"PYTHONUNBUFFERED=1\"",
            "set \"PYTHONIOENCODING=utf-8\""
        };
        foreach (var kv in launchOptions)
        {
            if (!IsValidOptionName(kv.Key)) continue;
            string safeVal = SanitizeOptionValue(kv.Value)
                .Replace("\"", string.Empty, StringComparison.Ordinal)
                .Replace("%", "%%", StringComparison.Ordinal);
            lines.Add($"set \"{kv.Key}={safeVal}\"");
        }
        lines.Add($"cd /d \"{workDir}\"");
        lines.Add(effectiveCmd);
        lines.Add(string.Empty);

        await File.WriteAllTextAsync(wrapCmd, string.Join("\r\n", lines), new UTF8Encoding(false), ct);

        // If running as LocalSystem Windows Service (Session 0) and an interactive user session is active,
        // launch inside Session 1 via WTSQueryUserToken so GPU/CUDA/XPU and Python .venv reparse points work cleanly!
        if (Session1Helper.IsRunningInSession0() && Session1Helper.IsInteractiveConsoleSessionActive())
        {
            Session1Helper.EnsureWindowsUserWritableDirectory(_logsDir);
            string cmdExe = PowerAndKeepAwakeService.ResolveWindowsSystemExe("cmd.exe");
            string cmdLine = $"\"{cmdExe}\" /d /s /c \"\"{wrapCmd}\" > \"{session.LogFilePath}\" 2>&1\"";

            if (Session1Helper.TryLaunchHiddenCommandInActiveUserSession(cmdLine, workDir, out int userPid))
            {
                session.AttachExternalLogTailedPid(userPid);
                await Task.Delay(600, ct);
                return ActionResultDto.Ok($"Started {displayLabel} in interactive user session (PID {userPid}).");
            }
        }

        // Direct managed launch with live piped stdout/stderr -> ring buffer + log file tee
        try
        {
            string cmdExe = PowerAndKeepAwakeService.ResolveWindowsSystemExe("cmd.exe");
            var psi = new ProcessStartInfo
            {
                FileName = cmdExe,
                Arguments = $"/d /s /c \"\"{wrapCmd}\"\"",
                WorkingDirectory = workDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            var proc = Process.Start(psi);
            if (proc is null)
                return ActionResultDto.Fail($"Could not start process for {displayLabel}.");

            session.AttachManagedProcess(proc);
            await Task.Delay(500, ct);
            return ActionResultDto.Ok($"Started {displayLabel} (PID {proc.Id}).");
        }
        catch (Exception ex)
        {
            return ActionResultDto.Fail($"Failed to start {displayLabel}: {ex.Message}");
        }
    }

    public async Task<ActionResultDto> StopScriptAsync(
        ScriptStopRequestDto request,
        CancellationToken ct = default)
    {
        if (request?.Script is null)
            return ActionResultDto.Fail("Missing script stop specification.");

        var spec = request.Script;
        string safeId = SanitizeSafeFileToken(spec.Id);
        string displayLabel = string.IsNullOrWhiteSpace(spec.DisplayName) ? safeId : spec.DisplayName;
        string optsFile = Path.Combine(_logsDir, $"{safeId}.opts.json");

        // Custom StopCommand path
        if (!string.IsNullOrWhiteSpace(spec.StopCommand))
        {
            string workDir = ResolveUserPath(spec.WorkingDirectory);
            if (OperatingSystem.IsLinux())
            {
                var (ok, stdOut, stdErr) = await PowerAndKeepAwakeService.RunAsLinuxDesktopUserAsync(
                    _config, "bash", ["-c", spec.StopCommand], 25, ct);
                try { File.Delete(optsFile); } catch { }
                if (_sessions.TryGetValue(safeId, out var s)) s.MarkStopped();
                return ok
                    ? ActionResultDto.Ok($"Stopped {displayLabel}.")
                    : ActionResultDto.Fail(FirstNonEmpty(stdErr, stdOut, $"Stop command failed for {displayLabel}."));
            }
            else if (OperatingSystem.IsWindows())
            {
                string cmdExe = PowerAndKeepAwakeService.ResolveWindowsSystemExe("cmd.exe");
                var (ok, stdOut, stdErr) = await PowerAndKeepAwakeService.RunCommandAsync(
                    cmdExe, ["/d", "/c", spec.StopCommand], 25, ct, workingDirectory: Directory.Exists(workDir) ? workDir : null);
                try { File.Delete(optsFile); } catch { }
                if (_sessions.TryGetValue(safeId, out var s)) s.MarkStopped();
                return ok
                    ? ActionResultDto.Ok($"Stopped {displayLabel}.")
                    : ActionResultDto.Fail(FirstNonEmpty(stdErr, stdOut, $"Stop command failed for {displayLabel}."));
            }
        }

        if (OperatingSystem.IsLinux())
            return await StopLinuxScriptAsync(spec, safeId, displayLabel, optsFile, ct);

        if (OperatingSystem.IsWindows())
            return await StopWindowsScriptAsync(spec, safeId, displayLabel, optsFile, ct);

        return ActionResultDto.Fail("Script stop is not supported on this OS.");
    }

    private async Task<ActionResultDto> StopLinuxScriptAsync(
        ScriptSpecDto spec,
        string safeId,
        string displayLabel,
        string optsFile,
        CancellationToken ct)
    {
        string pidFile = Path.Combine(_logsDir, $"{safeId}.pid");
        var targetPids = new HashSet<int>();

        if (_sessions.TryGetValue(safeId, out var sess) && sess.RootPid > 1)
            targetPids.Add(sess.RootPid);

        if (File.Exists(pidFile))
        {
            try
            {
                string raw = (await File.ReadAllTextAsync(pidFile, ct)).Trim();
                if (int.TryParse(raw, out int pfPid) && pfPid > 1 && Directory.Exists($"/proc/{pfPid}"))
                    targetPids.Add(pfPid);
            }
            catch { }
        }

        var procs = EnumerateProcesses();
        foreach (int pid in MatchScriptPids(spec, safeId, procs))
            targetPids.Add(pid);

        if (targetPids.Count == 0)
        {
            try { File.Delete(pidFile); } catch { }
            try { File.Delete(optsFile); } catch { }
            if (sess is not null) sess.MarkStopped();
            return ActionResultDto.Ok($"{displayLabel} is already stopped.");
        }

        // Send SIGTERM FIRST to process groups and PIDs so trap-based VRAM cleanup completes cleanly!
        foreach (int pid in targetPids)
        {
            await PowerAndKeepAwakeService.RunCommandAsync("kill", ["-TERM", "--", $"-{pid}"], 3, ct);
            await PowerAndKeepAwakeService.RunCommandAsync("kill", ["-TERM", pid.ToString(CultureInfo.InvariantCulture)], 3, ct);
        }

        // Wait up to 10s (25 x 400ms) for graceful SIGTERM exit
        List<int> survivors = [];
        for (int i = 0; i < 25; i++)
        {
            survivors = targetPids.Where(IsProcessAlive).ToList();
            if (survivors.Count == 0) break;
            await Task.Delay(400, ct);
        }

        // Escalate to SIGKILL only for survivors
        if (survivors.Count > 0)
        {
            foreach (int pid in survivors)
            {
                await PowerAndKeepAwakeService.RunCommandAsync("kill", ["-KILL", "--", $"-{pid}"], 3, ct);
                await PowerAndKeepAwakeService.RunCommandAsync("kill", ["-KILL", pid.ToString(CultureInfo.InvariantCulture)], 3, ct);
            }
            await Task.Delay(500, ct);
        }

        try { File.Delete(pidFile); } catch { }
        try { File.Delete(optsFile); } catch { }
        if (sess is not null) sess.MarkStopped();

        return ActionResultDto.Ok($"Stopped {displayLabel} cleanly.");
    }

    private async Task<ActionResultDto> StopWindowsScriptAsync(
        ScriptSpecDto spec,
        string safeId,
        string displayLabel,
        string optsFile,
        CancellationToken ct)
    {
        var targetPids = new HashSet<int>();
        if (_sessions.TryGetValue(safeId, out var sess) && sess.RootPid > 4 && IsProcessAlive(sess.RootPid))
            targetPids.Add(sess.RootPid);

        var procs = EnumerateProcesses();
        foreach (int pid in MatchScriptPids(spec, safeId, procs))
            targetPids.Add(pid);

        if (targetPids.Count == 0)
        {
            try { File.Delete(optsFile); } catch { }
            if (sess is not null) sess.MarkStopped();
            return ActionResultDto.Ok($"{displayLabel} is already stopped.");
        }

        string taskkill = PowerAndKeepAwakeService.ResolveWindowsSystemExe("taskkill.exe");

        async Task KillAllAsync(IEnumerable<int> pids)
        {
            foreach (int pid in pids)
            {
                await PowerAndKeepAwakeService.RunCommandAsync(taskkill, ["/T", "/F", "/PID", pid.ToString(CultureInfo.InvariantCulture)], 5, ct);
                try
                {
                    using var p = Process.GetProcessById(pid);
                    p.Kill(entireProcessTree: true);
                }
                catch { }
            }
        }

        await KillAllAsync(targetPids);

        // Wait up to 8s for heavy GPU/VRAM teardown with mid-wait retry
        DateTime deadline = DateTime.UtcNow.AddSeconds(8);
        bool retried = false;
        List<int> survivors = [];

        while (true)
        {
            survivors = targetPids.Where(IsProcessAlive).ToList();
            if (survivors.Count == 0 || DateTime.UtcNow >= deadline)
                break;

            if (!retried && DateTime.UtcNow >= deadline.AddSeconds(-5))
            {
                retried = true;
                await KillAllAsync(survivors);
            }

            await Task.Delay(250, ct);
        }

        if (survivors.Count > 0)
            return ActionResultDto.Fail($"Could not stop {displayLabel} (PID {string.Join(", ", survivors)} did not exit within 8s).");

        try { File.Delete(optsFile); } catch { }
        if (sess is not null) sess.MarkStopped();
        return ActionResultDto.Ok($"Stopped {targetPids.Count} process(es) for {displayLabel}.");
    }

    // =========================================================================
    // 3. Remote Directory Browser
    // =========================================================================

    public Task<DirectoryListingDto> BrowseDirectoryAsync(
        BrowseDirectoryRequestDto? request,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            string home = _config.ResolveDesktopUserHome();
            string req = ResolveUserPath(request?.Path);

            if (File.Exists(req))
                req = Path.GetDirectoryName(req) ?? home;

            while (!string.IsNullOrEmpty(req) && !Directory.Exists(req))
            {
                string? parent = Path.GetDirectoryName(req.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (string.IsNullOrEmpty(parent) || parent.Equals(req, StringComparison.OrdinalIgnoreCase))
                {
                    req = home;
                    break;
                }
                req = parent;
            }

            if (!Directory.Exists(req))
                req = OperatingSystem.IsWindows() ? @"C:\" : "/";

            string curPath = Path.GetFullPath(req);
            string parentPath = Directory.GetParent(curPath)?.FullName ?? string.Empty;
            if (parentPath.Equals(curPath, StringComparison.OrdinalIgnoreCase))
                parentPath = string.Empty;

            List<string> drives = OperatingSystem.IsWindows()
                ? DriveInfo.GetDrives()
                    .Where(d => d.IsReady)
                    .Select(d => d.RootDirectory.FullName)
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ToList()
                : ["/", "/home", "/opt"];

            HashSet<string> skipWindows = new(StringComparer.OrdinalIgnoreCase)
            {
                "$Recycle.Bin", "System Volume Information", "Recovery", "Config.Msi",
                "MSOCache", "hiberfil.sys", "pagefile.sys", "swapfile.sys", "DumpStack.log.tmp"
            };

            var dirs = new List<DirectoryEntryDto>();
            var files = new List<DirectoryEntryDto>();

            try
            {
                var di = new DirectoryInfo(curPath);
                foreach (var entry in di.EnumerateFileSystemInfos())
                {
                    ct.ThrowIfCancellationRequested();
                    if (OperatingSystem.IsWindows() && skipWindows.Contains(entry.Name))
                        continue;

                    try
                    {
                        bool isDir = entry is DirectoryInfo;
                        long size = entry is FileInfo fi ? fi.Length : 0L;
                        var dto = new DirectoryEntryDto
                        {
                            Name = entry.Name,
                            FullPath = entry.FullName,
                            IsDirectory = isDir,
                            Extension = isDir ? string.Empty : entry.Extension.ToLowerInvariant(),
                            SizeBytes = size,
                            Modified = entry.LastWriteTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                        };
                        if (isDir) dirs.Add(dto);
                        else files.Add(dto);
                    }
                    catch { }
                }
            }
            catch { }

            dirs.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
            files.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));

            var combined = dirs.Concat(files).Take(320).ToList();

            return new DirectoryListingDto
            {
                CurrentPath = curPath,
                DisplayPath = ToPortableDisplayPath(curPath, home),
                ParentPath = parentPath,
                UserHome = home,
                Drives = drives,
                Entries = combined
            };
        }, ct);
    }

    // =========================================================================
    // 4. Smart Script / App Auto-Analyzer (Static + Live Correlation)
    // =========================================================================

    public async Task<ScriptAutoDetectDto> AnalyzeScriptAsync(
        AnalyzeScriptRequestDto request,
        CancellationToken ct = default)
    {
        string rawPath = request?.Path?.Trim() ?? string.Empty;
        string target = ResolveUserPath(rawPath);
        if (!File.Exists(target) && !Directory.Exists(target))
            throw new FileNotFoundException($"Path not found on host: {target}", target);

        string home = _config.ResolveDesktopUserHome();
        bool isLinux = OperatingSystem.IsLinux();
        string workDirFull;
        string fileFull = string.Empty;
        string extraArgs = string.Empty;

        if (Directory.Exists(target))
        {
            workDirFull = Path.GetFullPath(target);
            fileFull = PickBestLauncherFileInDirectory(workDirFull, isLinux);
        }
        else
        {
            fileFull = Path.GetFullPath(target);
            workDirFull = Path.GetDirectoryName(fileFull) ?? home;
        }

        string fileName = !string.IsNullOrEmpty(fileFull) ? Path.GetFileName(fileFull) : string.Empty;
        string fileStem = !string.IsNullOrEmpty(fileName) ? Path.GetFileNameWithoutExtension(fileName) : string.Empty;
        string ext = !string.IsNullOrEmpty(fileName) ? Path.GetExtension(fileName).ToLowerInvariant() : string.Empty;
        string folderName = Path.GetFileName(workDirFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

        // Detect sibling multi-script glob pattern (e.g. start-*.sh, start-*.ps1, run-*.bat)
        string scriptGlob = string.Empty;
        string selectedScript = string.Empty;
        int matchCount = 0;

        if (ext is ".ps1" or ".bat" or ".cmd" or ".sh")
        {
            Match prefixMatch = Regex.Match(fileStem, @"^([A-Za-z0-9]+[-_]).+$");
            if (prefixMatch.Success)
            {
                string globCand = $"{prefixMatch.Groups[1].Value}*{ext}";
                try
                {
                    int sibs = Directory.EnumerateFiles(workDirFull, globCand, SearchOption.TopDirectoryOnly).Count();
                    if (sibs >= 2)
                    {
                        scriptGlob = globCand;
                        selectedScript = fileName;
                        matchCount = sibs;
                    }
                }
                catch { }
            }
        }

        string scriptToken = !string.IsNullOrEmpty(scriptGlob) ? "{script}" : fileName;
        string startCmd = string.Empty;
        string procName = string.Empty;
        string cmdMatch = string.Empty;
        string psExe = !isLinux && IsExecutableInPath("pwsh.exe") ? "pwsh" : "powershell.exe";

        switch (ext)
        {
            case ".sh":
                startCmd = $"bash \"{scriptToken}\"";
                break;
            case ".ps1":
                startCmd = $"{psExe} -NoProfile -ExecutionPolicy Bypass -File \"{scriptToken}\"";
                break;
            case ".bat":
            case ".cmd":
                startCmd = $"cmd.exe /c \"{scriptToken}\"";
                break;
            case ".py":
            {
                string pyExe = isLinux ? "python3" : "python";
                string[] venvCands = isLinux
                    ? [".venv/bin/python3", "venv/bin/python3"]
                    : [@"venv\Scripts\python.exe", @".venv\Scripts\python.exe", @"python_embeded\python.exe", @"..\python_embeded\python.exe"];
                foreach (string v in venvCands)
                {
                    if (File.Exists(Path.Combine(workDirFull, v)))
                    {
                        pyExe = isLinux ? $"./{v}" : $".\\{v}";
                        break;
                    }
                }
                startCmd = $"{pyExe} \"{fileName}\"";
                procName = isLinux ? "python3" : "python";
                cmdMatch = fileName;
                break;
            }
            case ".js":
            case ".mjs":
                startCmd = $"node \"{fileName}\"";
                procName = "node";
                cmdMatch = fileName;
                break;
            case ".exe":
                startCmd = $".\\{fileName}";
                procName = fileStem;
                break;
            default:
                if (!string.IsNullOrEmpty(fileName))
                {
                    startCmd = isLinux ? $"./\"{fileName}\"" : $"{psExe} -NoProfile -ExecutionPolicy Bypass -File \"{fileName}\"";
                    procName = fileStem;
                }
                break;
        }

        if (!string.IsNullOrEmpty(extraArgs) && !string.IsNullOrEmpty(startCmd))
            startCmd = $"{startCmd} {extraArgs}";

        // Inspect script text (up to 16 KB) for port, launched runtime/exe, LLM signals, @pccontrol header
        int detectedPort = 0;
        bool looksLikeLlm = false;
        string metaHeader = string.Empty;

        HashSet<string> ignoredExes = new(StringComparer.OrdinalIgnoreCase)
        {
            "pwsh", "powershell", "cmd", "conhost", "where", "taskkill", "chcp", "setx",
            "git", "pip", "pip3", "npm", "npx", "yarn", "pnpm", "winget", "curl", "wget",
            "robocopy", "xcopy", "timeout", "findstr", "sc", "net", "netsh", "reg", "icacls",
            "explorer", "notepad", "code", "wt", "start"
        };

        if (!string.IsNullOrEmpty(fileFull) && ext is ".ps1" or ".bat" or ".cmd" or ".py" or ".js" or ".mjs" or ".sh")
        {
            try
            {
                string rawContent = ReadPrefixText(fileFull, 24576);
                if (rawContent.Contains("@pccontrol:", StringComparison.OrdinalIgnoreCase))
                {
                    string hdr = string.Join('\n', rawContent.Replace("\r\n", "\n").Split('\n').Take(200));
                    metaHeader = hdr.Length > 16384 ? hdr[..16384] : hdr;
                }

                string[] activeLines = rawContent.Replace("\r\n", "\n").Split('\n')
                    .Where(l =>
                    {
                        string t = l.Trim();
                        return t.Length > 0 && !t.StartsWith('#') && !t.StartsWith("::", StringComparison.Ordinal) &&
                               !Regex.IsMatch(t, @"^REM\b", RegexOptions.IgnoreCase);
                    })
                    .ToArray();
                string joined = string.Join('\n', activeLines);
                if (joined.Length > 16384) joined = joined[..16384];

                if (Regex.IsMatch(joined, @"(--ctx-size|--n-gpu-layers|/props|/v1/models|llama-server|serverz|xedeek|ollama|vllm|\.gguf\b)", RegexOptions.IgnoreCase))
                    looksLikeLlm = true;

                Match mp = Regex.Match(joined, @"(?:--port|--listen-port|-p)\s*[=\s]\s*(\d{2,5})\b");
                if (!mp.Success)
                    mp = Regex.Match(joined, @"(?:PORT|LISTEN_PORT|SERVER_PORT)[""']?\s*[:=\-]\s*[""']?(?:\$\{[A-Z0-9_]+:-)?(\d{2,5})\b");
                if (!mp.Success)
                    mp = Regex.Match(joined, @"(?:127\.0\.0\.1|localhost|0\.0\.0\.0):(\d{2,5})\b");
                if (mp.Success && int.TryParse(mp.Groups[1].Value, out int pVal) && pVal is >= 1 and <= 65535)
                    detectedPort = pVal;

                if (string.IsNullOrEmpty(procName))
                {
                    Match rtMatch = Regex.Match(joined, @"(?:^|[\s&""'])((?:python3?|pythonw|node|bun|deno|uvicorn|gunicorn|java|javaw|dotnet)(?:\.exe)?)[""']?\s+([^\r\n]+)", RegexOptions.IgnoreCase | RegexOptions.Multiline);
                    if (rtMatch.Success)
                    {
                        string rt = Path.GetFileNameWithoutExtension(rtMatch.Groups[1].Value).ToLowerInvariant();
                        string rtArgs = rtMatch.Groups[2].Value;
                        procName = rt.StartsWith("python", StringComparison.Ordinal) ? (isLinux ? "python3" : "python") : rt;
                        Match argFile = Regex.Match(rtArgs, @"([^\s""'\\/]+\.(?:py|js|mjs|cjs|ts|jar|dll))", RegexOptions.IgnoreCase);
                        if (argFile.Success) cmdMatch = argFile.Groups[1].Value;
                        else
                        {
                            Match mod = Regex.Match(rtArgs, @"-m\s+([A-Za-z0-9_.\-]+)");
                            if (mod.Success) cmdMatch = mod.Groups[1].Value;
                        }
                    }
                    else if (Regex.IsMatch(joined, @"\bnpm\s+(?:run\s+)?(start|dev|serve)\b", RegexOptions.IgnoreCase))
                    {
                        procName = "node";
                        cmdMatch = folderName;
                    }

                    if (string.IsNullOrEmpty(procName) && !isLinux)
                    {
                        foreach (Match m in Regex.Matches(joined, @"([A-Za-z0-9_.\-]+\.exe)\b", RegexOptions.IgnoreCase))
                        {
                            string stem = Path.GetFileNameWithoutExtension(m.Groups[1].Value);
                            if (!ignoredExes.Contains(stem))
                            {
                                procName = stem;
                                break;
                            }
                        }
                    }
                }
            }
            catch { }
        }

        if (string.IsNullOrEmpty(procName))
        {
            procName = ext switch
            {
                ".sh" => "bash",
                ".ps1" => psExe,
                ".bat" or ".cmd" => "cmd",
                _ => fileStem
            };
        }

        // Cross-reference live running processes & listening ports
        int livePort = 0;
        try
        {
            var procs = EnumerateProcesses();
            var matchedPids = MatchScriptPids(new ScriptSpecDto
            {
                ProcessName = procName,
                ProcessCommandMatch = cmdMatch
            }, string.Empty, procs);

            if (matchedPids.Count > 0)
            {
                var listeners = await EnumerateListeningPortsAsync(ct);
                var pidSet = new HashSet<int>(matchedPids);
                livePort = listeners
                    .Where(l => pidSet.Contains(l.Pid) && l.Port < 49152)
                    .OrderBy(l => l.Port)
                    .Select(l => l.Port)
                    .FirstOrDefault();
            }
        }
        catch { }

        int finalPort = livePort > 0 ? livePort : detectedPort;
        string healthUrl = string.Empty;
        string propsUrl = string.Empty;

        if (finalPort > 0)
        {
            string scheme = "http";
            bool probeHealth = false;
            bool probeProps = false;

            if (livePort > 0)
            {
                var (hOk, hCode, _) = await ProbeUrlAsync($"http://127.0.0.1:{finalPort}/health", 1000, ct);
                if (hOk && hCode > 0 && hCode < 500)
                {
                    probeHealth = true;
                }
                else
                {
                    var (sOk, sCode, _) = await ProbeUrlAsync($"https://127.0.0.1:{finalPort}/", 1000, ct);
                    if (sOk && sCode > 0 && sCode < 500)
                        scheme = "https";
                }

                var (pOk, pCode, pBody) = await ProbeUrlAsync($"{scheme}://127.0.0.1:{finalPort}/props", 1000, ct);
                if (pOk && pCode == 200 && ParseLlmPropsJson(pBody, out string m, out string e, out int c) &&
                    (!string.IsNullOrEmpty(m) || !string.IsNullOrEmpty(e) || c > 0))
                {
                    probeProps = true;
                }
            }

            if (probeProps || looksLikeLlm)
            {
                healthUrl = $"{scheme}://127.0.0.1:{finalPort}/health";
                propsUrl = $"{scheme}://127.0.0.1:{finalPort}/props";
            }
            else if (probeHealth)
            {
                healthUrl = $"{scheme}://127.0.0.1:{finalPort}/health";
            }
            else
            {
                healthUrl = $"{scheme}://127.0.0.1:{finalPort}";
            }
        }

        bool genericFile = Regex.IsMatch(fileStem, @"^(start|run|launch|main|server|index|app|boot|webui)([-_].*)?$", RegexOptions.IgnoreCase);
        bool genericFolder = Regex.IsMatch(folderName, @"^(Desktop|Documents|Downloads|shortcuts|scripts|bin|Users|home)$", RegexOptions.IgnoreCase);
        string displayName = (genericFile && !string.IsNullOrEmpty(folderName) && !genericFolder)
            ? CleanFriendlyName(folderName)
            : (!string.IsNullOrEmpty(fileStem) ? CleanFriendlyName(fileStem) : CleanFriendlyName(folderName));

        var summaryParts = new List<string>();
        if (!string.IsNullOrEmpty(procName))
            summaryParts.Add($"Process: {procName}" + (!string.IsNullOrEmpty(cmdMatch) ? $" ({cmdMatch})" : string.Empty));
        if (finalPort > 0)
            summaryParts.Add($"Port :{finalPort}" + (livePort > 0 ? " (live)" : string.Empty));
        if (!string.IsNullOrEmpty(scriptGlob))
            summaryParts.Add($"{matchCount} scripts ({scriptGlob})");

        return new ScriptAutoDetectDto
        {
            DisplayName = displayName,
            WorkingDirectory = ToPortableDisplayPath(workDirFull, home),
            StartCommand = startCmd,
            ProcessName = procName,
            ProcessCommandMatch = cmdMatch,
            ScriptGlob = scriptGlob,
            SelectedScript = selectedScript,
            MatchingScriptCount = matchCount,
            LocalHealthUrl = healthUrl,
            LocalPropsUrl = propsUrl,
            DetectedPort = finalPort,
            Summary = string.Join(" · ", summaryParts),
            ScriptMetadataHeader = metaHeader
        };
    }

    // =========================================================================
    // 5. Running Apps Discovery
    // =========================================================================

    public async Task<List<RunningAppDto>> DiscoverRunningAppsAsync(CancellationToken ct = default)
    {
        var procs = EnumerateProcesses();
        var listeners = await EnumerateListeningPortsAsync(ct);
        string home = _config.ResolveDesktopUserHome();
        bool isLinux = OperatingSystem.IsLinux();

        var infraPorts = isLinux ? LinuxInfraPorts : WindowsInfraPorts;
        var portByPid = new Dictionary<int, int>();
        foreach (var l in listeners.OrderBy(x => x.Port))
        {
            if (l.Pid <= 4 || l.Port >= 49152 || infraPorts.Contains(l.Port)) continue;
            if (!portByPid.ContainsKey(l.Pid))
                portByPid[l.Pid] = l.Port;
        }

        HashSet<int> sysSvcPids = isLinux ? [] : WinScmHelper.GetAllServicePids();
        string winRoot = isLinux ? string.Empty : Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\');
        int desktopUid = isLinux ? PowerAndKeepAwakeService.ResolveLinuxDesktopUserIdentity(_config).Uid : -1;

        HashSet<string> ignoreProcs = new(StringComparer.OrdinalIgnoreCase)
        {
            "explorer", "dwm", "csrss", "svchost", "lsass", "services", "wininit", "sshd", "ssh",
            "conhost", "cmd", "powershell", "pwsh", "wt", "OpenConsole", "chrome", "msedge", "firefox",
            "brave", "opera", "Code", "devenv", "Discord", "Spotify", "Steam", "steamwebhelper", "obs64",
            "PowerToys", "SearchHost", "StartMenuExperienceHost", "ShellExperienceHost", "TextInputHost",
            "LockApp", "ApplicationFrameHost", "WUDFHost", "RuntimeBroker", "System", "Registry", "Idle",
            "htop", "btop", "Taskmgr", "notepad", "msedgewebview2", "PcControlAgent",
            "systemd", "bash", "sh", "zsh", "fish", "dbus-daemon", "pipewire", "pipewire-pulse",
            "wireplumber", "gnome-shell", "gjs", "gsd-media-keys", "xdg-desktop-por", "xdg-document-po",
            "xdg-permission-", "snapd", "cupsd", "cups-browsed", "avahi-daemon", "chronyd",
            "NetworkManager", "ModemManager", "polkitd", "udisksd", "upowerd", "colord", "rsyslogd", "cron"
        };

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<RunningAppDto>();

        foreach (var p in procs)
        {
            ct.ThrowIfCancellationRequested();
            if (p.Pid <= 4 || sysSvcPids.Contains(p.Pid)) continue;
            if (isLinux && desktopUid >= 0 && p.Uid != desktopUid) continue;

            string stem = Path.GetFileNameWithoutExtension(p.Name);
            if (string.IsNullOrWhiteSpace(stem) || ignoreProcs.Contains(stem)) continue;
            if (!isLinux)
            {
                if (string.IsNullOrEmpty(p.ExecutablePath)) continue;
                if (!string.IsNullOrEmpty(winRoot) && p.ExecutablePath.StartsWith(winRoot, StringComparison.OrdinalIgnoreCase)) continue;
                if (p.ExecutablePath.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase) ||
                    p.ExecutablePath.Contains(@"\ProgramData\Microsoft\", StringComparison.OrdinalIgnoreCase)) continue;
                if (stem.StartsWith("PowerToys.", StringComparison.OrdinalIgnoreCase) ||
                    stem.StartsWith("IntelGraphics", StringComparison.OrdinalIgnoreCase)) continue;
            }

            portByPid.TryGetValue(p.Pid, out int port);
            bool isRuntime = GenericRuntimes.Contains(stem);
            if (port == 0 && !isRuntime) continue;

            string workDir = !string.IsNullOrEmpty(p.WorkingDirectory)
                ? p.WorkingDirectory
                : (!string.IsNullOrEmpty(p.ExecutablePath) ? (Path.GetDirectoryName(p.ExecutablePath) ?? home) : home);
            string cmdMatch = string.Empty;
            string displayName = stem;
            string startCmd = !string.IsNullOrWhiteSpace(p.CommandLine) ? p.CommandLine.Trim() : $"\"{p.ExecutablePath}\"";

            if (isRuntime && !string.IsNullOrWhiteSpace(p.CommandLine))
            {
                Match m = Regex.Match(p.CommandLine, @"""([^""]+\.(?:py|js|mjs|cjs|ts|jar|rb|php))""|([^\s""]+\.(?:py|js|mjs|cjs|ts|jar|rb|php))", RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    string scriptFile = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                    string fName = Path.GetFileName(scriptFile);
                    cmdMatch = fName;
                    string? sDir = Path.GetDirectoryName(scriptFile);
                    if (!string.IsNullOrEmpty(sDir) && Directory.Exists(sDir))
                    {
                        workDir = sDir;
                        string leaf = Path.GetFileName(sDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                        displayName = !string.IsNullOrEmpty(leaf) && !Regex.IsMatch(leaf, @"^(src|app|bin|dist|scripts|server)$", RegexOptions.IgnoreCase)
                            ? leaf
                            : Path.GetFileNameWithoutExtension(fName);
                    }
                    else
                    {
                        displayName = Path.GetFileNameWithoutExtension(fName);
                    }
                }
                else
                {
                    Match mod = Regex.Match(p.CommandLine, @"-m\s+([A-Za-z0-9_.\-]+)");
                    if (mod.Success)
                    {
                        cmdMatch = mod.Groups[1].Value;
                        displayName = cmdMatch;
                    }
                    else if (port == 0)
                    {
                        continue;
                    }
                }
            }
            else if (!isLinux)
            {
                string parentLeaf = Path.GetFileName(workDir.TrimEnd('\\'));
                if (!string.IsNullOrEmpty(parentLeaf) &&
                    !Regex.IsMatch(parentLeaf, @"^(bin|x64|Release|Debug|Program Files|Program Files \(x86\))$", RegexOptions.IgnoreCase) &&
                    !parentLeaf.Equals(stem, StringComparison.OrdinalIgnoreCase))
                {
                    displayName = parentLeaf;
                }
            }

            string dedupeKey = $"{stem.ToLowerInvariant()}|{cmdMatch.ToLowerInvariant()}|{workDir.ToLowerInvariant()}";
            if (!seen.Add(dedupeKey)) continue;

            string healthUrl = string.Empty;
            string propsUrl = string.Empty;
            if (port > 0)
            {
                healthUrl = $"http://127.0.0.1:{port}";
                var (pOk, pCode, pBody) = await ProbeUrlAsync($"http://127.0.0.1:{port}/props", 800, ct);
                if (pOk && pCode == 200 && ParseLlmPropsJson(pBody, out string model, out string engine, out int ctx) &&
                    (!string.IsNullOrEmpty(model) || !string.IsNullOrEmpty(engine) || ctx > 0))
                {
                    healthUrl = $"http://127.0.0.1:{port}/health";
                    propsUrl = $"http://127.0.0.1:{port}/props";
                    if (!string.IsNullOrEmpty(engine)) displayName = engine;
                }
            }

            string detail = port > 0 ? $":{port} · {p.Name} · PID {p.Pid}" : $"{p.Name} · PID {p.Pid}";
            results.Add(new RunningAppDto
            {
                Pid = p.Pid,
                DisplayName = displayName,
                ProcessName = stem,
                ProcessCommandMatch = cmdMatch,
                WorkingDirectory = ToPortableDisplayPath(workDir, home),
                StartCommand = startCmd,
                ExecutablePath = p.ExecutablePath,
                Port = port,
                LocalHealthUrl = healthUrl,
                LocalPropsUrl = propsUrl,
                Detail = detail
            });
        }

        return results
            .OrderBy(r => r.Port == 0 ? 1 : 0)
            .ThenBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // =========================================================================
    // 6. Listening Port Auto-Scanner (Non-Hardcoded OS Metadata + Loopback HTTP/LLM Probe)
    // =========================================================================

    public async Task<List<DiscoveredPortDto>> ScanListeningPortsAsync(
        bool includeHighPorts,
        CancellationToken ct = default)
    {
        bool isLinux = OperatingSystem.IsLinux();
        var listeners = await EnumerateListeningPortsAsync(ct);
        var procsByPid = EnumerateProcesses().ToDictionary(p => p.Pid);
        var infraPorts = isLinux ? LinuxInfraPorts : WindowsInfraPorts;
        HashSet<int> sysSvcPids = isLinux ? [] : WinScmHelper.GetSystemAccountServicePids();
        string winRoot = isLinux ? string.Empty : Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\');
        int myPid = Environment.ProcessId;

        var grouped = new Dictionary<int, (int Port, string Bind, bool LoopbackOnly, int Pid, ProcessInfoRecord? Proc, bool IsSysService)>();

        foreach (var l in listeners.OrderBy(x => x.Port))
        {
            if (l.Port <= 0 || l.Port > 65535) continue;
            if (infraPorts.Contains(l.Port) || l.Port == _config.AgentPort) continue;
            if (!includeHighPorts && l.Port >= 49152) continue;
            if (!isLinux && l.Pid <= 4) continue;
            if (l.Pid == myPid) continue;

            procsByPid.TryGetValue(l.Pid, out var proc);

            if (!isLinux)
            {
                if (proc is null) continue;
                if (!string.IsNullOrEmpty(proc.ExecutablePath))
                {
                    if (!string.IsNullOrEmpty(winRoot) && proc.ExecutablePath.StartsWith(winRoot, StringComparison.OrdinalIgnoreCase)) continue;
                    if (proc.ExecutablePath.Contains(@"\ProgramData\Microsoft\Windows Defender\", StringComparison.OrdinalIgnoreCase)) continue;
                }
                else if (Regex.IsMatch(proc.Name, @"^(svchost|lsass|services|wininit|spoolsv|System|Registry|Memory Compression|sshd|mDNSResponder)(\.exe)?$", RegexOptions.IgnoreCase))
                {
                    continue;
                }
            }

            if (!grouped.TryGetValue(l.Port, out var existing))
            {
                grouped[l.Port] = (l.Port, l.BindAddress, l.LoopbackOnly, l.Pid, proc, sysSvcPids.Contains(l.Pid));
            }
            else if (!l.LoopbackOnly)
            {
                string bind = (l.BindAddress is "0.0.0.0" or "::" or "*") ? l.BindAddress : existing.Bind;
                grouped[l.Port] = (existing.Port, bind, false, existing.Pid, existing.Proc, existing.IsSysService);
            }
        }

        // Probe candidate ports in parallel (bounded concurrency)
        using var sem = new SemaphoreSlim(8);
        var tasks = grouped.Values.OrderBy(v => v.Port).Select(async entry =>
        {
            await sem.WaitAsync(ct);
            try
            {
                var probe = await ProbeLocalPortAsync(entry.Port, ct);
                if (!isLinux && entry.IsSysService && probe.Protocol == "TCP")
                    return null;

                string procName = entry.Proc?.Name ?? "unknown";
                string exe = entry.Proc?.ExecutablePath ?? string.Empty;
                string cmd = entry.Proc?.CommandLine ?? string.Empty;

                string friendly = InferFriendlyPortName(procName, exe, cmd, entry.Pid);
                if (!string.IsNullOrWhiteSpace(probe.Engine))
                    friendly = probe.Engine;
                else if (!string.IsNullOrWhiteSpace(probe.Title) &&
                         !Regex.IsMatch(probe.Title, @"^(Home|Index|Login|Error|404|Document)$", RegexOptions.IgnoreCase))
                    friendly = probe.Title;

                string detail = !string.IsNullOrWhiteSpace(probe.Model)
                    ? $"Model: {probe.Model}"
                    : !string.IsNullOrWhiteSpace(probe.Title)
                        ? probe.Title
                        : !string.IsNullOrWhiteSpace(probe.AuthRealm)
                            ? $"Web UI · Login ({probe.AuthRealm})"
                            : probe.StatusCode is 401 or 403
                                ? "Web UI · Login required"
                                : probe.IsXml
                                    ? $"XML/API · {procName}"
                                    : (entry.Pid > 0 ? $"{procName} · PID {entry.Pid}" : "TCP listener");

                return new DiscoveredPortDto
                {
                    Port = entry.Port,
                    BindAddress = entry.Bind,
                    LoopbackOnly = entry.LoopbackOnly,
                    Pid = entry.Pid,
                    ProcessName = procName,
                    SuggestedName = friendly,
                    Protocol = probe.Protocol,
                    UseHttps = probe.UseHttps,
                    Detail = detail,
                    LoadedModel = probe.Model,
                    ExecutablePath = exe
                };
            }
            finally
            {
                sem.Release();
            }
        });

        var probed = await Task.WhenAll(tasks);
        return probed
            .Where(p => p is not null)
            .Cast<DiscoveredPortDto>()
            .OrderBy(p => p.Protocol switch { "LLM API" => 0, "HTTPS" => 1, "HTTP" => 2, _ => 3 })
            .ThenBy(p => p.Port)
            .ToList();
    }

    // =========================================================================
    // 7. Live Console Source Resolution & WebSocket Streaming (/ws/console)
    // =========================================================================

    public Task<ConsoleSourceDto> ResolveConsoleAsync(
        ConsoleResolveRequestDto request,
        CancellationToken ct = default)
    {
        return Task.Run(() => ResolveConsoleCore(request ?? new ConsoleResolveRequestDto()), ct);
    }

    private ConsoleSourceDto ResolveConsoleCore(ConsoleResolveRequestDto req)
    {
        string safeId = !string.IsNullOrWhiteSpace(req.ScriptId)
            ? SanitizeSafeFileToken(req.ScriptId)
            : string.Empty;
        string svcName = (req.WindowsServiceName ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(svcName) && !IsSafeServiceName(svcName))
        {
            return new ConsoleSourceDto
            {
                SourceKind = "Unavailable",
                Detail = $"Invalid service name: '{svcName}'."
            };
        }

        int explicitPid = req.TargetPid ?? 0;

        if (OperatingSystem.IsLinux())
            return ResolveLinuxConsoleCore(req, safeId, svcName, explicitPid);

        if (OperatingSystem.IsWindows())
            return ResolveWindowsConsoleCore(req, safeId, svcName, explicitPid);

        return new ConsoleSourceDto { SourceKind = "Unavailable", Detail = "Unsupported OS." };
    }

    private ConsoleSourceDto ResolveLinuxConsoleCore(ConsoleResolveRequestDto req, string safeId, string unitName, int explicitPid)
    {
        if (!string.IsNullOrEmpty(unitName))
        {
            bool isUser = unitName.StartsWith("user:", StringComparison.OrdinalIgnoreCase);
            string realUnit = isUser ? unitName[5..] : unitName;
            var (_, valOut, _) = RunLinuxSystemctlAsync(isUser, ["show", realUnit, "-p", "ActiveState,MainPID", "--value"], 4, CancellationToken.None).GetAwaiter().GetResult();
            string[] lines = valOut.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            bool running = lines.Length > 0 && lines[0].Trim().Equals("active", StringComparison.OrdinalIgnoreCase);
            int pid = lines.Length > 1 && int.TryParse(lines[1].Trim(), out int mp) ? mp : 0;

            return new ConsoleSourceDto
            {
                SourceKind = "ServiceEventLog",
                IsRunning = running,
                TargetPid = pid,
                ServiceName = unitName,
                Detail = $"Live systemd {(isUser ? "user " : "")}journalctl stream for {realUnit}"
            };
        }

        string capLog = !string.IsNullOrEmpty(safeId) ? Path.Combine(_logsDir, $"{safeId}.log") : string.Empty;
        bool hasCapLog = !string.IsNullOrEmpty(capLog) && File.Exists(capLog);
        bool hasRing = !string.IsNullOrEmpty(safeId) && _sessions.TryGetValue(safeId, out var ringSess) && (ringSess.IsAlive || ringSess.HasBufferedOutput);

        var procs = EnumerateProcesses();
        List<ProcessInfoRecord> matched = [];
        if (explicitPid > 0)
        {
            matched = procs.Where(p => p.Pid == explicitPid).ToList();
        }
        if (matched.Count == 0)
        {
            var matchedPids = new HashSet<int>(MatchScriptPids(new ScriptSpecDto
            {
                Id = req.ScriptId,
                ProcessName = req.ProcessName,
                ProcessCommandMatch = req.ProcessCommandMatch
            }, safeId, procs));
            matched = procs.Where(p => matchedPids.Contains(p.Pid)).ToList();
        }

        bool isRunning = matched.Count > 0 || (!string.IsNullOrEmpty(safeId) && _sessions.TryGetValue(safeId, out var s) && s.IsAlive);
        int primaryPid = matched.Count > 0 ? matched[0].Pid : (_sessions.TryGetValue(safeId, out var s2) ? s2.RootPid : 0);
        DateTime procStartUtc = matched.Count > 0 ? matched[0].StartTimeUtc : DateTime.MinValue;

        // Inspect /proc/<pid>/fd/1 & fd/2 for redirected regular disk file
        string redirLog = string.Empty;
        foreach (var m in matched)
        {
            foreach (string fdn in new[] { "1", "2" })
            {
                try
                {
                    var fi = new FileInfo($"/proc/{m.Pid}/fd/{fdn}");
                    string? tgt = fi.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
                    if (!string.IsNullOrEmpty(tgt) &&
                        tgt.StartsWith('/') &&
                        !tgt.StartsWith("/dev/", StringComparison.Ordinal) &&
                        !tgt.StartsWith("/proc/", StringComparison.Ordinal) &&
                        !tgt.StartsWith("/sys/", StringComparison.Ordinal) &&
                        File.Exists(tgt))
                    {
                        redirLog = tgt;
                        break;
                    }
                }
                catch { }
            }
            if (!string.IsNullOrEmpty(redirLog)) break;
        }

        string bestAppLog = FindBestAppLogFile(ResolveUserPath(req.WorkingDirectory), string.Empty, isRunning, procStartUtc);

        bool capFresh = hasRing || (hasCapLog && (
            string.Equals(redirLog, capLog, StringComparison.Ordinal) ||
            (isRunning && File.GetLastWriteTimeUtc(capLog) >= procStartUtc.AddSeconds(-5))));

        if (isRunning)
        {
            if (capFresh)
                return new ConsoleSourceDto { SourceKind = "CapturedLog", IsRunning = true, TargetPid = primaryPid, LogFilePath = capLog, FallbackLogPath = bestAppLog, Detail = $"Live PC Control stdout/stderr stream (PID {primaryPid})" };
            if (!string.IsNullOrEmpty(redirLog))
                return new ConsoleSourceDto { SourceKind = "RedirectedLog", IsRunning = true, TargetPid = primaryPid, LogFilePath = redirLog, FallbackLogPath = bestAppLog, Detail = $"Auto-detected process stdout/stderr file (PID {primaryPid})" };
            if (!string.IsNullOrEmpty(bestAppLog))
                return new ConsoleSourceDto { SourceKind = "AppLogFile", IsRunning = true, TargetPid = primaryPid, LogFilePath = bestAppLog, FallbackLogPath = bestAppLog, Detail = $"Live tailing app log: {Path.GetFileName(bestAppLog)}" };
            return new ConsoleSourceDto { SourceKind = "Unavailable", IsRunning = true, TargetPid = primaryPid, Detail = $"PID {primaryPid} is running without a captured log file." };
        }

        if (hasCapLog || hasRing)
            return new ConsoleSourceDto { SourceKind = "CapturedLog", IsRunning = false, LogFilePath = capLog, FallbackLogPath = bestAppLog, Detail = "Last captured PC Control launcher log (app is stopped — watching for next Start)" };
        if (!string.IsNullOrEmpty(bestAppLog))
            return new ConsoleSourceDto { SourceKind = "AppLogFile", IsRunning = false, LogFilePath = bestAppLog, FallbackLogPath = bestAppLog, Detail = $"Latest app log (stopped): {Path.GetFileName(bestAppLog)}" };

        return new ConsoleSourceDto { SourceKind = "Unavailable", IsRunning = false, Detail = "App is currently stopped and no log output has been captured yet." };
    }

    private ConsoleSourceDto ResolveWindowsConsoleCore(ConsoleResolveRequestDto req, string safeId, string winSvcName, int explicitPid)
    {
        int curSession;
        using (var cur = Process.GetCurrentProcess()) curSession = cur.SessionId;
        bool interactive = Session1Helper.IsInteractiveConsoleSessionActive();

        string capLog = !string.IsNullOrEmpty(safeId) ? Path.Combine(_logsDir, $"{safeId}.log") : string.Empty;
        bool hasCapLog = !string.IsNullOrEmpty(capLog) && File.Exists(capLog);
        bool hasRing = !string.IsNullOrEmpty(safeId) && _sessions.TryGetValue(safeId, out var ringSess) && (ringSess.IsAlive || ringSess.HasBufferedOutput);

        var procs = EnumerateProcesses();
        var procById = procs.ToDictionary(p => p.Pid);
        var matched = new List<ProcessInfoRecord>();
        string serviceActualName = winSvcName;
        string serviceExeDir = string.Empty;

        if (!string.IsNullOrEmpty(winSvcName))
        {
            var svcInfo = WinScmHelper.GetServiceProcessInfo(winSvcName);
            serviceActualName = string.IsNullOrEmpty(svcInfo.ActualName) ? winSvcName : svcInfo.ActualName;
            serviceExeDir = svcInfo.ExeDir;
            if (svcInfo.Pid > 0 && procById.TryGetValue(svcInfo.Pid, out var svcProc))
            {
                // Include direct children first (e.g. sunshinesvc -> sunshine)
                matched.AddRange(procs.Where(p => p.ParentPid == svcInfo.Pid));
                matched.Add(svcProc);
            }
        }
        else if (explicitPid > 0 && procById.TryGetValue(explicitPid, out var expProc))
        {
            matched.Add(expProc);
        }

        if (matched.Count == 0 && string.IsNullOrEmpty(winSvcName))
        {
            var matchedPids = new HashSet<int>(MatchScriptPids(new ScriptSpecDto
            {
                Id = req.ScriptId,
                ProcessName = req.ProcessName,
                ProcessCommandMatch = req.ProcessCommandMatch
            }, safeId, procs));
            matched.AddRange(procs.Where(p => matchedPids.Contains(p.Pid)));
        }

        bool isRunning = matched.Count > 0 || (!string.IsNullOrEmpty(safeId) && _sessions.TryGetValue(safeId, out var s) && s.IsAlive);
        var primary = matched.FirstOrDefault();
        int primaryPid = primary?.Pid ?? (_sessions.TryGetValue(safeId, out var s2) ? s2.RootPid : 0);
        int primarySession = primary?.SessionId ?? 0;
        DateTime procStartUtc = primary?.StartTimeUtc ?? DateTime.MinValue;

        // Inspect PEB StdOut/StdErr & ConsoleHandle on matched PIDs + parent wrapper
        string pebDiskLog = string.Empty;
        bool hasConsole = false;
        int consolePid = primaryPid;
        int consoleSession = primarySession;

        if (matched.Count > 0)
        {
            var queue = new List<ProcessInfoRecord>(matched);
            foreach (var m in matched)
            {
                if (m.ParentPid > 4 && procById.TryGetValue(m.ParentPid, out var par) &&
                    Regex.IsMatch(par.Name, @"^(cmd|powershell|pwsh)\.exe$", RegexOptions.IgnoreCase))
                {
                    queue.Add(par);
                }
            }

            var seenIds = new HashSet<int>();
            foreach (var item in queue)
            {
                if (!seenIds.Add(item.Pid)) continue;
                var (cFlag, outPath, errPath) = WinProcNative.InspectProcessPebStdIo(item.Pid);
                if (string.IsNullOrEmpty(pebDiskLog) && !string.IsNullOrEmpty(outPath) && File.Exists(outPath))
                    pebDiskLog = outPath;
                if (string.IsNullOrEmpty(pebDiskLog) && !string.IsNullOrEmpty(errPath) && File.Exists(errPath))
                    pebDiskLog = errPath;
                if (!hasConsole && cFlag)
                {
                    hasConsole = true;
                    consolePid = item.Pid;
                    consoleSession = item.SessionId;
                }
            }
        }

        string exeDir = !string.IsNullOrEmpty(primary?.ExecutablePath)
            ? (Path.GetDirectoryName(primary.ExecutablePath) ?? string.Empty)
            : string.Empty;
        if (exeDir.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase))
            exeDir = string.Empty;

        string bestAppLog = FindBestAppLogFile(
            !string.IsNullOrWhiteSpace(req.WorkingDirectory) ? ResolveUserPath(req.WorkingDirectory) : string.Empty,
            FirstNonEmpty(serviceExeDir, exeDir, string.Empty),
            isRunning,
            procStartUtc);

        bool capFresh = hasRing || (hasCapLog && (
            (!string.IsNullOrEmpty(pebDiskLog) && pebDiskLog.Equals(capLog, StringComparison.OrdinalIgnoreCase)) ||
            (isRunning && procStartUtc > DateTime.MinValue && File.GetLastWriteTimeUtc(capLog) >= procStartUtc.AddSeconds(-5))));

        ConsoleSourceDto Make(string kind, string logPath, string detail, int pidOverride = -1, int sessOverride = -1) => new()
        {
            SourceKind = kind,
            IsRunning = isRunning,
            TargetPid = pidOverride >= 0 ? pidOverride : primaryPid,
            TargetSessionId = sessOverride >= 0 ? sessOverride : primarySession,
            CurrentSessionId = curSession,
            InteractiveSessionActive = interactive,
            LogFilePath = logPath,
            FallbackLogPath = bestAppLog,
            ServiceName = serviceActualName,
            Detail = detail
        };

        if (isRunning)
        {
            if (capFresh)
                return Make("CapturedLog", capLog, $"Live PC Control stdout/stderr stream (PID {primaryPid})");
            if (!string.IsNullOrEmpty(pebDiskLog))
                return Make("RedirectedLog", pebDiskLog, $"Auto-detected process stdout/stderr file (PID {primaryPid})");
            if (hasConsole && (consoleSession == curSession || (consoleSession > 0 && interactive)))
                return Make("LiveConsole", string.Empty, $"Attached to live remote console buffer (PID {consolePid} · Session {consoleSession})", consolePid, consoleSession);
            if (!string.IsNullOrEmpty(bestAppLog))
                return Make("AppLogFile", bestAppLog, $"Live tailing app log: {Path.GetFileName(bestAppLog)}");
            if (!string.IsNullOrEmpty(winSvcName))
                return Make("ServiceEventLog", string.Empty, $"Windows Event Log stream for {serviceActualName}");
            return Make("Unavailable", string.Empty, $"PID {primaryPid} is running externally without an interactive console window or log file.");
        }

        if (hasCapLog || hasRing)
            return Make("CapturedLog", capLog, "Last captured PC Control launcher log (app is stopped — watching for next Start)");
        if (!string.IsNullOrEmpty(bestAppLog))
            return Make("AppLogFile", bestAppLog, $"Latest app log (stopped): {Path.GetFileName(bestAppLog)}");
        if (!string.IsNullOrEmpty(winSvcName))
            return Make("ServiceEventLog", string.Empty, $"Recent Windows Event Log entries for {serviceActualName}");

        return Make("Unavailable", string.Empty, "App is currently stopped and no log output has been captured yet.");
    }

    public async Task StreamConsoleAsync(
        WebSocket webSocket,
        ConsoleResolveRequestDto request,
        CancellationToken ct = default)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        // If query parameters were omitted, allow client to send ConsoleResolveRequestDto as first WS text frame
        bool hasAnyTarget = !string.IsNullOrWhiteSpace(request.ScriptId) ||
                            !string.IsNullOrWhiteSpace(request.WindowsServiceName) ||
                            (request.TargetPid ?? 0) > 0 ||
                            !string.IsNullOrWhiteSpace(request.ProcessName) ||
                            !string.IsNullOrWhiteSpace(request.ProcessCommandMatch) ||
                            !string.IsNullOrWhiteSpace(request.WorkingDirectory);

        if (!hasAnyTarget && webSocket.State == WebSocketState.Open)
        {
            try
            {
                using var initCts = CancellationTokenSource.CreateLinkedTokenSource(linkedCts.Token);
                initCts.CancelAfter(2000);
                byte[] initBuf = new byte[8192];
                var res = await webSocket.ReceiveAsync(initBuf.AsMemory(), initCts.Token);
                if (res.MessageType == WebSocketMessageType.Text && res.Count > 0)
                {
                    var parsed = JsonSerializer.Deserialize<ConsoleResolveRequestDto>(
                        initBuf.AsSpan(0, res.Count), ProtocolJson.Default);
                    if (parsed is not null) request = parsed;
                }
            }
            catch { }
        }

        // Background receive loop to detect client WebSocket close cleanly without disturbing target process
        Task recvTask = Task.Run(async () =>
        {
            byte[] buf = new byte[512];
            try
            {
                while (!linkedCts.Token.IsCancellationRequested && webSocket.State == WebSocketState.Open)
                {
                    var r = await webSocket.ReceiveAsync(buf.AsMemory(), linkedCts.Token);
                    if (r.MessageType == WebSocketMessageType.Close)
                    {
                        linkedCts.Cancel();
                        break;
                    }
                }
            }
            catch
            {
                try { linkedCts.Cancel(); } catch { }
            }
        }, CancellationToken.None);

        try
        {
            var source = await ResolveConsoleAsync(request, linkedCts.Token);
            string safeId = !string.IsNullOrWhiteSpace(request.ScriptId) ? SanitizeSafeFileToken(request.ScriptId) : string.Empty;

            await SendConsoleFrameAsync(webSocket, "StatusMessage", source.Detail, null, linkedCts.Token);

            switch (source.SourceKind)
            {
                case "CapturedLog" when !string.IsNullOrEmpty(safeId) && _sessions.TryGetValue(safeId, out var ringSess):
                    await StreamFromRingBufferAsync(webSocket, ringSess, linkedCts.Token);
                    break;

                case "CapturedLog":
                case "RedirectedLog":
                case "AppLogFile":
                    if (string.IsNullOrWhiteSpace(source.LogFilePath))
                    {
                        await SendConsoleFrameAsync(webSocket, "StreamEnded", source.Detail, null, linkedCts.Token);
                    }
                    else
                    {
                        await StreamLogFileTailAsync(webSocket, source.LogFilePath, source.IsRunning, linkedCts.Token);
                    }
                    break;

                case "LiveConsole":
                    await StreamWindowsLiveConsoleAsync(webSocket, source, linkedCts.Token);
                    break;

                case "ServiceEventLog":
                    if (OperatingSystem.IsLinux())
                        await StreamLinuxJournalAsync(webSocket, source.ServiceName, linkedCts.Token);
                    else
                        await StreamWindowsEventLogAsync(webSocket, source.ServiceName, linkedCts.Token);
                    break;

                default:
                    await SendConsoleFrameAsync(webSocket, "StreamEnded", source.Detail, null, linkedCts.Token);
                    break;
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (Exception ex)
        {
            if (!linkedCts.Token.IsCancellationRequested && webSocket.State == WebSocketState.Open)
            {
                try
                {
                    await SendConsoleFrameAsync(webSocket, "Warning", $"Console stream error: {ex.Message}", null, CancellationToken.None);
                    await SendConsoleFrameAsync(webSocket, "StreamEnded", ex.Message, null, CancellationToken.None);
                }
                catch { }
            }
        }
        finally
        {
            try { linkedCts.Cancel(); } catch { }
            try { await recvTask.WaitAsync(TimeSpan.FromMilliseconds(400)); } catch { }
            if (webSocket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try
                {
                    using var closeCts = new CancellationTokenSource(500);
                    await webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Console stream ended", closeCts.Token);
                }
                catch { }
            }
        }
    }

    private static async Task StreamFromRingBufferAsync(WebSocket ws, ScriptRuntimeSession session, CancellationToken ct)
    {
        var (snapshot, subscription) = session.Subscribe();
        try
        {
            if (snapshot.Count > 0)
            {
                var sb = new StringBuilder();
                foreach (string chunk in snapshot)
                    sb.Append(chunk);
                if (sb.Length > 0)
                    await SendConsoleFrameAsync(ws, "Chunk", sb.ToString(), null, ct);
            }

            await foreach (var evt in subscription.Reader.ReadAllAsync(ct))
            {
                if (evt.IsClear)
                {
                    await SendConsoleFrameAsync(ws, "Clear", string.Empty, null, ct);
                    await SendConsoleFrameAsync(ws, "StatusMessage", "Script restarted — streaming fresh run", null, ct);
                }
                else if (!string.IsNullOrEmpty(evt.Chunk))
                {
                    await SendConsoleFrameAsync(ws, "Chunk", evt.Chunk, null, ct);
                }
            }
        }
        finally
        {
            session.Unsubscribe(subscription);
        }
    }

    private static async Task StreamLogFileTailAsync(WebSocket ws, string logFilePath, bool isRunning, CancellationToken ct)
    {
        const long maxInitialBytes = 131_072;
        long offset = 0;
        bool initialized = false;
        int pollMs = isRunning ? 150 : 400;
        byte[] buf = new byte[16384];

        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            if (File.Exists(logFilePath))
            {
                try
                {
                    using var fs = new FileStream(logFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    long len = fs.Length;

                    if (!initialized)
                    {
                        initialized = true;
                        if (len > maxInitialBytes)
                        {
                            offset = len - maxInitialBytes;
                            fs.Seek(offset, SeekOrigin.Begin);
                            while (fs.Position < len)
                            {
                                if (fs.ReadByte() == '\n') break;
                            }
                            offset = fs.Position;
                            await SendConsoleFrameAsync(ws, "StatusMessage", "Showing last 128 KB — live streaming new output", null, ct);
                        }
                    }
                    else if (len < offset)
                    {
                        offset = 0;
                        await SendConsoleFrameAsync(ws, "Clear", string.Empty, null, ct);
                        await SendConsoleFrameAsync(ws, "StatusMessage", "Log file restarted — streaming fresh run", null, ct);
                    }

                    while (len > offset && !ct.IsCancellationRequested)
                    {
                        fs.Seek(offset, SeekOrigin.Begin);
                        int toRead = (int)Math.Min(buf.Length, len - offset);
                        int read = await fs.ReadAsync(buf.AsMemory(0, toRead), ct);
                        if (read <= 0) break;
                        offset += read;
                        string chunk = Encoding.UTF8.GetString(buf, 0, read);
                        await SendConsoleFrameAsync(ws, "Chunk", chunk, null, ct);
                    }
                }
                catch (IOException)
                {
                    // Brief lock during file rotation; retry next tick
                }
            }

            await Task.Delay(pollMs, ct);
        }
    }

    private async Task StreamWindowsLiveConsoleAsync(WebSocket ws, ConsoleSourceDto source, CancellationToken ct)
    {
        Session1Helper.EnsureWindowsUserWritableDirectory(_logsDir);
        string streamFile = Path.Combine(_logsDir, $"con_{Guid.NewGuid():N}.stream");
        await File.WriteAllTextAsync(streamFile, string.Empty, new UTF8Encoding(false), ct);

        try
        {
            bool launched = Session1Helper.LaunchConsoleAttachHelper(
                source.TargetPid,
                source.TargetSessionId,
                Environment.ProcessId,
                streamFile);

            if (!launched)
            {
                if (!string.IsNullOrWhiteSpace(source.FallbackLogPath) && File.Exists(source.FallbackLogPath))
                {
                    await SendConsoleFrameAsync(ws, "SourceSwitched", "AppLogFile", "AppLogFile", ct);
                    await SendConsoleFrameAsync(ws, "StatusMessage", $"Console attach unavailable — switched live to {Path.GetFileName(source.FallbackLogPath)}", null, ct);
                    await StreamLogFileTailAsync(ws, source.FallbackLogPath, source.IsRunning, ct);
                    return;
                }

                await SendConsoleFrameAsync(ws, "Warning", "Could not launch Session-1 console attach helper.", null, ct);
                await SendConsoleFrameAsync(ws, "StreamEnded", "Console attach unavailable.", null, ct);
                return;
            }

            long offset = 0;
            bool switchedToFallback = false;

            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                if (File.Exists(streamFile))
                {
                    try
                    {
                        using var fs = new FileStream(streamFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        if (fs.Length > offset)
                        {
                            fs.Seek(offset, SeekOrigin.Begin);
                            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
                            string text = await sr.ReadToEndAsync(ct);
                            offset = fs.Position;

                            foreach (string rawLine in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                            {
                                string line = rawLine.TrimEnd('\r');
                                if (line.Length < 2 || line[1] != ':') continue;
                                char code = line[0];
                                string payload = line.Length > 2 ? line[2..] : string.Empty;

                                if (code == 'C')
                                {
                                    await SendConsoleFrameAsync(ws, "Clear", string.Empty, null, ct);
                                    continue;
                                }

                                string decoded;
                                try { decoded = Encoding.UTF8.GetString(Convert.FromBase64String(payload)); }
                                catch { continue; }

                                if (code == 'E' && !string.IsNullOrWhiteSpace(source.FallbackLogPath) && File.Exists(source.FallbackLogPath))
                                {
                                    switchedToFallback = true;
                                    break;
                                }

                                string kind = code switch
                                {
                                    'L' => "AppendLine",
                                    'R' => "ReplaceLastLine",
                                    'M' => "StatusMessage",
                                    'E' => "Warning",
                                    _ => "AppendLine"
                                };
                                await SendConsoleFrameAsync(ws, kind, decoded, null, ct);
                            }
                        }
                    }
                    catch (IOException) { }
                }

                if (switchedToFallback) break;
                await Task.Delay(150, ct);
            }

            if (switchedToFallback && !string.IsNullOrWhiteSpace(source.FallbackLogPath))
            {
                await SendConsoleFrameAsync(ws, "SourceSwitched", "AppLogFile", "AppLogFile", ct);
                await SendConsoleFrameAsync(ws, "StatusMessage", $"Console attach unavailable — switched live to {Path.GetFileName(source.FallbackLogPath)}", null, ct);
                await StreamLogFileTailAsync(ws, source.FallbackLogPath, source.IsRunning, ct);
            }
        }
        finally
        {
            // Deleting streamFile tells the helper cleanly to call FreeConsole() and exit (never sends Ctrl+C!)
            try { File.Delete(streamFile); } catch { }
        }
    }

    private async Task StreamLinuxJournalAsync(WebSocket ws, string rawUnit, CancellationToken ct)
    {
        if (!IsSafeServiceName(rawUnit))
        {
            await SendConsoleFrameAsync(ws, "Warning", $"Invalid service name: '{rawUnit}'.", null, ct);
            await SendConsoleFrameAsync(ws, "StreamEnded", "Invalid service name.", null, ct);
            return;
        }

        bool isUser = rawUnit.StartsWith("user:", StringComparison.OrdinalIgnoreCase);
        string unit = isUser ? rawUnit[5..] : rawUnit;
        await SendConsoleFrameAsync(ws, "StatusMessage", $"Streaming journalctl for {unit}", null, ct);

        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        var id = PowerAndKeepAwakeService.ResolveLinuxDesktopUserIdentity(_config);
        bool switchUser = isUser && AgentConfig.IsElevated() && !id.User.Equals("root", StringComparison.Ordinal);
        string? runuser = switchUser ? PowerAndKeepAwakeService.FindExecutableOnLinux("runuser", "/usr/sbin/runuser", "/sbin/runuser") : null;

        if (switchUser && !string.IsNullOrWhiteSpace(runuser))
        {
            psi.FileName = runuser;
            psi.ArgumentList.Add("-u");
            psi.ArgumentList.Add(id.User);
            psi.ArgumentList.Add("--");
            psi.ArgumentList.Add("env");
            psi.ArgumentList.Add($"XDG_RUNTIME_DIR={id.XdgRuntimeDir}");
            psi.ArgumentList.Add($"DBUS_SESSION_BUS_ADDRESS={id.DbusAddress}");
            psi.ArgumentList.Add("journalctl");
            psi.ArgumentList.Add("--user");
        }
        else
        {
            psi.FileName = "journalctl";
            if (isUser) psi.ArgumentList.Add("--user");
        }

        psi.ArgumentList.Add("-u");
        psi.ArgumentList.Add(unit);
        psi.ArgumentList.Add("-n");
        psi.ArgumentList.Add("120");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("--no-pager");

        using var proc = Process.Start(psi);
        if (proc is null)
        {
            await SendConsoleFrameAsync(ws, "Warning", "Could not start journalctl.", null, ct);
            return;
        }

        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });

        while (!ct.IsCancellationRequested)
        {
            string? line = await proc.StandardOutput.ReadLineAsync(ct);
            if (line is null) break;
            await SendConsoleFrameAsync(ws, "AppendLine", line, null, ct);
        }
    }

    private static async Task StreamWindowsEventLogAsync(WebSocket ws, string serviceName, CancellationToken ct)
    {
        if (!IsSafeServiceName(serviceName))
        {
            await SendConsoleFrameAsync(ws, "Warning", $"Invalid service name: '{serviceName}'.", null, ct);
            await SendConsoleFrameAsync(ws, "StreamEnded", "Invalid service name.", null, ct);
            return;
        }

        string shortName = Regex.Replace(serviceName ?? string.Empty, @"(Service|Svc)$", string.Empty, RegexOptions.IgnoreCase);
        string svcEsc = (serviceName ?? string.Empty).Replace("'", "''", StringComparison.Ordinal);
        string shortEsc = shortName.Replace("'", "''", StringComparison.Ordinal);

        await SendConsoleFrameAsync(ws, "StatusMessage", $"Streaming Windows Event Log entries matching {serviceName}", null, ct);

        long lastRecordId = 0;
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            string ps = $@"
$ProgressPreference = 'SilentlyContinue'
$events = Get-WinEvent -FilterHashtable @{{ LogName = @('Application','System'); StartTime = (Get-Date).AddDays(-3) }} -MaxEvents 150 -ErrorAction SilentlyContinue |
    Where-Object {{ ($_.RecordId -gt {lastRecordId}) -and ($_.ProviderName -like '*{shortEsc}*' -or $_.Message -like '*{svcEsc}*' -or $_.Message -like '*{shortEsc}*') }} |
    Sort-Object RecordId
foreach ($ev in $events) {{
    $ts = $ev.TimeCreated.ToString('yyyy-MM-dd HH:mm:ss')
    $lvl = if ($ev.LevelDisplayName) {{ $ev.LevelDisplayName }} else {{ 'Info' }}
    $msg = ([string]$ev.Message -replace ""`r?`n"", ' ').Trim()
    if ($msg.Length -gt 400) {{ $msg = $msg.Substring(0, 397) + '...' }}
    Write-Output ""$($ev.RecordId)|[$ts] [$lvl] $($ev.ProviderName): $msg""
}}
";
            var (ok, stdOut, _) = await PowerAndKeepAwakeService.RunCommandAsync(
                "powershell.exe",
                ["-NoProfile", "-NonInteractive", "-Command", ps],
                8,
                ct);

            if (ok && !string.IsNullOrWhiteSpace(stdOut))
            {
                foreach (string line in stdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    int sep = line.IndexOf('|');
                    if (sep <= 0) continue;
                    if (long.TryParse(line[..sep].Trim(), out long rid) && rid > lastRecordId)
                        lastRecordId = rid;
                    await SendConsoleFrameAsync(ws, "AppendLine", line[(sep + 1)..].TrimEnd('\r'), null, ct);
                }
            }

            await Task.Delay(2500, ct);
        }
    }

    private static async Task SendConsoleFrameAsync(
        WebSocket ws,
        string kind,
        string text,
        string? newSourceKind,
        CancellationToken ct)
    {
        if (ws.State != WebSocketState.Open) return;
        var frame = new ConsoleStreamFrameDto
        {
            Kind = kind,
            Text = text,
            NewSourceKind = newSourceKind
        };
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(frame, ProtocolJson.Default);
        await ws.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, endOfMessage: true, ct);
    }

    // =========================================================================
    // Cross-Platform Process & Listening Port Enumeration
    // =========================================================================

    private sealed record ProcessInfoRecord(
        int Pid,
        int ParentPid,
        int SessionId,
        string Name,
        string ExecutablePath,
        string CommandLine,
        string WorkingDirectory,
        DateTime StartTimeUtc,
        int Uid);

    private sealed record TcpListenerRecord(int Port, string BindAddress, bool LoopbackOnly, int Pid);

    private static List<ProcessInfoRecord> EnumerateProcesses()
    {
        if (OperatingSystem.IsLinux())
            return EnumerateLinuxProcesses();

        if (OperatingSystem.IsWindows())
            return WinProcNative.EnumerateWindowsProcesses();

        return [];
    }

    private static List<ProcessInfoRecord> EnumerateLinuxProcesses()
    {
        var list = new List<ProcessInfoRecord>();
        if (!Directory.Exists("/proc")) return list;

        try
        {
            foreach (string pdir in Directory.EnumerateDirectories("/proc"))
            {
                string bn = Path.GetFileName(pdir);
                if (bn.Length == 0 || !char.IsAsciiDigit(bn[0]) || !int.TryParse(bn, out int pid))
                    continue;

                try
                {
                    string comm = File.ReadAllText(Path.Combine(pdir, "comm")).Trim();
                    byte[] rawCmd = File.ReadAllBytes(Path.Combine(pdir, "cmdline"));
                    for (int i = 0; i < rawCmd.Length; i++)
                    {
                        if (rawCmd[i] == 0) rawCmd[i] = (byte)' ';
                    }
                    string cmd = Encoding.UTF8.GetString(rawCmd).Trim();

                    int ppid = 0;
                    try
                    {
                        string stat = File.ReadAllText(Path.Combine(pdir, "stat"));
                        int rp = stat.LastIndexOf(')');
                        if (rp >= 0 && rp + 2 < stat.Length)
                        {
                            string[] fields = stat[(rp + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                            if (fields.Length >= 2)
                                int.TryParse(fields[1], out ppid);
                        }
                    }
                    catch { }

                    int uid = 0;
                    try
                    {
                        foreach (string sline in File.ReadLines(Path.Combine(pdir, "status")))
                        {
                            if (sline.StartsWith("Uid:", StringComparison.Ordinal))
                            {
                                string[] parts = sline[4..].Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                                if (parts.Length > 0) int.TryParse(parts[0], out uid);
                                break;
                            }
                        }
                    }
                    catch { }

                    string exe = string.Empty;
                    try { exe = new FileInfo(Path.Combine(pdir, "exe")).ResolveLinkTarget(true)?.FullName ?? string.Empty; } catch { }

                    string cwd = string.Empty;
                    try { cwd = new DirectoryInfo(Path.Combine(pdir, "cwd")).ResolveLinkTarget(true)?.FullName ?? string.Empty; } catch { }

                    DateTime startUtc = Directory.GetLastWriteTimeUtc(pdir);
                    list.Add(new ProcessInfoRecord(pid, ppid, 0, comm, exe, cmd, cwd, startUtc, uid));
                }
                catch { }
            }
        }
        catch { }

        return list;
    }

    private static async Task<List<TcpListenerRecord>> EnumerateListeningPortsAsync(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
            return WinNetNative.GetWindowsTcpListeners();

        if (OperatingSystem.IsLinux())
        {
            var list = new List<TcpListenerRecord>();
            var (ok, ssOut, _) = await PowerAndKeepAwakeService.RunCommandAsync("ss", ["-tlnp"], 4, ct);
            if (!ok || string.IsNullOrWhiteSpace(ssOut))
                return list;

            string[] lines = ssOut.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i];
                string[] parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 4) continue;
                string la = parts[3];
                int lastColon = la.LastIndexOf(':');
                if (lastColon <= 0) continue;

                string addr = la[..lastColon].Trim('[', ']');
                if (!int.TryParse(la[(lastColon + 1)..], out int port)) continue;

                bool isLoop = addr is "127.0.0.1" or "::1";
                var pidMatches = SsPidRegex().Matches(line);
                if (pidMatches.Count == 0)
                {
                    list.Add(new TcpListenerRecord(port, addr, isLoop, 0));
                }
                else
                {
                    foreach (Match m in pidMatches)
                    {
                        if (int.TryParse(m.Groups[1].Value, out int pid))
                            list.Add(new TcpListenerRecord(port, addr, isLoop, pid));
                    }
                }
            }

            return list;
        }

        return [];
    }

    // =========================================================================
    // Loopback HTTP/HTTPS/LLM Probing Helpers
    // =========================================================================

    private sealed record LocalPortProbeResult(
        string Protocol,
        bool UseHttps,
        string Title,
        string Model,
        string Engine,
        string AuthRealm,
        int StatusCode,
        bool IsXml);

    private static HttpClient CreateLoopbackProbeHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromMilliseconds(700),
            SslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, _, _, _) => true
            }
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(3) };
    }

    private static async Task<(bool Ok, int StatusCode, string Body)> ProbeUrlAsync(string url, int timeoutMs, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme is not ("http" or "https")) ||
            !uri.IsLoopback)
        {
            return (false, 0, string.Empty);
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.TryAddWithoutValidation("User-Agent", "PcControlAgent/2.0");
            using var resp = await LocalProbeHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            string body = await ReadBoundedBodyAsync(resp.Content, 32768, cts.Token);
            return (true, (int)resp.StatusCode, body);
        }
        catch
        {
            return (false, 0, string.Empty);
        }
    }

    private static async Task<(bool Ok, int StatusCode, string ContentType, string WwwAuth, string Body)> ProbeLoopHttpDetailAsync(
        string scheme,
        int port,
        string path,
        int timeoutMs,
        CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{scheme}://127.0.0.1:{port}{path}");
            req.Headers.TryAddWithoutValidation("Accept", "text/html,application/json;q=0.9,*/*;q=0.8");
            req.Headers.TryAddWithoutValidation("User-Agent", "PcControlScanner/2.0");
            using var resp = await LocalProbeHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            string contentType = resp.Content.Headers.ContentType?.ToString() ?? string.Empty;
            string wwwAuth = resp.Headers.WwwAuthenticate.ToString();
            string body = await ReadBoundedBodyAsync(resp.Content, 8192, cts.Token);
            return (true, (int)resp.StatusCode, contentType, wwwAuth, body);
        }
        catch
        {
            return (false, 0, string.Empty, string.Empty, string.Empty);
        }
    }

    private static async Task<string> ReadBoundedBodyAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        try
        {
            await using var stream = await content.ReadAsStreamAsync(ct);
            byte[] buf = new byte[Math.Min(maxBytes, 4096)];
            using var ms = new MemoryStream();
            while (ms.Length < maxBytes)
            {
                int want = (int)Math.Min(buf.Length, maxBytes - ms.Length);
                int n = await stream.ReadAsync(buf.AsMemory(0, want), ct);
                if (n <= 0) break;
                ms.Write(buf, 0, n);
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }
        catch
        {
            return string.Empty;
        }
    }

    private static async Task<LocalPortProbeResult> ProbeLocalPortAsync(int port, CancellationToken ct)
    {
        string proto = "TCP";
        bool useHttps = false;
        string title = string.Empty;
        string model = string.Empty;
        string engine = string.Empty;
        string authRealm = string.Empty;
        int status = 0;
        string contentType = string.Empty;
        string snippet = string.Empty;

        var r = await ProbeLoopHttpDetailAsync("http", port, "/", 600, ct);
        bool plainToHttps = r.Ok && r.StatusCode == 400 &&
                            (r.Body.Contains("HTTPS", StringComparison.OrdinalIgnoreCase) ||
                             r.Body.Contains("SSL", StringComparison.OrdinalIgnoreCase) ||
                             r.Body.Contains("TLS", StringComparison.OrdinalIgnoreCase));

        if (r.Ok && !plainToHttps)
        {
            proto = "HTTP";
            status = r.StatusCode;
            contentType = r.ContentType;
            snippet = r.Body;
        }
        else
        {
            var rs = await ProbeLoopHttpDetailAsync("https", port, "/", 700, ct);
            if (rs.Ok)
            {
                proto = "HTTPS";
                useHttps = true;
                r = rs;
                status = rs.StatusCode;
                contentType = rs.ContentType;
                snippet = rs.Body;
            }
        }

        if (proto is "HTTP" or "HTTPS")
        {
            if (!string.IsNullOrWhiteSpace(r.WwwAuth))
            {
                Match rm = AuthRealmRegex().Match(r.WwwAuth);
                if (rm.Success) authRealm = rm.Groups[1].Value.Trim();
            }

            if (contentType.Contains("html", StringComparison.OrdinalIgnoreCase) ||
                snippet.Contains("<title", StringComparison.OrdinalIgnoreCase))
            {
                Match tm = HtmlTitleRegex().Match(snippet);
                if (tm.Success)
                {
                    title = Regex.Replace(WebUtility.HtmlDecode(tm.Groups[1].Value), @"\s+", " ").Trim();
                    if (title.Length > 48) title = title[..48].Trim();
                }
            }

            if (status is not (401 or 403) && !contentType.Contains("xml", StringComparison.OrdinalIgnoreCase))
            {
                string scheme = useHttps ? "https" : "http";
                var (pOk, pCode, pBody) = await ProbeUrlAsync($"{scheme}://127.0.0.1:{port}/props", 800, ct);
                if (pOk && pCode == 200 && ParseLlmPropsJson(pBody, out string pm, out string pe, out int pc) &&
                    (!string.IsNullOrEmpty(pm) || !string.IsNullOrEmpty(pe) || pc > 0))
                {
                    proto = "LLM API";
                    model = pm;
                    engine = pe;
                }

                if (proto != "LLM API")
                {
                    var (mOk, mCode, mBody) = await ProbeUrlAsync($"{scheme}://127.0.0.1:{port}/v1/models", 800, ct);
                    if (mOk && mCode == 200 && TryParseOpenAiModelsJson(mBody, out string om))
                    {
                        proto = "LLM API";
                        model = om;
                    }
                }
            }
        }

        bool isXml = contentType.Contains("xml", StringComparison.OrdinalIgnoreCase) ||
                     snippet.TrimStart().StartsWith("<?xml", StringComparison.OrdinalIgnoreCase);

        return new LocalPortProbeResult(proto, useHttps, title, model, engine, authRealm, status, isXml);
    }

    private static bool ParseLlmPropsJson(string json, out string model, out string engine, out int ctxLen)
    {
        model = string.Empty;
        engine = string.Empty;
        ctxLen = 0;
        if (string.IsNullOrWhiteSpace(json)) return false;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            var root = doc.RootElement;

            if (root.TryGetProperty("model", out var mp) && mp.ValueKind == JsonValueKind.String)
                model = mp.GetString() ?? string.Empty;
            if (root.TryGetProperty("engine", out var ep) && ep.ValueKind == JsonValueKind.String)
                engine = ep.GetString() ?? string.Empty;
            if (root.TryGetProperty("n_ctx", out var cp) && cp.TryGetInt32(out int n))
                ctxLen = n;

            if (root.TryGetProperty("xedeek", out var xed) && xed.ValueKind == JsonValueKind.Object)
            {
                if (string.IsNullOrEmpty(engine)) engine = "XeDeek";
                if (string.IsNullOrEmpty(model) && xed.TryGetProperty("model", out var xm) && xm.ValueKind == JsonValueKind.String)
                    model = xm.GetString() ?? string.Empty;
                if (ctxLen == 0 && xed.TryGetProperty("max_ctx", out var xc) && xc.TryGetInt32(out int xn))
                    ctxLen = xn;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryParseOpenAiModelsJson(string json, out string model)
    {
        model = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("data", out var data) ||
                data.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            string firstId = string.Empty;
            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string id = item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                    ? (idEl.GetString() ?? string.Empty)
                    : (item.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? (nEl.GetString() ?? string.Empty) : string.Empty);

                if (string.IsNullOrEmpty(firstId) && !string.IsNullOrEmpty(id))
                    firstId = id;

                if (item.TryGetProperty("loaded", out var loadedEl) && loadedEl.ValueKind == JsonValueKind.True && !string.IsNullOrEmpty(id))
                {
                    model = id;
                    return true;
                }
            }

            model = firstId;
            return true;
        }
        catch
        {
            return false;
        }
    }

    // =========================================================================
    // Helper Methods (Path Resolution, Option Handling, Matching)
    // =========================================================================

    private string ResolveUserPath(string? raw)
    {
        string home = _config.ResolveDesktopUserHome();
        if (string.IsNullOrWhiteSpace(raw))
            return home;

        string trimmed = raw.Trim();
        if (trimmed == "~")
            return home;

        if (trimmed.StartsWith("~/", StringComparison.Ordinal) || trimmed.StartsWith(@"~\", StringComparison.Ordinal))
        {
            string rest = trimmed[2..];
            if (OperatingSystem.IsWindows())
                rest = rest.Replace('/', '\\');
            return Path.Combine(home, rest);
        }

        return Environment.ExpandEnvironmentVariables(trimmed);
    }

    private static string ToPortableDisplayPath(string fullPath, string homeDir)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return "~";
        string normHome = homeDir.TrimEnd('/', '\\');
        StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        if (fullPath.TrimEnd('/', '\\').Equals(normHome, cmp))
            return "~";

        if (fullPath.StartsWith(normHome + Path.DirectorySeparatorChar, cmp) ||
            fullPath.StartsWith(normHome + "/", cmp))
        {
            string rel = fullPath[(normHome.Length + 1)..].Replace('\\', '/');
            return "~/" + rel;
        }

        return fullPath;
    }

    private static List<int> MatchScriptPids(ScriptSpecDto spec, string safeId, List<ProcessInfoRecord> procs)
    {
        bool isLinux = OperatingSystem.IsLinux();
        string procName = (spec.ProcessName ?? string.Empty).Trim();
        string cmdMatch = (spec.ProcessCommandMatch ?? string.Empty).Trim();
        string targetExe = !isLinux && !string.IsNullOrEmpty(procName) && !procName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? procName + ".exe"
            : procName;
        string wrapMarker = !string.IsNullOrEmpty(safeId) ? (isLinux ? $"{safeId}.sh" : $"{safeId}.cmd") : string.Empty;

        var matched = new HashSet<int>();
        foreach (var p in procs)
        {
            if (p.Pid == Environment.ProcessId) continue;

            if (!string.IsNullOrEmpty(wrapMarker) &&
                p.CommandLine.Contains(wrapMarker, StringComparison.OrdinalIgnoreCase))
            {
                matched.Add(p.Pid);
                continue;
            }

            if (string.IsNullOrEmpty(targetExe) && string.IsNullOrEmpty(cmdMatch))
                continue;

            bool nameOk;
            if (string.IsNullOrEmpty(targetExe))
            {
                nameOk = true;
            }
            else if (isLinux && targetExe.ToLowerInvariant() is "python" or "python3")
            {
                nameOk = p.Name.StartsWith("python", StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                nameOk = p.Name.Equals(targetExe, StringComparison.OrdinalIgnoreCase) ||
                         Path.GetFileNameWithoutExtension(p.Name).Equals(procName, StringComparison.OrdinalIgnoreCase);
            }

            bool cmdOk = string.IsNullOrEmpty(cmdMatch) ||
                         p.CommandLine.Contains(cmdMatch, StringComparison.OrdinalIgnoreCase);

            if (nameOk && cmdOk)
                matched.Add(p.Pid);
        }

        return matched.ToList();
    }

    private static int FindLowestListeningPortInTree(
        List<int> rootPids,
        Dictionary<int, List<int>> childrenByPpid,
        Dictionary<int, int> listenByPid)
    {
        int bestPort = 0;
        var seen = new HashSet<int>();
        var queue = new Queue<int>(rootPids);

        while (queue.Count > 0)
        {
            int cur = queue.Dequeue();
            if (!seen.Add(cur)) continue;

            if (listenByPid.TryGetValue(cur, out int p) && (bestPort == 0 || p < bestPort))
                bestPort = p;

            if (childrenByPpid.TryGetValue(cur, out var kids))
            {
                foreach (int kid in kids) queue.Enqueue(kid);
            }
        }

        return bestPort;
    }

    private static string ResolveEffectiveScriptCommand(ScriptSpecDto spec, string? overrideScriptFile)
    {
        string? choice = !string.IsNullOrWhiteSpace(overrideScriptFile)
            ? overrideScriptFile.Trim()
            : (!string.IsNullOrWhiteSpace(spec.SelectedScript) ? spec.SelectedScript.Trim() : null);

        if (!string.IsNullOrWhiteSpace(choice) && spec.StartCommand.Contains("{script}", StringComparison.Ordinal))
            return spec.StartCommand.Replace("{script}", choice, StringComparison.Ordinal);

        if (!string.IsNullOrWhiteSpace(choice) && !string.IsNullOrWhiteSpace(spec.ScriptGlob))
        {
            if (choice.EndsWith(".sh", StringComparison.OrdinalIgnoreCase))
                return $"bash \"{choice}\"";
            return choice.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)
                ? $"pwsh -NoProfile -ExecutionPolicy Bypass -File \"{choice}\""
                : $"cmd.exe /c \"{choice}\"";
        }

        return spec.StartCommand;
    }

    private static Dictionary<string, string> ResolveLaunchOptions(
        ScriptSpecDto spec,
        Dictionary<string, string>? explicitLaunchOptions)
    {
        var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (explicitLaunchOptions is { Count: > 0 })
        {
            foreach (var kv in explicitLaunchOptions)
            {
                if (!IsValidOptionName(kv.Key)) continue;
                string v = SanitizeOptionValue(kv.Value);
                if (!string.IsNullOrEmpty(v)) resolved[kv.Key] = v;
            }
            return resolved;
        }

        if (spec.DetectedOptions is { Count: > 0 })
        {
            foreach (var opt in spec.DetectedOptions)
            {
                if (!IsValidOptionName(opt.Name)) continue;
                string v = GetEffectiveOptionValue(spec, opt);
                if (!string.IsNullOrEmpty(v)) resolved[opt.Name] = v;
            }
        }

        if (spec.OptionValues is { Count: > 0 })
        {
            foreach (var kv in spec.OptionValues)
            {
                if (!IsValidOptionName(kv.Key) || resolved.ContainsKey(kv.Key)) continue;
                string v = SanitizeOptionValue(kv.Value);
                if (!string.IsNullOrEmpty(v)) resolved[kv.Key] = v;
            }
        }

        return resolved;
    }

    private static string GetEffectiveOptionValue(ScriptSpecDto spec, ScriptOptionDefinitionDto opt)
    {
        if (spec.OptionValues is { Count: > 0 })
        {
            foreach (var kv in spec.OptionValues)
            {
                if (kv.Key.Equals(opt.Name, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value))
                    return SanitizeOptionValue(kv.Value);
            }
        }

        if (!string.IsNullOrWhiteSpace(opt.DefaultValue))
            return SanitizeOptionValue(opt.DefaultValue);

        if (opt.Kind.Equals("Bool", StringComparison.OrdinalIgnoreCase))
            return "false";

        return opt.Choices.FirstOrDefault()?.Value ?? string.Empty;
    }

    private static string AppendCliOptionArgs(
        string baseCommand,
        ScriptSpecDto spec,
        Dictionary<string, string> launchOptions,
        bool isLinux)
    {
        if (string.IsNullOrWhiteSpace(baseCommand) || spec.DetectedOptions is not { Count: > 0 })
            return baseCommand;

        var sb = new StringBuilder(baseCommand.TrimEnd());
        foreach (var opt in spec.DetectedOptions)
        {
            if (string.IsNullOrWhiteSpace(opt.ArgTemplate) || opt.ArgTemplate.Length > 128 || !SafeArgTemplateRegex().IsMatch(opt.ArgTemplate))
                continue;

            string val = launchOptions.TryGetValue(opt.Name, out string? v) ? v : GetEffectiveOptionValue(spec, opt);
            bool isBool = opt.Kind.Equals("Bool", StringComparison.OrdinalIgnoreCase);

            if (isBool && !opt.ArgTemplate.Contains("{value}", StringComparison.OrdinalIgnoreCase))
            {
                if (IsTruthy(val))
                    sb.Append(' ').Append(opt.ArgTemplate.Trim());
                continue;
            }

            if (string.IsNullOrWhiteSpace(val)) continue;

            string quoted = isLinux
                ? $"'{val.Replace("'", "'\"'\"'", StringComparison.Ordinal)}'"
                : $"\"{val.Replace("\"", string.Empty, StringComparison.Ordinal)}\"";

            string expanded = opt.ArgTemplate.Contains("{value}", StringComparison.OrdinalIgnoreCase)
                ? opt.ArgTemplate.Replace("{value}", quoted, StringComparison.OrdinalIgnoreCase)
                : $"{opt.ArgTemplate.Trim()} {quoted}";
            sb.Append(' ').Append(expanded);
        }

        return sb.ToString();
    }

    private static string? ExtractScriptFilePath(string? workingDirectory, string? effectiveCommand)
    {
        if (string.IsNullOrWhiteSpace(effectiveCommand))
            return null;

        Match m = ScriptFileTokenRegex().Match(effectiveCommand);
        if (!m.Success) return null;

        string token = m.Groups[1].Success ? m.Groups[1].Value : (m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value);
        token = token.Trim();
        if (string.IsNullOrWhiteSpace(token) || token.Contains("{script}", StringComparison.OrdinalIgnoreCase))
            return null;

        if (token.StartsWith('/') || token.StartsWith("~/", StringComparison.Ordinal) ||
            token.StartsWith(@"~\", StringComparison.Ordinal) || token.StartsWith(@"\\", StringComparison.Ordinal) ||
            (token.Length >= 3 && char.IsLetter(token[0]) && token[1] == ':' && (token[2] == '\\' || token[2] == '/')))
        {
            return token;
        }

        while (token.StartsWith("./", StringComparison.Ordinal) || token.StartsWith(@".\", StringComparison.Ordinal))
            token = token[2..];

        string dir = string.IsNullOrWhiteSpace(workingDirectory) ? "~" : workingDirectory.Trim();
        bool useBackslash = dir.Contains('\\') && !dir.StartsWith("~/", StringComparison.Ordinal);
        char sep = useBackslash ? '\\' : '/';
        return $"{dir.TrimEnd('/', '\\')}{sep}{(useBackslash ? token.Replace('/', '\\') : token.Replace('\\', '/'))}";
    }

    private static string ReadScriptMetadataHeader(string filePath)
    {
        try
        {
            string chunk = ReadPrefixText(filePath, 24576);
            if (!chunk.Contains("@pccontrol:", StringComparison.OrdinalIgnoreCase))
                return string.Empty;

            string hdr = string.Join('\n', chunk.Replace("\r\n", "\n").Split('\n').Take(200));
            return hdr.Length > 16384 ? hdr[..16384] : hdr;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string ReadPrefixText(string filePath, int maxBytes)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        int len = (int)Math.Min(maxBytes, fs.Length);
        byte[] buf = new byte[len];
        int read = fs.Read(buf, 0, len);
        return Encoding.UTF8.GetString(buf, 0, read);
    }

    private static string PickBestLauncherFileInDirectory(string dir, bool isLinux)
    {
        try
        {
            var candidates = new List<(int Priority, string Name, string FullPath)>();
            foreach (string full in Directory.EnumerateFiles(dir))
            {
                string name = Path.GetFileName(full);
                string lower = name.ToLowerInvariant();
                string ext = Path.GetExtension(lower);
                int prio = 99;

                if (isLinux)
                {
                    if (Regex.IsMatch(lower, @"^(start|run|launch).*\.sh$")) prio = 0;
                    else if (ext == ".sh") prio = 1;
                    else if (Regex.IsMatch(lower, @"^(main|server|app|index|webserver)\.(py|js|mjs)$")) prio = 2;
                }
                else
                {
                    if (Regex.IsMatch(lower, @"^(start|run|launch).*\.(ps1|bat|cmd)$")) prio = 0;
                    else if (ext is ".ps1" or ".bat" or ".cmd") prio = 1;
                    else if (Regex.IsMatch(lower, @"^(main|server|app|index)\.(py|js|mjs)$")) prio = 2;
                    else if (ext == ".exe") prio = 3;
                }

                if (prio < 99)
                    candidates.Add((prio, name, full));
            }

            return candidates.OrderBy(c => c.Priority).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault().FullPath ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string InferFriendlyPortName(string procName, string exePath, string cmdLine, int pid)
    {
        string stem = Path.GetFileNameWithoutExtension(procName ?? string.Empty);
        if (GenericRuntimes.Contains(stem) && !string.IsNullOrWhiteSpace(cmdLine))
        {
            Match m = Regex.Match(cmdLine, @"""([^""]+\.(?:js|mjs|cjs|ts|py|ps1|jar|rb|php|sh))""|([^\s""']+\.(?:js|mjs|cjs|ts|py|ps1|jar|rb|php|sh))", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                string file = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                string? dir = Path.GetDirectoryName(file);
                if (!string.IsNullOrEmpty(dir))
                {
                    string leaf = Path.GetFileName(dir.TrimEnd('/', '\\'));
                    if (!string.IsNullOrEmpty(leaf) && !Regex.IsMatch(leaf, @"^(src|app|bin|dist|build|scripts|web|server|\.)$", RegexOptions.IgnoreCase))
                        return leaf;
                }
                string fStem = Path.GetFileNameWithoutExtension(file);
                if (!string.IsNullOrEmpty(fStem) && !Regex.IsMatch(fStem, @"^(main|index|server|app|run|start)$", RegexOptions.IgnoreCase))
                    return fStem;
            }

            Match mod = Regex.Match(cmdLine, @"(?:^|\s)-m\s+([A-Za-z0-9_.\-]+)");
            if (mod.Success) return mod.Groups[1].Value;
        }

        if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
        {
            string? dir = Path.GetDirectoryName(exePath);
            if (!string.IsNullOrEmpty(dir))
            {
                string parent = Path.GetFileName(dir.TrimEnd('/', '\\'));
                if (!string.IsNullOrEmpty(parent) &&
                    !Regex.IsMatch(parent, @"^(bin|x64|Release|Debug|Windows|System32|Program Files|Program Files \(x86\)|AppData|Local|Programs|usr|sbin)$", RegexOptions.IgnoreCase) &&
                    !parent.Equals(stem, StringComparison.OrdinalIgnoreCase))
                {
                    return $"{parent} ({stem})";
                }
            }
        }

        return string.IsNullOrEmpty(stem) ? $"PID {pid}" : stem;
    }

    private static string FindBestAppLogFile(string workDir, string altDir, bool isRunning, DateTime procStartUtc)
    {
        var searchDirs = new List<string>();
        void AddDir(string d)
        {
            if (string.IsNullOrWhiteSpace(d) || !Directory.Exists(d)) return;
            string full = Path.GetFullPath(d);
            if (!searchDirs.Contains(full, StringComparer.OrdinalIgnoreCase))
                searchDirs.Add(full);
            string leaf = Path.GetFileName(full.TrimEnd('/', '\\'));
            if (Regex.IsMatch(leaf, @"^(tools|bin|scripts|app|x64|Release|Debug|server)$", RegexOptions.IgnoreCase))
            {
                string? parent = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent) && !searchDirs.Contains(parent, StringComparer.OrdinalIgnoreCase))
                    searchDirs.Add(parent);
            }
        }

        AddDir(workDir);
        AddDir(altDir);

        var logs = new List<FileInfo>();
        foreach (string dir in searchDirs)
        {
            try
            {
                foreach (string f in Directory.EnumerateFiles(dir, "*.log"))
                    logs.Add(new FileInfo(f));

                foreach (string sub in new[] { "logs", "log", "config", "user", "data" })
                {
                    string sd = Path.Combine(dir, sub);
                    if (Directory.Exists(sd))
                    {
                        foreach (string f in Directory.EnumerateFiles(sd, "*.log"))
                            logs.Add(new FileInfo(f));
                    }
                }
            }
            catch { }
        }

        if (logs.Count == 0) return string.Empty;
        var sorted = logs.OrderByDescending(f => f.LastWriteTimeUtc).ToList();
        if (isRunning && procStartUtc > DateTime.MinValue)
        {
            var fresh = sorted.FirstOrDefault(f => f.LastWriteTimeUtc >= procStartUtc.AddMinutes(-2));
            if (fresh is not null) return fresh.FullName;
        }
        return sorted[0].FullName;
    }

    private static bool IsProcessAlive(int pid)
    {
        if (pid <= 0) return false;
        if (OperatingSystem.IsLinux())
            return Directory.Exists($"/proc/{pid}");

        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsExecutableInPath(string exeName)
    {
        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        char sep = OperatingSystem.IsWindows() ? ';' : ':';
        foreach (string dir in pathEnv.Split(sep, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                if (File.Exists(Path.Combine(dir.Trim(), exeName)))
                    return true;
            }
            catch { }
        }
        return false;
    }

    private static bool IsSafeServiceName(string? name)
        => !string.IsNullOrWhiteSpace(name) && SafeServiceNameRegex().IsMatch(name.Trim());

    private static bool IsValidOptionName(string? name)
        => !string.IsNullOrWhiteSpace(name) && ValidOptionNameRegex().IsMatch(name.Trim());

    private static string SanitizeOptionValue(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        string cleaned = value.Replace("\r", string.Empty).Replace("\n", string.Empty).Replace("\0", string.Empty).Trim();
        return cleaned.Length > 256 ? cleaned[..256] : cleaned;
    }

    private static bool IsTruthy(string? raw)
        => !string.IsNullOrWhiteSpace(raw) && raw.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on";

    private static string SanitizeSafeFileToken(string? raw)
    {
        string cleaned = UnsafeFileTokenRegex().Replace(raw ?? "script", "_");
        return string.IsNullOrWhiteSpace(cleaned) ? "script" : cleaned;
    }

    private static string CleanFriendlyName(string raw)
    {
        string n = Regex.Replace(raw ?? string.Empty, @"[-_]+", " ").Trim();
        return n.Length > 0 ? n : "Custom App";
    }

    private static string FirstNonEmpty(params string[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? string.Empty;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var sess in _sessions.Values)
            sess.Dispose();
    }

    // =========================================================================
    // In-Memory Ring-Buffered Managed Script Output Session
    // =========================================================================

    private sealed record RingEvent(bool IsClear, string Chunk);

    private sealed class ScriptRuntimeSession : IDisposable
    {
        private const int MaxRingBytes = 262_144; // 256 KB rolling in-memory buffer

        private readonly object _gate = new();
        private readonly LinkedList<string> _ring = new();
        private readonly HashSet<Channel<RingEvent>> _subscribers = [];
        private int _ringBytes;

        private Process? _managedProc;
        private CancellationTokenSource? _pumpCts;
        private StreamWriter? _logWriter;

        public string SafeId { get; }
        public string LogFilePath { get; private set; }
        public int RootPid { get; private set; }
        public Dictionary<string, string> AppliedOptions { get; private set; } = new(StringComparer.OrdinalIgnoreCase);

        public bool IsAlive => RootPid > 0 && IsProcessAlive(RootPid);
        public bool HasBufferedOutput
        {
            get { lock (_gate) return _ring.Count > 0; }
        }

        public ScriptRuntimeSession(string safeId, string logFilePath)
        {
            SafeId = safeId;
            LogFilePath = logFilePath;
        }

        public void ResetForNewRun(string logFilePath, Dictionary<string, string> options)
        {
            StopPumps();
            lock (_gate)
            {
                LogFilePath = logFilePath;
                AppliedOptions = new Dictionary<string, string>(options, StringComparer.OrdinalIgnoreCase);
                RootPid = 0;
                _ring.Clear();
                _ringBytes = 0;
                foreach (var sub in _subscribers)
                    sub.Writer.TryWrite(new RingEvent(IsClear: true, Chunk: string.Empty));
            }
        }

        public void AttachManagedProcess(Process proc)
        {
            var cts = new CancellationTokenSource();
            lock (_gate)
            {
                _managedProc = proc;
                RootPid = proc.Id;
                _pumpCts = cts;
                try
                {
                    var fs = new FileStream(LogFilePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    _logWriter = new StreamWriter(fs, new UTF8Encoding(false)) { AutoFlush = true };
                }
                catch { }
            }

            _ = Task.Run(() => PumpReaderAsync(proc.StandardOutput, cts.Token), CancellationToken.None);
            _ = Task.Run(() => PumpReaderAsync(proc.StandardError, cts.Token), CancellationToken.None);
            _ = Task.Run(async () =>
            {
                try { await proc.WaitForExitAsync(cts.Token); } catch { }
                await Task.Delay(250);
                CloseLogWriter();
            }, CancellationToken.None);
        }

        public void AttachExternalLogTailedPid(int pid)
        {
            var cts = new CancellationTokenSource();
            lock (_gate)
            {
                RootPid = pid;
                _pumpCts = cts;
            }

            _ = Task.Run(async () =>
            {
                long offset = 0;
                byte[] buf = new byte[8192];
                while (!cts.Token.IsCancellationRequested)
                {
                    if (File.Exists(LogFilePath))
                    {
                        try
                        {
                            using var fs = new FileStream(LogFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                            if (fs.Length < offset) offset = 0;
                            while (fs.Length > offset && !cts.Token.IsCancellationRequested)
                            {
                                fs.Seek(offset, SeekOrigin.Begin);
                                int n = await fs.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, fs.Length - offset)), cts.Token);
                                if (n <= 0) break;
                                offset += n;
                                AppendChunk(Encoding.UTF8.GetString(buf, 0, n), writeToDisk: false);
                            }
                        }
                        catch { }
                    }

                    if (!IsProcessAlive(pid))
                        break;

                    try { await Task.Delay(120, cts.Token); } catch { break; }
                }
            }, CancellationToken.None);
        }

        public void MarkStopped()
        {
            RootPid = 0;
            StopPumps();
        }

        public (List<string> Snapshot, Channel<RingEvent> Subscription) Subscribe()
        {
            var channel = Channel.CreateBounded<RingEvent>(new BoundedChannelOptions(512)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true
            });
            lock (_gate)
            {
                _subscribers.Add(channel);
                return (_ring.ToList(), channel);
            }
        }

        public void Unsubscribe(Channel<RingEvent> channel)
        {
            lock (_gate)
            {
                _subscribers.Remove(channel);
            }
            channel.Writer.TryComplete();
        }

        private async Task PumpReaderAsync(StreamReader reader, CancellationToken ct)
        {
            char[] buf = new char[4096];
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    int read = await reader.ReadAsync(buf.AsMemory(), ct);
                    if (read <= 0) break;
                    AppendChunk(new string(buf, 0, read), writeToDisk: true);
                }
            }
            catch { }
        }

        private void AppendChunk(string chunk, bool writeToDisk)
        {
            if (string.IsNullOrEmpty(chunk)) return;

            lock (_gate)
            {
                _ring.AddLast(chunk);
                _ringBytes += Encoding.UTF8.GetByteCount(chunk);
                while (_ringBytes > MaxRingBytes && _ring.First is not null)
                {
                    _ringBytes -= Encoding.UTF8.GetByteCount(_ring.First.Value);
                    _ring.RemoveFirst();
                }

                if (writeToDisk && _logWriter is not null)
                {
                    try { _logWriter.Write(chunk); } catch { }
                }

                foreach (var sub in _subscribers)
                    sub.Writer.TryWrite(new RingEvent(IsClear: false, Chunk: chunk));
            }
        }

        private void StopPumps()
        {
            CancellationTokenSource? cts;
            Process? proc;
            lock (_gate)
            {
                cts = _pumpCts;
                _pumpCts = null;
                proc = _managedProc;
                _managedProc = null;
            }

            try { cts?.Cancel(); } catch { }
            try { cts?.Dispose(); } catch { }
            try { proc?.Dispose(); } catch { }
            CloseLogWriter();
        }

        private void CloseLogWriter()
        {
            lock (_gate)
            {
                if (_logWriter is not null)
                {
                    try { _logWriter.Dispose(); } catch { }
                    _logWriter = null;
                }
            }
        }

        public void Dispose()
        {
            StopPumps();
            lock (_gate)
            {
                foreach (var sub in _subscribers)
                    sub.Writer.TryComplete();
                _subscribers.Clear();
            }
        }
    }

    // =========================================================================
    // Native Win32 Process Enumeration & PEB CommandLine/StdIO Inspection
    // =========================================================================

    private static class WinProcNative
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PROCESSENTRY32W
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_BASIC_INFORMATION
        {
            public IntPtr Reserved1;
            public IntPtr PebBaseAddress;
            public IntPtr Reserved2_0;
            public IntPtr Reserved2_1;
            public IntPtr UniqueProcessId;
            public IntPtr Reserved3;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ProcessIdToSessionId(uint dwProcessId, out uint pSessionId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessTimes(IntPtr hProcess, out long creation, out long exit, out long kernel, out long user);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, [Out] byte[] lpBuffer, int nSize, out IntPtr lpNumberOfBytesRead);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DuplicateHandle(IntPtr hSrcProc, IntPtr hSrc, IntPtr hDstProc, out IntPtr hDst, uint access, bool inherit, uint options);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll")]
        private static extern uint GetFileType(IntPtr hFile);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(IntPtr hFile, StringBuilder path, uint cch, uint flags);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationProcess(IntPtr hProcess, int infoClass, ref PROCESS_BASIC_INFORMATION pbi, int len, out int retLen);

        internal static List<ProcessInfoRecord> EnumerateWindowsProcesses()
        {
            var list = new List<ProcessInfoRecord>();
            IntPtr snap = CreateToolhelp32Snapshot(0x00000002u /* TH32CS_SNAPPROCESS */, 0);
            if (snap == IntPtr.Zero || snap == new IntPtr(-1))
                return list;

            try
            {
                var pe = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
                if (!Process32FirstW(snap, ref pe))
                    return list;

                var pathBuf = new StringBuilder(1024);
                do
                {
                    int pid = (int)pe.th32ProcessID;
                    int ppid = (int)pe.th32ParentProcessID;
                    string name = pe.szExeFile ?? string.Empty;

                    ProcessIdToSessionId(pe.th32ProcessID, out uint sessId);
                    string exePath = string.Empty;
                    string cmdLine = string.Empty;
                    DateTime startUtc = DateTime.MinValue;

                    if (pid > 4)
                    {
                        IntPtr hProc = OpenProcess(0x0410u /* PROCESS_QUERY_INFORMATION | PROCESS_VM_READ */, false, pid);
                        bool hasVmRead = hProc != IntPtr.Zero;
                        if (!hasVmRead)
                            hProc = OpenProcess(0x1000u /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);

                        if (hProc != IntPtr.Zero)
                        {
                            try
                            {
                                uint cap = (uint)pathBuf.Capacity;
                                pathBuf.Clear();
                                if (QueryFullProcessImageNameW(hProc, 0, pathBuf, ref cap))
                                    exePath = pathBuf.ToString();

                                if (GetProcessTimes(hProc, out long ftCreate, out _, out _, out _) && ftCreate > 0)
                                    startUtc = DateTime.FromFileTimeUtc(ftCreate);

                                if (hasVmRead && IntPtr.Size == 8)
                                    cmdLine = ReadPebCommandLine64(hProc);
                            }
                            catch { }
                            finally
                            {
                                CloseHandle(hProc);
                            }
                        }
                    }

                    list.Add(new ProcessInfoRecord(pid, ppid, (int)sessId, name, exePath, cmdLine, string.Empty, startUtc, 0));
                }
                while (Process32NextW(snap, ref pe));
            }
            finally
            {
                CloseHandle(snap);
            }

            return list;
        }

        private static string ReadPebCommandLine64(IntPtr hProc)
        {
            var pbi = new PROCESS_BASIC_INFORMATION();
            if (NtQueryInformationProcess(hProc, 0, ref pbi, Marshal.SizeOf<PROCESS_BASIC_INFORMATION>(), out _) != 0 ||
                pbi.PebBaseAddress == IntPtr.Zero)
            {
                return string.Empty;
            }

            byte[] ptrBuf = new byte[8];
            if (!ReadProcessMemory(hProc, IntPtr.Add(pbi.PebBaseAddress, 0x20), ptrBuf, 8, out _))
                return string.Empty;

            IntPtr procParams = (IntPtr)BitConverter.ToInt64(ptrBuf, 0);
            if (procParams == IntPtr.Zero)
                return string.Empty;

            // UNICODE_STRING CommandLine is at offset 0x70 in 64-bit RTL_USER_PROCESS_PARAMETERS
            byte[] ustr = new byte[16];
            if (!ReadProcessMemory(hProc, IntPtr.Add(procParams, 0x70), ustr, 16, out _))
                return string.Empty;

            ushort byteLen = BitConverter.ToUInt16(ustr, 0);
            IntPtr cmdPtr = (IntPtr)BitConverter.ToInt64(ustr, 8);
            if (byteLen == 0 || byteLen > 32768 || cmdPtr == IntPtr.Zero)
                return string.Empty;

            byte[] cmdBuf = new byte[byteLen];
            if (!ReadProcessMemory(hProc, cmdPtr, cmdBuf, byteLen, out _))
                return string.Empty;

            return Encoding.Unicode.GetString(cmdBuf).TrimEnd('\0');
        }

        internal static (bool HasConsole, string StdOutPath, string StdErrPath) InspectProcessPebStdIo(int pid)
        {
            if (IntPtr.Size != 8 || pid <= 4)
                return (false, string.Empty, string.Empty);

            IntPtr hProc = OpenProcess(0x0450u /* PROCESS_QUERY_INFORMATION | PROCESS_VM_READ | PROCESS_DUP_HANDLE */, false, pid);
            if (hProc == IntPtr.Zero)
                return (false, string.Empty, string.Empty);

            try
            {
                var pbi = new PROCESS_BASIC_INFORMATION();
                if (NtQueryInformationProcess(hProc, 0, ref pbi, Marshal.SizeOf<PROCESS_BASIC_INFORMATION>(), out _) != 0 ||
                    pbi.PebBaseAddress == IntPtr.Zero)
                {
                    return (false, string.Empty, string.Empty);
                }

                byte[] ptrBuf = new byte[8];
                if (!ReadProcessMemory(hProc, IntPtr.Add(pbi.PebBaseAddress, 0x20), ptrBuf, 8, out _))
                    return (false, string.Empty, string.Empty);

                IntPtr procParams = (IntPtr)BitConverter.ToInt64(ptrBuf, 0);
                if (procParams == IntPtr.Zero)
                    return (false, string.Empty, string.Empty);

                byte[] block = new byte[0x40];
                if (!ReadProcessMemory(hProc, procParams, block, block.Length, out _))
                    return (false, string.Empty, string.Empty);

                long consoleH = BitConverter.ToInt64(block, 0x10);
                IntPtr hOut = (IntPtr)BitConverter.ToInt64(block, 0x28);
                IntPtr hErr = (IntPtr)BitConverter.ToInt64(block, 0x30);

                bool hasConsole = consoleH is not (0 or -1 or -2 or -3);
                string outPath = TryGetDiskPath(hProc, hOut);
                string errPath = TryGetDiskPath(hProc, hErr);
                return (hasConsole, outPath, errPath);
            }
            catch
            {
                return (false, string.Empty, string.Empty);
            }
            finally
            {
                CloseHandle(hProc);
            }
        }

        private static string TryGetDiskPath(IntPtr hProc, IntPtr remoteHandle)
        {
            if (remoteHandle == IntPtr.Zero || remoteHandle == new IntPtr(-1))
                return string.Empty;

            if (!DuplicateHandle(hProc, remoteHandle, GetCurrentProcess(), out IntPtr local, 0, false, 2 /* DUPLICATE_SAME_ACCESS */))
                return string.Empty;

            try
            {
                if (GetFileType(local) != 1 /* FILE_TYPE_DISK */)
                    return string.Empty;

                var sb = new StringBuilder(1024);
                uint len = GetFinalPathNameByHandleW(local, sb, (uint)sb.Capacity, 0);
                if (len == 0) return string.Empty;

                string p = sb.ToString();
                if (p.StartsWith(@"\\?\", StringComparison.Ordinal)) p = p[4..];
                if (p.EndsWith(@"\NUL", StringComparison.OrdinalIgnoreCase)) return string.Empty;
                return p;
            }
            finally
            {
                CloseHandle(local);
            }
        }
    }

    // =========================================================================
    // Native Win32 IP Helper TCP Listening Table (IPv4 + IPv6, Zero PowerShell)
    // =========================================================================

    private static class WinNetNative
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct MIB_TCPROW_OWNER_PID
        {
            public uint dwState;
            public uint dwLocalAddr;
            public uint dwLocalPort;
            public uint dwRemoteAddr;
            public uint dwRemotePort;
            public uint dwOwningPid;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MIB_TCP6ROW_OWNER_PID
        {
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
            public byte[] ucLocalAddr;
            public uint dwLocalScopeId;
            public uint dwLocalPort;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
            public byte[] ucRemoteAddr;
            public uint dwRemoteScopeId;
            public uint dwRemotePort;
            public uint dwState;
            public uint dwOwningPid;
        }

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedTcpTable(
            IntPtr pTcpTable,
            ref int dwOutBufLen,
            bool sort,
            int ipVersion,
            int tblClass,
            uint reserved);

        internal static List<TcpListenerRecord> GetWindowsTcpListeners()
        {
            var list = new List<TcpListenerRecord>();
            ReadTable(list, ipVersion: 2 /* AF_INET */);
            ReadTable(list, ipVersion: 23 /* AF_INET6 */);
            return list;
        }

        private static void ReadTable(List<TcpListenerRecord> list, int ipVersion)
        {
            int size = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref size, true, ipVersion, 3 /* TCP_TABLE_OWNER_PID_LISTENER */, 0);
            if (size <= 4) return;

            IntPtr mem = Marshal.AllocHGlobal(size);
            try
            {
                if (GetExtendedTcpTable(mem, ref size, true, ipVersion, 3, 0) != 0)
                    return;

                int count = Marshal.ReadInt32(mem);
                IntPtr rowPtr = IntPtr.Add(mem, 4);

                if (ipVersion == 2)
                {
                    int rowSize = Marshal.SizeOf<MIB_TCPROW_OWNER_PID>();
                    for (int i = 0; i < count; i++)
                    {
                        var row = Marshal.PtrToStructure<MIB_TCPROW_OWNER_PID>(IntPtr.Add(rowPtr, i * rowSize));
                        int port = (int)(((row.dwLocalPort & 0xFFu) << 8) | ((row.dwLocalPort >> 8) & 0xFFu));
                        string addr = new IPAddress(row.dwLocalAddr).ToString();
                        list.Add(new TcpListenerRecord(port, addr, addr == "127.0.0.1", (int)row.dwOwningPid));
                    }
                }
                else
                {
                    int rowSize = Marshal.SizeOf<MIB_TCP6ROW_OWNER_PID>();
                    for (int i = 0; i < count; i++)
                    {
                        var row = Marshal.PtrToStructure<MIB_TCP6ROW_OWNER_PID>(IntPtr.Add(rowPtr, i * rowSize));
                        int port = (int)(((row.dwLocalPort & 0xFFu) << 8) | ((row.dwLocalPort >> 8) & 0xFFu));
                        string addr = new IPAddress(row.ucLocalAddr).ToString();
                        list.Add(new TcpListenerRecord(port, addr, addr == "::1", (int)row.dwOwningPid));
                    }
                }
            }
            catch { }
            finally
            {
                Marshal.FreeHGlobal(mem);
            }
        }
    }
}

// =============================================================================
// Native Win32 Service Control Manager (SCM) Helper (Zero NuGet!)
// =============================================================================
internal static class WinScmHelper
{
    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SC_MANAGER_ENUMERATE_SERVICE = 0x0004;
    private const uint SERVICE_QUERY_CONFIG = 0x0001;
    private const uint SERVICE_CHANGE_CONFIG = 0x0002;
    private const uint SERVICE_QUERY_STATUS = 0x0004;
    private const uint SERVICE_START = 0x0010;
    private const uint SERVICE_STOP = 0x0020;

    private const uint SERVICE_WIN32 = 0x00000030;
    private const uint SERVICE_STATE_ALL = 0x00000003;
    private const uint SERVICE_NO_CHANGE = 0xFFFFFFFF;
    private const uint SERVICE_CONTROL_STOP = 1;

    private const uint SERVICE_AUTO_START = 2;
    private const uint SERVICE_DEMAND_START = 3;
    private const uint SERVICE_DISABLED = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS_PROCESS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
        public uint dwProcessId;
        public uint dwServiceFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ENUM_SERVICE_STATUS_PROCESSW
    {
        public IntPtr lpServiceName;
        public IntPtr lpDisplayName;
        public SERVICE_STATUS_PROCESS ServiceStatusProcess;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QUERY_SERVICE_CONFIGW
    {
        public uint dwServiceType;
        public uint dwStartType;
        public uint dwErrorControl;
        public IntPtr lpBinaryPathName;
        public IntPtr lpLoadOrderGroup;
        public uint dwTagId;
        public IntPtr lpDependencies;
        public IntPtr lpServiceStartName;
        public IntPtr lpDisplayName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint dwAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(
        IntPtr hService,
        int infoLevel,
        IntPtr lpBuffer,
        uint cbBufSize,
        out uint pcbBytesNeeded);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryServiceConfigW(
        IntPtr hService,
        IntPtr lpServiceConfig,
        uint cbBufSize,
        out uint pcbBytesNeeded);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool EnumServicesStatusExW(
        IntPtr hSCManager,
        int infoLevel,
        uint dwServiceType,
        uint dwServiceState,
        IntPtr lpServices,
        uint cbBufSize,
        out uint pcbBytesNeeded,
        out uint lpServicesReturned,
        ref uint lpResumeHandle,
        string? pszGroupName);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool StartServiceW(IntPtr hService, uint dwNumServiceArgs, IntPtr lpServiceArgVectors);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ControlService(IntPtr hService, uint dwControl, out SERVICE_STATUS lpServiceStatus);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ChangeServiceConfigW(
        IntPtr hService,
        uint dwServiceType,
        uint dwStartType,
        uint dwErrorControl,
        string? lpBinaryPathName,
        string? lpLoadOrderGroup,
        IntPtr lpdwTagId,
        string? lpDependencies,
        string? lpServiceStartName,
        string? lpPassword,
        string? lpDisplayName);

    internal static ServiceStatusDto QuerySingleService(string requestedName)
    {
        if (!OperatingSystem.IsWindows())
            return NotFoundDto(requestedName);

        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero)
            return NotFoundDto(requestedName);

        try
        {
            string actualName = requestedName;
            IntPtr svc = OpenServiceW(scm, actualName, SERVICE_QUERY_STATUS | SERVICE_QUERY_CONFIG);
            if (svc == IntPtr.Zero && requestedName.Equals("SunshineService", StringComparison.OrdinalIgnoreCase))
            {
                actualName = "SunshineSvc";
                svc = OpenServiceW(scm, actualName, SERVICE_QUERY_STATUS | SERVICE_QUERY_CONFIG);
            }

            if (svc == IntPtr.Zero)
                return NotFoundDto(requestedName);

            try
            {
                uint state = QueryState(svc, out _);
                var (startType, displayName, _, _) = QueryConfig(svc);
                return new ServiceStatusDto
                {
                    RequestedName = requestedName,
                    ActualName = actualName,
                    DisplayName = string.IsNullOrWhiteSpace(displayName) ? actualName : displayName,
                    Status = MapState(state),
                    StartType = MapStartType(startType),
                    Scope = "system",
                    Exists = true
                };
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    internal static List<ServiceStatusDto> EnumerateAllServices()
    {
        var results = new List<ServiceStatusDto>();
        if (!OperatingSystem.IsWindows())
            return results;

        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT | SC_MANAGER_ENUMERATE_SERVICE);
        if (scm == IntPtr.Zero)
            return results;

        try
        {
            uint needed = 0, returned = 0, resume = 0;
            EnumServicesStatusExW(scm, 0, SERVICE_WIN32, SERVICE_STATE_ALL, IntPtr.Zero, 0, out needed, out returned, ref resume, null);
            if (needed == 0) return results;

            IntPtr buf = Marshal.AllocHGlobal((int)needed);
            try
            {
                resume = 0;
                if (!EnumServicesStatusExW(scm, 0, SERVICE_WIN32, SERVICE_STATE_ALL, buf, needed, out _, out returned, ref resume, null))
                    return results;

                int sz = Marshal.SizeOf<ENUM_SERVICE_STATUS_PROCESSW>();
                for (int i = 0; i < returned; i++)
                {
                    var item = Marshal.PtrToStructure<ENUM_SERVICE_STATUS_PROCESSW>(IntPtr.Add(buf, i * sz));
                    string name = Marshal.PtrToStringUni(item.lpServiceName) ?? string.Empty;
                    string disp = Marshal.PtrToStringUni(item.lpDisplayName) ?? name;
                    if (string.IsNullOrEmpty(name)) continue;

                    string startTypeStr = "Unknown";
                    IntPtr hSvc = OpenServiceW(scm, name, SERVICE_QUERY_CONFIG);
                    if (hSvc != IntPtr.Zero)
                    {
                        try
                        {
                            var (st, _, _, _) = QueryConfig(hSvc);
                            startTypeStr = MapStartType(st);
                        }
                        finally { CloseServiceHandle(hSvc); }
                    }

                    results.Add(new ServiceStatusDto
                    {
                        RequestedName = name,
                        ActualName = name,
                        DisplayName = disp,
                        Status = MapState(item.ServiceStatusProcess.dwCurrentState),
                        StartType = startTypeStr,
                        Scope = "system",
                        Exists = true
                    });
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }

        return results.OrderBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static HashSet<int> GetAllServicePids() => CollectServicePids(systemAccountsOnly: false);
    internal static HashSet<int> GetSystemAccountServicePids() => CollectServicePids(systemAccountsOnly: true);

    private static HashSet<int> CollectServicePids(bool systemAccountsOnly)
    {
        var pids = new HashSet<int>();
        if (!OperatingSystem.IsWindows()) return pids;

        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT | SC_MANAGER_ENUMERATE_SERVICE);
        if (scm == IntPtr.Zero) return pids;

        try
        {
            uint needed = 0, returned = 0, resume = 0;
            EnumServicesStatusExW(scm, 0, SERVICE_WIN32, SERVICE_STATE_ALL, IntPtr.Zero, 0, out needed, out returned, ref resume, null);
            if (needed == 0) return pids;

            IntPtr buf = Marshal.AllocHGlobal((int)needed);
            try
            {
                resume = 0;
                if (!EnumServicesStatusExW(scm, 0, SERVICE_WIN32, SERVICE_STATE_ALL, buf, needed, out _, out returned, ref resume, null))
                    return pids;

                int sz = Marshal.SizeOf<ENUM_SERVICE_STATUS_PROCESSW>();
                for (int i = 0; i < returned; i++)
                {
                    var item = Marshal.PtrToStructure<ENUM_SERVICE_STATUS_PROCESSW>(IntPtr.Add(buf, i * sz));
                    int pid = (int)item.ServiceStatusProcess.dwProcessId;
                    if (pid <= 4) continue;

                    if (!systemAccountsOnly)
                    {
                        pids.Add(pid);
                        continue;
                    }

                    string name = Marshal.PtrToStringUni(item.lpServiceName) ?? string.Empty;
                    IntPtr hSvc = OpenServiceW(scm, name, SERVICE_QUERY_CONFIG);
                    if (hSvc != IntPtr.Zero)
                    {
                        try
                        {
                            var (_, _, _, startName) = QueryConfig(hSvc);
                            if (Regex.IsMatch(startName, @"^(LocalSystem|NT AUTHORITY\\(LocalService|NetworkService|SYSTEM))$", RegexOptions.IgnoreCase))
                                pids.Add(pid);
                        }
                        finally { CloseServiceHandle(hSvc); }
                    }
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        finally { CloseServiceHandle(scm); }

        return pids;
    }

    internal static (string ActualName, int Pid, string ExeDir) GetServiceProcessInfo(string requestedName)
    {
        if (!OperatingSystem.IsWindows())
            return (requestedName, 0, string.Empty);

        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return (requestedName, 0, string.Empty);

        try
        {
            string actual = requestedName;
            IntPtr svc = OpenServiceW(scm, actual, SERVICE_QUERY_STATUS | SERVICE_QUERY_CONFIG);
            if (svc == IntPtr.Zero && requestedName.Equals("SunshineService", StringComparison.OrdinalIgnoreCase))
            {
                actual = "SunshineSvc";
                svc = OpenServiceW(scm, actual, SERVICE_QUERY_STATUS | SERVICE_QUERY_CONFIG);
            }
            if (svc == IntPtr.Zero) return (requestedName, 0, string.Empty);

            try
            {
                QueryState(svc, out int pid);
                var (_, _, binPath, _) = QueryConfig(svc);
                string exeDir = string.Empty;
                if (!string.IsNullOrWhiteSpace(binPath))
                {
                    Match m = Regex.Match(binPath.Trim(), @"^""([^""]+)""");
                    string exe = m.Success ? m.Groups[1].Value : binPath.Trim().Split(' ')[0];
                    if (!string.IsNullOrWhiteSpace(exe))
                        exeDir = Path.GetDirectoryName(exe) ?? string.Empty;
                }
                return (actual, pid, exeDir);
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    internal static ActionResultDto ControlService(string serviceName, string action, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return ActionResultDto.Fail("Not running on Windows.");

        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero)
            return ActionResultDto.Fail($"OpenSCManager failed (Win32 error {Marshal.GetLastWin32Error()}).");

        try
        {
            string actualName = serviceName;
            uint access = SERVICE_QUERY_STATUS | SERVICE_QUERY_CONFIG | SERVICE_CHANGE_CONFIG | SERVICE_START | SERVICE_STOP;
            IntPtr svc = OpenServiceW(scm, actualName, access);
            if (svc == IntPtr.Zero && serviceName.Equals("SunshineService", StringComparison.OrdinalIgnoreCase))
            {
                actualName = "SunshineSvc";
                svc = OpenServiceW(scm, actualName, access);
            }
            if (svc == IntPtr.Zero)
                return ActionResultDto.Fail($"Service '{serviceName}' was not found or access denied (Win32 error {Marshal.GetLastWin32Error()}).");

            try
            {
                switch (action)
                {
                    case "enable":
                        if (!ChangeServiceConfigW(svc, SERVICE_NO_CHANGE, SERVICE_AUTO_START, SERVICE_NO_CHANGE, null, null, IntPtr.Zero, null, null, null, null))
                            return ActionResultDto.Fail($"Failed to set {actualName} to Automatic (error {Marshal.GetLastWin32Error()}).");
                        if (QueryState(svc, out _) != 4 /* RUNNING */)
                        {
                            if (!StartServiceW(svc, 0, IntPtr.Zero))
                            {
                                int err = Marshal.GetLastWin32Error();
                                if (err != 1056 /* ERROR_SERVICE_ALREADY_RUNNING */)
                                    return ActionResultDto.Fail($"Failed to start {actualName} (error {err}).");
                            }
                            WaitForState(svc, 4, 15_000, ct);
                        }
                        return ActionResultDto.Ok($"{actualName} enabled and running.");

                    case "disable":
                        if (QueryState(svc, out _) != 1 /* STOPPED */)
                        {
                            ControlService(svc, SERVICE_CONTROL_STOP, out _);
                            WaitForState(svc, 1, 15_000, ct);
                        }
                        if (!ChangeServiceConfigW(svc, SERVICE_NO_CHANGE, SERVICE_DISABLED, SERVICE_NO_CHANGE, null, null, IntPtr.Zero, null, null, null, null))
                            return ActionResultDto.Fail($"Failed to disable {actualName} (error {Marshal.GetLastWin32Error()}).");
                        return ActionResultDto.Ok($"{actualName} stopped and disabled.");

                    case "start":
                    {
                        var (st, _, _, _) = QueryConfig(svc);
                        if (st == SERVICE_DISABLED)
                            ChangeServiceConfigW(svc, SERVICE_NO_CHANGE, SERVICE_DEMAND_START, SERVICE_NO_CHANGE, null, null, IntPtr.Zero, null, null, null, null);
                        if (QueryState(svc, out _) != 4)
                        {
                            if (!StartServiceW(svc, 0, IntPtr.Zero))
                            {
                                int err = Marshal.GetLastWin32Error();
                                if (err != 1056)
                                    return ActionResultDto.Fail($"Failed to start {actualName} (error {err}).");
                            }
                            WaitForState(svc, 4, 15_000, ct);
                        }
                        return ActionResultDto.Ok($"{actualName} started.");
                    }

                    case "stop":
                        if (QueryState(svc, out _) != 1)
                        {
                            ControlService(svc, SERVICE_CONTROL_STOP, out _);
                            WaitForState(svc, 1, 15_000, ct);
                        }
                        return ActionResultDto.Ok($"{actualName} stopped.");

                    default: // restart
                    {
                        var (st, _, _, _) = QueryConfig(svc);
                        if (st == SERVICE_DISABLED)
                            ChangeServiceConfigW(svc, SERVICE_NO_CHANGE, SERVICE_AUTO_START, SERVICE_NO_CHANGE, null, null, IntPtr.Zero, null, null, null, null);
                        if (QueryState(svc, out _) != 1)
                        {
                            ControlService(svc, SERVICE_CONTROL_STOP, out _);
                            WaitForState(svc, 1, 15_000, ct);
                        }
                        if (!StartServiceW(svc, 0, IntPtr.Zero))
                        {
                            int err = Marshal.GetLastWin32Error();
                            if (err != 1056)
                                return ActionResultDto.Fail($"Failed to restart {actualName} (error {err}).");
                        }
                        WaitForState(svc, 4, 15_000, ct);
                        return ActionResultDto.Ok($"{actualName} restarted.");
                    }
                }
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    internal static ActionResultDto SetStartType(string serviceName, string startType)
    {
        if (!OperatingSystem.IsWindows())
            return ActionResultDto.Fail("Not running on Windows.");

        uint targetStart = startType.ToLowerInvariant() switch
        {
            "automatic" or "auto" => SERVICE_AUTO_START,
            "manual" or "demand" => SERVICE_DEMAND_START,
            "disabled" => SERVICE_DISABLED,
            _ => SERVICE_NO_CHANGE
        };
        if (targetStart == SERVICE_NO_CHANGE)
            return ActionResultDto.Fail($"Invalid start type '{startType}'.");

        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero)
            return ActionResultDto.Fail($"OpenSCManager failed (error {Marshal.GetLastWin32Error()}).");

        try
        {
            string actualName = serviceName;
            IntPtr svc = OpenServiceW(scm, actualName, SERVICE_CHANGE_CONFIG);
            if (svc == IntPtr.Zero && serviceName.Equals("SunshineService", StringComparison.OrdinalIgnoreCase))
            {
                actualName = "SunshineSvc";
                svc = OpenServiceW(scm, actualName, SERVICE_CHANGE_CONFIG);
            }
            if (svc == IntPtr.Zero)
                return ActionResultDto.Fail($"Service '{serviceName}' was not found or access denied.");

            try
            {
                if (!ChangeServiceConfigW(svc, SERVICE_NO_CHANGE, targetStart, SERVICE_NO_CHANGE, null, null, IntPtr.Zero, null, null, null, null))
                    return ActionResultDto.Fail($"ChangeServiceConfig failed (error {Marshal.GetLastWin32Error()}).");

                return ActionResultDto.Ok($"{actualName} start type set to {startType}.");
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    private static uint QueryState(IntPtr hSvc, out int pid)
    {
        pid = 0;
        int sz = Marshal.SizeOf<SERVICE_STATUS_PROCESS>();
        IntPtr mem = Marshal.AllocHGlobal(sz);
        try
        {
            if (QueryServiceStatusEx(hSvc, 0 /* SC_STATUS_PROCESS_INFO */, mem, (uint)sz, out _))
            {
                var st = Marshal.PtrToStructure<SERVICE_STATUS_PROCESS>(mem);
                pid = (int)st.dwProcessId;
                return st.dwCurrentState;
            }
            return 0;
        }
        finally { Marshal.FreeHGlobal(mem); }
    }

    private static (uint StartType, string DisplayName, string BinaryPath, string StartName) QueryConfig(IntPtr hSvc)
    {
        QueryServiceConfigW(hSvc, IntPtr.Zero, 0, out uint needed);
        if (needed == 0) return (SERVICE_NO_CHANGE, string.Empty, string.Empty, string.Empty);

        IntPtr mem = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!QueryServiceConfigW(hSvc, mem, needed, out _))
                return (SERVICE_NO_CHANGE, string.Empty, string.Empty, string.Empty);

            var cfg = Marshal.PtrToStructure<QUERY_SERVICE_CONFIGW>(mem);
            return (
                cfg.dwStartType,
                Marshal.PtrToStringUni(cfg.lpDisplayName) ?? string.Empty,
                Marshal.PtrToStringUni(cfg.lpBinaryPathName) ?? string.Empty,
                Marshal.PtrToStringUni(cfg.lpServiceStartName) ?? string.Empty);
        }
        finally { Marshal.FreeHGlobal(mem); }
    }

    private static void WaitForState(IntPtr hSvc, uint desiredState, int timeoutMs, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs && !ct.IsCancellationRequested)
        {
            if (QueryState(hSvc, out _) == desiredState)
                return;
            Thread.Sleep(200);
        }
    }

    private static string MapState(uint state) => state switch
    {
        1 => "Stopped",
        2 => "Starting",
        3 => "Stopping",
        4 => "Running",
        5 => "ContinuePending",
        6 => "PausePending",
        7 => "Paused",
        _ => "Unknown"
    };

    private static string MapStartType(uint startType) => startType switch
    {
        0 => "Boot",
        1 => "System",
        2 => "Automatic",
        3 => "Manual",
        4 => "Disabled",
        _ => "Unknown"
    };

    private static ServiceStatusDto NotFoundDto(string name) => new()
    {
        RequestedName = name,
        ActualName = name,
        DisplayName = name,
        Status = "NotFound",
        StartType = "Unknown",
        Scope = "system",
        Exists = false
    };
}
