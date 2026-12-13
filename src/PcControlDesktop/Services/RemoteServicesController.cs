using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using PcControlDesktop.Models;

namespace PcControlDesktop.Services;

public sealed record ServicesQueryResult(bool Success, string Message, List<RemoteServiceStatus> Services);
public sealed record ScriptServicesQueryResult(bool Success, string Message, List<RemoteScriptServiceStatus> Scripts);
public sealed record AuthorizedKeysQueryResult(bool Success, string Message, RemoteSshdInfo? Info);

public sealed partial class RemoteServicesController
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    [GeneratedRegex(@"^[A-Za-z0-9._\-\$ ]{1,128}$")]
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
            return new ServicesQueryResult(true, "No Windows services configured.", []);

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

    public Task<CommandResult> EnableServiceAsync(PcProfile profile, string serviceName, CancellationToken ct)
    {
        if (!IsSafeServiceName(serviceName))
            return Task.FromResult(new CommandResult(false, $"Invalid service name: '{serviceName}'."));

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
        return PowerController.RunRemotePowerShellOutcomeAsync(profile, script, 25, $"{serviceName} enabled and running.", ct);
    }

    public Task<CommandResult> DisableServiceAsync(PcProfile profile, string serviceName, CancellationToken ct)
    {
        if (!IsSafeServiceName(serviceName))
            return Task.FromResult(new CommandResult(false, $"Invalid service name: '{serviceName}'."));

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
        return PowerController.RunRemotePowerShellOutcomeAsync(profile, script, 25, $"{serviceName} stopped and disabled.", ct);
    }

    public Task<CommandResult> RestartServiceAsync(PcProfile profile, string serviceName, CancellationToken ct)
    {
        if (!IsSafeServiceName(serviceName))
            return Task.FromResult(new CommandResult(false, $"Invalid service name: '{serviceName}'."));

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
        return PowerController.RunRemotePowerShellOutcomeAsync(profile, script, 25, $"{serviceName} restarted.", ct);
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

        string specBlocks = string.Join(",\n", scripts.Select(s => $@"
[PSCustomObject]@{{
    id        = '{PowerController.EscapePsSingleQuoted(s.Id)}'
    workDir   = '{PowerController.EscapePsSingleQuoted(s.WorkingDirectory)}'
    glob      = '{PowerController.EscapePsSingleQuoted(s.ScriptGlob)}'
    procName  = '{PowerController.EscapePsSingleQuoted(s.ProcessName)}'
    cmdMatch  = '{PowerController.EscapePsSingleQuoted(s.ProcessCommandMatch)}'
    healthUrl = '{PowerController.EscapePsSingleQuoted(s.LocalHealthUrl)}'
    propsUrl  = '{PowerController.EscapePsSingleQuoted(s.LocalPropsUrl)}'
}}"));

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
    $healthOk = $null
    $loadedModel = ''
    $ctxLen = 0
    $detail = ''

    if ($running -and -not [string]::IsNullOrWhiteSpace($spec.healthUrl)) {{
        try {{
            $h = Invoke-RestMethod -Uri $spec.healthUrl -Method Get -TimeoutSec 2 -ErrorAction Stop
            $healthOk = $true
            if ($h -and $h.status) {{ $detail = ""Health: $($h.status)"" }}
        }} catch {{
            $healthOk = $false
            $detail = 'Process running (endpoint warming up)'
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

    [PSCustomObject]@{{
        id                = $spec.id
        running           = $running
        pids              = $pids
        healthOk          = $healthOk
        loadedModel       = $loadedModel
        contextLength     = $ctxLen
        detail            = $detail
        discoveredScripts = $discovered
    }}
}}
ConvertTo-Json -InputObject @($results) -Depth 4 -Compress
";

        var (ok, stdOut, err) = await PowerController.RunRemotePowerShellAsync(profile, ps, 20, ct);
        if (!ok)
            return new ScriptServicesQueryResult(false, err, []);

        try
        {
            var parsed = JsonSerializer.Deserialize<List<RemoteScriptServiceStatus>>(
                PowerController.ExtractJsonArray(stdOut), JsonOptions) ?? [];
            return new ScriptServicesQueryResult(true, "App launchers refreshed.", parsed);
        }
        catch (Exception ex)
        {
            return new ScriptServicesQueryResult(false, $"Could not parse script status: {ex.Message}", []);
        }
    }

    public Task<CommandResult> StartScriptServiceAsync(
        PcProfile profile,
        ManagedScriptService service,
        string? overrideScriptFile,
        CancellationToken ct)
    {
        string effectiveCommand = ResolveEffectiveScriptCommand(service, overrideScriptFile);
        string workDirEsc = PowerController.EscapePsSingleQuoted(service.WorkingDirectory);
        string cmdEsc = PowerController.EscapePsSingleQuoted(effectiveCommand);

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
$cmd = '{cmdEsc}'
$shellCmd = ""cmd.exe /c `""cd /d `""$dir`"" && $cmd`""""
$r = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{{
    CommandLine      = $shellCmd
    CurrentDirectory = $dir
}}
if ($r.ReturnValue -ne 0) {{
    throw ""Win32_Process.Create failed with code $($r.ReturnValue)""
}}
Write-Output ""Started {PowerController.EscapePsSingleQuoted(service.DisplayName)} detached (PID $($r.ProcessId)).""
";
        return PowerController.RunRemotePowerShellOutcomeAsync(profile, ps, 16, $"Started {service.DisplayName}.", ct);
    }

    public Task<CommandResult> StopScriptServiceAsync(
        PcProfile profile,
        ManagedScriptService service,
        CancellationToken ct)
    {
        string ps;
        if (!string.IsNullOrWhiteSpace(service.StopCommand))
        {
            string workDirEsc = PowerController.EscapePsSingleQuoted(service.WorkingDirectory);
            string stopEsc = PowerController.EscapePsSingleQuoted(service.StopCommand);
            ps = $@"
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$dir = [Environment]::ExpandEnvironmentVariables('{workDirEsc}')
if ($dir.StartsWith('~/') -or $dir.StartsWith('~\')) {{ $dir = Join-Path $env:USERPROFILE $dir.Substring(2) }}
if (Test-Path -LiteralPath $dir) {{ Set-Location -LiteralPath $dir }}
& cmd.exe /c '{stopEsc}'
Write-Output ""Stopped {PowerController.EscapePsSingleQuoted(service.DisplayName)}.""
";
        }
        else
        {
            string procEsc = PowerController.EscapePsSingleQuoted(service.ProcessName.Trim());
            string matchEsc = PowerController.EscapePsSingleQuoted(service.ProcessCommandMatch.Trim());
            ps = $@"
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$target = '{procEsc}'
if (-not $target.EndsWith('.exe', [StringComparison]::OrdinalIgnoreCase)) {{ $target = ""$target.exe"" }}
$cmdMatch = '{matchEsc}'
$procs = @(Get-CimInstance -ClassName Win32_Process | Where-Object {{
    $_.Name -ieq $target -and (
        [string]::IsNullOrWhiteSpace($cmdMatch) -or
        ($_.CommandLine -and $_.CommandLine.IndexOf($cmdMatch, [StringComparison]::OrdinalIgnoreCase) -ge 0)
    )
}})
if ($procs.Count -eq 0) {{
    Write-Output ""{PowerController.EscapePsSingleQuoted(service.DisplayName)} is already stopped.""
}} else {{
    foreach ($p in $procs) {{
        Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
    }}
    Write-Output ""Stopped $($procs.Count) process(es) for {PowerController.EscapePsSingleQuoted(service.DisplayName)}.""
}}
";
        }

        return PowerController.RunRemotePowerShellOutcomeAsync(profile, ps, 16, $"Stopped {service.DisplayName}.", ct);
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

    public Task<CommandResult> RevokeRemoteAuthorizedKeyAsync(
        PcProfile profile,
        string keyBase64,
        CancellationToken ct)
    {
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
        return PowerController.RunRemotePowerShellOutcomeAsync(profile, ps, 16, "Authorized key revoked.", ct);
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
}
