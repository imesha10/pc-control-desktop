using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using PcControlDesktop.Models;

namespace PcControlDesktop.Services;

public sealed record ServicesQueryResult(bool Success, string Message, List<RemoteServiceStatus> Services);
public sealed record ScriptServicesQueryResult(bool Success, string Message, List<RemoteScriptServiceStatus> Scripts);
public sealed record AuthorizedKeysQueryResult(bool Success, string Message, RemoteSshdInfo? Info);
public sealed record PortScanQueryResult(bool Success, string Message, List<DiscoveredRemotePort> Ports);
public sealed record RemoteDirectoryResult(bool Success, string Message, RemoteDirectoryListing? Listing);
public sealed record ScriptAnalyzeQueryResult(bool Success, string Message, ScriptAutoDetectResult? Analysis);
public sealed record RunningAppsQueryResult(bool Success, string Message, List<DiscoveredRunningApp> Apps);

public sealed partial class RemoteServicesController
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly AgentClient _agentClient;

    public RemoteServicesController(AgentClient? agentClient = null)
    {
        _agentClient = agentClient ?? AgentClient.Shared;
    }

    private static (string ServiceName, string Scope) ParseServiceScope(string rawName, string? explicitScope = null)
    {
        string trimmed = (rawName ?? string.Empty).Trim();
        if (trimmed.StartsWith("user:", StringComparison.OrdinalIgnoreCase))
            return (trimmed[5..].Trim(), "user");
        return (trimmed, explicitScope?.Trim() ?? string.Empty);
    }

    [GeneratedRegex(@"^[A-Za-z0-9._\-:$@ ]{1,128}$")]
    private static partial Regex SafeServiceNameRegex();

    public static bool IsSafeServiceName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && SafeServiceNameRegex().IsMatch(name.Trim());

    public static string ResolveEffectiveScriptCommand(ManagedScriptService service, string? overrideScriptFile = null)
    {
        string? scriptChoice = !string.IsNullOrWhiteSpace(overrideScriptFile)
            ? overrideScriptFile.Trim()
            : (!string.IsNullOrWhiteSpace(service.SelectedScript) ? service.SelectedScript.Trim() : null);

        if (!string.IsNullOrWhiteSpace(scriptChoice) && service.StartCommand.Contains("{script}", StringComparison.Ordinal))
        {
            return service.StartCommand.Replace("{script}", scriptChoice, StringComparison.Ordinal);
        }

        if (!string.IsNullOrWhiteSpace(scriptChoice) && !string.IsNullOrWhiteSpace(service.ScriptGlob))
        {
            if (scriptChoice.EndsWith(".sh", StringComparison.OrdinalIgnoreCase))
                return $"bash \"{scriptChoice}\"";
            return scriptChoice.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)
                ? $"pwsh -NoProfile -ExecutionPolicy Bypass -File \"{scriptChoice}\""
                : $"cmd.exe /c \"{scriptChoice}\"";
        }

        return service.StartCommand;
    }

    // -------------------------------------------------------------------------
    // Windows Services
    // -------------------------------------------------------------------------

    public async Task<ServicesQueryResult> GetWindowsServicesStatusAsync(
        PcProfile profile,
        IReadOnlyList<ManagedWindowsService> entries,
        CancellationToken ct)
    {
        if (entries.Count == 0)
            return new ServicesQueryResult(true, "No services configured.", []);

        if (profile.UseAgent)
            return await _agentClient.GetServicesStatusAsync(profile, entries, ct);

        if (await new PowerController(_agentClient).ResolveRemoteOsAsync(profile, ct) == RemoteOsKind.Linux)
            return await GetLinuxServicesStatusAsync(profile, entries, ct);

        string namesLiteral = string.Join(",",
            entries.Select(e => $"'{PowerController.EscapePsSingleQuoted(e.ServiceName.Trim())}'"));

        string script = $@"
$ProgressPreference = 'SilentlyContinue'
$names = @({namesLiteral})
$results = foreach ($req in $names) {{
    $svc = Get-Service -Name $req -ErrorAction SilentlyContinue
    if (-not $svc -and $req -eq 'SunshineService') {{
        $svc = Get-Service -Name 'SunshineSvc' -ErrorAction SilentlyContinue
    }}
    if ($svc) {{
        $cim = Get-CimInstance -ClassName Win32_Service -Filter (""Name='"" + ($svc.Name -replace ""'"",""''"") + ""'"") -ErrorAction SilentlyContinue
        $startType = if ($cim -and $cim.StartMode) {{
            if ($cim.StartMode -eq 'Auto') {{ 'Automatic' }} else {{ [string]$cim.StartMode }}
        }} else {{
            [string]$svc.StartType
        }}
        [PSCustomObject]@{{
            RequestedName = $req
            ActualName    = [string]$svc.Name
            DisplayName   = [string]$svc.DisplayName
            Status        = [string]$svc.Status
            StartType     = $startType
            Exists        = $true
        }}
    }} else {{
        [PSCustomObject]@{{
            RequestedName = $req
            ActualName    = $req
            DisplayName   = $req
            Status        = 'NotFound'
            StartType     = 'Unknown'
            Exists        = $false
        }}
    }}
}}
ConvertTo-Json -InputObject @($results) -Compress
";

        var (ok, stdOut, err) = await PowerController.RunRemotePowerShellAsync(profile, script, 16, ct);
        if (!ok)
            return new ServicesQueryResult(false, err, []);

        try
        {
            var parsed = JsonSerializer.Deserialize<List<RemoteServiceStatus>>(
                PowerController.ExtractJsonArray(stdOut), JsonOptions) ?? [];
            return new ServicesQueryResult(true, "Windows services refreshed.", parsed);
        }
        catch (Exception ex)
        {
            return new ServicesQueryResult(false, $"Could not parse service status: {ex.Message}", []);
        }
    }

    public async Task<ServicesQueryResult> ListAllRemoteServicesAsync(PcProfile profile, CancellationToken ct)
    {
        if (profile.UseAgent)
            return await _agentClient.ListAllServicesAsync(profile, ct);

        if (await new PowerController(_agentClient).ResolveRemoteOsAsync(profile, ct) == RemoteOsKind.Linux)
            return await ListAllLinuxServicesAsync(profile, ct);

        const string script = @"
$ProgressPreference = 'SilentlyContinue'
$svcs = Get-CimInstance -ClassName Win32_Service |
    Sort-Object DisplayName |
    ForEach-Object {
        [PSCustomObject]@{
            RequestedName = [string]$_.Name
            ActualName    = [string]$_.Name
            DisplayName   = [string]$_.DisplayName
            Status        = [string]$_.State
            StartType     = if ($_.StartMode -eq 'Auto') { 'Automatic' } else { [string]$_.StartMode }
            Exists        = $true
        }
    }
ConvertTo-Json -InputObject @($svcs) -Compress
";

        var (ok, stdOut, err) = await PowerController.RunRemotePowerShellAsync(profile, script, 22, ct);
        if (!ok)
            return new ServicesQueryResult(false, err, []);

        try
        {
            var parsed = JsonSerializer.Deserialize<List<RemoteServiceStatus>>(
                PowerController.ExtractJsonArray(stdOut), JsonOptions) ?? [];
            return new ServicesQueryResult(true, $"Found {parsed.Count} remote services.", parsed);
        }
        catch (Exception ex)
        {
            return new ServicesQueryResult(false, $"Could not parse remote services: {ex.Message}", []);
        }
    }

    public async Task<CommandResult> EnableServiceAsync(PcProfile profile, string serviceName, CancellationToken ct)
    {
        if (!IsSafeServiceName(serviceName))
            return new CommandResult(false, $"Invalid service name: '{serviceName}'.");

        if (profile.UseAgent)
        {
            var (clean, scope) = ParseServiceScope(serviceName);
            return await _agentClient.ControlServiceAsync(profile, clean, "enable", scope, ct);
        }

        if (await new PowerController(_agentClient).ResolveRemoteOsAsync(profile, ct) == RemoteOsKind.Linux)
            return await ControlLinuxServiceAsync(profile, serviceName, "enable", ct);

        string esc = PowerController.EscapePsSingleQuoted(serviceName.Trim());
        string script = $@"
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$name = '{esc}'
$svc = Get-Service -Name $name -ErrorAction SilentlyContinue
if (-not $svc -and $name -eq 'SunshineService') {{ $svc = Get-Service -Name 'SunshineSvc' -ErrorAction SilentlyContinue }}
if (-not $svc) {{ throw ""Service '$name' was not found on the remote PC."" }}
Set-Service -Name $svc.Name -StartupType Automatic
if ($svc.Status -ne 'Running') {{
    Start-Service -Name $svc.Name
    $svc.WaitForStatus('Running', [TimeSpan]::FromSeconds(15))
}}
Write-Output ""$($svc.Name) enabled and running.""
";
        return await PowerController.RunRemotePowerShellOutcomeAsync(profile, script, 25, $"{serviceName} enabled and running.", ct);
    }

    public async Task<CommandResult> DisableServiceAsync(PcProfile profile, string serviceName, CancellationToken ct)
    {
        if (!IsSafeServiceName(serviceName))
            return new CommandResult(false, $"Invalid service name: '{serviceName}'.");

        if (profile.UseAgent)
        {
            var (clean, scope) = ParseServiceScope(serviceName);
            return await _agentClient.ControlServiceAsync(profile, clean, "disable", scope, ct);
        }

        if (await new PowerController(_agentClient).ResolveRemoteOsAsync(profile, ct) == RemoteOsKind.Linux)
            return await ControlLinuxServiceAsync(profile, serviceName, "disable", ct);

        string esc = PowerController.EscapePsSingleQuoted(serviceName.Trim());
        string script = $@"
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$name = '{esc}'
$svc = Get-Service -Name $name -ErrorAction SilentlyContinue
if (-not $svc -and $name -eq 'SunshineService') {{ $svc = Get-Service -Name 'SunshineSvc' -ErrorAction SilentlyContinue }}
if (-not $svc) {{ throw ""Service '$name' was not found on the remote PC."" }}
if ($svc.Status -ne 'Stopped') {{
    Stop-Service -Name $svc.Name -Force
    $svc.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(15))
}}
Set-Service -Name $svc.Name -StartupType Disabled
Write-Output ""$($svc.Name) stopped and disabled.""
";
        return await PowerController.RunRemotePowerShellOutcomeAsync(profile, script, 25, $"{serviceName} stopped and disabled.", ct);
    }

    public async Task<CommandResult> RestartServiceAsync(PcProfile profile, string serviceName, CancellationToken ct)
    {
        if (!IsSafeServiceName(serviceName))
            return new CommandResult(false, $"Invalid service name: '{serviceName}'.");

        if (profile.UseAgent)
        {
            var (clean, scope) = ParseServiceScope(serviceName);
            return await _agentClient.ControlServiceAsync(profile, clean, "restart", scope, ct);
        }

        if (await new PowerController(_agentClient).ResolveRemoteOsAsync(profile, ct) == RemoteOsKind.Linux)
            return await ControlLinuxServiceAsync(profile, serviceName, "restart", ct);

        string esc = PowerController.EscapePsSingleQuoted(serviceName.Trim());
        string script = $@"
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$name = '{esc}'
$svc = Get-Service -Name $name -ErrorAction SilentlyContinue
if (-not $svc -and $name -eq 'SunshineService') {{ $svc = Get-Service -Name 'SunshineSvc' -ErrorAction SilentlyContinue }}
if (-not $svc) {{ throw ""Service '$name' was not found on the remote PC."" }}
$cim = Get-CimInstance -ClassName Win32_Service -Filter (""Name='"" + ($svc.Name -replace ""'"",""''"") + ""'"") -ErrorAction SilentlyContinue
if ($cim -and $cim.StartMode -eq 'Disabled') {{
    Set-Service -Name $svc.Name -StartupType Automatic
}}
Restart-Service -Name $svc.Name -Force
$svc.WaitForStatus('Running', [TimeSpan]::FromSeconds(15))
Write-Output ""$($svc.Name) restarted.""
";
        return await PowerController.RunRemotePowerShellOutcomeAsync(profile, script, 25, $"{serviceName} restarted.", ct);
    }

    public async Task<CommandResult> SetServiceStartTypeAsync(
        PcProfile profile,
        string serviceName,
        string startType,
        string scope = "",
        CancellationToken ct = default)
    {
        if (!IsSafeServiceName(serviceName))
            return new CommandResult(false, $"Invalid service name: '{serviceName}'.");

        var (clean, resolvedScope) = ParseServiceScope(serviceName, scope);
        if (profile.UseAgent)
            return await _agentClient.SetServiceStartTypeAsync(profile, clean, startType, resolvedScope, ct);

        if (await new PowerController(_agentClient).ResolveRemoteOsAsync(profile, ct) == RemoteOsKind.Linux)
        {
            string ctl = resolvedScope.Equals("user", StringComparison.OrdinalIgnoreCase)
                ? "systemctl --user"
                : "sudo -n /usr/bin/systemctl";
            string esc = PowerController.EscapeBashSingleQuoted(clean);
            string verb = startType.Equals("Automatic", StringComparison.OrdinalIgnoreCase) ? "enable" : "disable";
            return await PowerController.RunRemoteBashOutcomeAsync(
                profile,
                $"set -euo pipefail; {ctl} {verb} '{esc}'",
                16,
                $"{clean} startup type set to {startType}.",
                ct);
        }

        string psStart = startType.Trim() switch
        {
            "Automatic" or "Auto" => "Automatic",
            "Disabled" => "Disabled",
            _ => "Manual"
        };
        string svcEsc = PowerController.EscapePsSingleQuoted(clean);
        string ps = $"$ErrorActionPreference='Stop'; Set-Service -Name '{svcEsc}' -StartupType {psStart}; Write-Output '{svcEsc} startup type set to {psStart}.'";
        return await PowerController.RunRemotePowerShellOutcomeAsync(profile, ps, 16, $"{clean} startup type set to {psStart}.", ct);
    }

    // -------------------------------------------------------------------------
    // Apps & Background Script Servers (InferZero, SillyTavern, custom scripts)
    // -------------------------------------------------------------------------

    public async Task<ScriptServicesQueryResult> GetScriptServicesStatusAsync(
        PcProfile profile,
        IReadOnlyList<ManagedScriptService> scripts,
        CancellationToken ct)
    {
        if (scripts.Count == 0)
            return new ScriptServicesQueryResult(true, "No app/script launchers configured.", []);

        if (profile.UseAgent)
            return await _agentClient.GetScriptStatusesAsync(profile, scripts, ct);

        if (await new PowerController(_agentClient).ResolveRemoteOsAsync(profile, ct) == RemoteOsKind.Linux)
            return await GetLinuxScriptServicesStatusAsync(profile, scripts, ct);

        string specBlocks = string.Join(",\n", scripts.Select(s =>
        {
            string effCmd = ResolveEffectiveScriptCommand(s);
            string scriptPath = ScriptOptionParser.ExtractScriptFilePath(s.WorkingDirectory, effCmd) ?? string.Empty;
            string safeId = SanitizeSafeFileToken(s.Id);
            return $@"
[PSCustomObject]@{{
    id         = '{PowerController.EscapePsSingleQuoted(s.Id)}'
    safeId     = '{PowerController.EscapePsSingleQuoted(safeId)}'
    workDir    = '{PowerController.EscapePsSingleQuoted(s.WorkingDirectory)}'
    glob       = '{PowerController.EscapePsSingleQuoted(s.ScriptGlob)}'
    scriptPath = '{PowerController.EscapePsSingleQuoted(scriptPath)}'
    procName   = '{PowerController.EscapePsSingleQuoted(s.ProcessName)}'
    cmdMatch   = '{PowerController.EscapePsSingleQuoted(s.ProcessCommandMatch)}'
    healthUrl  = '{PowerController.EscapePsSingleQuoted(s.LocalHealthUrl)}'
    propsUrl   = '{PowerController.EscapePsSingleQuoted(s.LocalPropsUrl)}'
}}";
        }));

        string ps = $@"
$ProgressPreference = 'SilentlyContinue'
function Resolve-UserPath([string]$p) {{
    if ([string]::IsNullOrWhiteSpace($p)) {{ return $env:USERPROFILE }}
    $expanded = [Environment]::ExpandEnvironmentVariables($p.Trim())
    if ($expanded -eq '~') {{ return $env:USERPROFILE }}
    if ($expanded.StartsWith('~/') -or $expanded.StartsWith('~\')) {{
        return Join-Path $env:USERPROFILE $expanded.Substring(2)
    }}
    return $expanded
}}
$allProcs = Get-CimInstance -ClassName Win32_Process -ErrorAction SilentlyContinue
$listenByPid = @{{}}
Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue |
    Where-Object {{ $_.OwningProcess -gt 4 -and $_.LocalPort -lt 49152 }} |
    Sort-Object LocalPort | ForEach-Object {{
        $op = [int]$_.OwningProcess
        if (-not $listenByPid.ContainsKey($op)) {{ $listenByPid[$op] = [int]$_.LocalPort }}
    }}
$specs = @(
{specBlocks}
)
$results = foreach ($spec in $specs) {{
    $targetName = $spec.procName.Trim()
    if ($targetName -and -not $targetName.EndsWith('.exe', [StringComparison]::OrdinalIgnoreCase)) {{
        $targetExe = ""$targetName.exe""
    }} else {{
        $targetExe = $targetName
    }}
    $matched = @($allProcs | Where-Object {{
        $nameOk = [string]::IsNullOrWhiteSpace($targetExe) -or ($_.Name -ieq $targetExe)
        $cmdOk = [string]::IsNullOrWhiteSpace($spec.cmdMatch) -or ($_.CommandLine -and $_.CommandLine.IndexOf($spec.cmdMatch, [StringComparison]::OrdinalIgnoreCase) -ge 0)
        $nameOk -and $cmdOk
    }})
    $pids = @($matched | ForEach-Object {{ [int]$_.ProcessId }})
    $running = ($pids.Count -gt 0)
    $listenPort = 0
    foreach ($pidItem in $pids) {{
        if ($listenByPid.ContainsKey($pidItem)) {{ $listenPort = $listenByPid[$pidItem]; break }}
    }}
    $healthOk = $null
    $loadedModel = ''
    $ctxLen = 0
    $detail = ''

    $effectiveHealthUrl = $spec.healthUrl
    if ([string]::IsNullOrWhiteSpace($effectiveHealthUrl) -and $listenPort -gt 0) {{
        $effectiveHealthUrl = ""http://127.0.0.1:$listenPort""
    }}

    if ($running -and -not [string]::IsNullOrWhiteSpace($effectiveHealthUrl)) {{
        try {{
            $h = Invoke-RestMethod -Uri $effectiveHealthUrl -Method Get -TimeoutSec 2 -ErrorAction Stop
            $healthOk = $true
            if ($h -and $h.status) {{ $detail = ""Health: $($h.status)"" }}
        }} catch {{
            try {{
                $wr = Invoke-WebRequest -Uri $effectiveHealthUrl -Method Get -TimeoutSec 1 -UseBasicParsing -ErrorAction Stop
                if ($wr.StatusCode -lt 500) {{ $healthOk = $true }}
            }} catch {{
                $healthOk = $false
                $detail = 'Process running (warming up)'
            }}
        }}
    }}
    if ($running -and -not [string]::IsNullOrWhiteSpace($spec.propsUrl)) {{
        try {{
            $pr = Invoke-RestMethod -Uri $spec.propsUrl -Method Get -TimeoutSec 2 -ErrorAction Stop
            if ($pr.model) {{ $loadedModel = [string]$pr.model }}
            if ($pr.n_ctx) {{ $ctxLen = [int]$pr.n_ctx }}
        }} catch {{}}
    }}

    $discovered = @()
    if (-not [string]::IsNullOrWhiteSpace($spec.glob)) {{
        $dir = Resolve-UserPath $spec.workDir
        if (Test-Path -LiteralPath $dir) {{
            $discovered = @(Get-ChildItem -LiteralPath $dir -Filter $spec.glob -File -ErrorAction SilentlyContinue | Sort-Object Name | ForEach-Object {{ $_.Name }})
        }}
    }}

    $metaScanned = $false
    $metaHeader = ''
    if (-not [string]::IsNullOrWhiteSpace($spec.scriptPath)) {{
        try {{
            $resolvedScript = Resolve-UserPath $spec.scriptPath
            if (Test-Path -LiteralPath $resolvedScript -PathType Leaf) {{
                $metaScanned = $true
                $hdrLines = @(Get-Content -LiteralPath $resolvedScript -TotalCount 200 -ErrorAction SilentlyContinue)
                $hdrText = $hdrLines -join ""`n""
                if ($hdrText.IndexOf('@pccontrol:', [StringComparison]::OrdinalIgnoreCase) -ge 0) {{
                    $metaHeader = if ($hdrText.Length -gt 16384) {{ $hdrText.Substring(0, 16384) }} else {{ $hdrText }}
                }}
            }}
        }} catch {{}}
    }}

    $appliedOpts = @{{}}
    if ($running) {{
        try {{
            $optsFile = Join-Path (Join-Path $env:TEMP 'pccontrol-logs') ($spec.safeId + '.opts.json')
            if (Test-Path -LiteralPath $optsFile -PathType Leaf) {{
                $rawOpts = Get-Content -LiteralPath $optsFile -Raw -ErrorAction SilentlyContinue
                if (-not [string]::IsNullOrWhiteSpace($rawOpts)) {{
                    $parsedOpts = ConvertFrom-Json -InputObject $rawOpts -ErrorAction SilentlyContinue
                    if ($parsedOpts) {{
                        foreach ($prop in $parsedOpts.PSObject.Properties) {{
                            $appliedOpts[$prop.Name] = [string]$prop.Value
                        }}
                    }}
                }}
            }}
        }} catch {{}}
    }}

    [PSCustomObject]@{{
        id                    = $spec.id
        running               = $running
        pids                  = $pids
        listeningPort         = $listenPort
        healthOk              = $healthOk
        loadedModel           = $loadedModel
        contextLength         = $ctxLen
        detail                = $detail
        discoveredScripts     = $discovered
        scriptMetadataScanned = $metaScanned
        scriptMetadataHeader  = $metaHeader
        appliedOptionValues   = $appliedOpts
    }}
}}
ConvertTo-Json -InputObject @($results) -Depth 5 -Compress
";

        var (ok, stdOut, err) = await PowerController.RunRemotePowerShellAsync(profile, ps, 20, ct);
        if (!ok)
            return new ScriptServicesQueryResult(false, err, []);

        try
        {
            var parsed = JsonSerializer.Deserialize<List<RemoteScriptServiceStatus>>(
                PowerController.ExtractJsonArray(stdOut), JsonOptions) ?? [];
            FinalizeParsedScriptStatuses(parsed);
            return new ScriptServicesQueryResult(true, "App launchers refreshed.", parsed);
        }
        catch (Exception ex)
        {
            return new ScriptServicesQueryResult(false, $"Could not parse script status: {ex.Message}", []);
        }
    }

    internal static string SanitizeSafeFileToken(string raw)
    {
        string cleaned = Regex.Replace(raw ?? "script", @"[^A-Za-z0-9._\-]", "_");
        return string.IsNullOrWhiteSpace(cleaned) ? "script" : cleaned;
    }

    public static string BuildScriptWrapperBatContent(
        string workingDirectory,
        string commandLine,
        IReadOnlyDictionary<string, string>? optionValues = null)
    {
        // Set PYTHONUNBUFFERED=1 and PYTHONIOENCODING=utf-8 so Python-based apps (ComfyUI,
        // FastAPI, uvicorn, Gradio, PyTorch scripts) flush stdout line-by-line in real time
        // when redirected to the PC Control captured log instead of block-buffering 8 KB chunks.
        var lines = new List<string>
        {
            "@echo off",
            "set \"PYTHONUNBUFFERED=1\"",
            "set \"PYTHONIOENCODING=utf-8\""
        };
        if (optionValues is { Count: > 0 })
            lines.AddRange(ScriptOptionParser.BuildWindowsBatchEnvLines(optionValues));
        lines.Add($"cd /d \"{workingDirectory}\"");
        lines.Add(commandLine);
        lines.Add(string.Empty);
        return string.Join("\r\n", lines);
    }

    public async Task<CommandResult> StartScriptServiceAsync(
        PcProfile profile,
        ManagedScriptService service,
        string? overrideScriptFile,
        CancellationToken ct)
    {
        if (profile.UseAgent)
            return await _agentClient.StartScriptAsync(profile, service, overrideScriptFile, ct);

        if (await new PowerController(_agentClient).ResolveRemoteOsAsync(profile, ct) == RemoteOsKind.Linux)
            return await StartLinuxScriptServiceAsync(profile, service, overrideScriptFile, ct);

        var launchOptions = ScriptOptionParser.ResolveLaunchOptions(service);
        string baseCommand = ResolveEffectiveScriptCommand(service, overrideScriptFile);
        string effectiveCommand = ScriptOptionParser.AppendCliOptionArgs(baseCommand, service, isLinux: false);
        string workDirEsc = PowerController.EscapePsSingleQuoted(service.WorkingDirectory);
        string cmdEsc = PowerController.EscapePsSingleQuoted(effectiveCommand);
        string safeId = SanitizeSafeFileToken(service.Id);
        string labelEsc = PowerController.EscapePsSingleQuoted(service.DisplayName);

        var batchEnvLines = ScriptOptionParser.BuildWindowsBatchEnvLines(launchOptions);
        string envBatB64 = batchEnvLines.Count > 0
            ? Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(string.Join("\r\n", batchEnvLines)))
            : string.Empty;
        string optsJsonB64 = launchOptions.Count > 0
            ? Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(launchOptions)))
            : string.Empty;

        // Launches via a clean per-launcher .cmd wrapper inside a one-shot user Scheduled Task
        // (Interactive if user session is logged on, S4U fallback if pre-login).
        // This avoids WMI Win32_Process.Create's Session-0 / WmiPrvSE reparse-point sandbox
        // ([WinError 448] untrusted mount point on Python .venv / PyTorch XPU / CUDA) AND avoids
        // cmd.exe /c nested quote stripping on filenames with spaces.
        string ps = $@"
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
function Resolve-UserPath([string]$p) {{
    if ([string]::IsNullOrWhiteSpace($p)) {{ return $env:USERPROFILE }}
    $expanded = [Environment]::ExpandEnvironmentVariables($p.Trim())
    if ($expanded -eq '~') {{ return $env:USERPROFILE }}
    if ($expanded.StartsWith('~/') -or $expanded.StartsWith('~\')) {{
        return Join-Path $env:USERPROFILE $expanded.Substring(2)
    }}
    return $expanded
}}
$dir = Resolve-UserPath '{workDirEsc}'
if (-not (Test-Path -LiteralPath $dir)) {{
    throw ""Working directory not found: $dir""
}}

$logDir = Join-Path $env:TEMP 'pccontrol-logs'
New-Item -ItemType Directory -Path $logDir -Force | Out-Null
$wrapCmd = Join-Path $logDir '{safeId}.cmd'
$logFile = Join-Path $logDir '{safeId}.log'
$optsFile = Join-Path $logDir '{safeId}.opts.json'
Remove-Item -LiteralPath $logFile -Force -ErrorAction SilentlyContinue

$cmdLine = '{cmdEsc}'
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$envBatB64 = '{envBatB64}'
$optsJsonB64 = '{optsJsonB64}'
if ($optsJsonB64) {{
    [System.IO.File]::WriteAllText($optsFile, [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($optsJsonB64)), $utf8NoBom)
}} else {{
    Remove-Item -LiteralPath $optsFile -Force -ErrorAction SilentlyContinue
}}

$batLines = New-Object System.Collections.Generic.List[string]
$batLines.Add('@echo off')
$batLines.Add('set ""PYTHONUNBUFFERED=1""')
$batLines.Add('set ""PYTHONIOENCODING=utf-8""')
if ($envBatB64) {{
    $envBlock = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($envBatB64))
    foreach ($el in ($envBlock -split ""`r?`n"")) {{
        if (-not [string]::IsNullOrWhiteSpace($el)) {{ $batLines.Add($el) }}
    }}
}}
$batLines.Add(""cd /d `""$dir`"""")
$batLines.Add($cmdLine)
$batContent = $batLines -join ""`r`n""
[System.IO.File]::WriteAllText($wrapCmd, $batContent + ""`r`n"", $utf8NoBom)

$hasInteractive = $false
try {{
    $q = (& quser.exe 2>$null) -join ""`n""
    $hasInteractive = ($q -match 'console' -and $q -match 'Active')
}} catch {{}}

$tag = [Guid]::NewGuid().ToString('N').Substring(0, 8)
$taskName = ""PcControlLaunch_{safeId}_$tag""
$curUser = [Security.Principal.WindowsIdentity]::GetCurrent().Name
$q = [string][char]34
$cmdArg = '/d /s /c ' + $q + $q + $wrapCmd + $q + ' > ' + $q + $logFile + $q + ' 2>&1' + $q
$psRun = 'Start-Process -FilePath cmd.exe -ArgumentList ' + $q + $cmdArg.Replace($q, '`' + $q) + $q + ' -WorkingDirectory ' + $q + $dir + $q + ' -WindowStyle Hidden'
$psRunB64 = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($psRun))
$act = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument ""-NoProfile -WindowStyle Hidden -EncodedCommand $psRunB64"" -WorkingDirectory $dir
$logonType = if ($hasInteractive) {{ 'Interactive' }} else {{ 'S4U' }}
$prin = New-ScheduledTaskPrincipal -UserId $curUser -LogonType $logonType -RunLevel Highest
$sett = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Hours 0)
Register-ScheduledTask -TaskName $taskName -Action $act -Principal $prin -Settings $sett -Force | Out-Null
try {{
    Start-ScheduledTask -TaskName $taskName
    Start-Sleep -Milliseconds 900
}} finally {{
    Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
}}
Write-Output ""Started {labelEsc} in user session ($logonType).""
";
        return await PowerController.RunRemotePowerShellOutcomeAsync(profile, ps, 22, $"Started {service.DisplayName}.", ct);
    }

    public async Task<CommandResult> StopScriptServiceAsync(
        PcProfile profile,
        ManagedScriptService service,
        CancellationToken ct)
    {
        if (profile.UseAgent)
            return await _agentClient.StopScriptAsync(profile, service, ct);

        if (await new PowerController(_agentClient).ResolveRemoteOsAsync(profile, ct) == RemoteOsKind.Linux)
            return await StopLinuxScriptServiceAsync(profile, service, ct);

        string safeId = SanitizeSafeFileToken(service.Id);
        string labelEsc = PowerController.EscapePsSingleQuoted(service.DisplayName);
        string ps;
        if (!string.IsNullOrWhiteSpace(service.StopCommand))
        {
            string workDirEsc = PowerController.EscapePsSingleQuoted(service.WorkingDirectory);
            string stopEsc = PowerController.EscapePsSingleQuoted(service.StopCommand);
            ps = $@"
$ErrorActionPreference = 'Continue'
$ProgressPreference = 'SilentlyContinue'
$dir = [Environment]::ExpandEnvironmentVariables('{workDirEsc}')
if ($dir.StartsWith('~/') -or $dir.StartsWith('~\')) {{ $dir = Join-Path $env:USERPROFILE $dir.Substring(2) }}
if (Test-Path -LiteralPath $dir) {{ Set-Location -LiteralPath $dir }}
& cmd.exe /d /c '{stopEsc}' 2>&1 | Out-Null
$global:LASTEXITCODE = 0
Remove-Item -LiteralPath (Join-Path (Join-Path $env:TEMP 'pccontrol-logs') '{safeId}.opts.json') -Force -ErrorAction SilentlyContinue
Write-Output ""Stopped {labelEsc}.""
";
        }
        else
        {
            string procEsc = PowerController.EscapePsSingleQuoted(service.ProcessName.Trim());
            string matchEsc = PowerController.EscapePsSingleQuoted(service.ProcessCommandMatch.Trim());
            ps = $@"
$ErrorActionPreference = 'Continue'
$ProgressPreference = 'SilentlyContinue'
$target = '{procEsc}'
if ($target -and -not $target.EndsWith('.exe', [StringComparison]::OrdinalIgnoreCase)) {{ $target = ""$target.exe"" }}
$cmdMatch = '{matchEsc}'
$wrapMarker = '{safeId}.cmd'

$allProcs = @(Get-CimInstance -ClassName Win32_Process -ErrorAction SilentlyContinue)
$procs = @($allProcs | Where-Object {{
    ($target -and $_.Name -ieq $target -and (
        [string]::IsNullOrWhiteSpace($cmdMatch) -or
        ($_.CommandLine -and $_.CommandLine.IndexOf($cmdMatch, [StringComparison]::OrdinalIgnoreCase) -ge 0)
    )) -or ($_.CommandLine -and $_.CommandLine.IndexOf($wrapMarker, [StringComparison]::OrdinalIgnoreCase) -ge 0)
}})

if ($procs.Count -eq 0) {{
    Remove-Item -LiteralPath (Join-Path (Join-Path $env:TEMP 'pccontrol-logs') '{safeId}.opts.json') -Force -ErrorAction SilentlyContinue
    Write-Output ""{labelEsc} is already stopped.""
}} else {{
    $targetPids = @($procs | ForEach-Object {{ [int]$_.ProcessId }} | Sort-Object -Unique)
    foreach ($pidVal in $targetPids) {{
        try {{ & taskkill.exe /T /F /PID $pidVal 2>&1 | Out-Null }} catch {{}}
        Stop-Process -Id $pidVal -Force -ErrorAction SilentlyContinue
    }}
    $global:LASTEXITCODE = 0

    # Wait up to 8 seconds for heavy GPU/VRAM or venv-child teardown (e.g. PyTorch XPU/CUDA, LLMs)
    # checking HasExited so a terminating process does not trigger a false error toast.
    $deadline = [DateTime]::UtcNow.AddSeconds(8)
    $retried = $false
    $survivors = @()
    while ($true) {{
        $survivors = @($targetPids | Where-Object {{
            $gp = Get-Process -Id $_ -ErrorAction SilentlyContinue
            if (-not $gp) {{ $false }}
            else {{
                try {{ -not $gp.HasExited }} catch {{ $true }}
            }}
        }})
        if ($survivors.Count -eq 0) {{ break }}
        if ([DateTime]::UtcNow -ge $deadline) {{ break }}
        if (-not $retried -and ([DateTime]::UtcNow -ge $deadline.AddSeconds(-5))) {{
            $retried = $true
            foreach ($sPid in $survivors) {{
                try {{ & taskkill.exe /T /F /PID $sPid 2>&1 | Out-Null }} catch {{}}
                Stop-Process -Id $sPid -Force -ErrorAction SilentlyContinue
            }}
            $global:LASTEXITCODE = 0
        }}
        Start-Sleep -Milliseconds 250
    }}

    if ($survivors.Count -gt 0) {{
        throw ""Could not stop {labelEsc} (PID $($survivors -join ', ') did not exit within 8s).""
    }}
    Remove-Item -LiteralPath (Join-Path (Join-Path $env:TEMP 'pccontrol-logs') '{safeId}.opts.json') -Force -ErrorAction SilentlyContinue
    Write-Output ""Stopped $($targetPids.Count) process(es) for {labelEsc}.""
}}
";
        }

        return await PowerController.RunRemotePowerShellOutcomeAsync(profile, ps, 26, $"Stopped {service.DisplayName}.", ct);
    }

    public async Task<CommandResult> GetScriptLogTailAsync(
        PcProfile profile,
        ManagedScriptService service,
        int tailLines,
        CancellationToken ct)
    {
        if (profile.UseAgent)
        {
            var target = new ConsoleTargetRequest(
                Key: $"script:{service.Id}",
                DisplayName: service.DisplayName,
                ScriptService: service,
                ProcessName: service.ProcessName,
                ProcessCommandMatch: service.ProcessCommandMatch,
                WorkingDirectory: service.WorkingDirectory);
            var resolved = await _agentClient.ResolveConsoleAsync(profile, target, ct);
            if (!resolved.Success || resolved.Source is null)
                return new CommandResult(false, resolved.Message);
            if (resolved.Source.Kind == ConsoleSourceKind.Unavailable)
                return new CommandResult(true, "(No log output captured yet. Click Start on this launcher to capture stdout & stderr.)");

            var captured = new List<string>();
            using var burstCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            burstCts.CancelAfter(TimeSpan.FromMilliseconds(900));
            try
            {
                await _agentClient.StreamConsoleAsync(profile, resolved.Source, evt =>
                {
                    if (evt.Kind == ConsoleStreamEventKind.AppendLine)
                        captured.Add(evt.Text);
                    else if (evt.Kind == ConsoleStreamEventKind.ReplaceLastLine && captured.Count > 0)
                        captured[^1] = evt.Text;
                }, burstCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }

            int maxLines = Math.Clamp(tailLines, 10, 200);
            var tail = captured.Count > maxLines ? captured.GetRange(captured.Count - maxLines, maxLines) : captured;
            return new CommandResult(true, tail.Count == 0 ? "(Log file is currently empty.)" : string.Join(Environment.NewLine, tail));
        }

        if (await new PowerController(_agentClient).ResolveRemoteOsAsync(profile, ct) == RemoteOsKind.Linux)
            return await GetLinuxScriptLogTailAsync(profile, service, tailLines, ct);

        string safeId = SanitizeSafeFileToken(service.Id);
        int lines = Math.Clamp(tailLines, 10, 200);
        string ps = $@"
$ProgressPreference = 'SilentlyContinue'
$logFile = Join-Path (Join-Path $env:TEMP 'pccontrol-logs') '{safeId}.log'
if (-not (Test-Path -LiteralPath $logFile)) {{
    Write-Output '(No log output captured yet. Click Start on this launcher to capture stdout & stderr.)'
}} else {{
    Get-Content -LiteralPath $logFile -Tail {lines} -ErrorAction SilentlyContinue
}}
";
        var (ok, stdOut, err) = await PowerController.RunRemotePowerShellAsync(profile, ps, 12, ct);
        return ok
            ? new CommandResult(true, string.IsNullOrWhiteSpace(stdOut) ? "(Log file is currently empty.)" : stdOut)
            : new CommandResult(false, err);
    }

    // -------------------------------------------------------------------------
    // Remote SSH Authorized Keys Inspection & Revocation
    // -------------------------------------------------------------------------

    private sealed class RawAuthorizedKeysPayload
    {
        public bool IsAdmin { get; set; }
        public string AuthorizedKeysPath { get; set; } = string.Empty;
        public string PasswordAuthSetting { get; set; } = "Unknown";
        public List<string> Lines { get; set; } = [];
    }

    public async Task<AuthorizedKeysQueryResult> ListRemoteAuthorizedKeysAsync(PcProfile profile, CancellationToken ct)
    {
        if (profile.UseAgent)
            return await _agentClient.GetSshInfoAsync(profile, ct);

        if (await new PowerController(_agentClient).ResolveRemoteOsAsync(profile, ct) == RemoteOsKind.Linux)
            return await ListLinuxAuthorizedKeysAsync(profile, ct);

        const string ps = @"
$ProgressPreference = 'SilentlyContinue'
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
$isAdmin = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
$sshdCfgPath = 'C:\ProgramData\ssh\sshd_config'
$useAdminFile = $isAdmin
$pwAuth = 'Default (usually yes)'
if (Test-Path -LiteralPath $sshdCfgPath) {
    $cfgLines = Get-Content -LiteralPath $sshdCfgPath -ErrorAction SilentlyContinue
    $hasMatchAdmin = $false
    foreach ($l in $cfgLines) {
        $t = $l.Trim()
        if ($t -match '^\s*Match\s+Group\s+administrators\b') { $hasMatchAdmin = $true }
        if ($t -match '^\s*PasswordAuthentication\s+(\S+)') { $pwAuth = $Matches[1] }
    }
    if ($isAdmin -and -not $hasMatchAdmin) { $useAdminFile = $false }
}
$targetPath = if ($useAdminFile) {
    'C:\ProgramData\ssh\administrators_authorized_keys'
} else {
    Join-Path (Join-Path $env:USERPROFILE '.ssh') 'authorized_keys'
}
$lines = @()
if (Test-Path -LiteralPath $targetPath) {
    $lines = @(Get-Content -LiteralPath $targetPath -ErrorAction SilentlyContinue | Where-Object {
        -not [string]::IsNullOrWhiteSpace($_) -and -not $_.TrimStart().StartsWith('#')
    })
}
[PSCustomObject]@{
    isAdmin             = $useAdminFile
    authorizedKeysPath  = $targetPath
    passwordAuthSetting = $pwAuth
    lines               = $lines
} | ConvertTo-Json -Depth 3 -Compress
";

        var (ok, stdOut, err) = await PowerController.RunRemotePowerShellAsync(profile, ps, 16, ct);
        if (!ok)
            return new AuthorizedKeysQueryResult(false, err, null);

        try
        {
            var raw = JsonSerializer.Deserialize<RawAuthorizedKeysPayload>(
                PowerController.ExtractJsonObject(stdOut), JsonOptions);
            if (raw is null)
                return new AuthorizedKeysQueryResult(false, "Empty SSH key response.", null);

            var keys = raw.Lines
                .Select(l => ParseAuthorizedKeyLine(l, raw.AuthorizedKeysPath))
                .Where(k => k is not null)
                .Cast<RemoteAuthorizedKeyEntry>()
                .ToList();

            var info = new RemoteSshdInfo(raw.IsAdmin, raw.AuthorizedKeysPath, raw.PasswordAuthSetting, keys);
            return new AuthorizedKeysQueryResult(true, $"Loaded {keys.Count} authorized key(s).", info);
        }
        catch (Exception ex)
        {
            return new AuthorizedKeysQueryResult(false, $"Could not parse remote keys: {ex.Message}", null);
        }
    }

    public async Task<CommandResult> RevokeRemoteAuthorizedKeyAsync(
        PcProfile profile,
        string keyBase64,
        CancellationToken ct)
    {
        if (profile.UseAgent)
            return await _agentClient.RevokeSshKeyAsync(profile, keyBase64, null, ct);

        if (await new PowerController(_agentClient).ResolveRemoteOsAsync(profile, ct) == RemoteOsKind.Linux)
            return await RevokeLinuxAuthorizedKeyAsync(profile, keyBase64, ct);

        string b64Esc = PowerController.EscapePsSingleQuoted(keyBase64.Trim());
        string ps = $@"
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$targetB64 = '{b64Esc}'
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
$isAdmin = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
$sshdCfgPath = 'C:\ProgramData\ssh\sshd_config'
$useAdminFile = $isAdmin
if (Test-Path -LiteralPath $sshdCfgPath) {{
    $cfgLines = Get-Content -LiteralPath $sshdCfgPath -ErrorAction SilentlyContinue
    $hasMatchAdmin = $false
    foreach ($l in $cfgLines) {{
        if ($l.Trim() -match '^\s*Match\s+Group\s+administrators\b') {{ $hasMatchAdmin = $true }}
    }}
    if ($isAdmin -and -not $hasMatchAdmin) {{ $useAdminFile = $false }}
}}
$targetPath = if ($useAdminFile) {{
    'C:\ProgramData\ssh\administrators_authorized_keys'
}} else {{
    Join-Path (Join-Path $env:USERPROFILE '.ssh') 'authorized_keys'
}}
if (-not (Test-Path -LiteralPath $targetPath)) {{ throw ""Authorized keys file not found at $targetPath"" }}
$before = @(Get-Content -LiteralPath $targetPath)
$after  = @($before | Where-Object {{ -not ($_ -and $_.Contains($targetB64)) }})
$removed = $before.Count - $after.Count
if ($removed -le 0) {{
    Write-Output 'Key was already absent.'
}} else {{
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllLines($targetPath, [string[]]$after, $utf8NoBom)
    if ($useAdminFile) {{
        & icacls $targetPath /inheritance:r /grant ""*S-1-5-18:F"" ""*S-1-5-32-544:F"" | Out-Null
    }} else {{
        $me = [Security.Principal.WindowsIdentity]::GetCurrent().Name
        & icacls $targetPath /inheritance:r /grant ""*S-1-5-18:F"" ""${{me}}:F"" | Out-Null
    }}
    & icacls $targetPath /remove:g ""*S-1-5-32-545"" ""*S-1-5-11"" ""*S-1-1-0"" 2>$null | Out-Null
    Write-Output ""Revoked $removed key entry from $targetPath.""
}}
";
        return await PowerController.RunRemotePowerShellOutcomeAsync(profile, ps, 16, "Authorized key revoked.", ct);
    }

    public static RemoteAuthorizedKeyEntry? ParseAuthorizedKeyLine(string rawLine, string sourceFile)
    {
        string trimmed = rawLine.Trim();
        if (string.IsNullOrWhiteSpace(trimmed) || trimmed.StartsWith('#'))
            return null;

        string[] tokens = trimmed.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        int typeIdx = Array.FindIndex(tokens, t =>
            t.StartsWith("ssh-", StringComparison.Ordinal) ||
            t.StartsWith("ecdsa-", StringComparison.Ordinal) ||
            t.StartsWith("sk-", StringComparison.Ordinal));
        if (typeIdx < 0 || typeIdx + 1 >= tokens.Length)
            return null;

        string keyType = tokens[typeIdx];
        string keyB64 = tokens[typeIdx + 1];
        string comment = typeIdx + 2 < tokens.Length
            ? string.Join(' ', tokens[(typeIdx + 2)..])
            : "(no label)";

        string fp = ComputeSha256Fingerprint(keyB64);
        return new RemoteAuthorizedKeyEntry(keyType, keyB64, comment, fp, trimmed, sourceFile);
    }

    public static string ComputeSha256Fingerprint(string keyBase64)
    {
        try
        {
            byte[] raw = Convert.FromBase64String(keyBase64.Trim());
            byte[] hash = SHA256.HashData(raw);
            return "SHA256:" + Convert.ToBase64String(hash).TrimEnd('=');
        }
        catch
        {
            return "SHA256:unknown";
        }
    }

    // -------------------------------------------------------------------------
    // Non-Hardcoded Auto-Scan for Non-System Listening Ports on Remote PC
    // -------------------------------------------------------------------------

    /// <summary>
    /// Discovers non-system TCP listening ports on the remote PC strictly using Windows OS/process
    /// metadata (SystemRoot, system service accounts, IANA ephemeral range) plus live local HTTP/LLM
    /// introspection — zero hardcoded app lists.
    /// </summary>
    public async Task<PortScanQueryResult> ScanRemoteListeningPortsAsync(
        PcProfile profile,
        bool includeHighPorts,
        CancellationToken ct)
    {
        if (profile.UseAgent)
            return await _agentClient.ScanListeningPortsAsync(profile, includeHighPorts, ct);

        if (await new PowerController(_agentClient).ResolveRemoteOsAsync(profile, ct) == RemoteOsKind.Linux)
            return await ScanLinuxListeningPortsAsync(profile, includeHighPorts, ct);

        string includeHighLiteral = includeHighPorts ? "$true" : "$false";
        string ps = $@"
$ProgressPreference = 'SilentlyContinue'
[System.Net.ServicePointManager]::ServerCertificateValidationCallback = {{ $true }}
try {{ [System.Net.ServicePointManager]::SecurityProtocol = [System.Net.SecurityProtocolType]::Tls12 -bor 3072 }} catch {{}}
$includeHigh = {includeHighLiteral}
$winRoot = [Environment]::GetFolderPath('Windows').TrimEnd('\')
$infraPorts = @(22, 135, 139, 445, 3389, 5040, 5354, 5357, 7680)
$genericRuntimes = @('node', 'python', 'python3', 'pythonw', 'pwsh', 'powershell', 'java', 'javaw', 'dotnet', 'bun', 'deno', 'ruby', 'uvicorn', 'gunicorn', 'php', 'cmd')

$conns = Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue | Sort-Object LocalPort
$procs = @{{}}
Get-CimInstance Win32_Process -ErrorAction SilentlyContinue | ForEach-Object {{ $procs[[int]$_.ProcessId] = $_ }}

$sysSvcPids = @{{}}
Get-CimInstance Win32_Service -ErrorAction SilentlyContinue | Where-Object {{
    $_.ProcessId -gt 0 -and $_.StartName -match '^(LocalSystem|NT AUTHORITY\\(LocalService|NetworkService|SYSTEM))$'
}} | ForEach-Object {{ $sysSvcPids[[int]$_.ProcessId] = $true }}

function Infer-FriendlyName([string]$procName, [string]$exePath, [string]$cmdLine) {{
    $stem = [System.IO.Path]::GetFileNameWithoutExtension($procName)
    $stemLower = $stem.ToLowerInvariant()

    if ($genericRuntimes -contains $stemLower -and -not [string]::IsNullOrWhiteSpace($cmdLine)) {{
        # Extract script file path folder from command line (e.g. ...\SillyTavern\server.js -> SillyTavern)
        $matches = [regex]::Matches($cmdLine, '""([^""]+\.(?:js|mjs|cjs|ts|py|ps1|jar|rb|php))""|([^\s""]+\.(?:js|mjs|cjs|ts|py|ps1|jar|rb|php))', 'IgnoreCase')
        foreach ($m in $matches) {{
            $file = if ($m.Groups[1].Success) {{ $m.Groups[1].Value }} else {{ $m.Groups[2].Value }}
            $dir = Split-Path -Path $file -Parent
            if ($dir) {{
                $leaf = Split-Path -Path $dir -Leaf
                if ($leaf -and $leaf -notmatch '^(src|app|bin|dist|build|scripts|web|server)$') {{
                    return $leaf
                }}
                $grand = Split-Path -Path (Split-Path -Path $dir -Parent) -Leaf
                if ($grand) {{ return $grand }}
            }}
            $fStem = [System.IO.Path]::GetFileNameWithoutExtension($file)
            if ($fStem -and $fStem -notmatch '^(main|index|server|app|run|start)$') {{ return $fStem }}
        }}
        if ($cmdLine -match '(?:^|\s)-m\s+([A-Za-z0-9_.\-]+)') {{
            return $Matches[1]
        }}
    }}

    if (-not [string]::IsNullOrWhiteSpace($exePath) -and (Test-Path -LiteralPath $exePath)) {{
        try {{
            $vi = (Get-Item -LiteralPath $exePath -ErrorAction SilentlyContinue).VersionInfo
            if ($vi.ProductName -and $vi.ProductName -notmatch 'Microsoft|Windows|Python|Node\.js|OpenJDK|Java|\.NET') {{
                return $vi.ProductName.Trim()
            }}
        }} catch {{}}
        $parent = Split-Path -Path (Split-Path -Path $exePath -Parent) -Leaf
        if ($parent -and $parent -notmatch '^(bin|x64|Release|Debug|Windows|System32|Program Files|Program Files \(x86\)|AppData|Local|Programs)$') {{
            if ($parent -ine $stem) {{ return ""$parent ($stem)"" }}
        }}
    }}

    return $stem
}}

function Invoke-LoopProbe([string]$scheme, [int]$port) {{
    try {{
        $req = [System.Net.HttpWebRequest]::Create(""$($scheme)://127.0.0.1:$port/"")
        $req.Proxy = $null
        $req.Timeout = 500
        $req.ReadWriteTimeout = 500
        $req.AllowAutoRedirect = $true
        $req.Accept = 'text/html,application/xhtml+xml,application/json;q=0.9,*/*;q=0.8'
        $req.UserAgent = 'PcControlScanner/1.2'
        $resp = $null
        try {{
            $resp = $req.GetResponse()
        }} catch [System.Net.WebException] {{
            $resp = $_.Exception.Response
        }}
        if ($resp) {{
            $code = 0
            try {{ $code = [int]$resp.StatusCode }} catch {{}}
            $ct = [string]$resp.ContentType
            $wwwAuth = [string]$resp.Headers['WWW-Authenticate']
            $snippet = ''
            try {{
                $sr = New-Object System.IO.StreamReader($resp.GetResponseStream())
                $buf = New-Object char[] 4096
                $read = $sr.ReadBlock($buf, 0, $buf.Length)
                $snippet = New-Object string($buf, 0, $read)
                $sr.Dispose()
            }} catch {{}}
            $resp.Dispose()
            return @{{ Ok = $true; Status = $code; ContentType = $ct; WwwAuth = $wwwAuth; Snippet = $snippet }}
        }}
    }} catch {{}}
    return @{{ Ok = $false; Status = 0; ContentType = ''; WwwAuth = ''; Snippet = '' }}
}}

function Probe-LocalHttp([int]$port) {{
    $proto = 'TCP'
    $useHttps = $false
    $title = ''
    $model = ''
    $engine = ''
    $authRealm = ''
    $status = 0
    $ct = ''

    $r = Invoke-LoopProbe 'http' $port
    $plainToHttps = ($r.Ok -and $r.Status -eq 400 -and $r.Snippet -match 'HTTPS|SSL|TLS')
    if ($r.Ok -and -not $plainToHttps) {{
        $proto = 'HTTP'
        $status = $r.Status
        $ct = $r.ContentType
    }} else {{
        $rs = Invoke-LoopProbe 'https' $port
        if ($rs.Ok) {{
            $proto = 'HTTPS'
            $useHttps = $true
            $r = $rs
            $status = $rs.Status
            $ct = $rs.ContentType
        }}
    }}

    if ($proto -eq 'HTTP' -or $proto -eq 'HTTPS') {{
        if ($r.WwwAuth -and $r.WwwAuth -match 'realm=""([^""]+)""') {{
            $authRealm = $Matches[1].Trim()
        }}
        if ($r.ContentType -match 'html' -or $r.Snippet -match '<title') {{
            if ($r.Snippet -match '<title[^>]*>([^<]+)</title>') {{
                $title = [System.Net.WebUtility]::HtmlDecode($Matches[1]).Trim()
                if ($title.Length -gt 48) {{ $title = $title.Substring(0, 48).Trim() }}
            }}
        }}

        if ($status -ne 401 -and $status -ne 403 -and $ct -notmatch 'xml') {{
            $scheme = if ($useHttps) {{ 'https' }} else {{ 'http' }}
            try {{
                $pr = Invoke-RestMethod -Uri ""$($scheme)://127.0.0.1:$port/props"" -Method Get -TimeoutSec 1 -ErrorAction Stop
                if ($pr -and ($pr.model -or $pr.engine -or $pr.n_ctx)) {{
                    $proto = 'LLM API'
                    if ($pr.model) {{ $model = [string]$pr.model }}
                    if ($pr.engine) {{ $engine = [string]$pr.engine }}
                }}
            }} catch {{}}

            if ($proto -ne 'LLM API') {{
                try {{
                    $md = Invoke-RestMethod -Uri ""$($scheme)://127.0.0.1:$port/v1/models"" -Method Get -TimeoutSec 1 -ErrorAction Stop
                    if ($md -and $md.data) {{
                        $proto = 'LLM API'
                        $first = @($md.data)[0]
                        if ($first.id) {{ $model = [string]$first.id }}
                        elseif ($first.name) {{ $model = [string]$first.name }}
                    }}
                }} catch {{}}
            }}
        }}
    }}

    $isXml = ($ct -match 'xml' -or $r.Snippet -match '^\s*<\?xml')
    return @{{ Protocol = $proto; UseHttps = $useHttps; Title = $title; Model = $model; Engine = $engine; AuthRealm = $authRealm; Status = $status; ContentType = $ct; IsXml = $isXml }}
}}

$grouped = @{{}}
foreach ($c in $conns) {{
    $port = [int]$c.LocalPort
    $pidVal = [int]$c.OwningProcess
    if ($pidVal -le 4) {{ continue }}
    if ($infraPorts -contains $port) {{ continue }}
    if (-not $includeHigh -and $port -ge 49152) {{ continue }}

    $p = $procs[$pidVal]
    if (-not $p) {{ continue }}

    $exe = [string]$p.ExecutablePath
    $name = [string]$p.Name
    $cmd = [string]$p.CommandLine

    if ($exe -and $exe.StartsWith($winRoot, [StringComparison]::OrdinalIgnoreCase)) {{ continue }}
    if ($exe -and $exe.IndexOf('\ProgramData\Microsoft\Windows Defender\', [StringComparison]::OrdinalIgnoreCase) -ge 0) {{ continue }}
    if (-not $exe -and $name -match '^(svchost|lsass|services|wininit|spoolsv|System|Registry|Memory Compression|sshd|mDNSResponder)(\.exe)?$') {{ continue }}

    $addr = [string]$c.LocalAddress
    $isLoop = ($addr -eq '127.0.0.1' -or $addr -eq '::1')

    if (-not $grouped.ContainsKey($port)) {{
        $grouped[$port] = [PSCustomObject]@{{
            Port         = $port
            BindAddress  = $addr
            LoopbackOnly = $isLoop
            Pid          = $pidVal
            ProcessName  = $name
            Exe          = $exe
            Cmd          = $cmd
            IsSysService = $sysSvcPids.ContainsKey($pidVal)
        }}
    }} elseif (-not $isLoop) {{
        $grouped[$port].LoopbackOnly = $false
        if ($addr -eq '0.0.0.0' -or $addr -eq '::') {{ $grouped[$port].BindAddress = $addr }}
    }}
}}

$results = @()
foreach ($entry in ($grouped.Values | Sort-Object Port)) {{
    $probe = Probe-LocalHttp $entry.Port
    # Skip non-HTTP system services (e.g. USB daemons / Bonjour) automatically
    if ($entry.IsSysService -and $probe.Protocol -eq 'TCP') {{ continue }}

    $friendly = Infer-FriendlyName $entry.ProcessName $entry.Exe $entry.Cmd
    if (-not [string]::IsNullOrWhiteSpace($probe.Engine)) {{
        $friendly = $probe.Engine
    }} elseif (-not [string]::IsNullOrWhiteSpace($probe.Title) -and $probe.Title -notmatch '^(Home|Index|Login|Error|404|Document)$') {{
        $friendly = $probe.Title
    }}

    $detail = if ($probe.Model) {{
        ""Model: $($probe.Model)""
    }} elseif ($probe.Title) {{
        $probe.Title
    }} elseif ($probe.AuthRealm) {{
        ""Web UI · Login ($($probe.AuthRealm))""
    }} elseif ($probe.Status -eq 401 -or $probe.Status -eq 403) {{
        ""Web UI · Login required""
    }} elseif ($probe.IsXml) {{
        ""XML/API · $($entry.ProcessName)""
    }} else {{
        ""$($entry.ProcessName) · PID $($entry.Pid)""
    }}

    $results += [PSCustomObject]@{{
        port           = $entry.Port
        bindAddress    = $entry.BindAddress
        loopbackOnly   = $entry.LoopbackOnly
        pid            = $entry.Pid
        processName    = $entry.ProcessName
        suggestedName  = $friendly
        protocol       = $probe.Protocol
        useHttps       = [bool]$probe.UseHttps
        detail         = $detail
        loadedModel    = $probe.Model
        executablePath = $entry.Exe
    }}
}}

ConvertTo-Json -InputObject @($results) -Depth 3 -Compress
";

        var (ok, stdOut, err) = await PowerController.RunRemotePowerShellAsync(profile, ps, 28, ct);
        if (!ok)
            return new PortScanQueryResult(false, err, []);

        try
        {
            var parsed = ParseScannedPortsJson(stdOut);
            return new PortScanQueryResult(true, $"Discovered {parsed.Count} non-system listening port(s).", parsed);
        }
        catch (Exception ex)
        {
            return new PortScanQueryResult(false, $"Could not parse port scan results: {ex.Message}", []);
        }
    }

    public static List<DiscoveredRemotePort> ParseScannedPortsJson(string rawStdOut)
    {
        var list = JsonSerializer.Deserialize<List<DiscoveredRemotePort>>(
            PowerController.ExtractJsonArray(rawStdOut), JsonOptions) ?? [];

        foreach (var item in list)
        {
            if (item.Protocol.Equals("HTTPS", StringComparison.OrdinalIgnoreCase))
                item.UseHttps = true;
        }

        return list
            .Where(p => p.Port is >= 1 and <= 65535)
            .OrderBy(p => p.Protocol switch { "LLM API" => 0, "HTTPS" => 1, "HTTP" => 2, _ => 3 })
            .ThenBy(p => p.Port)
            .ToList();
    }

    // -------------------------------------------------------------------------
    // Remote File & Folder Explorer over SSH (for Apps & Scripts picker)
    // -------------------------------------------------------------------------

    public async Task<RemoteDirectoryResult> BrowseRemoteDirectoryAsync(
        PcProfile profile,
        string? targetPath,
        CancellationToken ct)
    {
        if (profile.UseAgent)
            return await _agentClient.BrowseDirectoryAsync(profile, targetPath, ct);

        if (await new PowerController(_agentClient).ResolveRemoteOsAsync(profile, ct) == RemoteOsKind.Linux)
            return await BrowseLinuxDirectoryAsync(profile, targetPath, ct);

        string pathEsc = PowerController.EscapePsSingleQuoted(targetPath?.Trim() ?? "~");
        string ps = $@"
$ProgressPreference = 'SilentlyContinue'
function Resolve-UserPath([string]$p) {{
    if ([string]::IsNullOrWhiteSpace($p)) {{ return $env:USERPROFILE }}
    $expanded = [Environment]::ExpandEnvironmentVariables($p.Trim())
    if ($expanded -eq '~') {{ return $env:USERPROFILE }}
    if ($expanded.StartsWith('~/') -or $expanded.StartsWith('~\')) {{
        return Join-Path $env:USERPROFILE $expanded.Substring(2)
    }}
    return $expanded
}}
function To-DisplayPath([string]$full) {{
    $homeDir = $env:USERPROFILE.TrimEnd('\')
    if ($full -ieq $homeDir) {{ return '~' }}
    if ($full.StartsWith($homeDir + '\', [StringComparison]::OrdinalIgnoreCase)) {{
        return '~/' + $full.Substring($homeDir.Length + 1).Replace('\', '/')
    }}
    return $full
}}

$req = Resolve-UserPath '{pathEsc}'
if ((Test-Path -LiteralPath $req -PathType Leaf)) {{
    $req = Split-Path -Path $req -Parent
}}
while ($req -and -not (Test-Path -LiteralPath $req -PathType Container)) {{
    $parent = Split-Path -Path $req -Parent
    if (-not $parent -or $parent -eq $req) {{ $req = $env:USERPROFILE; break }}
    $req = $parent
}}
$curItem = Get-Item -LiteralPath $req -Force -ErrorAction SilentlyContinue
$curPath = if ($curItem) {{ $curItem.FullName }} else {{ $env:USERPROFILE }}
$parentPath = Split-Path -Path $curPath -Parent
if ($parentPath -eq $curPath) {{ $parentPath = '' }}

$drives = @(Get-PSDrive -PSProvider FileSystem -ErrorAction SilentlyContinue |
    Where-Object {{ $_.Root -match '^[A-Za-z]:\\$' }} |
    Sort-Object Name |
    ForEach-Object {{ $_.Root }})

$skipNames = @('$Recycle.Bin', 'System Volume Information', 'Recovery', 'Config.Msi', 'MSOCache', 'hiberfil.sys', 'pagefile.sys', 'swapfile.sys', 'DumpStack.log.tmp')
$rawItems = @(Get-ChildItem -LiteralPath $curPath -ErrorAction SilentlyContinue |
    Where-Object {{ $skipNames -notcontains $_.Name }})

$dirs = @($rawItems | Where-Object {{ $_.PSIsContainer }} | Sort-Object Name)
$files = @($rawItems | Where-Object {{ -not $_.PSIsContainer }} | Sort-Object Name)
$entries = @()
foreach ($it in ($dirs + $files | Select-Object -First 320)) {{
    $entries += [PSCustomObject]@{{
        name        = $it.Name
        fullPath    = $it.FullName
        isDirectory = [bool]$it.PSIsContainer
        extension   = if ($it.PSIsContainer) {{ '' }} else {{ $it.Extension.ToLowerInvariant() }}
        sizeBytes   = if ($it.PSIsContainer) {{ 0L }} else {{ [long]$it.Length }}
        modified    = $it.LastWriteTime.ToString('yyyy-MM-dd HH:mm')
    }}
}}

[PSCustomObject]@{{
    currentPath = $curPath
    displayPath = To-DisplayPath $curPath
    parentPath  = [string]$parentPath
    userHome    = $env:USERPROFILE
    drives      = $drives
    entries     = $entries
}} | ConvertTo-Json -Depth 4 -Compress
";

        var (ok, stdOut, err) = await PowerController.RunRemotePowerShellAsync(profile, ps, 18, ct);
        if (!ok)
            return new RemoteDirectoryResult(false, err, null);

        try
        {
            var listing = ParseRemoteDirectoryJson(stdOut);
            return listing is null
                ? new RemoteDirectoryResult(false, "Empty remote directory response.", null)
                : new RemoteDirectoryResult(true, $"Loaded {listing.Entries.Count} item(s).", listing);
        }
        catch (Exception ex)
        {
            return new RemoteDirectoryResult(false, $"Could not parse remote folder listing: {ex.Message}", null);
        }
    }

    // -------------------------------------------------------------------------
    // Smart Remote Script / App Auto-Detection (Static + Live Correlation)
    // -------------------------------------------------------------------------

    public async Task<ScriptAnalyzeQueryResult> AnalyzeRemoteScriptAsync(
        PcProfile profile,
        string selectedPath,
        CancellationToken ct)
    {
        if (profile.UseAgent)
            return await _agentClient.AnalyzeScriptAsync(profile, selectedPath, ct);

        if (await new PowerController(_agentClient).ResolveRemoteOsAsync(profile, ct) == RemoteOsKind.Linux)
            return await AnalyzeLinuxScriptAsync(profile, selectedPath, ct);

        string pathEsc = PowerController.EscapePsSingleQuoted(selectedPath.Trim());
        string ps = $@"
$ProgressPreference = 'SilentlyContinue'
[System.Net.ServicePointManager]::ServerCertificateValidationCallback = {{ $true }}
try {{ [System.Net.ServicePointManager]::SecurityProtocol = [System.Net.SecurityProtocolType]::Tls12 -bor 3072 }} catch {{}}

function Resolve-UserPath([string]$p) {{
    if ([string]::IsNullOrWhiteSpace($p)) {{ return $env:USERPROFILE }}
    $expanded = [Environment]::ExpandEnvironmentVariables($p.Trim())
    if ($expanded -eq '~') {{ return $env:USERPROFILE }}
    if ($expanded.StartsWith('~/') -or $expanded.StartsWith('~\')) {{
        return Join-Path $env:USERPROFILE $expanded.Substring(2)
    }}
    return $expanded
}}
function To-PortableDir([string]$full) {{
    $homeDir = $env:USERPROFILE.TrimEnd('\')
    if ($full -ieq $homeDir) {{ return '~' }}
    if ($full.StartsWith($homeDir + '\', [StringComparison]::OrdinalIgnoreCase)) {{
        return '~/' + $full.Substring($homeDir.Length + 1).Replace('\', '/')
    }}
    return $full
}}
function Clean-FriendlyName([string]$raw) {{
    $n = ($raw -replace '[-_]+', ' ').Trim()
    if ($n.Length -gt 0) {{ return $n }}
    return 'Custom App'
}}

$target = Resolve-UserPath '{pathEsc}'
if (-not (Test-Path -LiteralPath $target)) {{
    throw ""Path not found on remote PC: $target""
}}

$extraArgs = ''
$workDirFull = ''
$fileFull = ''

if (Test-Path -LiteralPath $target -PathType Container) {{
    $workDirFull = (Get-Item -LiteralPath $target).FullName
    # Pick the most likely launcher file in the selected folder
    $cand = Get-ChildItem -LiteralPath $workDirFull -File -ErrorAction SilentlyContinue |
        Where-Object {{ $_.Extension -match '^\.(ps1|bat|cmd|py|js|mjs|exe|lnk)$' }} |
        Sort-Object @{{ Expression = {{
            $n = $_.Name.ToLowerInvariant()
            if ($n -match '^(start|run|launch).*(\.ps1|\.bat|\.cmd)$') {{ 0 }}
            elseif ($n -match '\.(ps1|bat|cmd)$') {{ 1 }}
            elseif ($n -match '^(main|server|app|index)\.(py|js|mjs)$') {{ 2 }}
            elseif ($n -match '\.exe$') {{ 3 }}
            else {{ 4 }}
        }} }}, Name | Select-Object -First 1
    if ($cand) {{ $fileFull = $cand.FullName }}
}} else {{
    $fileFull = (Get-Item -LiteralPath $target).FullName
    $workDirFull = Split-Path -Path $fileFull -Parent
}}

# Resolve Windows .lnk shortcuts automatically
if ($fileFull -and [System.IO.Path]::GetExtension($fileFull) -ieq '.lnk') {{
    try {{
        $ws = New-Object -ComObject WScript.Shell
        $sc = $ws.CreateShortcut($fileFull)
        if ($sc.TargetPath -and (Test-Path -LiteralPath $sc.TargetPath)) {{
            $fileFull = $sc.TargetPath
            $extraArgs = [string]$sc.Arguments
            if ($sc.WorkingDirectory -and (Test-Path -LiteralPath $sc.WorkingDirectory -PathType Container)) {{
                $workDirFull = $sc.WorkingDirectory
            }} else {{
                $workDirFull = Split-Path -Path $fileFull -Parent
            }}
        }}
    }} catch {{}}
}}

$fileName = if ($fileFull) {{ Split-Path -Path $fileFull -Leaf }} else {{ '' }}
$fileStem = if ($fileName) {{ [System.IO.Path]::GetFileNameWithoutExtension($fileName) }} else {{ '' }}
$ext = if ($fileName) {{ [System.IO.Path]::GetExtension($fileName).ToLowerInvariant() }} else {{ '' }}
$folderName = Split-Path -Path $workDirFull -Leaf
$hasPwsh = [bool](Get-Command pwsh -ErrorAction SilentlyContinue)
$psExe = if ($hasPwsh) {{ 'pwsh' }} else {{ 'powershell.exe' }}

# Detect sibling multi-script pattern (e.g. start-*.ps1 or run-*.bat)
$scriptGlob = ''
$selectedScript = ''
$matchCount = 0
if ($ext -match '^\.(ps1|bat|cmd|sh)$' -and $fileStem -match '^([A-Za-z0-9]+[-_]).+$') {{
    $prefix = $Matches[1]
    $globCand = ""$prefix*$ext""
    $siblings = @(Get-ChildItem -LiteralPath $workDirFull -Filter $globCand -File -ErrorAction SilentlyContinue)
    if ($siblings.Count -ge 2) {{
        $scriptGlob = $globCand
        $selectedScript = $fileName
        $matchCount = $siblings.Count
    }}
}}

$scriptToken = if ($scriptGlob) {{ '{{script}}' }} else {{ $fileName }}
$startCmd = ''
$procName = ''
$cmdMatch = ''

switch ($ext) {{
    '.ps1' {{
        $startCmd = ""$psExe -NoProfile -ExecutionPolicy Bypass -File `""$scriptToken`""""
        if ($extraArgs) {{ $startCmd += "" $extraArgs"" }}
    }}
    '.bat' {{
        $startCmd = ""cmd.exe /c `""$scriptToken`""""
        if ($extraArgs) {{ $startCmd += "" $extraArgs"" }}
    }}
    '.cmd' {{
        $startCmd = ""cmd.exe /c `""$scriptToken`""""
        if ($extraArgs) {{ $startCmd += "" $extraArgs"" }}
    }}
    '.py' {{
        $pyExe = 'python'
        foreach ($v in @('venv\Scripts\python.exe', '.venv\Scripts\python.exe', 'python_embeded\python.exe', '..\python_embeded\python.exe')) {{
            $candPy = Join-Path $workDirFull $v
            if (Test-Path -LiteralPath $candPy) {{ $pyExe = "".\$v""; break }}
        }}
        $startCmd = ""$pyExe `""$fileName`""""
        if ($extraArgs) {{ $startCmd += "" $extraArgs"" }}
        $procName = 'python'
        $cmdMatch = $fileName
    }}
    '.js' {{
        $startCmd = ""node `""$fileName`""""
        if ($extraArgs) {{ $startCmd += "" $extraArgs"" }}
        $procName = 'node'
        $cmdMatch = $fileName
    }}
    '.mjs' {{
        $startCmd = ""node `""$fileName`""""
        if ($extraArgs) {{ $startCmd += "" $extraArgs"" }}
        $procName = 'node'
        $cmdMatch = $fileName
    }}
    '.exe' {{
        $startCmd = "".\$fileName""
        if ($extraArgs) {{ $startCmd += "" $extraArgs"" }}
        $procName = $fileStem
    }}
    default {{
        if ($fileName) {{ $startCmd = ""$psExe -NoProfile -ExecutionPolicy Bypass -File `""$fileName`"""" }}
    }}
}}

# Inspect script text (up to 16 KB) for launched process, command filter, port, @pccontrol options & LLM signals
$detectedPort = 0
$looksLikeLlm = $false
$metaHeader = ''
$ignoredExes = @('pwsh','powershell','cmd','conhost','where','taskkill','chcp','setx','git','pip','pip3','npm','npx','yarn','pnpm','winget','curl','wget','robocopy','xcopy','timeout','findstr','sc','net','netsh','reg','icacls','explorer','notepad','code','wt','start')

if ($fileFull -and $ext -match '^\.(ps1|bat|cmd|py|js|mjs|sh)$') {{
    try {{
        $rawLines = @(Get-Content -LiteralPath $fileFull -TotalCount 250 -ErrorAction SilentlyContinue)
        $rawJoined = $rawLines -join ""`n""
        if ($rawJoined.IndexOf('@pccontrol:', [StringComparison]::OrdinalIgnoreCase) -ge 0) {{
            $metaHeader = if ($rawJoined.Length -gt 16384) {{ $rawJoined.Substring(0, 16384) }} else {{ $rawJoined }}
        }}
        $activeLines = @($rawLines | Where-Object {{
            $t = $_.Trim()
            $t.Length -gt 0 -and -not $t.StartsWith('#') -and -not $t.StartsWith('::') -and -not ($t -match '^REM\b')
        }})
        $joined = $activeLines -join ""`n""
        if ($joined.Length -gt 16384) {{ $joined = $joined.Substring(0, 16384) }}

        if ($joined -match '(--ctx-size|--n-gpu-layers|/props|/v1/models|llama-server|serverz|ollama|vllm|\.gguf\b)') {{
            $looksLikeLlm = $true
        }}

        # Find port flag or loopback URL inside script
        if ($joined -match '(?:--port|--listen-port|-p)\s*[=\s]\s*(\d{{2,5}})\b') {{
            $detectedPort = [int]$Matches[1]
        }} elseif ($joined -match '(?:PORT|LISTEN_PORT|SERVER_PORT)\s*=\s*[''""]?(\d{{2,5}})\b') {{
            $detectedPort = [int]$Matches[1]
        }} elseif ($joined -match '(?:127\.0\.0\.1|localhost|0\.0\.0\.0):(\d{{2,5}})\b') {{
            $detectedPort = [int]$Matches[1]
        }}
        if ($detectedPort -lt 1 -or $detectedPort -gt 65535) {{ $detectedPort = 0 }}

        # Infer real process launched by wrapper scripts (.ps1 / .bat / .cmd)
        if (-not $procName) {{
            # 1. Explicit runtime invocation (python/node/uvicorn/java/dotnet/bun/deno)
            if ($joined -match '(?:^|[\s&""''])((?:python3?|pythonw|node|bun|deno|uvicorn|gunicorn|java|javaw|dotnet)(?:\.exe)?)[""'']?\s+([^\r\n]+)') {{
                $rt = [System.IO.Path]::GetFileNameWithoutExtension($Matches[1]).ToLowerInvariant()
                $rtArgs = $Matches[2]
                $procName = if ($rt -eq 'python3') {{ 'python' }} else {{ $rt }}
                if ($rtArgs -match '([^\s""''\\\/]+\.(?:py|js|mjs|cjs|ts|jar|dll))') {{
                    $cmdMatch = $Matches[1]
                }} elseif ($rtArgs -match '-m\s+([A-Za-z0-9_.\-]+)') {{
                    $cmdMatch = $Matches[1]
                }}
            }} elseif ($joined -match '\bnpm\s+(?:run\s+)?(start|dev|serve)\b') {{
                $procName = 'node'
                if ($folderName) {{ $cmdMatch = $folderName }}
            }}

            # 2. Explicit binary .exe invocation (e.g. .\serverz.exe, llama-server.exe, comfyui.exe)
            if (-not $procName) {{
                $exeMatches = [regex]::Matches($joined, '([A-Za-z0-9_.\-]+\.exe)\b', 'IgnoreCase')
                foreach ($m in $exeMatches) {{
                    $stem = [System.IO.Path]::GetFileNameWithoutExtension($m.Groups[1].Value)
                    if ($ignoredExes -notcontains $stem.ToLowerInvariant()) {{
                        $procName = $stem
                        break
                    }}
                }}
            }}
        }}
    }} catch {{}}
}}

if (-not $procName) {{
    $procName = if ($ext -eq '.ps1') {{ $psExe }} elseif ($ext -match '^\.(bat|cmd)$') {{ 'cmd' }} else {{ $fileStem }}
}}

# Cross-reference live running processes & listening ports to verify real port & endpoints!
$livePort = 0
try {{
    $targetExe = if ($procName.EndsWith('.exe', [StringComparison]::OrdinalIgnoreCase)) {{ $procName }} else {{ ""$procName.exe"" }}
    $matchedPids = @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue | Where-Object {{
        $_.Name -ieq $targetExe -and (
            [string]::IsNullOrWhiteSpace($cmdMatch) -or
            ($_.CommandLine -and $_.CommandLine.IndexOf($cmdMatch, [StringComparison]::OrdinalIgnoreCase) -ge 0)
        )
    }} | ForEach-Object {{ [int]$_.ProcessId }})
    if ($matchedPids.Count -gt 0) {{
        $conn = Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue |
            Where-Object {{ $matchedPids -contains [int]$_.OwningProcess -and $_.LocalPort -lt 49152 }} |
            Sort-Object LocalPort | Select-Object -First 1
        if ($conn) {{ $livePort = [int]$conn.LocalPort }}
    }}
}} catch {{}}

$finalPort = if ($livePort -gt 0) {{ $livePort }} else {{ $detectedPort }}
$healthUrl = ''
$propsUrl = ''

if ($finalPort -gt 0) {{
    $scheme = 'http'
    $probeHealth = $false
    $probeProps = $false
    if ($livePort -gt 0) {{
        # Live endpoint verification
        try {{
            $r = Invoke-WebRequest -Uri ""http://127.0.0.1:$finalPort/health"" -TimeoutSec 1 -UseBasicParsing -ErrorAction Stop
            if ($r.StatusCode -lt 500) {{ $probeHealth = $true }}
        }} catch {{
            try {{
                $rs = Invoke-WebRequest -Uri ""https://127.0.0.1:$finalPort/"" -TimeoutSec 1 -UseBasicParsing -ErrorAction Stop
                if ($rs.StatusCode -lt 500) {{ $scheme = 'https' }}
            }} catch [System.Net.WebException] {{
                if ($_.Exception.Response) {{ $scheme = 'https' }}
            }}
        }}
        try {{
            $pr = Invoke-RestMethod -Uri ""$($scheme)://127.0.0.1:$finalPort/props"" -TimeoutSec 1 -ErrorAction Stop
            if ($pr -and ($pr.model -or $pr.engine -or $pr.n_ctx)) {{ $probeProps = $true }}
        }} catch {{}}
    }}

    if ($probeProps -or $looksLikeLlm) {{
        $healthUrl = ""$($scheme)://127.0.0.1:$finalPort/health""
        $propsUrl = ""$($scheme)://127.0.0.1:$finalPort/props""
    }} elseif ($probeHealth) {{
        $healthUrl = ""$($scheme)://127.0.0.1:$finalPort/health""
    }} else {{
        $healthUrl = ""$($scheme)://127.0.0.1:$finalPort""
    }}
}}

# Choose a clean Display Name
$genericFile = $fileStem -match '^(start|run|launch|main|server|index|app|boot|webui)([-_].*)?$'
$displayName = if ($genericFile -and $folderName -and $folderName -notmatch '^(Desktop|Documents|Downloads|shortcuts|scripts|bin|Users)$') {{
    Clean-FriendlyName $folderName
}} elseif ($fileStem) {{
    Clean-FriendlyName $fileStem
}} else {{
    Clean-FriendlyName $folderName
}}

$parts = @()
if ($procName) {{ $parts += ""Process: $procName"" + $(if ($cmdMatch) {{ "" ($cmdMatch)"" }} else {{ '' }}) }}
if ($finalPort -gt 0) {{ $parts += ""Port :$finalPort"" + $(if ($livePort -gt 0) {{ ' (live)' }} else {{ '' }}) }}
if ($scriptGlob) {{ $parts += ""$matchCount scripts ($scriptGlob)"" }}

[PSCustomObject]@{{
    displayName         = $displayName
    workingDirectory    = To-PortableDir $workDirFull
    startCommand        = $startCmd
    processName         = $procName
    processCommandMatch = $cmdMatch
    scriptGlob          = $scriptGlob
    selectedScript      = $selectedScript
    matchingScriptCount = $matchCount
    localHealthUrl       = $healthUrl
    localPropsUrl        = $propsUrl
    detectedPort         = $finalPort
    summary              = ($parts -join ' · ')
    scriptMetadataHeader = $metaHeader
}} | ConvertTo-Json -Depth 3 -Compress
";

        var (ok, stdOut, err) = await PowerController.RunRemotePowerShellAsync(profile, ps, 22, ct);
        if (!ok)
            return new ScriptAnalyzeQueryResult(false, err, null);

        try
        {
            var analysis = ParseScriptAutoDetectJson(stdOut);
            return analysis is null
                ? new ScriptAnalyzeQueryResult(false, "Auto-detect returned empty result.", null)
                : new ScriptAnalyzeQueryResult(true, string.IsNullOrWhiteSpace(analysis.Summary) ? "Auto-detected launcher settings." : analysis.Summary, analysis);
        }
        catch (Exception ex)
        {
            return new ScriptAnalyzeQueryResult(false, $"Could not parse auto-detect output: {ex.Message}", null);
        }
    }

    // -------------------------------------------------------------------------
    // Detect Live Running User Apps / Servers on Remote PC
    // -------------------------------------------------------------------------

    public async Task<RunningAppsQueryResult> DetectRunningUserAppsAsync(PcProfile profile, CancellationToken ct)
    {
        if (profile.UseAgent)
            return await _agentClient.DiscoverRunningAppsAsync(profile, ct);

        if (await new PowerController(_agentClient).ResolveRemoteOsAsync(profile, ct) == RemoteOsKind.Linux)
            return await DetectLinuxRunningUserAppsAsync(profile, ct);

        const string ps = """
$ProgressPreference = 'SilentlyContinue'
$winRoot = [Environment]::GetFolderPath('Windows').TrimEnd('\')
$homeDir = $env:USERPROFILE.TrimEnd('\')
function To-PortableDir([string]$full) {
    if (-not $full) { return '~' }
    if ($full -ieq $homeDir) { return '~' }
    if ($full.StartsWith($homeDir + '\', [StringComparison]::OrdinalIgnoreCase)) {
        return '~/' + $full.Substring($homeDir.Length + 1).Replace('\', '/')
    }
    return $full
}

$ignoreProcs = @('explorer','dwm','csrss','svchost','lsass','services','wininit','sshd','ssh','conhost','cmd','powershell','pwsh','wt','OpenConsole','chrome','msedge','firefox','brave','opera','Code','devenv','Discord','Spotify','Steam','steamwebhelper','obs64','PowerToys','SearchHost','StartMenuExperienceHost','ShellExperienceHost','TextInputHost','LockApp','ApplicationFrameHost','WUDFHost','RuntimeBroker','System','Registry','Idle','htop','btop','Taskmgr','notepad','msedgewebview2')
$runtimes = @('python','python3','pythonw','node','bun','deno','java','javaw','uvicorn','gunicorn','dotnet','ruby','php')
$infraPorts = @(22, 135, 139, 445, 3389, 5040, 5354, 5357, 7680)

$portByPid = @{}
Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue |
    Where-Object { $_.OwningProcess -gt 4 -and $_.LocalPort -lt 49152 -and ($infraPorts -notcontains [int]$_.LocalPort) } |
    Sort-Object LocalPort | ForEach-Object {
        $p = [int]$_.OwningProcess
        if (-not $portByPid.ContainsKey($p)) { $portByPid[$p] = [int]$_.LocalPort }
    }

$sysSvcPids = @{}
Get-CimInstance Win32_Service -ErrorAction SilentlyContinue | Where-Object { $_.ProcessId -gt 0 } |
    ForEach-Object { $sysSvcPids[[int]$_.ProcessId] = $true }

$seen = @{}
$results = @()
$procs = Get-CimInstance Win32_Process -ErrorAction SilentlyContinue
foreach ($p in $procs) {
    $pidVal = [int]$p.ProcessId
    if ($pidVal -le 4 -or $sysSvcPids.ContainsKey($pidVal)) { continue }
    $exe = [string]$p.ExecutablePath
    if (-not $exe) { continue }
    if ($exe.StartsWith($winRoot, [StringComparison]::OrdinalIgnoreCase)) { continue }
    if ($exe.IndexOf('\WindowsApps\', [StringComparison]::OrdinalIgnoreCase) -ge 0) { continue }
    if ($exe.IndexOf('\ProgramData\Microsoft\', [StringComparison]::OrdinalIgnoreCase) -ge 0) { continue }

    $stem = [System.IO.Path]::GetFileNameWithoutExtension([string]$p.Name)
    $stemLower = $stem.ToLowerInvariant()
    if ($ignoreProcs -contains $stem -or $stem -like 'PowerToys.*' -or $stem -like 'IntelGraphics*') { continue }

    $port = if ($portByPid.ContainsKey($pidVal)) { $portByPid[$pidVal] } else { 0 }
    $isRuntime = $runtimes -contains $stemLower
    if ($port -eq 0 -and -not $isRuntime) { continue }

    $cmd = [string]$p.CommandLine
    $workDir = Split-Path -Path $exe -Parent
    $cmdMatch = ''
    $displayName = $stem
    $startCmd = "`"$exe`""

    if ($isRuntime -and $cmd) {
        $m = [regex]::Match($cmd, '"([^"]+\.(?:py|js|mjs|cjs|ts|jar|rb|php))"|([^\s"]+\.(?:py|js|mjs|cjs|ts|jar|rb|php))', 'IgnoreCase')
        if ($m.Success) {
            $scriptFile = if ($m.Groups[1].Success) { $m.Groups[1].Value } else { $m.Groups[2].Value }
            $fName = Split-Path -Path $scriptFile -Leaf
            $cmdMatch = $fName
            $sDir = Split-Path -Path $scriptFile -Parent
            if ($sDir -and (Test-Path -LiteralPath $sDir -PathType Container)) {
                $workDir = $sDir
                $leaf = Split-Path -Path $sDir -Leaf
                if ($leaf -and $leaf -notmatch '^(src|app|bin|dist|scripts|server)$') { $displayName = $leaf }
                else { $displayName = [System.IO.Path]::GetFileNameWithoutExtension($fName) }
            } else {
                $displayName = [System.IO.Path]::GetFileNameWithoutExtension($fName)
            }
            $startCmd = $cmd.Trim()
        } elseif ($cmd -match '-m\s+([A-Za-z0-9_.\-]+)') {
            $cmdMatch = $Matches[1]
            $displayName = $Matches[1]
            $startCmd = $cmd.Trim()
        } else {
            if ($port -eq 0) { continue }
            $startCmd = $cmd.Trim()
        }
    } else {
        $parentLeaf = Split-Path -Path $workDir -Leaf
        if ($parentLeaf -and $parentLeaf -notmatch '^(bin|x64|Release|Debug|Program Files|Program Files \(x86\))$' -and $parentLeaf -ine $stem) {
            $displayName = $parentLeaf
        }
        if ($cmd) { $startCmd = $cmd.Trim() }
    }

    $dedupeKey = ($stemLower + '|' + $cmdMatch.ToLowerInvariant() + '|' + $workDir.ToLowerInvariant())
    if ($seen.ContainsKey($dedupeKey)) { continue }
    $seen[$dedupeKey] = $true

    $healthUrl = ''
    $propsUrl = ''
    if ($port -gt 0) {
        $healthUrl = "http://127.0.0.1:$port"
        try {
            $pr = Invoke-RestMethod -Uri "http://127.0.0.1:$port/props" -TimeoutSec 1 -ErrorAction Stop
            if ($pr -and ($pr.model -or $pr.engine -or $pr.n_ctx)) {
                $healthUrl = "http://127.0.0.1:$port/health"
                $propsUrl = "http://127.0.0.1:$port/props"
                if ($pr.engine) { $displayName = [string]$pr.engine }
            }
        } catch {}
    }

    $detail = if ($port -gt 0) { ":$port · $($p.Name) · PID $pidVal" } else { "$($p.Name) · PID $pidVal" }
    $results += [PSCustomObject]@{
        pid                 = $pidVal
        displayName         = $displayName
        processName         = $stem
        processCommandMatch = $cmdMatch
        workingDirectory    = To-PortableDir $workDir
        startCommand        = $startCmd
        executablePath      = $exe
        port                = $port
        localHealthUrl      = $healthUrl
        localPropsUrl       = $propsUrl
        detail              = $detail
    }
}
ConvertTo-Json -InputObject @($results | Sort-Object @{Expression={$_.port -eq 0}}, DisplayName) -Depth 3 -Compress
""";

        var (ok, stdOut, err) = await PowerController.RunRemotePowerShellAsync(profile, ps, 22, ct);
        if (!ok)
            return new RunningAppsQueryResult(false, err, []);

        try
        {
            var apps = ParseRunningAppsJson(stdOut);
            return new RunningAppsQueryResult(true, $"Found {apps.Count} running user app(s).", apps);
        }
        catch (Exception ex)
        {
            return new RunningAppsQueryResult(false, $"Could not parse running apps: {ex.Message}", []);
        }
    }

    public static RemoteDirectoryListing? ParseRemoteDirectoryJson(string rawStdOut)
    {
        var listing = JsonSerializer.Deserialize<RemoteDirectoryListing>(
            PowerController.ExtractJsonObject(rawStdOut), JsonOptions);
        if (listing is null) return null;
        listing.Drives ??= [];
        listing.Entries ??= [];
        return listing;
    }

    private static void FinalizeParsedScriptStatuses(List<RemoteScriptServiceStatus> list)
    {
        foreach (var s in list)
        {
            s.AppliedOptionValues = s.AppliedOptionValues is not null
                ? new Dictionary<string, string>(s.AppliedOptionValues, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            s.ParsedOptions = ScriptOptionParser.Parse(s.ScriptMetadataHeader);
        }
    }

    public static ScriptAutoDetectResult? ParseScriptAutoDetectJson(string rawStdOut)
    {
        var result = JsonSerializer.Deserialize<ScriptAutoDetectResult>(
            PowerController.ExtractJsonObject(rawStdOut), JsonOptions);
        if (result is not null)
        {
            result.DetectedOptions = ScriptOptionParser.Parse(result.ScriptMetadataHeader);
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
        }
        return result;
    }

    public static List<DiscoveredRunningApp> ParseRunningAppsJson(string rawStdOut)
        => JsonSerializer.Deserialize<List<DiscoveredRunningApp>>(
            PowerController.ExtractJsonArray(rawStdOut), JsonOptions) ?? [];

    public static int? TryExtractLocalPort(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri) && uri.Port is >= 1 and <= 65535)
            return uri.Port;
        return null;
    }
}
