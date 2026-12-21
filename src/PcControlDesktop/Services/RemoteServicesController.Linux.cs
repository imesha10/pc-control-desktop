using System.Text;
using System.Text.Json;
using PcControlDesktop.Models;

namespace PcControlDesktop.Services;

public sealed partial class RemoteServicesController
{
    private static async Task<(bool Ok, string StdOut, string Err)> RunLinuxPythonJsonAsync(
        PcProfile profile,
        string pythonScript,
        int timeoutSeconds,
        CancellationToken ct)
    {
        string normalized = pythonScript.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal);
        string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(normalized));
        return await PowerController.RunRemoteBashAsync(
            profile,
            $"python3 -c \"import base64; exec(base64.b64decode('{b64}').decode('utf-8'))\"",
            timeoutSeconds,
            ct);
    }

    // -------------------------------------------------------------------------
    // Systemd Services (system + user: units)
    // -------------------------------------------------------------------------

    private async Task<ServicesQueryResult> GetLinuxServicesStatusAsync(
        PcProfile profile,
        IReadOnlyList<ManagedWindowsService> entries,
        CancellationToken ct)
    {
        string reqJson = JsonSerializer.Serialize(entries.Select(e => new
        {
            name = e.ServiceName.Trim(),
            label = e.EffectiveLabel,
            scope = e.Scope ?? string.Empty
        }));
        string reqB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(reqJson));

        string py = $@"
import base64, json, subprocess

items = json.loads(base64.b64decode('{reqB64}').decode('utf-8'))
results = []

def run(cmd):
    try:
        return subprocess.check_output(cmd, stderr=subprocess.DEVNULL, text=True, timeout=4).strip()
    except Exception:
        return ''

for it in items:
    req = it['name']
    is_user = req.startswith('user:') or it.get('scope', '').lower() == 'user'
    unit = req[5:] if req.startswith('user:') else req
    if not unit.endswith('.service') and '.' not in unit:
        unit_q = unit + '.service'
    else:
        unit_q = unit
    base = ['systemctl', '--user'] if is_user else ['systemctl']
    out = run(base + ['show', unit_q, '-p', 'LoadState,ActiveState,UnitFileState,Description,Id', '--no-pager'])
    kv = {{}}
    for line in out.splitlines():
        if '=' in line:
            k, v = line.split('=', 1)
            kv[k.strip()] = v.strip()
    load_state = kv.get('LoadState', 'not-found')
    active_state = kv.get('ActiveState', 'inactive')
    unit_file_state = kv.get('UnitFileState', 'static')
    exists = load_state != 'not-found'
    status = 'NotFound' if not exists else ('Running' if active_state == 'active' else ('Failed' if active_state == 'failed' else ('Starting' if active_state == 'activating' else 'Stopped')))
    start_type = 'Automatic' if unit_file_state in ('enabled', 'enabled-runtime') else ('Disabled' if unit_file_state in ('disabled', 'masked', 'masked-runtime') else ('Manual' if unit_file_state in ('static', 'indirect', 'alias') else 'Unknown'))
    actual = ('user:' + kv.get('Id', unit_q)) if is_user else kv.get('Id', unit_q)
    desc = kv.get('Description') or it.get('label') or unit
    results.append({{
        'RequestedName': req,
        'ActualName': actual if exists else req,
        'DisplayName': desc,
        'Status': status,
        'StartType': start_type,
        'Scope': 'user' if is_user else 'system',
        'Exists': exists
    }})

