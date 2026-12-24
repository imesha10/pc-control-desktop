using System.IO;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using PcControl.Protocol;
using PcControlAgent;
using Xunit;

namespace PcControlDesktop.Tests;

public sealed class AgentAuthAndSecurityTests : IDisposable
{
    private readonly string _tempDir;

    public AgentAuthAndSecurityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"pccontrol-auth-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _now = initialUtc;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    [Fact]
    public void CertAndAuthStore_GeneratesPersistentEcdsaP256CertWithValidThumbprintAndSans()
    {
        var cfg = AgentConfig.LoadOrCreate(_tempDir);
        string firstThumb;

        using (var store1 = new CertAndAuthStore(cfg))
        {
            Assert.NotNull(store1.ServerCertificate);
            Assert.True(store1.ServerCertificate.HasPrivateKey);
            Assert.NotNull(store1.ServerCertificate.GetECDsaPublicKey());
            Assert.Equal(64, store1.TlsThumbprint.Length);
            Assert.Equal(store1.TlsThumbprint.ToUpperInvariant(), store1.TlsThumbprint);
            Assert.True(store1.ServerCertificate.NotAfter.ToUniversalTime() > DateTime.UtcNow.AddYears(9));
            Assert.False(store1.IsPairingActive); // OFF by default unless opened
            firstThumb = store1.TlsThumbprint;
        }

        // Reloading from the same data directory MUST preserve the exact same pinned certificate thumbprint
        using (var store2 = new CertAndAuthStore(cfg))
        {
            Assert.Equal(firstThumb, store2.TlsThumbprint);
        }
    }

    [Fact]
    public void CertAndAuthStore_PairingCodeExpiresAfterWindowAndIsSingleUse()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var cfg = AgentConfig.LoadOrCreate(_tempDir);

        using var store = new CertAndAuthStore(cfg, timeProvider: clock);
        Assert.False(store.IsPairingActive);

        // Start a 5-minute pairing window and let it expire
        PairingWindowInfo expiringWindow = store.StartPairingWindow(TimeSpan.FromMinutes(5));
        Assert.True(store.IsPairingActive);
        Assert.Equal(6, expiringWindow.Code.Length);
        Assert.Matches(@"^\d{3}-\d{3}$", expiringWindow.FormattedCode);

        clock.Advance(TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(59));
        Assert.True(store.IsPairingActive);

        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.False(store.IsPairingActive);
        Assert.False(store.TryCompletePairing(
            new PairingCompleteRequest { Code = expiringWindow.Code, ClientName = "ExpiredClient" },
            out _, out _, out string expMsg));
        Assert.Contains("off", expMsg, StringComparison.OrdinalIgnoreCase);

        // Open a fresh window, pair using dashed XXX-XXX format, and confirm single-use replay rejection
        PairingWindowInfo validWindow = store.StartPairingWindow(TimeSpan.FromMinutes(5));
        bool ok = store.TryCompletePairing(
            new PairingCompleteRequest
            {
                Code = validWindow.FormattedCode,
                ClientId = "desktop-test-01",
                ClientName = "Test Desktop"
            },
            out PairedClientRecord? record,
            out string secret,
            out _);

        Assert.True(ok);
        Assert.NotNull(record);
        Assert.Equal("desktop-test-01", record!.ClientId);
        Assert.False(string.IsNullOrWhiteSpace(secret));
        Assert.False(store.IsPairingActive); // Immediately cleared on use

        // Replaying the exact same pairing code MUST fail
        Assert.False(store.TryCompletePairing(
            new PairingCompleteRequest { Code = validWindow.Code, ClientName = "ReplayAttacker" },
            out _, out _, out _));

        // Raw secret MUST NOT appear anywhere in paired_clients.json on disk (salted SHA-256 only!)
        string clientsJson = File.ReadAllText(Path.Combine(_tempDir, "paired_clients.json"));
        Assert.DoesNotContain(secret, clientsJson, StringComparison.Ordinal);
        Assert.Contains("desktop-test-01", clientsJson, StringComparison.Ordinal);

