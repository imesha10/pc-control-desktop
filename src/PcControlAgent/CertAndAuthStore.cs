using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using PcControl.Protocol;

namespace PcControlAgent;

/// <summary>
/// Persisted paired-client record stored in <c>paired_clients.json</c>.
/// Stores only a salted SHA-256 hash of the client secret — never the raw token.
/// </summary>
public sealed class PairedClientRecord
{
    public string ClientId { get; set; } = string.Empty;
    public string ClientName { get; set; } = string.Empty;
    public string SaltBase64 { get; set; } = string.Empty;
    public string TokenHashHex { get; set; } = string.Empty;
    public DateTimeOffset PairedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastSeenUtc { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Active pairing window details returned to local CLI (<c>PcControlAgent pair</c>).
/// </summary>
public sealed record PairingWindowInfo(
    string Code,
    string FormattedCode,
    DateTimeOffset ExpiresAtUtc,
    string TlsThumbprint);

/// <summary>
/// Manages the agent's self-signed ECDSA P-256 TLS certificate, SHA-256 thumbprint,
/// paired-client token store (salted SHA-256 + constant-time verification),
/// single-use rate-limited 6-digit pairing window, local IPC secret, and LAN-only IP checks.
/// </summary>
public sealed class CertAndAuthStore : IDisposable
{
    public const string LocalSecretHeader = "X-Local-Secret";

    private readonly AgentConfig _config;
    private readonly TimeProvider _timeProvider;
    private readonly object _sync = new();
    private readonly string _certPfxPath;
    private readonly string _clientsPath;
    private readonly string _localSecretPath;
    private readonly string _pairTriggerPath;
    private readonly string _pairActivePath;

    private List<PairedClientRecord> _clients = [];
    private DateTimeOffset _lastSeenPersistUtc = DateTimeOffset.MinValue;

    private string? _activePairingCode;
    private DateTimeOffset _pairingExpiresAtUtc = DateTimeOffset.MinValue;
    private int _failedPairingAttempts;
    private bool _pairingLockedOut;
    private bool _disposed;

    public X509Certificate2 ServerCertificate { get; }
    public string TlsThumbprint { get; }
    public string LocalSecret { get; }

    public CertAndAuthStore(
        AgentConfig config,
        TimeProvider? timeProvider = null,
        bool openPairingImmediately = false,
        bool autoOpenIfUnpaired = false)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _timeProvider = timeProvider ?? TimeProvider.System;

        Directory.CreateDirectory(_config.DataDirectory);

        _certPfxPath = Path.Combine(_config.DataDirectory, "server.pfx");
        _clientsPath = Path.Combine(_config.DataDirectory, "paired_clients.json");
        _localSecretPath = Path.Combine(_config.DataDirectory, "local.secret");
        _pairTriggerPath = Path.Combine(_config.DataDirectory, "pair.trigger");
        _pairActivePath = Path.Combine(_config.DataDirectory, "pair.active");

        ServerCertificate = LoadOrGenerateServerCertificate();
        TlsThumbprint = ComputeCertThumbprintSha256(ServerCertificate);
        LocalSecret = LoadOrCreateLocalSecret();
        LoadPairedClients();

        // Clear any stale pair.active file from a previous crash
        TryDeleteFile(_pairActivePath);

        if (openPairingImmediately || (autoOpenIfUnpaired && PairedClientCount == 0))
        {
            StartPairingWindow();
        }
    }

    public string PairTriggerPath => _pairTriggerPath;
    public string PairActivePath => _pairActivePath;
    public string LocalSecretPath => _localSecretPath;

    public int PairedClientCount
    {
        get
        {
            lock (_sync)
                return _clients.Count;
        }
    }

    public bool IsPairingActive
    {
        get
        {
            lock (_sync)
            {
                ExpirePairingIfNeededLocked();
                return _activePairingCode is not null && !_pairingLockedOut;
            }
        }
    }

    public IReadOnlyList<PairedClientRecord> ListPairedClients()
    {
        lock (_sync)
        {
            return _clients
                .Select(c => new PairedClientRecord
                {
                    ClientId = c.ClientId,
                    ClientName = c.ClientName,
                    SaltBase64 = string.Empty, // Never leak hash/salt metadata outside store
                    TokenHashHex = string.Empty,
                    PairedAtUtc = c.PairedAtUtc,
                    LastSeenUtc = c.LastSeenUtc
                })
                .ToList();
        }
    }

    public PairingWindowInfo StartPairingWindow(TimeSpan? duration = null)
    {
        TimeSpan ttl = duration is { TotalSeconds: >= 5 }
            ? duration.Value
            : TimeSpan.FromSeconds(ProtocolConstants.DefaultPairingWindowSeconds);

        lock (_sync)
        {
            string code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
            DateTimeOffset expiresAt = _timeProvider.GetUtcNow().Add(ttl);

            _activePairingCode = code;
            _pairingExpiresAtUtc = expiresAt;
            _failedPairingAttempts = 0;
            _pairingLockedOut = false;

            var info = new PairingWindowInfo(code, FormatPairingCode(code), expiresAt, TlsThumbprint);
            WritePairActiveFileLocked(info);
            return info;
        }
    }

    public void ClosePairingWindow()
    {
        lock (_sync)
        {
            _activePairingCode = null;
            _pairingExpiresAtUtc = DateTimeOffset.MinValue;
            _failedPairingAttempts = 0;
            _pairingLockedOut = false;
            TryDeleteFile(_pairActivePath);
        }
    }

    public PairingWindowInfo? GetActivePairingWindowInfo()
    {
        lock (_sync)
        {
            ExpirePairingIfNeededLocked();
            if (_activePairingCode is null || _pairingLockedOut)
                return null;

            return new PairingWindowInfo(
                _activePairingCode,
                FormatPairingCode(_activePairingCode),
                _pairingExpiresAtUtc,
                TlsThumbprint);
        }
    }

    /// <summary>
    /// Checks for a file-based pairing trigger (<c>pair.trigger</c>) created by a local CLI invocation
    /// and opens a fresh 5-minute pairing window if present.
    /// </summary>
    public PairingWindowInfo? PollPairingTriggerFile()
    {
        if (!File.Exists(_pairTriggerPath))
            return null;

        TryDeleteFile(_pairTriggerPath);
        return StartPairingWindow();
    }

    public PairingStatusResponse GetPairingStatus()
    {
        lock (_sync)
        {
            ExpirePairingIfNeededLocked();
            DateTimeOffset now = _timeProvider.GetUtcNow();
            bool active = _activePairingCode is not null && !_pairingLockedOut;
            int remaining = active
                ? Math.Max(0, (int)Math.Ceiling((_pairingExpiresAtUtc - now).TotalSeconds))
                : 0;

            return new PairingStatusResponse
            {
                PairingActive = active,
                ExpiresAtUtc = active ? _pairingExpiresAtUtc : null,
                RemainingSeconds = remaining,
                PairedClientCount = _clients.Count,
                LockedOut = _pairingLockedOut,
                MachineId = _config.MachineId,
                OsId = _config.OsId,
                OsKind = AgentConfig.CurrentOsKind,
                Hostname = Environment.MachineName,
                DisplayName = _config.DisplayName,
                TlsThumbprint = TlsThumbprint,
                ProtocolVersion = ProtocolConstants.ProtocolVersion
            };
        }
    }

    public bool TryCompletePairing(
        PairingCompleteRequest request,
        out PairedClientRecord? pairedClient,
        out string authToken,
        out string message)
    {
        ArgumentNullException.ThrowIfNull(request);

        pairedClient = null;
        authToken = string.Empty;

        string normalizedInput = NormalizePairingCode(request.Code);

        lock (_sync)
        {
            ExpirePairingIfNeededLocked();

            if (_pairingLockedOut)
            {
                message = "Pairing window was locked after too many failed attempts. Run 'PcControlAgent pair' on the host PC to generate a new code.";
                return false;
            }

            if (_activePairingCode is null)
            {
                message = "Pairing is currently off. Run 'PcControlAgent pair' on the host PC to open a 5-minute pairing window.";
                return false;
            }

            bool codeMatches = normalizedInput.Length == 6 &&
                               FixedTimeEqualsUtf8(normalizedInput, _activePairingCode);

            if (!codeMatches)
            {
                _failedPairingAttempts++;
                if (_failedPairingAttempts >= ProtocolConstants.MaxPairingAttempts)
                {
                    _activePairingCode = null;
                    _pairingExpiresAtUtc = DateTimeOffset.MinValue;
                    _pairingLockedOut = true;
                    TryDeleteFile(_pairActivePath);
                    message = "Too many invalid pairing attempts. Pairing window has been closed for security.";
                }
                else
                {
                    int left = ProtocolConstants.MaxPairingAttempts - _failedPairingAttempts;
                    message = $"Invalid pairing code ({left} attempt{(left == 1 ? "" : "s")} remaining).";
                }
                return false;
            }

            // Single-use: immediately clear the pairing code upon match
            _activePairingCode = null;
            _pairingExpiresAtUtc = DateTimeOffset.MinValue;
            _failedPairingAttempts = 0;
            _pairingLockedOut = false;
            TryDeleteFile(_pairActivePath);

            string clientId = SanitizeClientId(request.ClientId);
            string clientName = string.IsNullOrWhiteSpace(request.ClientName)
                ? "PC Control Desktop"
                : request.ClientName.Trim();
            if (clientName.Length > 120)
                clientName = clientName[..120];

            string secret = GenerateUrlSafeToken(32);
            byte[] saltBytes = RandomNumberGenerator.GetBytes(16);
            string saltBase64 = Convert.ToBase64String(saltBytes);
            string tokenHashHex = ComputeSaltedTokenHashHex(saltBase64, secret);
            DateTimeOffset now = _timeProvider.GetUtcNow();

            _clients.RemoveAll(c => c.ClientId.Equals(clientId, StringComparison.OrdinalIgnoreCase));
            var record = new PairedClientRecord
            {
                ClientId = clientId,
                ClientName = clientName,
                SaltBase64 = saltBase64,
                TokenHashHex = tokenHashHex,
                PairedAtUtc = now,
                LastSeenUtc = now
            };
            _clients.Add(record);
            SavePairedClientsLocked();

            pairedClient = record;
            authToken = secret;
            message = $"Paired successfully as '{clientName}'.";
            return true;
        }
    }

    public bool ValidateBearerToken(string? rawToken, out PairedClientRecord? matchedClient)
    {
        matchedClient = null;
        if (string.IsNullOrWhiteSpace(rawToken))
            return false;

        string trimmed = rawToken.Trim();
        int dot = trimmed.IndexOf('.');
        if (dot <= 0 || dot >= trimmed.Length - 1)
            return false;

        string clientId = trimmed[..dot];
        string secret = trimmed[(dot + 1)..];
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(secret))
            return false;

        lock (_sync)
        {
            var record = _clients.FirstOrDefault(c =>
                c.ClientId.Equals(clientId, StringComparison.OrdinalIgnoreCase));

            if (record is null || string.IsNullOrEmpty(record.SaltBase64) || string.IsNullOrEmpty(record.TokenHashHex))
            {
                // Perform dummy hash work to avoid timing discrepancy between unknown client and bad secret
                _ = SHA256.HashData(Encoding.UTF8.GetBytes($"dummy:{secret}"));
                return false;
            }

            byte[] expectedHash;
            try
            {
                expectedHash = Convert.FromHexString(record.TokenHashHex);
            }
            catch
            {
                return false;
            }

            byte[] candidateHash = ComputeSaltedTokenHashBytes(record.SaltBase64, secret);
            if (!CryptographicOperations.FixedTimeEquals(candidateHash, expectedHash))
                return false;

            DateTimeOffset now = _timeProvider.GetUtcNow();
            record.LastSeenUtc = now;
            if ((now - _lastSeenPersistUtc).TotalSeconds >= 60)
            {
                _lastSeenPersistUtc = now;
                SavePairedClientsLocked();
            }

            matchedClient = record;
            return true;
        }
    }