print(json.dumps(results))
";
        var (ok, stdOut, err) = await RunLinuxPythonJsonAsync(profile, py, 16, ct);
        if (!ok) return new ServicesQueryResult(false, err, []);

        try
        {
            var parsed = JsonSerializer.Deserialize<List<RemoteServiceStatus>>(
                PowerController.ExtractJsonArray(stdOut), JsonOptions) ?? [];
            return new ServicesQueryResult(true, "Systemd services refreshed.", parsed);
        }
        catch (Exception ex)
        {
            return new ServicesQueryResult(false, $"Could not parse systemd service status: {ex.Message}", []);
        }
    }

    private async Task<ServicesQueryResult> ListAllLinuxServicesAsync(PcProfile profile, CancellationToken ct)
    {
        const string py = """
import json, subprocess

def run(cmd):
    try:
        return subprocess.check_output(cmd, stderr=subprocess.DEVNULL, text=True, timeout=8).strip()
    except Exception:
        return ""

results = []
seen = set()

def collect(is_user):
    base = ["systemctl", "--user"] if is_user else ["systemctl"]
    prefix = "user:" if is_user else ""
    scope = "user" if is_user else "system"

    active_map = {}
    desc_map = {}
    for line in run(base + ["list-units", "--type=service", "--all", "--no-pager", "--no-legend", "--plain"]).splitlines():
        parts = line.split(None, 4)
        if len(parts) >= 4:
            uid = parts[0].strip()
            active = parts[2].strip()
            desc = parts[4].strip() if len(parts) >= 5 else uid
            active_map[uid] = active
            desc_map[uid] = desc

    for line in run(base + ["list-unit-files", "--type=service", "--no-pager", "--no-legend"]).splitlines():
        parts = line.split()
        if len(parts) < 2:
            continue
        uid = parts[0].strip()
        if "@" in uid and uid.endswith("@.service"):
            continue
        uf_state = parts[1].strip()
        req = prefix + uid
        if req in seen:
            continue
        seen.add(req)
        active = active_map.get(uid, "inactive")
        status = "Running" if active == "active" else ("Failed" if active == "failed" else ("Starting" if active == "activating" else "Stopped"))
        start_type = "Automatic" if uf_state in ("enabled", "enabled-runtime") else ("Disabled" if uf_state in ("disabled", "masked", "masked-runtime") else "Manual")
        clean_name = desc_map.get(uid) or uid.replace(".service", "")
        results.append({
            "RequestedName": req,
            "ActualName": req,
            "DisplayName": (f"[user] {clean_name}" if is_user and not clean_name.startswith("[user]") else clean_name),
            "Status": status,
            "StartType": start_type,
            "Scope": scope,
            "Exists": True
        })

collect(True)
collect(False)
results.sort(key=lambda x: (0 if x["Scope"] == "user" else 1, x["DisplayName"].lower()))
print(json.dumps(results))
""";
        var (ok, stdOut, err) = await RunLinuxPythonJsonAsync(profile, py, 20, ct);
        if (!ok) return new ServicesQueryResult(false, err, []);

        try
        {
            var parsed = JsonSerializer.Deserialize<List<RemoteServiceStatus>>(
                PowerController.ExtractJsonArray(stdOut), JsonOptions) ?? [];
            return new ServicesQueryResult(true, $"Found {parsed.Count} systemd service(s).", parsed);
        }
        catch (Exception ex)
        {
            return new ServicesQueryResult(false, $"Could not parse systemd services: {ex.Message}", []);
        }
    }

    private static Task<CommandResult> ControlLinuxServiceAsync(
        PcProfile profile,
        string rawServiceName,
        string mode, // "enable" | "disable" | "restart"
        CancellationToken ct)
    {
        if (!IsSafeServiceName(rawServiceName))
            return Task.FromResult(new CommandResult(false, $"Invalid service name: '{rawServiceName}'."));

        string trimmed = rawServiceName.Trim();
        bool isUser = trimmed.StartsWith("user:", StringComparison.OrdinalIgnoreCase);
        string unit = isUser ? trimmed[5..] : trimmed;
        string esc = PowerController.EscapeBashSingleQuoted(unit);
        string ctl = isUser ? "systemctl --user" : "sudo -n /usr/bin/systemctl";

        string cmdBody = mode switch
        {
            "enable" => $"{ctl} enable --now '{esc}' 2>/dev/null || {ctl} start '{esc}'\necho '{esc} enabled and running.'",
            "disable" => $"{ctl} disable --now '{esc}' 2>/dev/null || {ctl} stop '{esc}'\necho '{esc} stopped and disabled.'",
            _ => $"{ctl} restart '{esc}'\necho '{esc} restarted.'"
        };

        string script = $"set -euo pipefail\n{cmdBody}";
        string fallback = mode switch
        {
            "enable" => $"{unit} enabled and running.",
            "disable" => $"{unit} stopped and disabled.",
            _ => $"{unit} restarted."
        };
        return PowerController.RunRemoteBashOutcomeAsync(profile, script, 25, fallback, ct);
    }

    // -------------------------------------------------------------------------
    // Linux Apps & Scripts Launchers (SIGTERM-first graceful stop!)
    // -------------------------------------------------------------------------

    private async Task<ScriptServicesQueryResult> GetLinuxScriptServicesStatusAsync(
        PcProfile profile,
        IReadOnlyList<ManagedScriptService> scripts,
        CancellationToken ct)
    {
        string specsJson = JsonSerializer.Serialize(scripts.Select(s =>
        {
            string effCmd = ResolveEffectiveScriptCommand(s);
            string scriptPath = ScriptOptionParser.ExtractScriptFilePath(s.WorkingDirectory, effCmd) ?? string.Empty;
            return new
            {
                id = s.Id,
                workDir = s.WorkingDirectory,
                glob = s.ScriptGlob,
                scriptPath,
                procName = s.ProcessName,
                cmdMatch = s.ProcessCommandMatch,
                healthUrl = s.LocalHealthUrl,
                propsUrl = s.LocalPropsUrl
            };
        }));
        string specsB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(specsJson));

        string py = $@"
import base64, glob, json, os, pwd, re, subprocess, urllib.request, ssl

specs = json.loads(base64.b64decode('{specsB64}').decode('utf-8'))

def resolve_dir(p):
    if not p: return os.path.expanduser('~')
    if p == '~': return os.path.expanduser('~')
    if p.startswith('~/'): return os.path.expanduser(p)
    return os.path.expandvars(p)

# Collect processes & parent map so child listeners (e.g. webserver.py under a .sh wrapper) are found
procs = []
children_by_ppid = {{}}
for pdir in glob.glob('/proc/[0-9]*'):
    try:
        pid = int(os.path.basename(pdir))
        comm = open(os.path.join(pdir, 'comm'), encoding='utf-8', errors='replace').read().strip()
        cmd = open(os.path.join(pdir, 'cmdline'), 'rb').read().replace(b'\x00', b' ').decode('utf-8', errors='replace').strip()
        ppid = 0
        stat_txt = open(os.path.join(pdir, 'stat'), encoding='utf-8', errors='replace').read()
        rp = stat_txt.rfind(')')
        if rp != -1:
            fields = stat_txt[rp + 2:].split()
            if len(fields) >= 2:
                ppid = int(fields[1])
        procs.append((pid, comm, cmd))
        children_by_ppid.setdefault(ppid, []).append(pid)
    except (OSError, ValueError):
        continue

# Map listening ports by PID using ss
listen_by_pid = {{}}
try:
    ss_out = subprocess.check_output(['ss', '-tlnp'], stderr=subprocess.DEVNULL, text=True, timeout=4)
    for line in ss_out.splitlines()[1:]:
        parts = line.split()
        if len(parts) < 4: continue
        la = parts[3]
        if ':' not in la: continue
        try:
            port = int(la.rsplit(':', 1)[1])
        except ValueError:
            continue
        if port >= 49152: continue
        for m in re.finditer(r'pid=(\d+)', line):
            pid = int(m.group(1))
            if pid not in listen_by_pid or port < listen_by_pid[pid]:
                listen_by_pid[pid] = port
except Exception:
    pass

ctx_noverify = ssl.create_default_context()
ctx_noverify.check_hostname = False
ctx_noverify.verify_mode = ssl.CERT_NONE

def http_get_json(url, timeout=2.0):
    req = urllib.request.Request(url, headers={{'User-Agent': 'PcControl/1.8'}})
    with urllib.request.urlopen(req, timeout=timeout, context=ctx_noverify) as resp:
        raw = resp.read(65536).decode('utf-8', errors='replace')
        return resp.status, raw

