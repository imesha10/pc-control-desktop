using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using PcControlDesktop.Models;

namespace PcControlDesktop.Services;

public static class WakeOnLanMath
{
    public static byte[] ParseMacAddress(string mac)
    {
        string cleaned = mac.Replace("-", "").Replace(":", "").Replace(" ", "").Trim();
        if (cleaned.Length != 12)
            throw new FormatException($"Invalid MAC address: '{mac}'. Expected 12 hex digits.");

        var bytes = new byte[6];
        for (int i = 0; i < 6; i++)
        {
            bytes[i] = Convert.ToByte(cleaned.Substring(i * 2, 2), 16);
        }
        return bytes;
    }

    public static string FormatMacAddress(string mac, char separator = '-')
    {
        try
        {
            byte[] bytes = ParseMacAddress(mac);
            return string.Join(separator, bytes.Select(b => b.ToString("X2")));
        }
        catch
        {
            return mac.Trim().ToUpperInvariant();
        }
    }

    public static byte[] BuildMagicPacket(byte[] macBytes)
    {
        if (macBytes.Length != 6)
            throw new ArgumentException("MAC address must be exactly 6 bytes.", nameof(macBytes));

        var packet = new byte[6 + 16 * 6];
        for (int i = 0; i < 6; i++) packet[i] = 0xFF;
        for (int i = 0; i < 16; i++) Buffer.BlockCopy(macBytes, 0, packet, 6 + i * 6, 6);
        return packet;
    }

    public static string? CalculateBroadcastAddress(string ipv4, int prefixLength)
    {
        if (!IPAddress.TryParse(ipv4.Trim(), out IPAddress? ip) || ip.AddressFamily != AddressFamily.InterNetwork)
            return null;
        if (prefixLength is < 0 or > 32)
            return null;

        byte[] ipBytes = ip.GetAddressBytes();
        uint ipUint = ((uint)ipBytes[0] << 24) | ((uint)ipBytes[1] << 16) | ((uint)ipBytes[2] << 8) | ipBytes[3];
        uint mask = prefixLength == 0 ? 0u : uint.MaxValue << (32 - prefixLength);
        uint bcast = ipUint | ~mask;

        return new IPAddress(
        [
            (byte)((bcast >> 24) & 0xFF),
            (byte)((bcast >> 16) & 0xFF),
            (byte)((bcast >> 8) & 0xFF),
            (byte)(bcast & 0xFF)
        ]).ToString();
    }

    public static bool IsInSameSubnet(IPAddress a, IPAddress b, IPAddress mask)
    {
        byte[] aBytes = a.GetAddressBytes();
        byte[] bBytes = b.GetAddressBytes();
        byte[] mBytes = mask.GetAddressBytes();
        if (aBytes.Length != 4 || bBytes.Length != 4 || mBytes.Length != 4)
            return false;

        for (int i = 0; i < 4; i++)
        {
            if ((aBytes[i] & mBytes[i]) != (bBytes[i] & mBytes[i]))
                return false;
        }
        return true;
    }
}