        // Token validation + revocation
        string bearer = $"{record.ClientId}.{secret}";
        Assert.True(store.ValidateBearerToken(bearer, out var matched));
        Assert.Equal("desktop-test-01", matched!.ClientId);

        Assert.False(store.ValidateBearerToken($"{record.ClientId}.wrong-secret", out _));
        Assert.False(store.ValidateBearerToken($"unknown-client.{secret}", out _));
        Assert.False(store.ValidateBearerToken("malformed-no-dot", out _));
        Assert.False(store.ValidateBearerToken(null, out _));

        Assert.True(store.RevokeClient("desktop-test-01"));
        Assert.False(store.ValidateBearerToken(bearer, out _));
    }

    [Fact]
    public void CertAndAuthStore_RateLimitsAndLocksOutAfterFiveFailedPairingAttempts()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var cfg = AgentConfig.LoadOrCreate(_tempDir);
        using var store = new CertAndAuthStore(cfg, timeProvider: clock);

        PairingWindowInfo window = store.StartPairingWindow(TimeSpan.FromMinutes(5));
        string wrongCode = window.Code == "000000" ? "999999" : "000000";

        for (int i = 1; i < ProtocolConstants.MaxPairingAttempts; i++)
        {
            Assert.False(store.TryCompletePairing(
                new PairingCompleteRequest { Code = wrongCode, ClientName = "Brute" },
                out _, out _, out _));
            Assert.True(store.IsPairingActive);
            Assert.False(store.GetPairingStatus().LockedOut);
        }

        // 5th failed attempt locks out and closes the pairing window immediately
        Assert.False(store.TryCompletePairing(
            new PairingCompleteRequest { Code = wrongCode, ClientName = "Brute" },
            out _, out _, out string lockMsg));
        Assert.Contains("Too many", lockMsg, StringComparison.OrdinalIgnoreCase);
        Assert.False(store.IsPairingActive);
        Assert.True(store.GetPairingStatus().LockedOut);

        // Even submitting the previously valid code MUST fail once locked out
        Assert.False(store.TryCompletePairing(
            new PairingCompleteRequest { Code = window.Code, ClientName = "LegitAfterLockout" },
            out _, out _, out _));
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("10.0.0.5", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.254", true)]
    [InlineData("192.168.1.50", true)]
    [InlineData("::ffff:192.168.1.50", true)]
    [InlineData("169.254.10.20", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fd12:3456:789a::1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("1.1.1.1", false)]
    [InlineData("172.15.255.255", false)]
    [InlineData("172.32.0.1", false)]
    [InlineData("::ffff:8.8.8.8", false)]
    [InlineData("2001:4860:4860::8888", false)]
    public void CertAndAuthStore_IsAllowedLanAddress_EnforcesStrictLanOnlyPolicy(string ipStr, bool expected)
    {
        Assert.Equal(expected, CertAndAuthStore.IsAllowedLanAddress(IPAddress.Parse(ipStr)));
    }

    [Fact]
    public void CertAndAuthStore_IsAllowedLanAddress_RejectsNull()
    {
        Assert.False(CertAndAuthStore.IsAllowedLanAddress(null));
    }

    [Fact]
    public void SshSetupService_ValidatesPublicKeysAndBlocksInjection()
    {
        const string validKey = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8g pc-control@desktop";
        Assert.True(SshSetupService.TryValidateAndNormalizePublicKey(validKey, "fallback", out string norm, out string b64, out _));
        Assert.Equal(validKey, norm);
        Assert.StartsWith("AAAAC3", b64);

        // Reject embedded newline injection, invalid key types, invalid base64, short blobs
        Assert.False(SshSetupService.TryValidateAndNormalizePublicKey(validKey + "\ncommand=\"evil\" ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8g", null, out _, out _, out _));
        Assert.False(SshSetupService.TryValidateAndNormalizePublicKey("command=\"evil\" " + validKey, null, out _, out _, out _));
        Assert.False(SshSetupService.TryValidateAndNormalizePublicKey("ssh-ed25519 not-valid-base64!!!", null, out _, out _, out _));
        Assert.False(SshSetupService.TryValidateAndNormalizePublicKey("ssh-ed25519 AAAA", null, out _, out _, out _));
    }
}
