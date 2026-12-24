using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using PcControl.Protocol;

namespace PcControlAgent;

/// <summary>
/// Cross-platform SSH inspection, one-click public key installation, and key revocation service.
/// Handles Windows OpenSSH (<c>administrators_authorized_keys</c> vs user <c>.ssh/authorized_keys</c> with <c>icacls</c>)
/// and Linux OpenSSH (<c>/home/&lt;desktopUser&gt;/.ssh/authorized_keys</c> with <c>chmod 700/600</c> and <c>chown</c>).
/// </summary>
public sealed partial class SshSetupService
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly HashSet<string> AllowedKeyTypes = new(StringComparer.Ordinal)
    {
        "ssh-ed25519",
        "ssh-rsa",
        "ecdsa-sha2-nistp256",
        "ecdsa-sha2-nistp384",
        "ecdsa-sha2-nistp521",
        "sk-ssh-ed25519@openssh.com",
        "sk-ecdsa-sha2-nistp256@openssh.com"
    };

    private readonly AgentConfig _config;

    public SshSetupService(AgentConfig config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    public string GetHostKeyAlias()
        => SshConfigBlockBuilder.BuildDefaultHostKeyAlias(Environment.MachineName, AgentConfig.CurrentOsKind);

    public string GetEffectiveSshUser() => _config.ResolveEffectiveSshUser();

    public int GetEffectiveSshPort()
    {
        int detected = AgentConfig.DetectConfiguredSshPort();
        return detected is >= 1 and <= 65535 ? detected : _config.SshPort;
    }

    public async Task<SshInfoResponseDto> GetSshInfoAsync(CancellationToken ct)
    {
        var (isAdminFile, targetPath, pwAuth) = ResolveTargetAuthorizedKeysInfo();
        var keys = new List<AuthorizedKeyEntryDto>();

        if (File.Exists(targetPath))
        {
            try
            {
                string[] lines = await File.ReadAllLinesAsync(targetPath, ct);
                foreach (string line in lines)
                {
                    var parsed = ParseAuthorizedKeyLine(line, targetPath);
                    if (parsed is not null)
                        keys.Add(parsed);
                }
            }
            catch
            {
                // Return empty list if file cannot be read
            }
        }

        bool sshRunning = await IsSshServiceRunningAsync(ct);

        return new SshInfoResponseDto
        {
            IsAdmin = isAdminFile,
            AuthorizedKeysPath = targetPath,
            PasswordAuthSetting = pwAuth,
            Keys = keys,
            SshUser = GetEffectiveSshUser(),
            SshPort = GetEffectiveSshPort(),
            HostKeyAlias = GetHostKeyAlias(),
            SshServiceRunning = sshRunning
        };
    }

    public async Task<SshAutoSetupResponse> AutoSetupSshAsync(SshAutoSetupRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!TryValidateAndNormalizePublicKey(
                request.ClientPublicKey,
                request.KeyComment,
                out string normalizedLine,
                out string keyBase64,
                out string validationError))
        {
            return new SshAutoSetupResponse
            {
                Success = false,
                Message = validationError
            };
        }

        var (isAdminFile, targetPath, pwAuth) = ResolveTargetAuthorizedKeysInfo();
        string sshUser = GetEffectiveSshUser();
        int sshPort = GetEffectiveSshPort();
        string hostKeyAlias = !string.IsNullOrWhiteSpace(request.PreferredAlias)
            ? SshConfigBlockBuilder.BuildDefaultHostKeyAlias(request.PreferredAlias, AgentConfig.CurrentOsKind)
            : GetHostKeyAlias();
        var net = AgentConfig.GetNetworkSnapshot();

        try
        {
            string? dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            var existingLines = File.Exists(targetPath)
                ? (await File.ReadAllLinesAsync(targetPath, ct)).ToList()
                : new List<string>();

            bool alreadyPresent = existingLines.Any(l =>
            {
                var parsed = ParseAuthorizedKeyLine(l, targetPath);
                return parsed is not null && string.Equals(parsed.KeyBase64, keyBase64, StringComparison.Ordinal);
            });

            if (!alreadyPresent)
            {
                existingLines.Add(normalizedLine);
                await File.WriteAllLinesAsync(targetPath, existingLines, Utf8NoBom, ct);
            }

            await ApplyAuthorizedKeysPermissionsAsync(targetPath, isAdminFile, sshUser, ct);
            bool sshRunning = await EnsureSshServiceRunningAsync(ct);

            string statusMsg = alreadyPresent
                ? $"SSH public key already authorized in {targetPath}."
                : $"Installed SSH public key into {targetPath}.";
            if (!sshRunning)
                statusMsg += " (OpenSSH server is not running or not installed.)";

            return new SshAutoSetupResponse
            {
                Success = true,
                Message = statusMsg,
                SshUser = sshUser,
                SshPort = sshPort,
                HostKeyAlias = hostKeyAlias,
                SuggestedHostName = net.PrimaryIp,
                AuthorizedKeysPath = targetPath,
                PasswordAuthSetting = pwAuth,
                KeyAlreadyPresent = alreadyPresent,
                SshServiceRunning = sshRunning
            };
        }
        catch (Exception ex)
        {
            return new SshAutoSetupResponse
            {
                Success = false,
                Message = $"Failed to install SSH public key: {ex.Message}",
                SshUser = sshUser,
                SshPort = sshPort,
                HostKeyAlias = hostKeyAlias,
                SuggestedHostName = net.PrimaryIp,
                AuthorizedKeysPath = targetPath,
                PasswordAuthSetting = pwAuth
            };
        }
    }

    public async Task<ActionResultDto> RevokeKeyAsync(RevokeKeyRequestDto request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        string targetB64 = (request.KeyBase64 ?? string.Empty).Trim();
        string targetFp = (request.FingerprintSha256 ?? string.Empty).Trim();

        if (string.IsNullOrEmpty(targetB64) && string.IsNullOrEmpty(targetFp))
            return ActionResultDto.Fail("Specify either keyBase64 or fingerprintSha256 to revoke.");

        var (isAdminFile, targetPath, _) = ResolveTargetAuthorizedKeysInfo();
        if (!File.Exists(targetPath))
            return ActionResultDto.Fail($"Authorized keys file not found at {targetPath}.");

        try
        {
            string[] before = await File.ReadAllLinesAsync(targetPath, ct);
            var after = new List<string>(before.Length);
            int removed = 0;

            foreach (string line in before)
            {
                var parsed = ParseAuthorizedKeyLine(line, targetPath);
                bool matches = parsed is not null &&
                    ((!string.IsNullOrEmpty(targetB64) &&
                      string.Equals(parsed.KeyBase64, targetB64, StringComparison.Ordinal)) ||
                     (!string.IsNullOrEmpty(targetFp) &&
                      string.Equals(parsed.FingerprintSha256, targetFp, StringComparison.OrdinalIgnoreCase)));

                if (matches)
                {
                    removed++;
                }
                else
                {
                    after.Add(line);
                }
            }

            if (removed == 0)
                return ActionResultDto.Ok("Key was already absent.");

            await File.WriteAllLinesAsync(targetPath, after, Utf8NoBom, ct);
            await ApplyAuthorizedKeysPermissionsAsync(targetPath, isAdminFile, GetEffectiveSshUser(), ct);
            return ActionResultDto.Ok($"Revoked {removed} key entry from {targetPath}.");
        }
        catch (Exception ex)
        {
            return ActionResultDto.Fail($"Failed to revoke SSH key: {ex.Message}");
        }
    }

    public static bool TryValidateAndNormalizePublicKey(
        string? rawKey,
        string? fallbackComment,
        out string normalizedLine,
        out string keyBase64,
        out string error)
    {
        normalizedLine = string.Empty;
        keyBase64 = string.Empty;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(rawKey))
        {
            error = "Client public key is empty.";
            return false;
        }

        string trimmed = rawKey.Trim();
        if (trimmed.IndexOfAny(['\r', '\n', '\0']) >= 0)
        {
            error = "Public key must be a single line with no embedded line breaks.";
            return false;
        }

        if (trimmed.Length > 16384)
        {
            error = "Public key exceeds maximum allowed length.";
            return false;
        }

        string[] tokens = trimmed.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 2)
        {
            error = "Invalid OpenSSH public key format (expected '<key-type> <base64> [comment]').";
            return false;
        }

        string keyType = tokens[0];
        if (!AllowedKeyTypes.Contains(keyType))
        {
            error = $"Unsupported SSH key type '{keyType}'.";
            return false;
        }

        string b64 = tokens[1];
        try
        {
            byte[] decoded = Convert.FromBase64String(b64);
            if (decoded.Length < 16)
            {
                error = "SSH public key blob is unexpectedly short.";
                return false;
            }
        }
        catch
        {
            error = "SSH public key data is not valid Base64.";
            return false;
        }

        string comment = tokens.Length >= 3
            ? string.Join(' ', tokens[2..])
            : (fallbackComment ?? string.Empty).Trim();

        comment = comment.Replace("\r", "").Replace("\n", "").Trim();
        if (comment.Length > 200)
            comment = comment[..200];

        keyBase64 = b64;
        normalizedLine = string.IsNullOrEmpty(comment)
            ? $"{keyType} {b64}"
            : $"{keyType} {b64} {comment}";
        return true;
    }

    public static AuthorizedKeyEntryDto? ParseAuthorizedKeyLine(string rawLine, string sourceFile)
    {
        string trimmed = (rawLine ?? string.Empty).Trim();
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

        return new AuthorizedKeyEntryDto
        {
            KeyType = keyType,
            KeyBase64 = keyB64,
            Comment = comment,
            FingerprintSha256 = ComputeSha256Fingerprint(keyB64),
            RawLine = trimmed,
            SourceFile = sourceFile
        };
    }

    public static string ComputeSha256Fingerprint(string keyBase64)
    {
        try
        {
            byte[] keyBytes = Convert.FromBase64String(keyBase64);
            byte[] hash = SHA256.HashData(keyBytes);
            return "SHA256:" + Convert.ToBase64String(hash).TrimEnd('=');
        }
        catch
        {
            return "SHA256:(invalid)";
        }
    }

    private (bool IsAdminFile, string AuthorizedKeysPath, string PasswordAuthSetting) ResolveTargetAuthorizedKeysInfo()
    {
        if (OperatingSystem.IsWindows())
        {
            const string sshdConfigPath = @"C:\ProgramData\ssh\sshd_config";
            bool isElevated = AgentConfig.IsElevated();
            bool hasMatchAdmin = true; // Windows OpenSSH default enables Match Group administrators
            string pwAuth = "Default (usually yes)";

            if (File.Exists(sshdConfigPath))
            {
                hasMatchAdmin = false;
                try
                {
                    foreach (string raw in File.ReadLines(sshdConfigPath))
                    {
                        string t = raw.Trim();
                        if (t.Length == 0 || t.StartsWith('#')) continue;
                        if (MatchAdminGroupRegex().IsMatch(t))
                            hasMatchAdmin = true;
                        var m = PasswordAuthRegex().Match(t);
                        if (m.Success)
                            pwAuth = m.Groups[1].Value;
                    }
                }
                catch
                {
                    // Use defaults
                }
            }

            bool useAdminFile = isElevated && hasMatchAdmin;
            string path = useAdminFile
                ? @"C:\ProgramData\ssh\administrators_authorized_keys"
                : Path.Combine(_config.ResolveDesktopUserHome(), ".ssh", "authorized_keys");

            return (useAdminFile, path, pwAuth);
        }

        // Linux
        string linuxPwAuth = "yes (default)";
        foreach (string cfg in AgentConfig.BuildLinuxSshdConfigPaths())
        {
            if (!File.Exists(cfg)) continue;
            try
            {
                foreach (string raw in File.ReadLines(cfg))
                {
                    string t = raw.Trim();
                    if (t.Length == 0 || t.StartsWith('#')) continue;
                    var m = PasswordAuthRegex().Match(t);
                    if (m.Success)
                        linuxPwAuth = m.Groups[1].Value;
                }
            }
            catch
            {
                // Ignore unreadable drop-in files
            }
        }

        string linuxHome = _config.ResolveDesktopUserHome();
        string linuxTarget = Path.Combine(linuxHome, ".ssh", "authorized_keys");
        return (false, linuxTarget, linuxPwAuth);
    }

    private async Task ApplyAuthorizedKeysPermissionsAsync(
        string targetPath,
        bool isAdminFile,
        string sshUser,
        CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            if (isAdminFile)
            {
                await RunProcessQuietAsync(
                    "icacls.exe",
                    [targetPath, "/inheritance:r", "/grant", "*S-1-5-18:F", "/grant", "*S-1-5-32-544:F"],
                    ct);
            }
            else
            {
                string account = !string.IsNullOrWhiteSpace(sshUser)
                    ? sshUser
                    : WindowsIdentity.GetCurrent().Name;
                await RunProcessQuietAsync(
                    "icacls.exe",
                    [targetPath, "/inheritance:r", "/grant", "*S-1-5-18:F", "/grant", $"{account}:F"],
                    ct);
            }

            await RunProcessQuietAsync(
                "icacls.exe",
                [targetPath, "/remove:g", "*S-1-5-32-545", "*S-1-5-11", "*S-1-1-0"],
                ct);
            return;
        }

        if (OperatingSystem.IsLinux())
        {
            string? sshDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrWhiteSpace(sshDir))
            {
                try
                {
                    File.SetUnixFileMode(
                        sshDir,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
                catch
                {
                    await RunProcessQuietAsync("chmod", ["700", "--", sshDir], ct);
                }
            }

            try
            {
                File.SetUnixFileMode(targetPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch
            {
                await RunProcessQuietAsync("chmod", ["600", "--", targetPath], ct);
            }

            if (AgentConfig.IsElevated() && !string.IsNullOrWhiteSpace(sshUser) &&
                !sshUser.Equals("root", StringComparison.Ordinal))
            {
                // Trailing colon sets owner to sshUser and group to sshUser's primary login group
                string ownerSpec = $"{sshUser}:";
                if (!string.IsNullOrWhiteSpace(sshDir))
                    await RunProcessQuietAsync("chown", ["--", ownerSpec, sshDir], ct);
                await RunProcessQuietAsync("chown", ["--", ownerSpec, targetPath], ct);
            }
        }
    }

    private static async Task<bool> IsSshServiceRunningAsync(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            var (ok, output) = await RunProcessCaptureAsync("sc.exe", ["query", "sshd"], ct);
            return ok && output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
        }

        if (OperatingSystem.IsLinux())
        {
            var (ok1, out1) = await RunProcessCaptureAsync("systemctl", ["is-active", "ssh"], ct);
            if (ok1 && out1.Trim().Equals("active", StringComparison.OrdinalIgnoreCase))
                return true;

            var (ok2, out2) = await RunProcessCaptureAsync("systemctl", ["is-active", "sshd"], ct);
            return ok2 && out2.Trim().Equals("active", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static async Task<bool> EnsureSshServiceRunningAsync(CancellationToken ct)
    {
        if (await IsSshServiceRunningAsync(ct))
            return true;

        if (OperatingSystem.IsWindows())
        {
            await RunProcessQuietAsync("sc.exe", ["start", "sshd"], ct);
            await Task.Delay(300, ct);
            return await IsSshServiceRunningAsync(ct);
        }

        if (OperatingSystem.IsLinux())
        {
            var (ok1, _) = await RunProcessCaptureAsync("systemctl", ["start", "ssh"], ct);
            if (!ok1)
                await RunProcessQuietAsync("systemctl", ["start", "sshd"], ct);
            await Task.Delay(250, ct);
            return await IsSshServiceRunningAsync(ct);
        }

        return false;
    }

    private static async Task RunProcessQuietAsync(string fileName, string[] args, CancellationToken ct)
    {
        _ = await RunProcessCaptureAsync(fileName, args, ct);
    }

    private static async Task<(bool Ok, string StdOut)> RunProcessCaptureAsync(
        string fileName,
        string[] args,
        CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (string arg in args)
                psi.ArgumentList.Add(arg);

            using var proc = Process.Start(psi);
            if (proc is null)
                return (false, string.Empty);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));

            string stdout = await proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token);
            return (proc.ExitCode == 0, stdout);
        }
        catch
        {
            return (false, string.Empty);
        }
    }

    [GeneratedRegex(@"^\s*Match\s+Group\s+administrators\b", RegexOptions.IgnoreCase)]
    private static partial Regex MatchAdminGroupRegex();

    [GeneratedRegex(@"^\s*PasswordAuthentication\s+(\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex PasswordAuthRegex();
}