public sealed class PowerController
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public async Task<ProbeResult> CheckStatusAsync(PcProfile profile, CancellationToken ct)
    {
        if (!profile.IsNetworkConfigured)
            return new ProbeResult(PcState.NotConfigured);

        // 1. Check SSH TCP port first — proves OS & sshd are ready + records latency
        var (tcpOk, latencyMs) = await CanConnectTcpAsync(profile.HostIp.Trim(), profile.SshPort, 1200, ct);
        if (tcpOk)
            return new ProbeResult(PcState.Online, latencyMs);

        // 2. Fallback ICMP ping — detects PC booting before sshd comes online
        try
        {
            using var ping = new Ping();
            PingReply reply = await ping.SendPingAsync(profile.HostIp.Trim(), 800).WaitAsync(ct);
            if (reply.Status == IPStatus.Success)
                return new ProbeResult(PcState.Booting, reply.RoundtripTime);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Report Offline below
        }

        return new ProbeResult(PcState.Offline);
    }

    public async Task<CommandResult> SendWakeOnLanAsync(PcProfile profile, CancellationToken ct)
    {
        byte[] macBytes;
        try
        {
            macBytes = WakeOnLanMath.ParseMacAddress(profile.MacAddress);
        }
        catch (Exception ex)
        {
            return new CommandResult(false, ex.Message);
        }

        byte[] packet = WakeOnLanMath.BuildMagicPacket(macBytes);

        IPAddress broadcastIp = IPAddress.TryParse(profile.BroadcastAddress?.Trim(), out IPAddress? parsedBroadcast)
            ? parsedBroadcast
            : IPAddress.Broadcast;

        IPAddress? hostIp = IPAddress.TryParse(profile.HostIp?.Trim(), out IPAddress? parsedHost) ? parsedHost : null;
        int[] ports = profile.WolPort == 7 ? [7, 9] : [profile.WolPort, 7];

        List<IPAddress> localEndpoints = GetMatchingLocalIPv4Addresses(hostIp);
        if (localEndpoints.Count == 0)
            localEndpoints.Add(IPAddress.Any);

        int packetsSent = 0;
        for (int burst = 0; burst < 3; burst++)
        {
            ct.ThrowIfCancellationRequested();

            foreach (IPAddress localIp in localEndpoints)
            {
                using var udp = new UdpClient(new IPEndPoint(localIp, 0));
                udp.EnableBroadcast = true;

                foreach (int port in ports)
                {
                    try
                    {
                        await udp.SendAsync(packet, packet.Length, new IPEndPoint(broadcastIp, port));
                        packetsSent++;
                    }
                    catch
                    {
                        // Continue trying fallback broadcast endpoints
                    }

                    if (!broadcastIp.Equals(IPAddress.Broadcast))
                    {
                        try
                        {
                            await udp.SendAsync(packet, packet.Length, new IPEndPoint(IPAddress.Broadcast, port));
                        }
                        catch
                        {
                            // Ignore fallback errors
                        }
                    }
                }
            }

            if (burst < 2)
                await Task.Delay(150, ct);
        }

        string formattedMac = WakeOnLanMath.FormatMacAddress(profile.MacAddress);
        return packetsSent > 0
            ? new CommandResult(true, $"Magic Packet sent to {formattedMac} via {broadcastIp}.")
            : new CommandResult(false, "Failed to send Wake-on-LAN packet on any active network adapter.");
    }

    public Task<CommandResult> SleepAsync(PcProfile profile, CancellationToken ct)
    {
        // Detached WMI process survives SSH disconnect, waits 2s, then triggers true S3 Standby (keeps WoL armed)
        const string innerScript =
            "Start-Sleep -Seconds 2; " +
            "Add-Type -Namespace Win32 -Name Power -MemberDefinition '[DllImport(\"powrprof.dll\", SetLastError=true)] public static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);'; " +
            "[Win32.Power]::SetSuspendState($false, $false, $false) | Out-Null";

        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(innerScript));
        string launcher =
            $"Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{{ CommandLine = 'powershell.exe -NoProfile -WindowStyle Hidden -EncodedCommand {encoded}' }} | Out-Null";

        return RunRemotePowerShellOutcomeAsync(profile, launcher, 12, "Sleep command sent (true S3 standby — WoL stays armed).", ct);
    }

    public Task<CommandResult> ShutdownAsync(PcProfile profile, CancellationToken ct)
        => RunSshOutcomeAsync(profile, "shutdown /s /t 2", 12, "Full S5 shutdown command sent (Fast Startup bypassed).", ct);

    public Task<CommandResult> RestartAsync(PcProfile profile, CancellationToken ct)
        => RunSshOutcomeAsync(profile, "shutdown /r /t 2", 12, "Clean restart command sent.", ct);

    public async Task<CommandResult> TestSshConnectionAsync(PcProfile profile, CancellationToken ct)
    {
        var (ok, stdOut, err) = await RunSshRawAsync(profile, "echo PC_CONTROL_SSH_OK", 10, ct);
        if (ok && stdOut.Contains("PC_CONTROL_SSH_OK", StringComparison.Ordinal))
            return new CommandResult(true, $"SSH connection to '{profile.EffectiveSshTarget}' verified!");
        return new CommandResult(false, string.IsNullOrWhiteSpace(err) ? "SSH connection failed." : err);
    }

    public async Task<(bool Success, RemoteNetworkInfo? Info, string Message)> DetectRemoteNetworkInfoAsync(
        PcProfile profile,
        CancellationToken ct)
    {
        string hostEsc = EscapePsSingleQuoted(profile.HostIp?.Trim() ?? string.Empty);
        string ps = $@"
$ProgressPreference = 'SilentlyContinue'
$targetIp = '{hostEsc}'
$ipObj = $null
if (-not [string]::IsNullOrWhiteSpace($targetIp)) {{
    $ipObj = Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue |
        Where-Object {{ $_.IPAddress -eq $targetIp }} |
        Select-Object -First 1
}}
$adapter = $null
if ($ipObj) {{
    $adapter = Get-NetAdapter -InterfaceIndex $ipObj.InterfaceIndex -ErrorAction SilentlyContinue
}}
if (-not $adapter -or [string]::IsNullOrWhiteSpace($adapter.MacAddress)) {{
    $adapter = Get-NetAdapter -Physical -ErrorAction SilentlyContinue |
        Where-Object {{ $_.Status -eq 'Up' -and -not [string]::IsNullOrWhiteSpace($_.MacAddress) }} |
        Sort-Object @{{ Expression = {{ if ($_.Name -match 'Ethernet') {{ 0 }} else {{ 1 }} }} }} |
        Select-Object -First 1
    if ($adapter) {{
        $ipObj = Get-NetIPAddress -InterfaceIndex $adapter.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue |
            Select-Object -First 1
    }}
}}
if (-not $adapter -or [string]::IsNullOrWhiteSpace($adapter.MacAddress)) {{
    throw 'Could not locate an active network adapter with a MAC address on the remote PC.'
}}
[PSCustomObject]@{{
    macAddress         = [string]$adapter.MacAddress
    ipAddress          = if ($ipObj) {{ [string]$ipObj.IPAddress }} else {{ $targetIp }}
    prefixLength       = if ($ipObj) {{ [int]$ipObj.PrefixLength }} else {{ 24 }}
    adapterName        = [string]$adapter.Name
    adapterDescription = [string]$adapter.InterfaceDescription
    computerName       = [string]$env:COMPUTERNAME
}} | ConvertTo-Json -Compress
";

        var (ok, stdOut, err) = await RunRemotePowerShellAsync(profile, ps, 14, ct);
        if (!ok)
            return (false, null, err);

        try
        {
            string jsonObj = ExtractJsonObject(stdOut);
            var info = JsonSerializer.Deserialize<RemoteNetworkInfo>(jsonObj, JsonOptions);
            if (info is null || string.IsNullOrWhiteSpace(info.MacAddress))
                return (false, null, "Remote PC returned empty adapter info.");

            info.MacAddress = WakeOnLanMath.FormatMacAddress(info.MacAddress);
            info.BroadcastAddress = WakeOnLanMath.CalculateBroadcastAddress(info.IpAddress, info.PrefixLength) ?? string.Empty;
            return (true, info, $"Detected MAC {info.MacAddress} ({info.AdapterName}).");
        }
        catch (Exception ex)
        {
            return (false, null, $"Could not parse remote network info: {ex.Message}");
        }
    }

    private const string StdinBase64LoaderScript =
        "$b=[Console]::In.ReadLine(); if($b){ Invoke-Expression ([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b.Trim()))) }";

    internal static (string RemoteCommand, string? StdInLine) BuildRemotePowerShellInvocation(string psScript)
    {
        string utf16B64 = Convert.ToBase64String(Encoding.Unicode.GetBytes(psScript));

        // Windows OpenSSH Server (cmd.exe) caps command lines at 8,191 characters.
        // For short scripts use direct -EncodedCommand; for longer scripts use a tiny
        // ~393-char stdin Base64 loader so command length is never exceeded.
        if (utf16B64.Length <= 5000)
        {
            return ($"powershell -NoProfile -NonInteractive -EncodedCommand {utf16B64}", null);
        }

        string loaderB64 = Convert.ToBase64String(Encoding.Unicode.GetBytes(StdinBase64LoaderScript));
        string payloadUtf8B64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(psScript));
        return ($"powershell -NoProfile -NonInteractive -EncodedCommand {loaderB64}", payloadUtf8B64);
    }

    internal static (ProcessStartInfo? Psi, string? StdInLine, string Error) CreateStreamingPowerShellStartInfo(
        PcProfile profile,
        string psScript)
    {
        string target = profile.EffectiveSshTarget;
        if (string.IsNullOrWhiteSpace(target))
            return (null, null, "Configure an SSH host alias or IP + username in Settings first.");

        var (remoteCommand, stdInLine) = BuildRemotePowerShellInvocation(psScript);
        string sshExe = ResolveSshExecutable();
        var psi = new ProcessStartInfo
        {
            FileName = sshExe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = stdInLine is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-T");
        if (stdInLine is null)
            psi.ArgumentList.Add("-n");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("RemoteCommand=none");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("RequestTTY=no");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("BatchMode=yes");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("ConnectTimeout=8");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("StrictHostKeyChecking=accept-new");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("ServerAliveInterval=15");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("ServerAliveCountMax=3");

        if (string.IsNullOrWhiteSpace(profile.SshHost) && profile.SshPort is > 0 and not 22)
        {
            psi.ArgumentList.Add("-p");
            psi.ArgumentList.Add(profile.SshPort.ToString());
        }

        psi.ArgumentList.Add(target);
        psi.ArgumentList.Add(remoteCommand);
        return (psi, stdInLine, string.Empty);
    }

    internal static Task<(bool Success, string StdOut, string Error)> RunRemotePowerShellAsync(
        PcProfile profile,
        string psScript,
        int timeoutSeconds,
        CancellationToken ct)
    {
        var (remoteCommand, stdInLine) = BuildRemotePowerShellInvocation(psScript);
        return RunSshRawAsync(profile, remoteCommand, timeoutSeconds, ct, stdInLine);
    }

    internal static async Task<CommandResult> RunRemotePowerShellOutcomeAsync(
        PcProfile profile,
        string psScript,
        int timeoutSeconds,
        string fallbackSuccess,
        CancellationToken ct)
    {
        var (ok, stdOut, err) = await RunRemotePowerShellAsync(profile, psScript, timeoutSeconds, ct);
        return ok
            ? new CommandResult(true, string.IsNullOrWhiteSpace(stdOut) ? fallbackSuccess : stdOut)
            : new CommandResult(false, err);
    }

    internal static async Task<CommandResult> RunSshOutcomeAsync(
        PcProfile profile,
        string remoteCommand,
        int timeoutSeconds,
        string successMessage,
        CancellationToken ct)
    {
        var (ok, _, err) = await RunSshRawAsync(profile, remoteCommand, timeoutSeconds, ct);
        return ok ? new CommandResult(true, successMessage) : new CommandResult(false, err);
    }

    internal static async Task<(bool Success, string StdOut, string Error)> RunSshRawAsync(
        PcProfile profile,
        string remoteCommand,
        int timeoutSeconds,
        CancellationToken ct,
        string? stdInLine = null)
    {
        string target = profile.EffectiveSshTarget;
        if (string.IsNullOrWhiteSpace(target))
            return (false, string.Empty, "Configure an SSH host alias or IP + username in Settings first.");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        string sshExe = ResolveSshExecutable();
        var psi = new ProcessStartInfo
        {
            FileName = sshExe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = stdInLine is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-T");
        if (stdInLine is null)
            psi.ArgumentList.Add("-n");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("RemoteCommand=none");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("RequestTTY=no");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("BatchMode=yes");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("ConnectTimeout=8");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("StrictHostKeyChecking=accept-new");

        // Only pass -p explicitly if not using a ~/.ssh/config alias (aliases may define their own Port)
        if (string.IsNullOrWhiteSpace(profile.SshHost) && profile.SshPort is > 0 and not 22)
        {
            psi.ArgumentList.Add("-p");
            psi.ArgumentList.Add(profile.SshPort.ToString());
        }

        psi.ArgumentList.Add(target);
        psi.ArgumentList.Add(remoteCommand);

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null)
                return (false, string.Empty, "Could not start ssh.exe.");

            Task<string> stdOutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            Task<string> stdErrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

            if (stdInLine is not null)
            {
                try
                {
                    await proc.StandardInput.WriteLineAsync(stdInLine.AsMemory(), timeoutCts.Token);
                    await proc.StandardInput.FlushAsync(timeoutCts.Token);
                }
                catch
                {
                    // Remote process may have closed early; capture real error from stdout/stderr below
                }
                finally
                {
                    try { proc.StandardInput.Close(); } catch { }
                }
            }

            await proc.WaitForExitAsync(timeoutCts.Token);

            string stdOut = (await stdOutTask).Trim();
            string stdErr = (await stdErrTask).Trim();

            if (proc.ExitCode == 0)
                return (true, stdOut, string.Empty);

            string detail = string.IsNullOrWhiteSpace(stdErr)
                ? $"SSH exited with code {proc.ExitCode}."
                : FormatRemoteError(stdErr);
            return (false, stdOut, detail);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, string.Empty, "SSH timed out — is the remote PC online?");
        }
        catch (Exception ex)
        {
            return (false, string.Empty, $"SSH error: {ex.Message}");
        }
    }

    internal static string ResolveSshExecutable()
    {
        string sys32 = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "OpenSSH",
            "ssh.exe");
        return File.Exists(sys32) ? sys32 : "ssh.exe";
    }

    internal static string EscapePsSingleQuoted(string value) => value.Replace("'", "''");

    internal static string ExtractJsonArray(string raw)
    {
        int start = raw.IndexOf('[');
        int end = raw.LastIndexOf(']');
        if (start >= 0 && end > start)
            return raw[start..(end + 1)];
        int objStart = raw.IndexOf('{');
        int objEnd = raw.LastIndexOf('}');
        if (objStart >= 0 && objEnd > objStart)
            return $"[{raw[objStart..(objEnd + 1)]}]";
        return "[]";
    }

    internal static string ExtractJsonObject(string raw)
    {
        int start = raw.IndexOf('{');
        int end = raw.LastIndexOf('}');
        return start >= 0 && end > start ? raw[start..(end + 1)] : "{}";
    }

    internal static string FormatRemoteError(string stdErr)
    {
        if (string.IsNullOrWhiteSpace(stdErr))
            return "Remote command failed.";

        string text = stdErr.Trim();

        // Decode PowerShell CLIXML stderr payloads (<Objs ...><S S="Error">...</S></Objs>) into clean plain text
        int objsIdx = text.IndexOf("<Objs", StringComparison.OrdinalIgnoreCase);
        if (objsIdx >= 0)
        {
            string xmlPart = text[objsIdx..];
            var extracted = new List<string>();
            try
            {
                var doc = XDocument.Parse(xmlPart);
                foreach (var el in doc.Descendants().Where(e =>
                    e.Name.LocalName == "S" &&
                    string.Equals((string?)e.Attribute("S"), "Error", StringComparison.OrdinalIgnoreCase)))
                {
                    string chunk = DecodeCliXmlEscapes(el.Value);
                    if (!string.IsNullOrWhiteSpace(chunk))
                        extracted.Add(chunk);
                }
            }
            catch
            {
                foreach (Match m in Regex.Matches(xmlPart, @"<S\s+S=""Error"">([^<]+)</S>", RegexOptions.IgnoreCase))
                {
                    string chunk = DecodeCliXmlEscapes(WebUtility.HtmlDecode(m.Groups[1].Value));
                    if (!string.IsNullOrWhiteSpace(chunk))
                        extracted.Add(chunk);
                }
            }

            if (extracted.Count > 0)
                text = string.Concat(extracted);
        }

        // Filter out PowerShell boilerplate stack-trace noise and pick the clearest human-readable line(s)
        var meaningful = new List<string>();
        foreach (string raw in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("#< CLIXML", StringComparison.OrdinalIgnoreCase)) continue;
            if (line.StartsWith("Pseudo-terminal will not be allocated", StringComparison.OrdinalIgnoreCase)) continue;
            if (line.StartsWith("At line:", StringComparison.OrdinalIgnoreCase)) break;
            if (line.StartsWith("+ ")) continue;
            if (line.StartsWith("CategoryInfo", StringComparison.OrdinalIgnoreCase)) continue;
            if (line.StartsWith("FullyQualifiedErrorId", StringComparison.OrdinalIgnoreCase)) continue;

            meaningful.Add(line);
            if (meaningful.Count >= 2) break;
        }

        string result = meaningful.Count > 0 ? string.Join(" ", meaningful) : text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return result.Length > 260 ? result[..257].TrimEnd() + "…" : result;
    }

    private static string DecodeCliXmlEscapes(string value)
        => value
            .Replace("_x000D__x000A_", "\n", StringComparison.Ordinal)
            .Replace("_x000A_", "\n", StringComparison.Ordinal)
            .Replace("_x000D_", "\r", StringComparison.Ordinal)
            .Replace("_x0009_", " ", StringComparison.Ordinal);

    private static async Task<(bool Ok, long? LatencyMs)> CanConnectTcpAsync(string host, int port, int timeoutMs, CancellationToken ct)
    {
        try
        {
            var sw = Stopwatch.StartNew();
            using var client = new TcpClient();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);
            await client.ConnectAsync(host, port, timeoutCts.Token);
            sw.Stop();
            return (client.Connected, Math.Max(1, sw.ElapsedMilliseconds));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return (false, null);
        }
    }

    private static List<IPAddress> GetMatchingLocalIPv4Addresses(IPAddress? targetHostIp)
    {
        var sameSubnet = new List<IPAddress>();
        var otherActive = new List<IPAddress>();

        foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up ||
                nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
            {
                continue;
            }

            foreach (UnicastIPAddressInformation unicast in nic.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                    continue;

                if (targetHostIp is not null && unicast.IPv4Mask is not null &&
                    WakeOnLanMath.IsInSameSubnet(unicast.Address, targetHostIp, unicast.IPv4Mask))
                {
                    sameSubnet.Add(unicast.Address);
                }
                else
                {
                    otherActive.Add(unicast.Address);
                }
            }
        }

        return sameSubnet.Count > 0 ? sameSubnet : otherActive;
    }
}