results = []
for spec in specs:
    sid = spec['id']
    safe_id = re.sub(r'[^A-Za-z0-9._\-]', '_', sid or 'script')
    pname = (spec.get('procName') or '').strip().lower()
    cmatch = (spec.get('cmdMatch') or '').strip().lower()
    matched_pids = []
    for pid, comm, cmd in procs:
        cl = comm.lower()
        cmdl = cmd.lower()
        if f'{{safe_id}}.sh' in cmdl:
            matched_pids.append(pid)
            continue
        if pname or cmatch:
            name_ok = (not pname) or (cl == pname) or (pname in ('python', 'python3') and cl.startswith('python'))
            cmd_ok = (not cmatch) or (cmatch in cmdl)
            if name_ok and cmd_ok:
                matched_pids.append(pid)
    matched_pids = sorted(set(matched_pids))
    running = len(matched_pids) > 0
    lport = 0
    seen_tree = set()
    queue = list(matched_pids)
    while queue:
        cur = queue.pop(0)
        if cur in seen_tree:
            continue
        seen_tree.add(cur)
        if cur in listen_by_pid and (lport == 0 or listen_by_pid[cur] < lport):
            lport = listen_by_pid[cur]
        queue.extend(children_by_ppid.get(cur, ()))

    health_ok = None
    loaded_model = ''
    ctx_len = 0
    detail = ''
    hurl = (spec.get('healthUrl') or '').strip()
    if not hurl and lport > 0:
        hurl = f'http://127.0.0.1:{{lport}}'

    if running and hurl:
        try:
            code, body = http_get_json(hurl, 2.0)
            if code < 500:
                health_ok = True
                try:
                    j = json.loads(body)
                    if isinstance(j, dict) and j.get('status'):
                        st_val = j['status']
                        detail = f'Health: {{st_val}}'
                except Exception:
                    pass
        except Exception:
            health_ok = False
            detail = 'Process running (warming up)'

    purl = (spec.get('propsUrl') or '').strip()
    if running and purl:
        try:
            code, body = http_get_json(purl, 2.0)
            if code == 200:
                pr = json.loads(body)
                if isinstance(pr, dict):
                    loaded_model = str(pr.get('model') or '')
                    ctx_len = int(pr.get('n_ctx') or 0)
                    xed = pr.get('xedeek')
                    if isinstance(xed, dict):
                        if not loaded_model and xed.get('model'):
                            loaded_model = str(xed['model'])
                        if ctx_len == 0 and xed.get('max_ctx'):
                            ctx_len = int(xed['max_ctx'])
        except Exception:
            pass

    discovered = []
    sg = (spec.get('glob') or '').strip()
    if sg:
        wd = resolve_dir(spec.get('workDir') or '~')
        if os.path.isdir(wd):
            discovered = sorted(os.path.basename(f) for f in glob.glob(os.path.join(wd, sg)) if os.path.isfile(f))

    meta_scanned = False
    meta_header = ''
    sp_raw = (spec.get('scriptPath') or '').strip()
    if sp_raw:
        sp = resolve_dir(sp_raw)
        if os.path.isfile(sp):
            meta_scanned = True
            try:
                with open(sp, encoding='utf-8', errors='replace') as sf:
                    chunk = sf.read(24576)
                if '@pccontrol:' in chunk.lower():
                    hdr_lines = chunk.splitlines()[:200]
                    meta_header = '\n'.join(hdr_lines)[:16384]
            except OSError:
                pass

    applied_opts = {{}}
    if running:
        try:
            user_tok = os.environ.get('USER') or pwd.getpwuid(os.getuid()).pw_name
            opts_path = f'/tmp/pccontrol-logs-{{user_tok}}/{{safe_id}}.opts.json'
            if os.path.isfile(opts_path):
                loaded_opts = json.loads(open(opts_path, encoding='utf-8', errors='replace').read())
                if isinstance(loaded_opts, dict):
                    applied_opts = {{str(k): str(v) for k, v in loaded_opts.items()}}
        except Exception:
            pass

    results.append({{
        'id': sid,
        'running': running,
        'pids': matched_pids,
        'listeningPort': lport,
        'healthOk': health_ok,
        'loadedModel': loaded_model,
        'contextLength': ctx_len,
        'detail': detail,
        'discoveredScripts': discovered,
        'scriptMetadataScanned': meta_scanned,
        'scriptMetadataHeader': meta_header,
        'appliedOptionValues': applied_opts
    }})

print(json.dumps(results))
";
        var (ok, stdOut, err) = await RunLinuxPythonJsonAsync(profile, py, 20, ct);
        if (!ok) return new ScriptServicesQueryResult(false, err, []);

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

    private Task<CommandResult> StartLinuxScriptServiceAsync(
        PcProfile profile,
        ManagedScriptService service,
        string? overrideScriptFile,
        CancellationToken ct)
    {
        var launchOptions = ScriptOptionParser.ResolveLaunchOptions(service);
        string baseCommand = ResolveEffectiveScriptCommand(service, overrideScriptFile);
        string effectiveCommand = ScriptOptionParser.AppendCliOptionArgs(baseCommand, service, isLinux: true);
        string safeId = SanitizeSafeFileToken(service.Id);
        string workDirEsc = PowerController.EscapeBashSingleQuoted(service.WorkingDirectory);
        string labelEsc = PowerController.EscapeBashSingleQuoted(service.DisplayName);
        string cmdB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(effectiveCommand));
        string envExports = ScriptOptionParser.BuildLinuxEnvExports(launchOptions);
        string envB64 = string.IsNullOrEmpty(envExports)
            ? string.Empty
            : Convert.ToBase64String(Encoding.UTF8.GetBytes(envExports));
        string optsJsonB64 = launchOptions.Count > 0
            ? Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(launchOptions)))
            : string.Empty;

        string bash = $@"
