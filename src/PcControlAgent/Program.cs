using System.Net;
using System.Security.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PcControl.Protocol;
using PcControlAgent.Services;

namespace PcControlAgent;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        // Fast path for CLI subcommands & Windows Session-1 display helper
        if (ServiceInstaller.TryHandleCliCommand(args, out int cliExitCode))
            return cliExitCode;

        string? dataDirOverride = ServiceInstaller.TryGetStringOption(args, "--data-dir");
        int? portOverride = ServiceInstaller.TryGetIntOption(args, "--port");
        string? userOverride = ServiceInstaller.TryGetStringOption(args, "--user");
        bool openPairFlag = args.Any(a => a.Equals("--pair", StringComparison.OrdinalIgnoreCase));
        bool allowAnyIpFlag = args.Any(a => a.Equals("--allow-any-ip", StringComparison.OrdinalIgnoreCase));

        AgentConfig config = AgentConfig.LoadOrCreate(dataDirOverride);
        bool dirty = false;
        if (portOverride is >= 1 and <= 65535 && config.AgentPort != portOverride.Value)
        {
            config.AgentPort = portOverride.Value;
            dirty = true;
        }
        if (!string.IsNullOrWhiteSpace(userOverride))
        {
            config.DesktopUser = userOverride.Trim();
            dirty = true;
        }
        if (allowAnyIpFlag)
        {
            config.AllowLanOnly = false;
        }
        if (dirty)
            config.Save();

        using var authStore = new CertAndAuthStore(
            config,
            timeProvider: null,
            openPairingImmediately: openPairFlag,
            autoOpenIfUnpaired: true);

        await using WebApplication app = BuildWebApplication(config, authStore, enableDiscovery: true, bindLoopbackOnly: false);

        if (ServiceInstaller.ShouldRunAsWindowsService(args))
        {
            if (ServiceInstaller.TryRunAsWindowsService(app))
                return 0;
        }

        PrintStartupBanner(config, authStore);
        await app.RunAsync();
        return 0;
    }

    /// <summary>
    /// Builds a configured <see cref="WebApplication"/> hosting the full <c>PcControlAgent</c> HTTPS/WebSocket API.
    /// Exposed as <c>internal</c> so integration tests can host the exact production server on loopback.
    /// </summary>
    internal static WebApplication BuildWebApplication(
        AgentConfig config,
        CertAndAuthStore authStore,
        bool enableDiscovery = true,
        bool bindLoopbackOnly = false)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = config.DataDirectory
        });

        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(opts =>
        {
            opts.SingleLine = true;
            opts.TimestampFormat = "HH:mm:ss ";
        });
        builder.Logging.SetMinimumLevel(LogLevel.Information);
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            IPAddress bindAddr = bindLoopbackOnly ? IPAddress.Loopback : IPAddress.Any;
            kestrel.Listen(bindAddr, config.AgentPort, listenOptions =>
            {
                listenOptions.UseHttps(authStore.ServerCertificate, https =>
                {
                    https.SslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12;
                });
            });
        });

        builder.Services.Configure<JsonOptions>(opts =>
        {
            opts.SerializerOptions.PropertyNamingPolicy = ProtocolJson.Default.PropertyNamingPolicy;
            opts.SerializerOptions.PropertyNameCaseInsensitive = ProtocolJson.Default.PropertyNameCaseInsensitive;
            opts.SerializerOptions.DefaultIgnoreCondition = ProtocolJson.Default.DefaultIgnoreCondition;
        });

        // Core agent singletons
        builder.Services.AddSingleton(config);
        builder.Services.AddSingleton(authStore);
        builder.Services.AddSingleton<TcpTunnelProxy>();
        builder.Services.AddSingleton<SshSetupService>();

        // Native OS operational services (PcControlAgent.Services)
        builder.Services.AddSingleton<PowerAndKeepAwakeService>();
        builder.Services.AddSingleton<BootManagerService>();
        builder.Services.AddSingleton<DisplayAndVramService>();
        builder.Services.AddSingleton<ServicesAndScriptsService>();

        if (enableDiscovery)
        {
            builder.Services.AddSingleton<LanDiscoveryService>();
            builder.Services.AddHostedService(sp => sp.GetRequiredService<LanDiscoveryService>());
        }

        WebApplication app = builder.Build();
        AgentEndpoints.ConfigurePipelineAndRoutes(app);
        return app;
    }

    private static void PrintStartupBanner(AgentConfig config, CertAndAuthStore authStore)
    {
        var net = AgentConfig.GetNetworkSnapshot();
        string ips = net.AllLanIps.Count > 0 ? string.Join(", ", net.AllLanIps) : net.PrimaryIp;

        Console.WriteLine();
        Console.WriteLine($"PC Control Agent v2.0 ({AgentConfig.CurrentOsKind})");
        Console.WriteLine($"  Listening      : https://0.0.0.0:{config.AgentPort} (TLS 1.3/1.2)");
        Console.WriteLine($"  LAN IP(s)      : {ips}");
        Console.WriteLine($"  UDP Discovery  : {config.DiscoveryPort} (LAN-only={config.AllowLanOnly})");
        Console.WriteLine($"  Data Directory : {config.DataDirectory}");
        Console.WriteLine($"  TLS Thumbprint : {authStore.TlsThumbprint}");
        Console.WriteLine($"  Paired Clients : {authStore.PairedClientCount}");

        if (OperatingSystem.IsWindows() && !AgentConfig.IsElevated())
        {
            string exeName = Path.GetFileName(Environment.ProcessPath) ?? string.Empty;
            if (string.IsNullOrWhiteSpace(exeName))
                exeName = "PcControlAgent.exe";

            Console.WriteLine();
            Console.WriteLine("  [WARNING] Running WITHOUT Administrator privileges (interactive user mode).");
            Console.WriteLine("            UEFI dual-boot switching, VDD/display switching, and Windows Service");
            Console.WriteLine("            control require installing as a LocalSystem Windows Service.");
            Console.WriteLine($"            Open Administrator PowerShell and run: .\\{exeName} install");
        }
        else if (OperatingSystem.IsLinux() && !AgentConfig.IsElevated())
        {
            string exeName = Path.GetFileName(Environment.ProcessPath) ?? string.Empty;
            if (string.IsNullOrWhiteSpace(exeName))
                exeName = "pccontrol-agent";

            Console.WriteLine();
            Console.WriteLine("  [WARNING] Running WITHOUT root privileges (interactive user mode).");
            Console.WriteLine("            UEFI dual-boot switching, display/service control, and systemd integration");
            Console.WriteLine($"            require installing as a root service: sudo ./{exeName} install");
        }

        PairingWindowInfo? activePairing = authStore.GetActivePairingWindowInfo();
        if (activePairing is not null)
        {
            int secs = Math.Max(0, (int)Math.Ceiling((activePairing.ExpiresAtUtc - DateTimeOffset.UtcNow).TotalSeconds));
            Console.WriteLine();
            Console.WriteLine("  ********************************************************");
            Console.WriteLine($"  *  PAIRING CODE: {activePairing.FormattedCode}  (valid {secs / 60}m {secs % 60:D2}s, single-use)  *");
            Console.WriteLine("  ********************************************************");
        }
        else
        {
            Console.WriteLine("  Pairing        : OFF (run 'PcControlAgent pair' to open a 5-minute window)");
        }

        Console.WriteLine();
    }
}