    public bool TryAuthenticateHttpRequest(HttpContext context, out PairedClientRecord? matchedClient)
    {
        matchedClient = null;
        string? rawToken = null;

        string authHeader = context.Request.Headers.Authorization.ToString();
        if (!string.IsNullOrWhiteSpace(authHeader) &&
            authHeader.StartsWith(ProtocolConstants.AuthorizationScheme + " ", StringComparison.OrdinalIgnoreCase))
        {
            rawToken = authHeader[(ProtocolConstants.AuthorizationScheme.Length + 1)..].Trim();
        }
        else if (context.WebSockets.IsWebSocketRequest &&
                 context.Request.Query.TryGetValue("token", out var tokenQuery))
        {
            rawToken = tokenQuery.ToString().Trim();
        }

        return ValidateBearerToken(rawToken, out matchedClient);
    }

    public bool ValidateLocalSecret(string? providedSecret)
    {
        if (string.IsNullOrWhiteSpace(providedSecret))
            return false;

        return FixedTimeEqualsUtf8(providedSecret.Trim(), LocalSecret);
    }

    public bool RevokeClient(string clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId))
            return false;

        lock (_sync)
        {
            int removed = _clients.RemoveAll(c =>
                c.ClientId.Equals(clientId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                SavePairedClientsLocked();
                return true;
            }
            return false;
        }
    }

    /// <summary>
    /// Allows only Loopback, RFC1918 private IPv4 (<c>10/8</c>, <c>172.16/12</c>, <c>192.168/16</c>),
    /// link-local (<c>169.254/16</c>, <c>fe80::/10</c>), and IPv6 ULA (<c>fc00::/7</c>).
    /// Rejects public routable internet addresses when <see cref="AgentConfig.AllowLanOnly"/> is enabled.
    /// </summary>
    public static bool IsAllowedLanAddress(IPAddress? remoteIp)
    {
        if (remoteIp is null)
            return false;

        IPAddress ip = remoteIp.IsIPv4MappedToIPv6 ? remoteIp.MapToIPv4() : remoteIp;

        if (IPAddress.IsLoopback(ip))
            return true;

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] b = ip.GetAddressBytes();
            if (b.Length != 4) return false;

            // 10.0.0.0/8
            if (b[0] == 10) return true;
            // 172.16.0.0/12
            if (b[0] == 172 && b[1] is >= 16 and <= 31) return true;
            // 192.168.0.0/16
            if (b[0] == 192 && b[1] == 168) return true;
            // 169.254.0.0/16 (link-local)
            if (b[0] == 169 && b[1] == 254) return true;
            // 127.0.0.0/8 (redundant guard)
            if (b[0] == 127) return true;

            return false;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal) return true;
            byte[] b = ip.GetAddressBytes();
            // fc00::/7 Unique Local Address (ULA)
            if (b.Length == 16 && (b[0] & 0xFE) == 0xFC) return true;
            return false;
        }

        return false;
    }

    public static string ComputeCertThumbprintSha256(X509Certificate2 cert)
        => Convert.ToHexString(cert.GetCertHash(HashAlgorithmName.SHA256));

    public static string FormatPairingCode(string sixDigits)
    {
        string norm = NormalizePairingCode(sixDigits);
        return norm.Length == 6 ? $"{norm[..3]}-{norm[3..]}" : norm;
    }

    public static string NormalizePairingCode(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        var sb = new StringBuilder(6);
        foreach (char c in input)
        {
            if (char.IsAsciiDigit(c))
                sb.Append(c);
        }
        return sb.ToString();
    }

    private void ExpirePairingIfNeededLocked()
    {
        if (_activePairingCode is not null && _timeProvider.GetUtcNow() >= _pairingExpiresAtUtc)
        {
            _activePairingCode = null;
            _pairingExpiresAtUtc = DateTimeOffset.MinValue;
            _failedPairingAttempts = 0;
            _pairingLockedOut = false;
            TryDeleteFile(_pairActivePath);
        }
    }

    private X509Certificate2 LoadOrGenerateServerCertificate()
    {
        if (File.Exists(_certPfxPath))
        {
            try
            {
                var loaded = X509CertificateLoader.LoadPkcs12FromFile(
                    _certPfxPath,
                    password: null,
                    keyStorageFlags: X509KeyStorageFlags.Exportable);

                if (loaded.HasPrivateKey && loaded.NotAfter.ToUniversalTime() > DateTime.UtcNow.AddDays(30))
                    return loaded;

                loaded.Dispose();
            }
            catch
            {
                // Corrupt or unreadable PFX — regenerate cleanly
            }
        }

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string shortId = _config.OsId.Length >= 8 ? _config.OsId[..8] : _config.OsId;
        var req = new CertificateRequest(
            $"CN=PcControlAgent-{shortId}",
            ecdsa,
            HashAlgorithmName.SHA256);

        req.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(certificateAuthority: false, hasPathLengthConstraint: false, 0, critical: true));

        req.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));

        req.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension(
                new OidCollection { new("1.3.6.1.5.5.7.3.1") }, // Server Authentication
                critical: false));

        req.CertificateExtensions.Add(
            new X509SubjectKeyIdentifierExtension(req.PublicKey, critical: false));

        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        string hostSan = SshConfigBlockBuilder.SanitizeAlias(Environment.MachineName, "localhost");
        if (!hostSan.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            san.AddDnsName(hostSan);
        san.AddIpAddress(IPAddress.Loopback);
        san.AddIpAddress(IPAddress.IPv6Loopback);

        var net = AgentConfig.GetNetworkSnapshot();
        foreach (string lanIp in net.AllLanIps)
        {
            if (IPAddress.TryParse(lanIp, out IPAddress? parsed))
                san.AddIpAddress(parsed);
        }
        req.CertificateExtensions.Add(san.Build());

        DateTimeOffset now = DateTimeOffset.UtcNow;
        using X509Certificate2 ephemeral = req.CreateSelfSigned(now.AddDays(-1), now.AddYears(10));
        byte[] pfxBytes = ephemeral.Export(X509ContentType.Pfx);

        string tempPath = _certPfxPath + $".{Guid.NewGuid():N}.tmp";
        File.WriteAllBytes(tempPath, pfxBytes);
        File.Move(tempPath, _certPfxPath, overwrite: true);
        TryRestrictPrivateFile(_certPfxPath);

        return X509CertificateLoader.LoadPkcs12(
            pfxBytes,
            password: null,
            keyStorageFlags: X509KeyStorageFlags.Exportable);
    }

    private string LoadOrCreateLocalSecret()
    {
        if (File.Exists(_localSecretPath))
        {
            try
            {
                string existing = File.ReadAllText(_localSecretPath).Trim();
                if (existing.Length >= 32)
                    return existing;
            }
            catch
            {
                // Regenerate below
            }
        }

        string secret = GenerateUrlSafeToken(32);
        string tempPath = _localSecretPath + $".{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tempPath, secret);
        File.Move(tempPath, _localSecretPath, overwrite: true);
        TryRestrictPrivateFile(_localSecretPath);
        return secret;
    }

    private void LoadPairedClients()
    {
        if (!File.Exists(_clientsPath))
        {
            _clients = [];
            return;
        }

        try
        {
            string raw = File.ReadAllText(_clientsPath);
            _clients = JsonSerializer.Deserialize<List<PairedClientRecord>>(raw, ProtocolJson.Default) ?? [];
        }
        catch
        {
            _clients = [];
        }
    }

    private void SavePairedClientsLocked()
    {
        try
        {
            Directory.CreateDirectory(_config.DataDirectory);
            string json = JsonSerializer.Serialize(_clients, ProtocolJson.Indented);
            string tempPath = _clientsPath + $".{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _clientsPath, overwrite: true);
            TryRestrictPrivateFile(_clientsPath);
        }
        catch
        {
            // Avoid crashing live requests on transient disk errors
        }
    }

    private void WritePairActiveFileLocked(PairingWindowInfo info)
    {
        try
        {
            string json = JsonSerializer.Serialize(info, ProtocolJson.Indented);
            string tempPath = _pairActivePath + $".{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _pairActivePath, overwrite: true);
            TryRestrictPrivateFile(_pairActivePath);
        }
        catch
        {
            // Non-fatal
        }
    }

    private static string SanitizeClientId(string? raw)
    {
        if (!string.IsNullOrWhiteSpace(raw))
        {
            var sb = new StringBuilder(raw.Length);
            foreach (char c in raw.Trim())
            {
                if (char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
                    sb.Append(c);
            }
            string cleaned = sb.ToString();
            if (cleaned.Length is >= 4 and <= 64)
                return cleaned;
        }

        return $"cli-{Guid.NewGuid():N}"[..16];
    }

    private static string GenerateUrlSafeToken(int numBytes)
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(numBytes);
        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    private static byte[] ComputeSaltedTokenHashBytes(string saltBase64, string secret)
        => SHA256.HashData(Encoding.UTF8.GetBytes($"{saltBase64}:{secret}"));

    private static string ComputeSaltedTokenHashHex(string saltBase64, string secret)
        => Convert.ToHexString(ComputeSaltedTokenHashBytes(saltBase64, secret));

    private static bool FixedTimeEqualsUtf8(string a, string b)
    {
        byte[] aBytes = Encoding.UTF8.GetBytes(a);
        byte[] bBytes = Encoding.UTF8.GetBytes(b);
        return CryptographicOperations.FixedTimeEquals(aBytes, bBytes);
    }

    internal static void TryRestrictPrivateFile(string filePath)
    {
        if (OperatingSystem.IsLinux())
        {
            try
            {
                File.SetUnixFileMode(filePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch
            {
                // Ignore if filesystem does not support POSIX permissions
            }
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Ignore cleanup errors
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        TryDeleteFile(_pairActivePath);
        ServerCertificate.Dispose();
    }
}