set -euo pipefail
resolve_dir() {{
  local p=""$1""
  if [ -z ""$p"" ] || [ ""$p"" = ""~"" ]; then echo ""$HOME""; return; fi
  if [[ ""$p"" == ""~/""* ]]; then echo ""$HOME/${{p#""~/""}}""; return; fi
  echo ""$p""
}}
dir=""$(resolve_dir '{workDirEsc}')""
if [ ! -d ""$dir"" ]; then
  echo ""Working directory not found: $dir"" >&2
  exit 1
fi

logDir=""/tmp/pccontrol-logs-${{USER:-$(id -un)}}""
mkdir -p ""$logDir""
wrapSh=""$logDir/{safeId}.sh""
logFile=""$logDir/{safeId}.log""
pidFile=""$logDir/{safeId}.pid""
optsFile=""$logDir/{safeId}.opts.json""
rm -f ""$logFile""

if [ -n '{optsJsonB64}' ]; then
  echo '{optsJsonB64}' | base64 -d > ""$optsFile""
else
  rm -f ""$optsFile""
fi

cmdLine=""$(echo '{cmdB64}' | base64 -d)""
cat > ""$wrapSh"" <<'EOF'
#!/usr/bin/env bash
export PATH=""$HOME/.local/bin:$HOME/.cargo/bin:$PATH""
export PYTHONUNBUFFERED=1
export PYTHONIOENCODING=utf-8
EOF
if [ -n '{envB64}' ]; then
  echo '{envB64}' | base64 -d >> ""$wrapSh""
fi
printf 'cd %q\n' ""$dir"" >> ""$wrapSh""
printf 'exec %s\n' ""$cmdLine"" >> ""$wrapSh""
chmod +x ""$wrapSh""

setsid bash ""$wrapSh"" > ""$logFile"" 2>&1 < /dev/null &
newPid=$!
printf '%s\n' ""$newPid"" > ""$pidFile""
sleep 0.9
echo ""Started {labelEsc} (PID $newPid).""
";
        return PowerController.RunRemoteBashOutcomeAsync(profile, bash, 22, $"Started {service.DisplayName}.", ct);
    }

    private Task<CommandResult> StopLinuxScriptServiceAsync(
        PcProfile profile,
        ManagedScriptService service,
        CancellationToken ct)
    {
        string safeId = SanitizeSafeFileToken(service.Id);
        string labelEsc = PowerController.EscapeBashSingleQuoted(service.DisplayName);

        if (!string.IsNullOrWhiteSpace(service.StopCommand))
        {
            string workDirEsc = PowerController.EscapeBashSingleQuoted(service.WorkingDirectory);
            string stopB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(service.StopCommand));
            string bashCustom = $@"
set -euo pipefail
dir='{workDirEsc}'
[[ ""$dir"" == ""~/""* ]] && dir=""$HOME/${{dir#""~/""}}""
[ ""$dir"" = ""~"" ] && dir=""$HOME""
[ -d ""$dir"" ] && cd ""$dir""
stopCmd=""$(echo '{stopB64}' | base64 -d)""
bash -c ""$stopCmd""
rm -f ""/tmp/pccontrol-logs-${{USER:-$(id -un)}}/{safeId}.opts.json""
echo ""Stopped {labelEsc}.""
";
            return PowerController.RunRemoteBashOutcomeAsync(profile, bashCustom, 26, $"Stopped {service.DisplayName}.", ct);
        }

        string procEsc = PowerController.EscapeBashSingleQuoted(service.ProcessName.Trim().ToLowerInvariant());
        string matchEsc = PowerController.EscapeBashSingleQuoted(service.ProcessCommandMatch.Trim().ToLowerInvariant());

        // Sends SIGTERM FIRST to the tracked process group so trap-based cleanup (e.g.
        // start-heretic-webui.sh unloading XeDeek VRAM!) completes cleanly before SIGKILL fallback.
        string bash = $@"
set -u
logDir=""/tmp/pccontrol-logs-${{USER:-$(id -un)}}""
pidFile=""$logDir/{safeId}.pid""
wrapMarker=""{safeId}.sh""
targetName='{procEsc}'
cmdMatch='{matchEsc}'

pids=()
if [ -f ""$pidFile"" ]; then
  p=""$(tr -dc '0-9' < ""$pidFile"" || true)""
  if [ -n ""$p"" ] && kill -0 ""$p"" 2>/dev/null; then
    pids+=(""$p"")
    kill -TERM -- ""-$p"" 2>/dev/null || kill -TERM ""$p"" 2>/dev/null || true
  fi
fi

for pdir in /proc/[0-9]*; do
  pid=""${{pdir#/proc/}}""
  [ ""$pid"" = ""$$"" ] && continue
  if [[ "" ${{pids[*]-}} "" == *"" $pid ""* ]]; then continue; fi
  comm=""$(cat ""$pdir/comm"" 2>/dev/null | tr 'A-Z' 'a-z' || true)""
  cmd=""$(tr '\0' ' ' < ""$pdir/cmdline"" 2>/dev/null | tr 'A-Z' 'a-z' || true)""
  matched=0
  if [[ ""$cmd"" == *""$wrapMarker""* ]]; then
    matched=1
  elif [ -n ""$targetName"" ] || [ -n ""$cmdMatch"" ]; then
    nameOk=0
    if [ -z ""$targetName"" ] || [ ""$comm"" = ""$targetName"" ]; then nameOk=1
    elif [[ (""$targetName"" = ""python"" || ""$targetName"" = ""python3"") && ""$comm"" == python* ]]; then nameOk=1
    fi
    cmdOk=0
    if [ -z ""$cmdMatch"" ] || [[ ""$cmd"" == *""$cmdMatch""* ]]; then cmdOk=1; fi
    if [ ""$nameOk"" -eq 1 ] && [ ""$cmdOk"" -eq 1 ]; then matched=1; fi
  fi
  if [ ""$matched"" -eq 1 ]; then
    pids+=(""$pid"")
    kill -TERM ""$pid"" 2>/dev/null || true
  fi
done

if [ ""${{#pids[@]}}"" -eq 0 ]; then
  rm -f ""$pidFile"" ""$logDir/{safeId}.opts.json""
  echo ""{labelEsc} is already stopped.""
  exit 0
fi

# Wait up to 10 seconds for graceful SIGTERM exit (model unload & VRAM release)
alive=()
for _ in $(seq 1 25); do
  alive=()
  for pid in ""${{pids[@]}}""; do
    if kill -0 ""$pid"" 2>/dev/null; then
      alive+=(""$pid"")
    fi
  done
  [ ""${{#alive[@]}}"" -eq 0 ] && break
  sleep 0.4
done

# Escalate to SIGKILL only for survivors
if [ ""${{#alive[@]}}"" -gt 0 ]; then
  for pid in ""${{alive[@]}}""; do
    kill -KILL -- ""-$pid"" 2>/dev/null || kill -KILL ""$pid"" 2>/dev/null || true
  done
  sleep 0.5
fi

rm -f ""$pidFile"" ""$logDir/{safeId}.opts.json""
echo ""Stopped {labelEsc} cleanly.""
";
        return PowerController.RunRemoteBashOutcomeAsync(profile, bash, 28, $"Stopped {service.DisplayName}.", ct);
    }

    private async Task<CommandResult> GetLinuxScriptLogTailAsync(
        PcProfile profile,
        ManagedScriptService service,
        int tailLines,
        CancellationToken ct)
    {
        string safeId = SanitizeSafeFileToken(service.Id);
        int lines = Math.Clamp(tailLines, 10, 200);
        string bash = $@"
logFile=""/tmp/pccontrol-logs-${{USER:-$(id -un)}}/{safeId}.log""
if [ ! -f ""$logFile"" ]; then
  echo '(No log output captured yet. Click Start on this launcher to capture stdout & stderr.)'
else
  tail -n {lines} ""$logFile""
fi
";
        var (ok, stdOut, err) = await PowerController.RunRemoteBashAsync(profile, bash, 12, ct);
        return ok
            ? new CommandResult(true, string.IsNullOrWhiteSpace(stdOut) ? "(Log file is currently empty.)" : stdOut)
            : new CommandResult(false, err);
    }

    // -------------------------------------------------------------------------
    // SSH Authorized Keys
    // -------------------------------------------------------------------------

    private async Task<AuthorizedKeysQueryResult> ListLinuxAuthorizedKeysAsync(PcProfile profile, CancellationToken ct)
    {
        const string py = """
import glob, json, os, re

target = os.path.expanduser("~/.ssh/authorized_keys")
pw_auth = "yes (default)"
for cfg in ["/etc/ssh/sshd_config"] + sorted(glob.glob("/etc/ssh/sshd_config.d/*.conf")):
    try:
        for line in open(cfg, encoding="utf-8", errors="replace"):
            t = line.strip()
            if not t or t.startswith("#"):
                continue
            m = re.match(r"^PasswordAuthentication\s+(\S+)", t, re.IGNORECASE)
            if m:
                pw_auth = m.group(1)
    except OSError:
        pass

lines = []
if os.path.isfile(target):
    try:
        for line in open(target, encoding="utf-8", errors="replace"):
            s = line.strip()
            if s and not s.startswith("#"):
                lines.append(s)
    except OSError:
        pass

print(json.dumps({
    "isAdmin": False,
    "authorizedKeysPath": target,
    "passwordAuthSetting": pw_auth,
    "lines": lines
}))
""";
        var (ok, stdOut, err) = await RunLinuxPythonJsonAsync(profile, py, 14, ct);
        if (!ok) return new AuthorizedKeysQueryResult(false, err, null);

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

    private Task<CommandResult> RevokeLinuxAuthorizedKeyAsync(
        PcProfile profile,
        string keyBase64,
        CancellationToken ct)
    {
        string b64Esc = PowerController.EscapeBashSingleQuoted(keyBase64.Trim());
        string bash = $@"
python3 - '{b64Esc}' <<'PYEOF'
import os, sys
target_b64 = sys.argv[1].strip()
path = os.path.expanduser('~/.ssh/authorized_keys')
if not os.path.isfile(path):
    sys.stderr.write(f'Authorized keys file not found at {{path}}\n')
    sys.exit(1)
lines = open(path, encoding='utf-8').read().splitlines()
after = [l for l in lines if target_b64 not in l]
removed = len(lines) - len(after)
if removed <= 0:
    print('Key was already absent.')
else:
    with open(path, 'w', encoding='utf-8') as f:
        f.write('\n'.join(after) + ('\n' if after else ''))
    os.chmod(path, 0o600)
    print(f'Revoked {{removed}} key entry from {{path}}.')
PYEOF
";
        return PowerController.RunRemoteBashOutcomeAsync(profile, bash, 14, "Authorized key revoked.", ct);
    }

    // -------------------------------------------------------------------------
    // Non-Hardcoded Port Auto-Scan (ss -tlnp + HTTP/HTTPS/LLM probe)
    // -------------------------------------------------------------------------

    private async Task<PortScanQueryResult> ScanLinuxListeningPortsAsync(
        PcProfile profile,
        bool includeHighPorts,
        CancellationToken ct)
    {
        string incHigh = includeHighPorts ? "True" : "False";
        string py = $@"
import json, os, re, ssl, subprocess, urllib.request, urllib.error

INCLUDE_HIGH = {incHigh}
INFRA_PORTS = {{22, 53, 631, 5353}}
RUNTIMES = {{'python', 'python3', 'node', 'bun', 'deno', 'java', 'dotnet', 'ruby', 'php', 'uvicorn', 'gunicorn', 'bash', 'sh'}}

ctx_noverify = ssl.create_default_context()
ctx_noverify.check_hostname = False
ctx_noverify.verify_mode = ssl.CERT_NONE

def run(cmd):
    try:
        return subprocess.check_output(cmd, stderr=subprocess.DEVNULL, text=True, timeout=4)
    except Exception:
        return ''

def infer_name(pid, comm, cmd):
    cl = (comm or '').lower()
    if cl in RUNTIMES and cmd:
        m = re.search(r'([^\s""\'\\]+\.(?:py|js|mjs|cjs|ts|jar|rb|php|sh))', cmd, re.IGNORECASE)
        if m:
            fp = m.group(1)
            d = os.path.dirname(fp)
            if d:
                leaf = os.path.basename(d)
                if leaf and leaf.lower() not in ('src', 'app', 'bin', 'dist', 'build', 'scripts', 'web', 'server', '.'):
                    return leaf
            return os.path.splitext(os.path.basename(fp))[0]
    return comm or f'PID {{pid}}'

def http_probe(scheme, port, path='/', timeout=0.6):
    url = f'{{scheme}}://127.0.0.1:{{port}}{{path}}'
    req = urllib.request.Request(url, headers={{'Accept': 'text/html,application/json;q=0.9,*/*;q=0.8', 'User-Agent': 'PcControlScanner/1.8'}})
    try:
        with urllib.request.urlopen(req, timeout=timeout, context=ctx_noverify) as r:
            body = r.read(4096).decode('utf-8', errors='replace')
            return True, r.status, r.headers.get('Content-Type', ''), r.headers.get('WWW-Authenticate', ''), body
    except urllib.error.HTTPError as e:
        body = ''
        try:
            body = e.read(4096).decode('utf-8', errors='replace')
        except Exception:
            pass
        return True, e.code, e.headers.get('Content-Type', '') if e.headers else '', e.headers.get('WWW-Authenticate', '') if e.headers else '', body
    except Exception:
        return False, 0, '', '', ''

ss_out = run(['ss', '-tlnp'])
grouped = {{}}
for line in ss_out.splitlines()[1:]:
    parts = line.split()
    if len(parts) < 4: continue
    la = parts[3]
    if ':' not in la: continue
    addr, port_s = la.rsplit(':', 1)
    addr = addr.strip('[]')
    try:
        port = int(port_s)
    except ValueError:
        continue
    if port in INFRA_PORTS: continue
    if not INCLUDE_HIGH and port >= 49152: continue
    m_pid = re.search(r'pid=(\d+)', line)
    pid = int(m_pid.group(1)) if m_pid else 0
    is_loop = addr in ('127.0.0.1', '::1')
    if port not in grouped:
        grouped[port] = {{'port': port, 'bind': addr, 'loop': is_loop, 'pid': pid}}
    elif not is_loop:
        grouped[port]['loop'] = False
        grouped[port]['bind'] = addr

results = []
for port in sorted(grouped.keys()):
    e = grouped[port]
    pid = e['pid']
    comm = ''
    cmd = ''
    exe = ''
    if pid > 0:
        try: comm = open(f'/proc/{{pid}}/comm').read().strip()
        except OSError: pass
        try: cmd = open(f'/proc/{{pid}}/cmdline', 'rb').read().replace(b'\x00', b' ').decode('utf-8', errors='replace').strip()
        except OSError: pass
        try: exe = os.readlink(f'/proc/{{pid}}/exe')
        except OSError: pass

    proto = 'TCP'
    use_https = False
    title = ''
    model = ''
    engine = ''
    auth_realm = ''

    ok, code, ct, www, body = http_probe('http', port)
    plain_https = ok and code == 400 and any(k in body.upper() for k in ('HTTPS', 'SSL', 'TLS'))
    if ok and not plain_https:
        proto = 'HTTP'
    else:
        ok2, code2, ct2, www2, body2 = http_probe('https', port)
        if ok2:
            proto, use_https = 'HTTPS', True
            code, ct, www, body = code2, ct2, www2, body2

    if proto in ('HTTP', 'HTTPS'):
        if www:
            mm = re.search(r'realm=""([^""]+)""', www, re.IGNORECASE)
            if mm: auth_realm = mm.group(1).strip()
        mt = re.search(r'<title[^>]*>([^<]+)</title>', body, re.IGNORECASE)
        if mt:
            title = re.sub(r'\s+', ' ', mt.group(1)).strip()[:48]
        if code not in (401, 403):
            scheme = 'https' if use_https else 'http'
            pok, pcode, _pct, _pw, pbody = http_probe(scheme, port, '/props', 0.8)
            if pok and pcode == 200:
                try:
                    pr = json.loads(pbody)
                    if isinstance(pr, dict) and (pr.get('model') or pr.get('engine') or pr.get('n_ctx') or pr.get('xedeek')):
                        proto = 'LLM API'
                        model = str(pr.get('model') or '')
                        engine = str(pr.get('engine') or '')
                        if isinstance(pr.get('xedeek'), dict):
                            engine = engine or 'XeDeek'
                            model = model or str(pr['xedeek'].get('model') or '')
                except Exception:
                    pass
            if proto != 'LLM API':
                mok, mcode, _mct, _mw, mbody = http_probe(scheme, port, '/v1/models', 0.8)
                if mok and mcode == 200:
                    try:
                        md = json.loads(mbody)
                        data = md.get('data') if isinstance(md, dict) else None
                        if isinstance(data, list):
                            proto = 'LLM API'
                            for item in data:
                                if isinstance(item, dict) and item.get('loaded'):
                                    model = str(item.get('id') or ''); break
                            if not model and data and isinstance(data[0], dict):
                                model = str(data[0].get('id') or '')
                    except Exception:
                        pass

    friendly = engine or (title if title and title.lower() not in ('home', 'index', 'login', 'error', '404', 'document') else infer_name(pid, comm, cmd))
    if model:
        detail = f'Model: {{model}}'
    elif title:
        detail = title
    elif auth_realm:
        detail = f'Web UI · Login ({{auth_realm}})'
    elif code in (401, 403):
        detail = 'Web UI · Login required'
    else:
        svc_lbl = comm or 'service'
        detail = f'{{svc_lbl}} · PID {{pid}}' if pid > 0 else 'TCP listener'

    results.append({{
        'port': port,
        'bindAddress': e['bind'],
        'loopbackOnly': e['loop'],
        'pid': pid,
        'processName': comm or 'unknown',
        'suggestedName': friendly,
        'protocol': proto,
        'useHttps': use_https,
        'detail': detail,
        'loadedModel': model,
        'executablePath': exe
    }})

print(json.dumps(results))
";
        var (ok, stdOut, err) = await RunLinuxPythonJsonAsync(profile, py, 24, ct);
        if (!ok) return new PortScanQueryResult(false, err, []);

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

    // -------------------------------------------------------------------------
    // Remote Directory Browser & Script Auto-Detection
    // -------------------------------------------------------------------------

    private async Task<RemoteDirectoryResult> BrowseLinuxDirectoryAsync(
        PcProfile profile,
        string? targetPath,
        CancellationToken ct)
    {
        string pathB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(targetPath?.Trim() ?? "~"));
        string py = $@"
import base64, datetime, json, os

home = os.path.expanduser('~')
raw = base64.b64decode('{pathB64}').decode('utf-8').strip() or '~'
if raw == '~':
    req = home
elif raw.startswith('~/'):
    req = os.path.join(home, raw[2:])
else:
    req = os.path.expandvars(raw)

if os.path.isfile(req):
    req = os.path.dirname(req)
while req and not os.path.isdir(req):
    parent = os.path.dirname(req)
    if not parent or parent == req:
        req = home; break
    req = parent

cur = os.path.abspath(req)
parent = os.path.dirname(cur)
if parent == cur: parent = ''

if cur == home:
    disp = '~'
elif cur.startswith(home + '/'):
    disp = '~/' + cur[len(home) + 1:]
else:
    disp = cur

dirs, files = [], []
try:
    for name in os.listdir(cur):
        full = os.path.join(cur, name)
        try:
            st = os.stat(full)
            is_dir = os.path.isdir(full)
            mod = datetime.datetime.fromtimestamp(st.st_mtime).strftime('%Y-%m-%d %H:%M')
            entry = {{
                'name': name,
                'fullPath': full,
                'isDirectory': is_dir,
                'extension': '' if is_dir else os.path.splitext(name)[1].lower(),
                'sizeBytes': 0 if is_dir else int(st.st_size),
                'modified': mod
            }}
            (dirs if is_dir else files).append(entry)
        except OSError:
            pass
except OSError:
    pass

dirs.sort(key=lambda x: x['name'].lower())
files.sort(key=lambda x: x['name'].lower())
entries = (dirs + files)[:320]

print(json.dumps({{
    'currentPath': cur,
    'displayPath': disp,
    'parentPath': parent,
    'userHome': home,
    'drives': ['/', '/home', '/opt'],
    'entries': entries
}}))
";
        var (ok, stdOut, err) = await RunLinuxPythonJsonAsync(profile, py, 16, ct);
        if (!ok) return new RemoteDirectoryResult(false, err, null);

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

    private async Task<ScriptAnalyzeQueryResult> AnalyzeLinuxScriptAsync(
        PcProfile profile,
        string selectedPath,
        CancellationToken ct)
    {
        string pathB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(selectedPath.Trim()));
        string py = $@"
import base64, glob, json, os, re, subprocess, sys

home = os.path.expanduser('~')
raw = base64.b64decode('{pathB64}').decode('utf-8').strip()
target = home if raw == '~' else (os.path.join(home, raw[2:]) if raw.startswith('~/') else os.path.expandvars(raw))
if not os.path.exists(target):
    sys.stderr.write(f'Path not found on remote host: {{target}}\n')
    sys.exit(1)

if os.path.isdir(target):
    wdir = os.path.abspath(target)
    cands = []
    for name in os.listdir(wdir):
        full = os.path.join(wdir, name)
        if not os.path.isfile(full): continue
        ext = os.path.splitext(name)[1].lower()
        nl = name.lower()
        prio = 99
        if re.match(r'^(start|run|launch).*\.sh$', nl): prio = 0
        elif ext == '.sh': prio = 1
        elif re.match(r'^(main|server|app|index|webserver)\.(py|js|mjs)$', nl): prio = 2
        elif os.access(full, os.X_OK): prio = 3
        if prio < 99: cands.append((prio, name, full))
    cands.sort()
    f_full = cands[0][2] if cands else ''
else:
    f_full = os.path.abspath(target)
    wdir = os.path.dirname(f_full)

f_name = os.path.basename(f_full) if f_full else ''
f_stem, ext = os.path.splitext(f_name)
ext = ext.lower()
folder_name = os.path.basename(wdir)

script_glob = ''
selected_script = ''
match_count = 0
if ext == '.sh':
    m = re.match(r'^([A-Za-z0-9]+[-_]).+$', f_stem)
    if m:
        gc = m.group(1) + '*.sh'
        sibs = glob.glob(os.path.join(wdir, gc))
        if len(sibs) >= 2:
            script_glob, selected_script, match_count = gc, f_name, len(sibs)

token = '{{script}}' if script_glob else f_name
start_cmd = ''
proc_name = ''
cmd_match = ''

if ext == '.sh':
    start_cmd = f'bash ""{{token}}""'
elif ext == '.py':
    py_exe = 'python3'
    for v in ('.venv/bin/python3', 'venv/bin/python3'):
        if os.path.isfile(os.path.join(wdir, v)):
            py_exe = f'./{{v}}'; break
    start_cmd = f'{{py_exe}} ""{{f_name}}""'
    proc_name, cmd_match = 'python3', f_name
elif ext in ('.js', '.mjs'):
    start_cmd = f'node ""{{f_name}}""'
    proc_name, cmd_match = 'node', f_name
elif f_name:
    start_cmd = f'./""{{f_name}}""'
    proc_name = f_stem

port = 0
looks_llm = False
meta_header = ''
if f_full and ext in ('.sh', '.py', '.js', '.mjs'):
    try:
        content = open(f_full, encoding='utf-8', errors='replace').read(24576)
        if '@pccontrol:' in content.lower():
            meta_header = '\n'.join(content.splitlines()[:200])[:16384]
        if re.search(r'(xedeek|llama-server|ollama|vllm|/props|/v1/models|--ctx-size)', content, re.IGNORECASE):
            looks_llm = True
        mp = re.search(r'(?:--port|-p)\s*[=\s]\s*(\d{{2,5}})\b', content)
        if not mp:
            mp = re.search(r'(?:PORT|LISTEN_PORT|SERVER_PORT)[""\']?\s*[:=\-]\s*[""\']?(?:\$\{{[A-Z0-9_]+:-)?(\d{{2,5}})\b', content)
        if not mp:
            mp = re.search(r'(?:127\.0\.0\.1|localhost|0\.0\.0\.0):(\d{{2,5}})\b', content)
        if mp:
            v = int(mp.group(1))
            if 1 <= v <= 65535: port = v
        if not proc_name:
            mr = re.search(r'\b(python3?|node|uvicorn|gunicorn|bun|deno)\b[^\n]*?([^\s""\'/]+\.(?:py|js|mjs|cjs))', content)
            if mr:
                proc_name = 'python3' if mr.group(1).startswith('python') else mr.group(1)
                cmd_match = mr.group(2)
    except OSError:
        pass

if not proc_name:
    proc_name = 'bash' if ext == '.sh' else f_stem

hurl = f'http://127.0.0.1:{{port}}/health' if (port and looks_llm) else (f'http://127.0.0.1:{{port}}' if port else '')
purl = f'http://127.0.0.1:{{port}}/props' if (port and looks_llm) else ''

disp_wdir = '~' if wdir == home else ('~/' + wdir[len(home) + 1:] if wdir.startswith(home + '/') else wdir)
nice = re.sub(r'[-_]+', ' ', f_stem or folder_name).strip() or 'Custom App'
parts = []
if proc_name: parts.append(f'Process: {{proc_name}}' + (f' ({{cmd_match}})' if cmd_match else ''))
if port: parts.append(f'Port :{{port}}')
if script_glob: parts.append(f'{{match_count}} scripts ({{script_glob}})')

print(json.dumps({{
    'displayName': nice,
    'workingDirectory': disp_wdir,
    'startCommand': start_cmd,
    'processName': proc_name,
    'processCommandMatch': cmd_match,
    'scriptGlob': script_glob,
    'selectedScript': selected_script,
    'matchingScriptCount': match_count,
    'localHealthUrl': hurl,
    'localPropsUrl': purl,
    'detectedPort': port,
    'summary': ' · '.join(parts),
    'scriptMetadataHeader': meta_header
}}))
";
        var (ok, stdOut, err) = await RunLinuxPythonJsonAsync(profile, py, 18, ct);
        if (!ok) return new ScriptAnalyzeQueryResult(false, err, null);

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

    private async Task<RunningAppsQueryResult> DetectLinuxRunningUserAppsAsync(PcProfile profile, CancellationToken ct)
    {
        const string py = """
import glob, json, os, re, subprocess

home = os.path.expanduser("~")
IGNORE = {
    "systemd", "sshd", "bash", "sh", "zsh", "fish", "dbus-daemon", "pipewire",
    "pipewire-pulse", "wireplumber", "gnome-shell", "gjs", "gsd-media-keys",
    "xdg-desktop-por", "xdg-document-po", "xdg-permission-", "snapd", "cupsd",
    "cups-browsed", "avahi-daemon", "chronyd", "NetworkManager", "ModemManager",
    "polkitd", "udisksd", "upowerd", "colord", "rsyslogd", "cron", "htop", "btop"
}
RUNTIMES = {"python", "python3", "node", "bun", "deno", "java", "uvicorn", "gunicorn", "dotnet", "ruby", "php"}
INFRA_PORTS = {22, 53, 631, 5353}

port_by_pid = {}
try:
    ss_out = subprocess.check_output(["ss", "-tlnp"], stderr=subprocess.DEVNULL, text=True, timeout=4)
    for line in ss_out.splitlines()[1:]:
        parts = line.split()
        if len(parts) < 4 or ":" not in parts[3]:
            continue
        try:
            port = int(parts[3].rsplit(":", 1)[1])
        except ValueError:
            continue
        if port in INFRA_PORTS or port >= 49152:
            continue
        for m in re.finditer(r"pid=(\d+)", line):
            pid = int(m.group(1))
            if pid not in port_by_pid or port < port_by_pid[pid]:
                port_by_pid[pid] = port
except Exception:
    pass

my_uid = os.getuid()
results = []
seen = set()

for pdir in glob.glob("/proc/[0-9]*"):
    try:
        st = os.stat(pdir)
        if st.st_uid != my_uid:
            continue
        pid = int(os.path.basename(pdir))
        comm = open(os.path.join(pdir, "comm"), encoding="utf-8", errors="replace").read().strip()
        cmd = open(os.path.join(pdir, "cmdline"), "rb").read().replace(b"\x00", b" ").decode("utf-8", errors="replace").strip()
        cwd = os.readlink(os.path.join(pdir, "cwd")) if os.path.exists(os.path.join(pdir, "cwd")) else home
        exe = os.readlink(os.path.join(pdir, "exe")) if os.path.exists(os.path.join(pdir, "exe")) else ""
    except OSError:
        continue
    if comm in IGNORE or not cmd:
        continue
    port = port_by_pid.get(pid, 0)
    is_rt = comm.lower() in RUNTIMES
    if port == 0 and not is_rt:
        continue
    cmd_match = ""
    disp_name = comm
    if is_rt:
        m = re.search(r"([^\s\"'/]+\.(?:py|js|mjs|cjs|ts|jar|rb|php))", cmd, re.IGNORECASE)
        if m:
            cmd_match = m.group(1)
            disp_name = os.path.splitext(cmd_match)[0]
        elif port == 0:
            continue
    key = (comm.lower(), cmd_match.lower(), cwd.lower())
    if key in seen:
        continue
    seen.add(key)
    disp_cwd = "~" if cwd == home else ("~/" + cwd[len(home) + 1:] if cwd.startswith(home + "/") else cwd)
    hurl = f"http://127.0.0.1:{port}" if port > 0 else ""
    detail = f":{port} · {comm} · PID {pid}" if port > 0 else f"{comm} · PID {pid}"
    results.append({
        "pid": pid,
        "displayName": disp_name,
        "processName": comm,
        "processCommandMatch": cmd_match,
        "workingDirectory": disp_cwd,
        "startCommand": cmd,
        "executablePath": exe,
        "port": port,
        "localHealthUrl": hurl,
        "localPropsUrl": "",
        "detail": detail
    })

results.sort(key=lambda x: (x["port"] == 0, x["displayName"].lower()))
print(json.dumps(results))
""";
        var (ok, stdOut, err) = await RunLinuxPythonJsonAsync(profile, py, 18, ct);
        if (!ok) return new RunningAppsQueryResult(false, err, []);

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
}
