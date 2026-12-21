using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using PcControlDesktop.Interop;
using PcControlDesktop.Models;
using PcControlDesktop.Services;

namespace PcControlDesktop;

public partial class MainWindow : Window
{
    private readonly ConfigService _configService = new();
    private readonly PowerController _powerController = new();
    private readonly RemoteServicesController _servicesController = new();
    private readonly RemoteConsoleStreamService _consoleStreamService = new();
    private readonly RemoteDisplayController _displayController = new();
    private readonly RemoteKeepAwakeService _keepAwake = new();
    private readonly SshTunnelService _tunnel = new();
    private readonly TrayIconManager _tray;
    private readonly DispatcherTimer _pollTimer;
    private readonly DispatcherTimer _displayPollTimer;
    private readonly DispatcherTimer _uptimeTimer;
    private readonly DispatcherTimer _toastTimer;
    private readonly Storyboard _powerOrbitStoryboard;
    private readonly Storyboard _bridgeSpinStoryboard;
    private readonly List<LogEntry> _logs = [];
    private readonly CancellationTokenSource _windowCts = new();
    private DateTime _toastDeadlineUtc;
    private TimeSpan _toastRemaining = TimeSpan.Zero;
    private bool _toastPersistent;
    private bool _toastHovered;
    private string _toastCopyText = string.Empty;
    private int _toastVersion;

    private AppConfig _config;
    private PcState _pcState = PcState.Checking;
    private long? _lastLatencyMs;
    private string _busyPowerLabel = string.Empty;
    private bool _isPowerBusy;
    private bool _isServicesBusy;
    private bool _isDisplayBusy;
    private bool _isDisplayLivePolling;
    private DisplayLivePollMode _displayLiveMode = DisplayLivePollMode.Every5Seconds;
    private CancellationTokenSource? _displayStreamCts;
    private int _displayStreamGeneration;
    private DateTime _lastLiveDotPulseUtc = DateTime.MinValue;
    private bool _isQuitting;
    private bool _suppressInputEvents = true;
    private bool _isLogExpanded;
    private int _activeTab;
    private int _servicesSubTab;
    private bool _servicesLoadedOnce;
    private bool _displayLoadedOnce;
    private bool _remoteBrowserLoaded;
    private readonly bool _demoMode;
    private readonly string? _demoCaptureDir;

    private CancellationTokenSource? _powerActionCts;
    private Dictionary<string, RemoteServiceStatus> _winStatuses = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, RemoteScriptServiceStatus> _scriptStatuses = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, string>> _scriptSessionOptionBaselines = new(StringComparer.OrdinalIgnoreCase);
    private List<RemoteServiceStatus> _allRemoteServices = [];
    private List<DiscoveredRunningApp> _detectedRunningApps = [];
    private bool _isScanningRunningApps;
    private List<DiscoveredRemotePort> _scannedRemotePorts = [];
    private bool _isScanningPorts;
    private readonly HashSet<string> _expandedForwardGroups = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dialogs.ScriptConsoleWindow> _openConsoleWindows = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, TunnelRuntimeState>? _demoTunnelStates;
    private RemoteDisplaySnapshot? _displaySnapshot;
    private RemoteSleepPolicy? _sleepPolicy;
    private bool _sleepPolicyLoadedOnce;
    private bool _isSleepPolicyBusy;
    private bool _manualKeepAwake;
    private bool _wakeKeepAwake;
    private bool _bridgeKeepAwakeMuted;
    private bool _suppressKeepAwakeToggle;
    private RemoteSshdInfo? _remoteSshdInfo;
    private List<SshConfigService.SshHostEntry> _discoveredHosts = [];

    public MainWindow(bool startMinimized = false, bool forceAutoConnect = false, bool demoMode = false, string? demoCaptureDir = null)
    {
        InitializeComponent();

        _demoMode = demoMode;
        _demoCaptureDir = demoCaptureDir;

        _config = demoMode ? BuildDemoConfig() : _configService.Load();
        if (!demoMode)
            _config.StartWithWindows = StartupService.IsEnabled();

        ThemeManager.ApplyTheme(Application.Current.Resources, _config.ThemeMode);
        _discoveredHosts = SshConfigService.DiscoverHosts();

        // Orbital spin storyboards
        _powerOrbitStoryboard = new Storyboard { RepeatBehavior = RepeatBehavior.Forever };
        var pSpin = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(1500));
        Storyboard.SetTarget(pSpin, PowerOrbSpinTransform);
        Storyboard.SetTargetProperty(pSpin, new PropertyPath(RotateTransform.AngleProperty));
        _powerOrbitStoryboard.Children.Add(pSpin);

        _bridgeSpinStoryboard = new Storyboard { RepeatBehavior = RepeatBehavior.Forever };
        var bSpin = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(1600));
        Storyboard.SetTarget(bSpin, BridgeSpinTransform);
        Storyboard.SetTargetProperty(bSpin, new PropertyPath(RotateTransform.AngleProperty));
        _bridgeSpinStoryboard.Children.Add(bSpin);

        _tray = new TrayIconManager(_config.Profile.DisplayName, showIcon: !demoMode);
        WireTrayEvents();

        _tunnel.StateChanged += () => Dispatcher.Invoke(() =>
        {
            RefreshBridgeUi();
            _ = SyncKeepAwakeAsync();
        });
        _tunnel.LogAdded += entry => Dispatcher.Invoke(() => AppendLog(entry));
        _keepAwake.StateChanged += () => Dispatcher.Invoke(RenderSleepGuardUi);
        _keepAwake.LogAdded += entry => Dispatcher.Invoke(() => AppendLog(entry));

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _pollTimer.Tick += async (_, _) =>
        {
            if (!_isPowerBusy && !_demoMode)
                await RefreshPowerStatusAsync(quiet: true, alsoRefreshServices: false);
        };

        _displayPollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _displayPollTimer.Tick += async (_, _) => await OnDisplayLivePollTickAsync();

        _uptimeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _uptimeTimer.Tick += (_, _) => UpdateBridgeUptimeText();

        _toastTimer = new DispatcherTimer();
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            HideToastAnimated();
        };

        StateChanged += (_, _) =>
        {
            UpdateMaximizedFrameMargin();
            UpdateDisplayPollingState();
        };
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        PopulateSettingsInputs();
        PopulateBridgeInputs();
        PopulateDisplayOptions();
        _suppressInputEvents = false;

        ApplyProfileToUi();
        RefreshHostSwitcherButton();
        SwitchTab(0);
        SwitchServicesSubTab(0);
        UpdateThemeSwatchSelection();
        RefreshBridgeUi();
        RenderDisplayUi();
        RenderSleepGuardUi();

        AppendLog(new LogEntry(DateTime.Now, LogLevel.Info, "App",
            $"PC Control Desktop ready ({_config.Profile.DisplayName})"));

        _tunnel.SetWindowVisible(!startMinimized);

        Loaded += async (_, _) =>
        {
            if (_demoMode)
            {
                await ApplyDemoShowcaseAsync();
                return;
            }

            await RefreshPowerStatusAsync(quiet: false, alsoRefreshServices: true);
            _pollTimer.Start();

            if (_config.Bridge.AutoConnectOnLaunch || forceAutoConnect)
                _ = ToggleBridgeMasterAsync();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyDwmMica();
        UpdateMaximizedFrameMargin();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        ApplyDwmMica();
        UpdateMaximizedFrameMargin();
        InvalidateMeasure();
        InvalidateVisual();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (_isQuitting) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_isQuitting) return;
            NativeMethods.EnsureWindowOnScreen(this);
            ApplyDwmMica();
            UpdateMaximizedFrameMargin();
            InvalidateMeasure();
            InvalidateVisual();
        });
    }

    private void UpdateMaximizedFrameMargin()
    {
        RootWindowGrid.Margin = NativeMethods.GetMaximizedFrameThickness(this);
    }

    public void RefreshWindowTheme()
    {
        ApplyDwmMica();
        UpdateNavTabStyles();
        UpdateServicesSubTabStyles();
        UpdateThemeSwatchSelection();
        ApplyPowerStateVisuals();
        RenderPinnedServicesOnHome();
        RenderWindowsServiceCards();
        RenderRemoteBrowserResults();
        RenderScriptServiceCards();
        RenderRemoteKeysPanel();
        RefreshBridgeUi();
        RenderDisplayUi();
        RenderSleepGuardUi();
        foreach (var win in _openConsoleWindows.Values.ToList())
            win.RefreshWindowTheme();
    }

    private void ApplyDwmMica()
    {
        if (PresentationSource.FromVisual(this) is HwndSource hs && hs.CompositionTarget is not null)
            hs.CompositionTarget.BackgroundColor = Colors.Transparent;

        NativeMethods.ApplyWindows11Backdrop(
            this,
            ThemeManager.IsDarkMode,
            useAcrylic: false,
            midnightOled: ThemeManager.IsMidnightOled);
    }

    private void WireTrayEvents()
    {
        _tray.RestoreRequested += () => Dispatcher.BeginInvoke(RestoreFromTray);
        _tray.OpenServicesRequested += () => Dispatcher.BeginInvoke(() => { RestoreFromTray(); SwitchTab(2); });
        _tray.WakeRequested += () => Dispatcher.BeginInvoke(async () => await ExecuteWakeAsync());
        _tray.SleepRequested += () => Dispatcher.BeginInvoke(async () => await ExecuteSleepAsync());
        _tray.ShutdownRequested += () => Dispatcher.BeginInvoke(async () =>
        {
            if (_config.Profile.ConfirmShutdown && !IsVisible) RestoreFromTray();
            await ExecuteShutdownAsync();
        });
        _tray.ToggleBridgeRequested += () => Dispatcher.BeginInvoke(async () => await ToggleBridgeMasterAsync());
        _tray.CopyApiUrlRequested += () => Dispatcher.BeginInvoke(() => CopyToClipboard(GetPrimaryOpenAiUrl(), null));
        _tray.CopyOpenCodeRequested += () => Dispatcher.BeginInvoke(() => CopyToClipboard(GetPrimaryOpenCodeSnippet(), null));
        _tray.RemoteDesktopRequested += () => Dispatcher.BeginInvoke(LaunchRemoteDesktop);
        _tray.QuitRequested += () => Dispatcher.BeginInvoke(async () => await QuitApplicationAsync());
    }

    public void RestoreFromTray()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;

        NativeMethods.EnsureWindowOnScreen(this);
        ApplyDwmMica();
        UpdateMaximizedFrameMargin();

        _tunnel.SetWindowVisible(true);
        _ = _tunnel.ProbeAllActiveAsync();

        Activate();
        Topmost = true;
        Topmost = false;
        Focus();

        _pollTimer.Interval = TimeSpan.FromSeconds(5);
        UpdateDisplayPollingState();
        if (!_isPowerBusy && !_demoMode)
            _ = RefreshPowerStatusAsync(quiet: true, alsoRefreshServices: false);
    }

    private void HideToTray()
    {
        _tunnel.SetWindowVisible(false);
        Hide();
        _pollTimer.Interval = TimeSpan.FromSeconds(8);
        UpdateDisplayPollingState();

        if (!_config.Bridge.HasShownTrayHint && !_demoMode)
        {
            _config.Bridge.HasShownTrayHint = true;
            SaveConfigSafe();
            _tray.ShowHiddenHintBalloon();
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_isQuitting && !_demoMode)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }
        base.OnClosing(e);
    }

    private async Task QuitApplicationAsync()
    {
        if (_isQuitting) return;
        _isQuitting = true;

        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        _pollTimer.Stop();
        _displayPollTimer.Stop();
        StopDisplayStream();
        _uptimeTimer.Stop();
        _toastTimer.Stop();
        _powerActionCts?.Cancel();
        _windowCts.Cancel();
        foreach (var win in _openConsoleWindows.Values.ToList())
        {
            try { win.Close(); } catch { }
        }
        _openConsoleWindows.Clear();
        await _keepAwake.StopAsync("App shutting down.");
        _keepAwake.Dispose();
        await _tunnel.DisconnectAllAsync("App shutting down.");
        _tunnel.Dispose();
        _tray.Dispose();
        _powerActionCts?.Dispose();
        _windowCts.Dispose();

        Application.Current.Shutdown(0);
    }

    // -------------------------------------------------------------------------
    // Navigation & Global Shortcuts
    // -------------------------------------------------------------------------

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            if (e.Key == Key.D1) { SwitchTab(0); e.Handled = true; }
            else if (e.Key == Key.D2) { SwitchTab(1); e.Handled = true; }
            else if (e.Key == Key.D3) { SwitchTab(2); e.Handled = true; }
            else if (e.Key == Key.D4) { SwitchTab(3); e.Handled = true; }
            else if (e.Key == Key.D5) { SwitchTab(4); e.Handled = true; }
        }
        else if (e.Key == Key.Escape && FeedbackBanner.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            HideToastAnimated();
        }
        else if (e.Key == Key.F5)
        {
            e.Handled = true;
            if (_activeTab == 0) _ = RefreshPowerStatusAsync(quiet: false, alsoRefreshServices: true);
            else if (_activeTab == 1) _ = RefreshDisplayStatusAsync(quiet: false);
            else if (_activeTab == 2) _ = RefreshAllServicesAsync(quiet: false);
            else if (_activeTab == 3) _ = _tunnel.ProbeAllActiveAsync();
        }
    }

    private void OnNavTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out int idx))
            SwitchTab(idx);
    }

    private void OnJumpToServicesClick(object sender, RoutedEventArgs e) => SwitchTab(2);
    private void OnJumpToBridgeClick(object sender, RoutedEventArgs e) => SwitchTab(3);

    private void SwitchTab(int index)
    {
        _activeTab = index;
        PowerPage.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        DisplayPage.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        ServicesPage.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
        BridgePage.Visibility = index == 3 ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = index == 4 ? Visibility.Visible : Visibility.Collapsed;

        MainScrollViewer.ScrollToTop();
        UpdateNavTabStyles();
        UpdateDisplayPollingState();

        if (index == 1 && !_displayLoadedOnce && !_demoMode && _pcState == PcState.Online && _config.Profile.IsSshConfigured)
        {
            _ = RefreshDisplayStatusAsync(quiet: true);
        }
        else if (index == 2 && !_servicesLoadedOnce && !_demoMode && _pcState == PcState.Online && _config.Profile.IsSshConfigured)
        {
            _ = RefreshAllServicesAsync(quiet: true);
        }
    }

    private void UpdateNavTabStyles()
    {
        Button[] tabs = [TabPowerBtn, TabDisplayBtn, TabServicesBtn, TabBridgeBtn, TabSettingsBtn];
        for (int i = 0; i < tabs.Length; i++)
        {
            bool selected = i == _activeTab;
            tabs[i].Background = selected ? GetBrush("NavPillActiveBgBrush") : Brushes.Transparent;
            tabs[i].BorderBrush = selected ? GetBrush("NavPillActiveBorderBrush") : Brushes.Transparent;
            tabs[i].Foreground = selected ? GetBrush("TextPrimaryBrush") : GetBrush("TextSecondaryBrush");
        }
    }

    // -------------------------------------------------------------------------
    // Power Home Page: Status, Wake-on-LAN (3-Stage Tracker), Sleep, Restart, Shut Down
    // -------------------------------------------------------------------------

    private void ApplyProfileToUi()
    {
        var p = _config.Profile;
        Title = $"{p.DisplayName} — PC Control Desktop";
        PcNameText.Text = string.IsNullOrWhiteSpace(p.DisplayName) ? "Desktop PC" : p.DisplayName;
        PcIpChipText.Text = string.IsNullOrWhiteSpace(p.HostIp) ? "Not set" : p.HostIp;

        if (p.IsWakeConfigured)
        {
            PcMacChip.Visibility = Visibility.Visible;
            PcMacChipText.Text = WakeOnLanMath.FormatMacAddress(p.MacAddress);
        }
        else
        {
            PcMacChip.Visibility = Visibility.Collapsed;
        }

        // Contextual Setup Callout
        if (!p.IsNetworkConfigured)
        {
            SetupCalloutCard.Visibility = Visibility.Visible;
            SetupCalloutTitle.Text = "Configure Your Target PC";
            SetupCalloutBody.Text = "Add your PC's LAN IP and SSH host alias (or import a JSON config) in Settings.";
            SetupCalloutBtn.Content = "Open Settings";
            SetupCalloutBtn.Tag = "settings";
        }
        else if (!p.IsWakeConfigured && p.IsSshConfigured)
        {
            SetupCalloutCard.Visibility = Visibility.Visible;
            SetupCalloutTitle.Text = "Auto-Detect Wake-on-LAN MAC";
            SetupCalloutBody.Text = "Detect your PC's Ethernet MAC & subnet broadcast automatically over SSH while it's online.";
            SetupCalloutBtn.Content = "Auto-Detect MAC";
            SetupCalloutBtn.Tag = "detectmac";
        }
        else
        {
            SetupCalloutCard.Visibility = Visibility.Collapsed;
        }

        RenderPinnedServicesOnHome();
        RefreshHostSwitcherButton();
        UpdateTraySnapshot();
    }

    private async void OnSetupCalloutClick(object sender, RoutedEventArgs e)
    {
        string tag = SetupCalloutBtn.Tag as string ?? string.Empty;
        if (tag == "detectmac")
            await ExecuteAutoDetectMacAsync();
        else if (tag == "switchdualboot")
        {
            if (!string.IsNullOrWhiteSpace(_dualBootOfferHostId))
                await SwitchActiveHostAsync(_dualBootOfferHostId);
            else if (_dualBootOfferEntry is not null)
                await SwitchToSshConfigEntryAsync(_dualBootOfferEntry);
        }
        else
            SwitchTab(4);
    }

    private async Task RefreshPowerStatusAsync(bool quiet, bool alsoRefreshServices)
    {
        if (!_config.Profile.IsNetworkConfigured)
        {
            _pcState = PcState.NotConfigured;
            _lastLatencyMs = null;
            ApplyPowerStateVisuals();
            return;
        }

        if (!quiet)
        {
            _pcState = PcState.Checking;
            ApplyPowerStateVisuals();
        }

        try
        {
            ProbeResult probe = await _powerController.CheckStatusAsync(_config.Profile, _windowCts.Token);
            _pcState = probe.State;
            _lastLatencyMs = probe.LatencyMs;
            ApplyPowerStateVisuals();

            if (probe.State == PcState.Online && _config.Profile.IsSshConfigured)
            {
                if (probe.BannerOs != RemoteOsKind.Auto && _config.Profile.OsKind == RemoteOsKind.Auto && _config.Profile.RuntimeDetectedOs != probe.BannerOs)
                {
                    _config.Profile.RuntimeDetectedOs = probe.BannerOs;
                    RefreshHostSwitcherButton();
                    RenderDisplayUi();
                    RenderSleepGuardUi();
                    UpdateServicesSubTabStyles();
                }

                if (HandleDualBootMismatchIfDetected(probe))
                {
                    StopDisplayStream();
                    RefreshHostSwitcherButton();
                    return;
                }

                if (!_config.Profile.IsWakeConfigured)
                    _ = TryAutoFillMacSilentAsync();

                if (!_sleepPolicyLoadedOnce || !quiet)
                    _ = RefreshSleepPolicyAsync(quiet: true);

                if (alsoRefreshServices && !_isServicesBusy)
                    _ = RefreshAllServicesAsync(quiet: true);

                UpdateDisplayPollingState();
            }
            else if (probe.State == PcState.Offline)
            {
                StopDisplayStream();
                _wakeKeepAwake = false;
                _sleepPolicyLoadedOnce = false;
                if (_keepAwake.IsRequested)
                    _ = _keepAwake.StopAsync("Remote PC went offline.", releaseRemote: false);
            }
            RefreshHostSwitcherButton();
            RenderSleepGuardUi();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!quiet) ShowBanner(BannerKind.Error, "Status check failed", ex.Message);
        }
    }

    private async void OnPowerRefreshClick(object sender, RoutedEventArgs e)
    {
        if (_isPowerBusy) return;
        await RefreshPowerStatusAsync(quiet: false, alsoRefreshServices: true);
    }

    private async void OnWakeClick(object sender, RoutedEventArgs e) => await ExecuteWakeAsync();
    private async void OnSleepClick(object sender, RoutedEventArgs e) => await ExecuteSleepAsync();
    private async void OnRestartClick(object sender, RoutedEventArgs e) => await ExecuteRestartAsync();
    private async void OnShutdownClick(object sender, RoutedEventArgs e) => await ExecuteShutdownAsync();
    private void OnCancelPowerActionClick(object sender, RoutedEventArgs e) => _powerActionCts?.Cancel();

    private async Task ExecuteWakeAsync()
    {
        if (!_config.Profile.IsWakeConfigured)
        {
            ShowBanner(BannerKind.Warning, "MAC address required", "Configure or auto-detect your PC's Ethernet MAC in Settings first.");
            return;
        }

        await RunBusyPowerActionAsync("Waking…", showBootTracker: true, async ct =>
        {
            UpdateBootTracker(stage: 1, elapsedSec: 0, totalSec: Math.Max(15, _config.Profile.WakeTimeoutSeconds));
            AppendLog(new LogEntry(DateTime.Now, LogLevel.Info, "Power", $"Sending WoL Magic Packet to {_config.Profile.MacAddress}"));

            CommandResult sendRes = await _powerController.SendWakeOnLanAsync(_config.Profile, ct);
            if (!sendRes.Success)
            {
                ShowBanner(BannerKind.Error, "Wake-on-LAN failed", sendRes.Message);
                AppendLog(new LogEntry(DateTime.Now, LogLevel.Error, "Power", sendRes.Message));
                return;
            }

            AppendLog(new LogEntry(DateTime.Now, LogLevel.Success, "Power", sendRes.Message));
            var sw = Stopwatch.StartNew();
            int timeoutSec = Math.Max(15, _config.Profile.WakeTimeoutSeconds);

            while (sw.Elapsed.TotalSeconds < timeoutSec)
            {
                ct.ThrowIfCancellationRequested();
                int elapsed = (int)sw.Elapsed.TotalSeconds;

                ProbeResult probe = await _powerController.CheckStatusAsync(_config.Profile, ct);
                _pcState = probe.State;
                _lastLatencyMs = probe.LatencyMs;
                ApplyPowerStateVisuals();

                if (probe.State == PcState.Online)
                {
                    UpdateBootTracker(stage: 3, elapsedSec: elapsed, totalSec: timeoutSec);
                    if (_config.KeepAwake.AutoKeepAwakeOnWake)
                    {
                        _wakeKeepAwake = true;
                        _bridgeKeepAwakeMuted = false;
                        _ = _keepAwake.StartAsync(_config.Profile, "auto after Wake-on-LAN");
                    }
                    string keepNote = _config.KeepAwake.AutoKeepAwakeOnWake
                        ? $"SSH responded in {elapsed}s ({probe.LatencyMs} ms) · Keep-Awake armed."
                        : $"SSH responded in {elapsed}s ({probe.LatencyMs} ms).";
                    ShowBanner(BannerKind.Success, $"{_config.Profile.DisplayName} is Online!", keepNote);
                    AppendLog(new LogEntry(DateTime.Now, LogLevel.Success, "Power", $"PC awake & SSH ready in {elapsed}s."));
                    _ = RefreshSleepPolicyAsync(quiet: true);
                    _ = RefreshAllServicesAsync(quiet: true);
                    return;
                }

                int stage = probe.State == PcState.Booting ? 2 : 1;
                UpdateBootTracker(stage: stage, elapsedSec: elapsed, totalSec: timeoutSec);
                await Task.Delay(1500, ct);
            }

            ShowBanner(BannerKind.Warning, $"Wake timeout ({timeoutSec}s) reached",
                "Check wired Ethernet, MAC address, and BIOS ErP Ready = Disabled.");
        });
    }

    private async Task ExecuteSleepAsync()
    {
        if (!_config.Profile.IsSshConfigured)
        {
            ShowBanner(BannerKind.Warning, "SSH not configured", "Add your SSH Host Alias or IP + Username in Settings.");
            return;
        }

        await RunBusyPowerActionAsync("Sleeping…", showBootTracker: false, async ct =>
        {
            bool isLinux = _config.Profile.EffectiveOsKind == RemoteOsKind.Linux;

            // On Linux, SleepAsync releases any remote systemd-inhibit keep-awake lock in-band
            // inside the same SSH command (saving an entire SSH round-trip). Run local tunnel
            // teardown in parallel with stopping the Keep-Awake loop for both Linux and Windows.
            Task keepAwakeTask = ReleaseKeepAwakeForPowerTransitionAsync(
                "Released Keep-Awake before remote Sleep.",
                releaseRemote: !isLinux);
            Task tunnelTask = _tunnel.AnyRunningOrBusy
                ? _tunnel.DisconnectAllAsync("Closed SSH tunnels before remote Sleep.")
                : Task.CompletedTask;
            await Task.WhenAll(keepAwakeTask, tunnelTask);

            PowerBusyText.Text = isLinux && _config.KeepAwake.UnloadVramBeforeLinuxSleep
                ? $"Freeing GPU VRAM & sending Linux suspend over SSH ({_config.Profile.EffectiveSshTarget})…"
                : $"Sending true S3 Sleep command over SSH ({_config.Profile.EffectiveSshTarget})…";

            CommandResult res = await _powerController.SleepAsync(
                _config.Profile,
                _config.KeepAwake.UnloadVramBeforeLinuxSleep,
                ct);
            if (!res.Success)
            {
                ShowBanner(BannerKind.Error, "Sleep failed", res.Message);
                AppendLog(new LogEntry(DateTime.Now, LogLevel.Error, "Power", $"Sleep failed: {res.Message}"));
                return;
            }

            AppendLog(new LogEntry(DateTime.Now, LogLevel.Success, "Power", res.Message));
            PowerBusyText.Text = "Sleep command sent — waiting for PC to enter S3 standby…";
            bool offline = await WaitForOfflineAsync(25, ct);
            if (offline)
            {
                _pcState = PcState.Offline;
                _lastLatencyMs = null;
                ApplyPowerStateVisuals();
                ShowBanner(BannerKind.Success, $"{_config.Profile.DisplayName} is now asleep", "S3 standby active — Wake-on-LAN remains armed.");
            }
            else if (isLinux || _config.Profile.EffectiveOsKind == RemoteOsKind.Linux)
            {
                PowerBusyText.Text = "Host still online — inspecting Linux suspend logs…";
                string diag = await _powerController.DiagnoseLinuxSleepFailureAsync(_config.Profile, ct);
                AppendLog(new LogEntry(DateTime.Now, LogLevel.Error, "Power", $"Sleep did not complete: {diag}"));
                ShowBanner(BannerKind.Error, "Linux host did not sleep", diag);
            }
            else
            {
                ShowBanner(BannerKind.Info, "Sleep command sent", "Still waiting for network interface to power down.");
            }
        });
    }

    private async Task ExecuteShutdownAsync()
    {
        if (!_config.Profile.IsSshConfigured)
        {
            ShowBanner(BannerKind.Warning, "SSH not configured", "Add your SSH Host Alias or IP + Username in Settings.");
            return;
        }

        if (_config.Profile.ConfirmShutdown)
        {
            MessageBoxResult answer = MessageBox.Show(
                this,
                $"Shut down {_config.Profile.DisplayName} ({_config.Profile.HostIp})?\n\nRuns full S5 shutdown (shutdown /s /t 2), bypassing Fast Startup so Wake-on-LAN stays armed. Unsaved work will be closed.",
                "Confirm Shut Down",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) return;
        }

        await RunBusyPowerActionAsync("Shutting down…", showBootTracker: false, async ct =>
        {
            bool isLinux = _config.Profile.EffectiveOsKind == RemoteOsKind.Linux;
            Task keepAwakeTask = ReleaseKeepAwakeForPowerTransitionAsync(
                "Released Keep-Awake before remote Shut Down.",
                releaseRemote: !isLinux);
            Task tunnelTask = _tunnel.AnyRunningOrBusy
                ? _tunnel.DisconnectAllAsync("Closed SSH tunnels before remote Shut Down.")
                : Task.CompletedTask;
            await Task.WhenAll(keepAwakeTask, tunnelTask);

            PowerBusyText.Text = $"Sending full S5 shutdown over SSH ({_config.Profile.EffectiveSshTarget})…";
            CommandResult res = await _powerController.ShutdownAsync(_config.Profile, ct);
            if (!res.Success)
            {
                ShowBanner(BannerKind.Error, "Shut Down failed", res.Message);
                AppendLog(new LogEntry(DateTime.Now, LogLevel.Error, "Power", $"Shutdown failed: {res.Message}"));
                return;
            }

            AppendLog(new LogEntry(DateTime.Now, LogLevel.Success, "Power", res.Message));
            PowerBusyText.Text = "Shutdown command sent — waiting for PC to power off…";
            bool offline = await WaitForOfflineAsync(45, ct);
            if (offline)
            {
                _pcState = PcState.Offline;
                _lastLatencyMs = null;
                ApplyPowerStateVisuals();
                ShowBanner(BannerKind.Success, $"{_config.Profile.DisplayName} is powered off", "Full S5 shutdown complete.");
            }
            else
            {
                ShowBanner(BannerKind.Info, "Shutdown command sent", "PC may still be finishing Windows updates.");
            }
        });
    }

    private async Task ExecuteRestartAsync()
    {
        if (!_config.Profile.IsSshConfigured)
        {
            ShowBanner(BannerKind.Warning, "SSH not configured", "Add your SSH Host Alias or IP + Username in Settings.");
            return;
        }

        if (_config.Profile.ConfirmShutdown)
        {
            MessageBoxResult answer = MessageBox.Show(
                this,
                $"Restart {_config.Profile.DisplayName} ({_config.Profile.HostIp})?\n\nUnsaved work open on that PC will be closed.",
                "Confirm Restart",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question,
                MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) return;
        }

        await RunBusyPowerActionAsync("Restarting…", showBootTracker: false, async ct =>
        {
            bool isLinux = _config.Profile.EffectiveOsKind == RemoteOsKind.Linux;
            await ReleaseKeepAwakeForPowerTransitionAsync(
                "Released Keep-Awake before remote Restart.",
                releaseRemote: !isLinux);

            PowerBusyText.Text = $"Sending clean reboot over SSH ({_config.Profile.EffectiveSshTarget})…";
            CommandResult res = await _powerController.RestartAsync(_config.Profile, ct);
            if (!res.Success)
            {
                ShowBanner(BannerKind.Error, "Restart failed", res.Message);
                AppendLog(new LogEntry(DateTime.Now, LogLevel.Error, "Power", $"Restart failed: {res.Message}"));
                return;
            }

            AppendLog(new LogEntry(DateTime.Now, LogLevel.Success, "Power", res.Message));
            var sw = Stopwatch.StartNew();
            PowerBusyText.Text = "Restarting — waiting for PC to go offline…";
            _ = await WaitForOfflineAsync(28, ct);

            _pcState = PcState.Booting;
            ApplyPowerStateVisuals();

            int timeoutSec = Math.Max(30, _config.Profile.WakeTimeoutSeconds) + 30;
            while (sw.Elapsed.TotalSeconds < timeoutSec)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(1500, ct);
                ProbeResult probe = await _powerController.CheckStatusAsync(_config.Profile, ct);
                if (probe.State == PcState.Online)
                {
                    _pcState = PcState.Online;
                    _lastLatencyMs = probe.LatencyMs;
                    ApplyPowerStateVisuals();
                    ShowBanner(BannerKind.Success, $"{_config.Profile.DisplayName} restarted!", $"Back online in {(int)sw.Elapsed.TotalSeconds}s.");
                    _ = RefreshSleepPolicyAsync(quiet: true);
                    _ = RefreshAllServicesAsync(quiet: true);
                    return;
                }
                PowerBusyText.Text = $"Waiting for PC to come back online… {(int)sw.Elapsed.TotalSeconds}s";
            }

            ShowBanner(BannerKind.Info, "Restart command sent", "Still waiting for SSH to come back online.");
        });
    }

    // -------------------------------------------------------------------------
    // Sleep Guard: Live Remote Keep-Awake & Unattended WoL Sleep Timer
    // -------------------------------------------------------------------------

    private async Task ReleaseKeepAwakeForPowerTransitionAsync(string reason, bool releaseRemote = true)
    {
        _manualKeepAwake = false;
        _wakeKeepAwake = false;
        _bridgeKeepAwakeMuted = false;
        await _keepAwake.StopAsync(reason, releaseRemote: releaseRemote);
        RenderSleepGuardUi();
    }

    private async Task SyncKeepAwakeAsync()
    {
        if (_demoMode || _isQuitting) return;

        bool bridgeActive = _tunnel.AnyRunningOrBusy;
        if (!bridgeActive)
            _bridgeKeepAwakeMuted = false;

        bool bridgeWants = _config.KeepAwake.AutoKeepAwakeWithBridge && bridgeActive && !_bridgeKeepAwakeMuted;
        bool shouldHold = _pcState == PcState.Online
            && _config.Profile.IsSshConfigured
            && !_isPowerBusy
            && (_manualKeepAwake || _wakeKeepAwake || bridgeWants);

        if (shouldHold)
        {
            string reason = _manualKeepAwake ? "manual toggle"
                : (bridgeWants ? "active SSH Bridge" : "Wake-on-LAN session");
            await _keepAwake.StartAsync(_config.Profile, reason);
        }
        else if (_keepAwake.IsRequested)
        {
            await _keepAwake.StopAsync("Keep-Awake released.");
        }

        RenderSleepGuardUi();
    }

    private async void OnKeepAwakeToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressKeepAwakeToggle || _demoMode) return;
        bool turnOn = KeepAwakeToggle.IsChecked == true;

        if (turnOn)
        {
            if (!_config.Profile.IsSshConfigured)
            {
                ShowBanner(BannerKind.Warning, "SSH not configured", "Configure your SSH host in Settings first.");
                RenderSleepGuardUi();
                return;
            }
            if (_pcState != PcState.Online)
            {
                ShowBanner(BannerKind.Info, "Remote PC is offline", "Wake the PC first to hold a live Keep-Awake session.");
                RenderSleepGuardUi();
                return;
            }

            _manualKeepAwake = true;
            _bridgeKeepAwakeMuted = false;
            await _keepAwake.StartAsync(_config.Profile, "manual toggle");
        }
        else
        {
            _manualKeepAwake = false;
            _wakeKeepAwake = false;
            if (_tunnel.AnyRunningOrBusy) _bridgeKeepAwakeMuted = true;
            await _keepAwake.StopAsync("Keep-Awake turned off.");
        }

        RenderSleepGuardUi();
    }

    private void OnUnattendTimerMenuClick(object sender, RoutedEventArgs e)
        => UnattendTimerPopup.IsOpen = !UnattendTimerPopup.IsOpen;

    private async void OnSelectUnattendTimeoutClick(object sender, RoutedEventArgs e)
    {
        UnattendTimerPopup.IsOpen = false;
        if (_demoMode || _isSleepPolicyBusy) return;
        if (sender is not Button { Tag: string tag } || !int.TryParse(tag, out int seconds)) return;
        if (!_config.Profile.IsSshConfigured || _pcState != PcState.Online)
        {
            ShowBanner(BannerKind.Warning, "Remote PC must be online", "Wake your remote PC to update its Windows unattended sleep timer.");
            return;
        }

        _isSleepPolicyBusy = true;
        RenderSleepGuardUi();
        try
        {
            var res = await _keepAwake.SetUnattendedSleepTimeoutAsync(_config.Profile, seconds, _windowCts.Token);
            if (res.Success)
            {
                if (res.Policy is not null)
                {
                    _sleepPolicy = res.Policy;
                    _sleepPolicyLoadedOnce = true;
                }
                ShowBanner(BannerKind.Success, res.Message);
                AppendLog(new LogEntry(DateTime.Now, LogLevel.Success, "Power", res.Message));
            }
            else
            {
                ShowBanner(BannerKind.Error, "Could not update remote sleep timer", res.Message);
                AppendLog(new LogEntry(DateTime.Now, LogLevel.Error, "Power", res.Message));
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            _isSleepPolicyBusy = false;
            RenderSleepGuardUi();
        }
    }

    private async Task RefreshSleepPolicyAsync(bool quiet)
    {
        if (_demoMode || _isSleepPolicyBusy || !_config.Profile.IsSshConfigured) return;
        _isSleepPolicyBusy = true;
        try
        {
            var res = await _keepAwake.QuerySleepPolicyAsync(_config.Profile, _windowCts.Token);
            if (res.Success && res.Policy is not null)
            {
                _sleepPolicy = res.Policy;
                _sleepPolicyLoadedOnce = true;
            }
            else if (!quiet)
            {
                ShowBanner(BannerKind.Error, "Could not query remote sleep policy", res.Message);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            _isSleepPolicyBusy = false;
            RenderSleepGuardUi();
        }
    }

    private void RenderSleepGuardUi()
    {
        bool isLinux = _config.Profile.IsLinux;
        bool online = _pcState == PcState.Online || _demoMode;
        bool isActive = _demoMode ? true : _keepAwake.State == KeepAwakeState.Active;
        bool isConnecting = !_demoMode && _keepAwake.State == KeepAwakeState.Connecting;
        bool isError = !_demoMode && _keepAwake.State == KeepAwakeState.Error;

        _suppressKeepAwakeToggle = true;
        KeepAwakeToggle.IsChecked = _demoMode ? true : _keepAwake.IsRequested;
        KeepAwakeToggle.IsEnabled = !_demoMode && online && !_isPowerBusy && _config.Profile.IsSshConfigured;
        _suppressKeepAwakeToggle = false;

        if (isActive)
        {
            KeepAwakeIconBox.Background = GetBrush("OnlineBgBrush");
            KeepAwakeIconGlyph.Foreground = GetBrush("OnlineAccentBrush");
            KeepAwakeStatusPill.Background = GetBrush("OnlineBgBrush");
            KeepAwakeStatusDot.Fill = GetBrush("OnlineAccentBrush");
            KeepAwakeStatusText.Foreground = GetBrush("OnlineAccentBrush");
            string why = _demoMode ? "Auto · Bridge"
                : (_manualKeepAwake ? "Active" : (_tunnel.AnyRunningOrBusy && _config.KeepAwake.AutoKeepAwakeWithBridge ? "Active · Bridge" : "Active · Wake"));
            KeepAwakeStatusText.Text = why;
            KeepAwakeSubText.Text = isLinux
                ? "Holding systemd-inhibit sleep lock · Display & GPU D3 untouched"
                : "Holding remote SYSTEM lease · Display & GPU D3 sleep untouched";
            SleepGuardCard.BorderBrush = GetBrush("OnlineBorderBrush");
        }
        else if (isConnecting)
        {
            KeepAwakeIconBox.Background = GetBrush("BootingBgBrush");
            KeepAwakeIconGlyph.Foreground = GetBrush("BootingAccentBrush");
            KeepAwakeStatusPill.Background = GetBrush("BootingBgBrush");
            KeepAwakeStatusDot.Fill = GetBrush("BootingAccentBrush");
            KeepAwakeStatusText.Foreground = GetBrush("BootingAccentBrush");
            KeepAwakeStatusText.Text = "Arming…";
            KeepAwakeSubText.Text = _keepAwake.Detail;
            SleepGuardCard.BorderBrush = GetBrush("BootingBorderBrush");
        }
        else if (isError)
        {
            KeepAwakeIconBox.Background = GetBrush("DangerBgBrush");
            KeepAwakeIconGlyph.Foreground = GetBrush("DangerAccentBrush");
            KeepAwakeStatusPill.Background = GetBrush("DangerBgBrush");
            KeepAwakeStatusDot.Fill = GetBrush("DangerAccentBrush");
            KeepAwakeStatusText.Foreground = GetBrush("DangerAccentBrush");
            KeepAwakeStatusText.Text = "Error";
            KeepAwakeSubText.Text = _keepAwake.Detail;
            SleepGuardCard.BorderBrush = GetBrush("DangerBorderBrush");
        }
        else
        {
            KeepAwakeIconBox.Background = GetBrush("SubtleSurfaceBrush");
            KeepAwakeIconGlyph.Foreground = GetBrush("TextSecondaryBrush");
            if (_sleepPolicy is { IsAggressiveDefault: true } && online)
            {
                KeepAwakeStatusPill.Background = GetBrush("BootingBgBrush");
                KeepAwakeStatusDot.Fill = GetBrush("BootingAccentBrush");
                KeepAwakeStatusText.Foreground = GetBrush("BootingAccentBrush");
                KeepAwakeStatusText.Text = "2m WoL Timer!";
                KeepAwakeSubText.Text = "Windows will auto-sleep 2m after WoL unless Keep-Awake or timer is raised";
                SleepGuardCard.BorderBrush = GetBrush("BootingBorderBrush");
            }
            else
            {
                KeepAwakeStatusPill.Background = GetBrush("OfflineBgBrush");
                KeepAwakeStatusDot.Fill = GetBrush("OfflineAccentBrush");
                KeepAwakeStatusText.Foreground = GetBrush("OfflineAccentBrush");
                KeepAwakeStatusText.Text = "Off";
                KeepAwakeSubText.Text = isLinux
                    ? "systemd-inhibit sleep lock · Never wakes display or GPU D3"
                    : (online
                        ? "Auto-arms on Wake & Bridge · Never wakes display or GPU D3 sleep"
                        : "Auto-arms when you Wake PC · Released cleanly on Sleep or Quit");
                SleepGuardCard.BorderBrush = GetBrush("CardBorderBrush");
            }
        }

        if (isLinux || _sleepPolicy is { IsLinux: true })
        {
            UnattendTimerBtn.Visibility = Visibility.Collapsed;
            if (_sleepPolicy is { IsLinux: true })
            {
                string wolStr = _sleepPolicy.WakeOnLanEnabled ? "Armed (g)" : "Off";
                string idleStr = _sleepPolicy.SleepMasked
                    ? "Masked"
                    : RemoteKeepAwakeService.FormatSleepDuration(_sleepPolicy.NormalSleepSeconds);
                UnattendTimerMetaText.Text = $"WoL: {wolStr}  ·  Idle Auto-Sleep: {idleStr}";
                UnattendTimerMetaText.Foreground = !_sleepPolicy.WakeOnLanEnabled
                    ? GetBrush("BootingAccentBrush")
                    : GetBrush("TextSecondaryBrush");

                if (!string.IsNullOrWhiteSpace(_sleepPolicy.DualBootTargetEntry))
                {
                    DualBootActionRow.Visibility = Visibility.Visible;
                    DualBootMetaText.Text = $"GRUB: {_sleepPolicy.DualBootTargetEntry}";
                    RebootToWindowsBtn.IsEnabled = !_demoMode && online && !_isPowerBusy;
                }
                else
                {
                    DualBootActionRow.Visibility = Visibility.Collapsed;
                }
            }
            else
            {
                UnattendTimerMetaText.Text = online ? "Linux Power & WoL: Querying…" : "Linux Power & WoL: Available when online";
                UnattendTimerMetaText.Foreground = GetBrush("TextSecondaryBrush");
                DualBootActionRow.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            DualBootActionRow.Visibility = Visibility.Collapsed;
            UnattendTimerBtn.Visibility = Visibility.Visible;
            UnattendTimerBtn.IsEnabled = !_demoMode && online && !_isSleepPolicyBusy && !_isPowerBusy && _config.Profile.IsSshConfigured;
            if (_sleepPolicy is not null)
            {
                string unattendLabel = RemoteKeepAwakeService.FormatSleepDuration(_sleepPolicy.UnattendedSleepSeconds);
                string normalLabel = RemoteKeepAwakeService.FormatSleepDuration(_sleepPolicy.NormalSleepSeconds);
                UnattendTimerBtnText.Text = _isSleepPolicyBusy ? "Saving…" : unattendLabel;
                UnattendTimerMetaText.Text = $"WoL Safety Net: {unattendLabel}  ·  Normal Sleep: {normalLabel}";
                UnattendTimerMetaText.Foreground = _sleepPolicy.IsAggressiveDefault
                    ? GetBrush("BootingAccentBrush")
                    : GetBrush("TextSecondaryBrush");
            }
            else
            {
                UnattendTimerBtnText.Text = _isSleepPolicyBusy ? "…" : "Timer";
                UnattendTimerMetaText.Text = online
                    ? "WoL Safety Net: Querying powercfg…"
                    : "WoL Safety Net: Available when PC is online";
                UnattendTimerMetaText.Foreground = GetBrush("TextSecondaryBrush");
            }
        }
    }

    private async Task<bool> WaitForOfflineAsync(int maxSeconds, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        await Task.Delay(600, ct);
        while (sw.Elapsed.TotalSeconds < maxSeconds)
        {
            ct.ThrowIfCancellationRequested();
            ProbeResult probe = await _powerController.CheckStatusAsync(_config.Profile, ct, fastOfflineProbe: true);
            if (probe.State == PcState.Offline) return true;
            await Task.Delay(500, ct);
        }
        return false;
    }

    private async Task RunBusyPowerActionAsync(string busyLabel, bool showBootTracker, Func<CancellationToken, Task> work)
    {
        if (_isPowerBusy) return;
        _isPowerBusy = true;
        _busyPowerLabel = busyLabel;
        _powerActionCts?.Dispose();
        _powerActionCts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);

        WakePrimaryButton.Visibility = showBootTracker ? Visibility.Collapsed : Visibility.Visible;
        BootTrackerCard.Visibility = showBootTracker ? Visibility.Visible : Visibility.Collapsed;
        PowerBusyStrip.Visibility = showBootTracker ? Visibility.Collapsed : Visibility.Visible;
        ApplyPowerStateVisuals();
        RenderSleepGuardUi();

        try
        {
            await work(_powerActionCts.Token);
        }
        catch (OperationCanceledException)
        {
            if (!_windowCts.IsCancellationRequested)
            {
                ShowBanner(BannerKind.Info, "Action cancelled.");
                await RefreshPowerStatusAsync(quiet: true, alsoRefreshServices: false);
            }
        }
        catch (Exception ex)
        {
            ShowBanner(BannerKind.Error, "Unexpected error", ex.Message);
        }
        finally
        {
            _isPowerBusy = false;
            _busyPowerLabel = string.Empty;
            WakePrimaryButton.Visibility = Visibility.Visible;
            BootTrackerCard.Visibility = Visibility.Collapsed;
            PowerBusyStrip.Visibility = Visibility.Collapsed;
            ApplyPowerStateVisuals();
            RenderSleepGuardUi();
        }
    }

    private void UpdateBootTracker(int stage, int elapsedSec, int totalSec)
    {
        BootTrackerHeadline.Text = $"Waking {_config.Profile.DisplayName}  •  {elapsedSec}s / {totalSec}s";
        BootTrackerProgress.Value = totalSec > 0 ? Math.Clamp(elapsedSec * 100.0 / totalSec, 6, 100) : 10;

        Brush active = GetBrush("BootingAccentBrush");
        Brush online = GetBrush("OnlineAccentBrush");
        Brush muted = GetBrush("TextMutedBrush");
        Brush textPrimary = GetBrush("TextPrimaryBrush");
        Brush textSecondary = GetBrush("TextSecondaryBrush");

        Stage1Dot.Fill = stage >= 1 ? active : muted;
        Stage1Text.Foreground = stage >= 1 ? textPrimary : textSecondary;

        Stage2Dot.Fill = stage >= 2 ? active : muted;
        Stage2Text.Foreground = stage >= 2 ? textPrimary : textSecondary;
        Stage2Text.FontWeight = stage >= 2 ? FontWeights.SemiBold : FontWeights.Normal;

        Stage3Dot.Fill = stage >= 3 ? online : muted;
        Stage3Text.Foreground = stage >= 3 ? online : textSecondary;
        Stage3Text.FontWeight = stage >= 3 ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private void ApplyPowerStateVisuals()
    {
        string label;
        string accentHex;
        string bgKey;
        string borderKey;
        string fgKey;
        string ambientHex;
        bool spinOrbit = false;

        if (_isPowerBusy)
        {
            label = string.IsNullOrWhiteSpace(_busyPowerLabel) ? "Working…" : _busyPowerLabel;
            accentHex = "#FBBF24";
            bgKey = "BootingBgBrush";
            borderKey = "BootingBorderBrush";
            fgKey = "BootingAccentBrush";
            ambientHex = "#24F59E0B";
            spinOrbit = true;
        }
        else
        {
            switch (_pcState)
            {
                case PcState.Online:
                    label = _lastLatencyMs.HasValue ? $"Online · {_lastLatencyMs.Value} ms" : "Online";
                    accentHex = "#34D399";
                    bgKey = "OnlineBgBrush";
                    borderKey = "OnlineBorderBrush";
                    fgKey = "OnlineAccentBrush";
                    ambientHex = "#2410B981";
                    break;
                case PcState.Booting:
                    label = "Booting…";
                    accentHex = "#FBBF24";
                    bgKey = "BootingBgBrush";
                    borderKey = "BootingBorderBrush";
                    fgKey = "BootingAccentBrush";
                    ambientHex = "#24F59E0B";
                    spinOrbit = true;
                    break;
                case PcState.Checking:
                    label = "Probing LAN…";
                    accentHex = "#38BDF8";
                    bgKey = "ChipFillBrush";
                    borderKey = "NavPillActiveBorderBrush";
                    fgKey = "ChipTextBrush";
                    ambientHex = "#2238BDF8";
                    spinOrbit = true;
                    break;
                case PcState.NotConfigured:
                    label = "Setup Required";
                    accentHex = "#38BDF8";
                    bgKey = "ChipFillBrush";
                    borderKey = "NavPillActiveBorderBrush";
                    fgKey = "ChipTextBrush";
                    ambientHex = "#2038BDF8";
                    break;
                default:
                    label = "Offline";
                    accentHex = "#FB7185";
                    bgKey = "OfflineBgBrush";
                    borderKey = "OfflineBorderBrush";
                    fgKey = "OfflineAccentBrush";
                    ambientHex = "#1C6366F1";
                    break;
            }
        }

        Color accentColor = ColorFromHex(accentHex);
        SolidColorBrush accentBrush = BrushFromHex(accentHex);

        AmbientGlowStop.Color = ColorFromHex(ambientHex);
        NavPowerDot.Fill = accentBrush;

        PcStatusPill.Background = GetBrush(bgKey);
        PcStatusPill.BorderBrush = GetBrush(borderKey);
        PcStatusDot.Fill = GetBrush(fgKey);
        PcStatusLabel.Foreground = GetBrush(fgKey);
        PcStatusLabel.Text = label;

        PowerOrbGlowStop.Color = accentColor;
        PowerOrbGlow.Opacity = _pcState == PcState.Online || spinOrbit ? 0.34 : 0.14;
        PowerOrbOuterRing.Stroke = new SolidColorBrush(Color.FromArgb(0x45, accentColor.R, accentColor.G, accentColor.B));
        PowerOrbCore.Background = new SolidColorBrush(Color.FromArgb(0x24, accentColor.R, accentColor.G, accentColor.B));
        PowerOrbCore.BorderBrush = new SolidColorBrush(Color.FromArgb(0x88, accentColor.R, accentColor.G, accentColor.B));
        PowerOrbGlyph.Foreground = accentBrush;
        PowerOrbArc.Stroke = accentBrush;

        if (_pcState == PcState.Online && !_isPowerBusy)
            PowerHeroCard.BorderBrush = GetBrush("OnlineBorderBrush");
        else if (spinOrbit)
            PowerHeroCard.BorderBrush = GetBrush("BootingBorderBrush");
        else
            PowerHeroCard.BorderBrush = GetBrush("CardBorderBrush");

        if (spinOrbit)
        {
            PowerOrbOrbitCanvas.Visibility = Visibility.Visible;
            _powerOrbitStoryboard.Begin(this, isControllable: true);
        }
        else
        {
            _powerOrbitStoryboard.Stop(this);
            PowerOrbSpinTransform.Angle = 0;
            PowerOrbOrbitCanvas.Visibility = Visibility.Collapsed;
        }

        // Smart Wake CTA: luminous gradient when Offline/Booting; subtle secondary pill when already Online
        bool isOnline = _pcState == PcState.Online && !_isPowerBusy;
        if (isOnline)
        {
            WakePrimaryButton.Background = GetBrush("SecondaryBtnFillBrush");
            WakePrimaryButton.BorderBrush = GetBrush("SecondaryBtnBorderBrush");
            WakePrimaryButton.BorderThickness = new Thickness(1);
            WakePrimaryButton.Foreground = GetBrush("TextPrimaryBrush");
            WakeBtnIcon.Foreground = GetBrush("OnlineAccentBrush");
            WakeBtnText.Text = "PC Online  •  Send Magic Packet Anyway";
        }
        else
        {
            WakePrimaryButton.Background = CreateGrad("#0EA5E9", "#10B981");
            WakePrimaryButton.BorderBrush = Brushes.Transparent;
            WakePrimaryButton.BorderThickness = new Thickness(0);
            WakePrimaryButton.Foreground = Brushes.White;
            WakeBtnIcon.Foreground = Brushes.White;
            WakeBtnText.Text = "Wake PC  •  Magic Packet";
        }

        WakePrimaryButton.IsEnabled = !_isPowerBusy && _config.Profile.IsWakeConfigured;
        PowerRefreshBtn.IsEnabled = !_isPowerBusy;

        bool sshPowerEnabled = !_isPowerBusy && _config.Profile.IsSshConfigured && _pcState != PcState.Offline;
        SleepBtn.IsEnabled = sshPowerEnabled;
        RestartBtn.IsEnabled = sshPowerEnabled;
        ShutdownBtn.IsEnabled = sshPowerEnabled;
        RemoteDesktopBtn.IsEnabled = !_isPowerBusy && _config.Profile.IsNetworkConfigured;

        UpdateTraySnapshot();
    }

    private void OnRemoteDesktopClick(object sender, RoutedEventArgs e) => LaunchRemoteDesktop();

    private void LaunchRemoteDesktop()
    {
        try
        {
            string cmd = string.IsNullOrWhiteSpace(_config.Profile.RemoteDesktopCommand)
                ? "mstsc.exe"
                : _config.Profile.RemoteDesktopCommand;
            string args = (_config.Profile.RemoteDesktopArgs ?? "/v:{HostIp}")
                .Replace("{HostIp}", _config.Profile.HostIp, StringComparison.OrdinalIgnoreCase)
                .Replace("{SshHost}", _config.Profile.EffectiveSshTarget, StringComparison.OrdinalIgnoreCase);

            Process.Start(new ProcessStartInfo
            {
                FileName = cmd,
                Arguments = args,
                UseShellExecute = true
            });
            AppendLog(new LogEntry(DateTime.Now, LogLevel.Info, "RDP", $"Launched {cmd} {args}"));
        }
        catch (Exception ex)
        {
            ShowBanner(BannerKind.Error, "Could not launch Remote Desktop", ex.Message);
        }
    }

    private async void OnQuitClick(object sender, RoutedEventArgs e) => await QuitApplicationAsync();

    // -------------------------------------------------------------------------
    // Shared Feedback Banner, Tray Snapshot & Helpers
    // -------------------------------------------------------------------------

    private enum BannerKind { Info, Success, Warning, Error }

    private void ShowBanner(BannerKind kind, string title, string detail = "")
    {
        _toastVersion++;
        _toastTimer.Stop();
        _toastHovered = false;

        var (bgKey, borderKey, fgKey, glyph, durationSec) = kind switch
        {
            BannerKind.Success => ("OnlineBgBrush", "OnlineBorderBrush", "OnlineAccentBrush", "\uE73E", 3.6),
            BannerKind.Warning => ("BootingBgBrush", "BootingBorderBrush", "BootingAccentBrush", "\uE7BA", 5.5),
            BannerKind.Error => ("DangerBgBrush", "DangerBorderBrush", "DangerAccentBrush", "\uEA39", 0.0),
            _ => ("ChipFillBrush", "NavPillActiveBorderBrush", "ChipTextBrush", "\uE946", 4.0)
        };

        FeedbackBanner.BorderBrush = GetBrush(borderKey);
        ToastTintOverlay.Background = GetBrush(bgKey);
        ToastIconBg.Background = GetBrush(bgKey);
        ToastIconBg.BorderBrush = GetBrush(borderKey);
        ToastIconGlyph.Text = glyph;
        ToastIconGlyph.Foreground = GetBrush(fgKey);
        ToastProgressBar.Background = GetBrush(fgKey);

        BannerTitleText.Text = title;
        _toastCopyText = string.IsNullOrWhiteSpace(detail) ? title : $"{title}: {detail}";
        ToastCopyBtn.Visibility = kind == BannerKind.Error ? Visibility.Visible : Visibility.Collapsed;

        if (!string.IsNullOrWhiteSpace(detail))
        {
            BannerDetailText.Text = detail;
            BannerDetailText.Visibility = Visibility.Visible;
        }
        else
        {
            BannerDetailText.Visibility = Visibility.Collapsed;
        }

        FeedbackBanner.Visibility = Visibility.Visible;
        FeedbackBanner.IsHitTestVisible = true;

        // Smooth Fluent entrance glide + fade
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        FeedbackBanner.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        ToastSlideTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(12.0, 0.0, TimeSpan.FromMilliseconds(190)) { EasingFunction = ease });

        _toastPersistent = durationSec <= 0;
        if (_toastPersistent)
        {
            ToastProgressBar.Visibility = Visibility.Collapsed;
            ToastProgressScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            ToastProgressScale.ScaleX = 1.0;
        }
        else
        {
            ToastProgressBar.Visibility = Visibility.Visible;
            StartToastCountdown(TimeSpan.FromSeconds(durationSec));
        }
    }

    private void StartToastCountdown(TimeSpan duration)
    {
        _toastRemaining = duration;
        _toastDeadlineUtc = DateTime.UtcNow + duration;
        _toastTimer.Interval = duration;
        _toastTimer.Start();

        ToastProgressScale.BeginAnimation(
            ScaleTransform.ScaleXProperty,
            new DoubleAnimation(1.0, 0.0, duration));
    }

    private void HideToastAnimated()
    {
        _toastTimer.Stop();
        if (FeedbackBanner.Visibility != Visibility.Visible) return;

        int capturedVersion = _toastVersion;
        FeedbackBanner.IsHitTestVisible = false;
        ToastProgressScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        fadeOut.Completed += (_, _) =>
        {
            if (_toastVersion == capturedVersion)
                FeedbackBanner.Visibility = Visibility.Collapsed;
        };
        FeedbackBanner.BeginAnimation(OpacityProperty, fadeOut);
        ToastSlideTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8.0, TimeSpan.FromMilliseconds(160)));
    }

    private void OnToastMouseEnter(object sender, MouseEventArgs e)
    {
        if (_toastPersistent || FeedbackBanner.Visibility != Visibility.Visible) return;
        _toastHovered = true;
        _toastTimer.Stop();
        TimeSpan left = _toastDeadlineUtc - DateTime.UtcNow;
        _toastRemaining = left > TimeSpan.FromMilliseconds(250) ? left : TimeSpan.FromMilliseconds(250);
        double frozenScale = ToastProgressScale.ScaleX;
        ToastProgressScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        ToastProgressScale.ScaleX = frozenScale;
    }

    private void OnToastMouseLeave(object sender, MouseEventArgs e)
    {
        if (_toastPersistent || !_toastHovered || FeedbackBanner.Visibility != Visibility.Visible) return;
        _toastHovered = false;
        _toastDeadlineUtc = DateTime.UtcNow + _toastRemaining;
        _toastTimer.Interval = _toastRemaining;
        _toastTimer.Start();
        ToastProgressScale.BeginAnimation(
            ScaleTransform.ScaleXProperty,
            new DoubleAnimation(ToastProgressScale.ScaleX, 0.0, _toastRemaining));
    }

    private void OnToastSurfaceClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep && IsInsideButton(dep)) return;
        HideToastAnimated();
    }

    private static bool IsInsideButton(DependencyObject? dep)
    {
        while (dep is not null)
        {
            if (dep is Button) return true;
            dep = VisualTreeHelper.GetParent(dep);
        }
        return false;
    }

    private void OnCopyToastClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (!string.IsNullOrWhiteSpace(_toastCopyText))
            CopyToClipboard(_toastCopyText, ToastCopyBtn);
    }

    private void OnDismissBannerClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        HideToastAnimated();
    }

    private void UpdateTraySnapshot()
    {
        string pcLabel = _isPowerBusy
            ? _busyPowerLabel
            : _pcState switch
            {
                PcState.Online => _lastLatencyMs.HasValue ? $"Online ({_lastLatencyMs} ms)" : "Online",
                PcState.Booting => "Booting…",
                PcState.Checking => "Checking…",
                PcState.Offline => "Offline",
                _ => "Not Configured"
            };

        var (aggState, headline, subtitle, anyRunning) = GetBridgeSummaryForTray();

        _tray.UpdateSnapshot(new TraySnapshot(
            DisplayName: _config.Profile.DisplayName,
            HostIp: _config.Profile.HostIp,
            PcState: _pcState,
            PcStatusLabel: pcLabel,
            IsPowerBusy: _isPowerBusy,
            BridgeState: aggState,
            BridgeHeadline: headline,
            BridgeSubtitle: subtitle,
            BridgeAnyRunning: anyRunning));
    }

    private void AppendLog(LogEntry entry)
    {
        _logs.Add(entry);
        if (_logs.Count > 250) _logs.RemoveAt(0);

        string tag = entry.Level switch
        {
            LogLevel.Success => "OK",
            LogLevel.Warning => "WARN",
            LogLevel.Error => "ERR",
            _ => "INFO"
        };

        string line = $"[{entry.Timestamp:HH:mm:ss}] [{entry.Category}/{tag}] {entry.Message}";
        if (LogTextBox.Text.Length > 0)
            LogTextBox.AppendText(Environment.NewLine + line);
        else
            LogTextBox.Text = line;

        LogCountText.Text = _logs.Count.ToString();
        LogScrollViewer.ScrollToEnd();
    }

    private void SaveConfigSafe()
    {
        if (_demoMode) return;
        try
        {
            _configService.Save(_config);
        }
        catch (Exception ex)
        {
            ShowBanner(BannerKind.Error, "Could not save config.json", ex.Message);
        }
    }

    private async void CopyToClipboard(string text, Button? feedbackButton, TextBlock? feedbackTextBlock = null)
    {
        try
        {
            Clipboard.SetText(text);
            AppendLog(new LogEntry(DateTime.Now, LogLevel.Info, "Clipboard", "Copied to clipboard."));

            if (feedbackTextBlock is not null)
            {
                string orig = feedbackTextBlock.Text;
                feedbackTextBlock.Text = "Copied ✓";
                await Task.Delay(1400);
                feedbackTextBlock.Text = orig;
            }
            else if (feedbackButton is not null)
            {
                object orig = feedbackButton.Content;
                feedbackButton.Content = "Copied ✓";
                await Task.Delay(1400);
                feedbackButton.Content = orig;
            }
        }
        catch { }
    }

    private Brush GetBrush(string key) => (Brush)Application.Current.Resources[key];
    private static Color ColorFromHex(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    private static SolidColorBrush BrushFromHex(string hex)
    {
        var b = new SolidColorBrush(ColorFromHex(hex));
        b.Freeze();
        return b;
    }

    private static LinearGradientBrush CreateGrad(string startHex, string endHex)
    {
        var g = new LinearGradientBrush(ColorFromHex(startHex), ColorFromHex(endHex), new Point(0, 0), new Point(1, 1));
        g.Freeze();
        return g;
    }

    // -------------------------------------------------------------------------
    // Demo Mode & Automated High-DPI Screenshot Capture (--demo --capture-docs=<dir>)
    // -------------------------------------------------------------------------

    private static AppConfig BuildDemoConfig()
    {
        var cfg = new AppConfig
        {
            ThemeMode = AppThemeMode.Midnight,
            Profile = new PcProfile
            {
                DisplayName = "Workstation PC",
                SshHost = "WORKSTATION",
                HostIp = "192.168.1.50",
                SshUsername = "admin",
                SshPort = 22,
                OsKind = RemoteOsKind.Windows,
                MacAddress = "00-11-22-33-44-55",
                BroadcastAddress = "192.168.1.255",
                WolPort = 9,
                WakeTimeoutSeconds = 60,
                ConfirmShutdown = true,
                RemoteDesktopCommand = "mstsc.exe",
                RemoteDesktopArgs = "/v:{HostIp}"
            },
            WindowsServices =
            [
                new ManagedWindowsService { ServiceName = "SunshineService", DisplayName = "Sunshine", PinnedToHome = true },
                new ManagedWindowsService { ServiceName = "OpenVPNService", DisplayName = "OpenVPN Service", PinnedToHome = false }
            ],
            ScriptServices =
            [
                new ManagedScriptService
                {
                    Id = "inferzero-demo",
                    DisplayName = "InferZero LLM",
                    WorkingDirectory = "~/apps/inferzero",
                    StartCommand = "pwsh -NoProfile -ExecutionPolicy Bypass -File \"{script}\"",
                    ScriptGlob = "start-*.ps1",
                    SelectedScript = "start-qwen4-q4kxl.ps1",
                    ProcessName = "serverz",
                    LocalHealthUrl = "http://127.0.0.1:18080/health",
                    LocalPropsUrl = "http://127.0.0.1:18080/props",
                    PinnedToHome = true,
                    OptionValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["CONTEXT_LEVEL"] = "64k"
                    },
                    DetectedOptions =
                    [
                        new ScriptOptionDefinition
                        {
                            Name = "CONTEXT_LEVEL",
                            Label = "Context Size",
                            Kind = ScriptOptionKind.Choice,
                            DefaultValue = "32k",
                            AllowCustom = true,
                            Description = "Model context window (auto-detected from @pccontrol header)",
                            Choices =
                            [
                                new ScriptOptionChoice { Value = "4k", Label = "4K", Description = "4,096 tokens · fastest, full VRAM residency" },
                                new ScriptOptionChoice { Value = "32k", Label = "32K", Description = "32,768 tokens · balanced daily sweet spot" },
                                new ScriptOptionChoice { Value = "64k", Label = "64K", Description = "65,536 tokens · extended sessions" },
                                new ScriptOptionChoice { Value = "128k", Label = "128K", Description = "131,072 tokens · maximum context" }
                            ]
                        }
                    ]
                },
                new ManagedScriptService
                {
                    Id = "sillytavern-demo",
                    DisplayName = "SillyTavern",
                    WorkingDirectory = "~/apps/sillytavern",
                    StartCommand = "pwsh -NoProfile -ExecutionPolicy Bypass -File \"./start.ps1\"",
                    ProcessName = "node",
                    ProcessCommandMatch = "SillyTavern",
                    LocalHealthUrl = "http://127.0.0.1:8000",
                    PinnedToHome = false
                }
            ],
            Bridge = new BridgeSettings
            {
                SshHost = "WORKSTATION",
                Forwards =
                [
                    new PortForwardRule { Id = "fwd-inferzero", Name = "InferZero LLM", LocalPort = 18080, RemotePort = 18080, Enabled = true },
                    new PortForwardRule { Id = "fwd-sunshine-ui", Name = "Sunshine", LocalPort = 47990, RemotePort = 47990, UseHttps = true, Enabled = true },
                    new PortForwardRule { Id = "fwd-sunshine-api", Name = "Sunshine", LocalPort = 47989, RemotePort = 47989, Enabled = true },
                    new PortForwardRule { Id = "fwd-comfy", Name = "ComfyUI", LocalPort = 3000, RemotePort = 8188, Enabled = false }
                ],
                AutoReconnect = true,
                AutoConnectOnLaunch = false
            }
        };

        cfg.EnsureHostsMigrated();
        cfg.Hosts.Add(new HostWorkspace
        {
            Id = "host-linux-demo",
            Profile = new PcProfile
            {
                DisplayName = "AI Server (Ubuntu)",
                SshHost = "ai-server",
                HostIp = "192.168.1.51",
                SshUsername = "ubuntu",
                SshPort = 22,
                OsKind = RemoteOsKind.Linux,
                MacAddress = "00-11-22-33-44-66",
                BroadcastAddress = "192.168.1.255"
            },
            WindowsServices =
            [
                new ManagedWindowsService { ServiceName = "user:xedeek.service", DisplayName = "XeDeek Daemon", Scope = "user", PinnedToHome = true },
                new ManagedWindowsService { ServiceName = "gdm3.service", DisplayName = "GNOME Display Manager", PinnedToHome = false }
            ],
            ScriptServices =
            [
                ConfigImportExport.XeDeekTemplate()
            ],
            Bridge = new BridgeSettings
            {
                SshHost = "ai-server",
                Forwards =
                [
                    new PortForwardRule { Id = "fwd-xedeek-ui", Name = "XeDeek WebUI", LocalPort = 8090, RemotePort = 8090, Enabled = true },
                    new PortForwardRule { Id = "fwd-xedeek-api", Name = "XeDeek API", LocalPort = 8080, RemotePort = 8080, Enabled = true }
                ],
                AutoReconnect = true
            }
        });
        return cfg;
    }

    private async Task ApplyDemoShowcaseAsync()
    {
        _pcState = PcState.Online;
        _lastLatencyMs = 2;

        _winStatuses = new Dictionary<string, RemoteServiceStatus>(StringComparer.OrdinalIgnoreCase)
        {
            ["SunshineService"] = new RemoteServiceStatus
            {
                RequestedName = "SunshineService",
                ActualName = "SunshineService",
                DisplayName = "Sunshine",
                Status = "Running",
                StartType = "Automatic",
                Exists = true
            },
            ["OpenVPNService"] = new RemoteServiceStatus
            {
                RequestedName = "OpenVPNService",
                ActualName = "OpenVPNService",
                DisplayName = "OpenVPN Service",
                Status = "Stopped",
                StartType = "Disabled",
                Exists = true
            }
        };

        _scriptStatuses = new Dictionary<string, RemoteScriptServiceStatus>(StringComparer.OrdinalIgnoreCase)
        {
            ["inferzero-demo"] = new RemoteScriptServiceStatus
            {
                Id = "inferzero-demo",
                Running = true,
                Pids = [14820],
                HealthOk = true,
                LoadedModel = "Qwen4-35B-A3B-Q4_K_XL",
                ContextLength = 65536,
                Detail = "Health: ok",
                DiscoveredScripts = ["start-qwen4-q4kxl.ps1", "start-deepseek-r1.ps1", "start-gemma3-27b.ps1"],
                AppliedOptionValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["CONTEXT_LEVEL"] = "64k"
                }
            },
            ["sillytavern-demo"] = new RemoteScriptServiceStatus
            {
                Id = "sillytavern-demo",
                Running = false,
                Pids = [],
                Detail = ""
            }
        };

        _remoteSshdInfo = new RemoteSshdInfo(
            IsAdmin: true,
            AuthorizedKeysPath: @"C:\ProgramData\ssh\administrators_authorized_keys",
            PasswordAuthSetting: "no",
            Keys:
            [
                new RemoteAuthorizedKeyEntry("ssh-ed25519", "AAAAC3NzaC1lZDI1NTE5AAAAIDemoDesktopKey1", "desktop-laptop@win11", "SHA256:4kP9nB2qR8tM1xW5vC3eF7gH0jL2mN9pQ", "ssh-ed25519 ...", @"C:\ProgramData\ssh\administrators_authorized_keys"),
                new RemoteAuthorizedKeyEntry("ssh-ed25519", "AAAAC3NzaC1lZDI1NTE5AAAAIDemoPhoneKey2", "pc-control@mobile", "SHA256:9xK2pLm8vQ4rT7nW1yB5cE3fG6hJ0kM2", "ssh-ed25519 ...", @"C:\ProgramData\ssh\administrators_authorized_keys")
            ]);

        var demoEndpoint = new EndpointStatus
        {
            IsReachable = true,
            IsHealthy = true,
            StatusMessage = "Ready",
            ModelName = "Qwen4-35B-A3B-Q4_K_XL",
            ServiceName = "InferZero",
            ContextLength = 65536,
            BusySlots = 0,
            TotalSlots = 4,
            LatencyMs = 4,
            HasVision = true
        };

        _demoTunnelStates = new Dictionary<string, TunnelRuntimeState>(StringComparer.OrdinalIgnoreCase)
        {
            ["fwd-inferzero"] = new TunnelRuntimeState(
                "fwd-inferzero", "WORKSTATION", 18080, 18080, BridgeState.Ready, "Qwen4-35B-A3B-Q4_K_XL",
                DateTime.Now.AddMinutes(-84), demoEndpoint, null),
            ["fwd-sunshine-ui"] = new TunnelRuntimeState(
                "fwd-sunshine-ui", "WORKSTATION", 47990, 47990, BridgeState.Ready, "HTTPS Web UI · Login (Sunshine)",
                DateTime.Now.AddMinutes(-42),
                new EndpointStatus { IsReachable = true, IsHealthy = true, UseHttps = true, RequiresAuth = true, ServiceName = "HTTPS Web UI · Login (Sunshine)", LatencyMs = 3 }, null),
            ["fwd-sunshine-api"] = new TunnelRuntimeState(
                "fwd-sunshine-api", "WORKSTATION", 47989, 47989, BridgeState.Ready, "HTTP XML/API",
                DateTime.Now.AddMinutes(-42),
                new EndpointStatus { IsReachable = true, IsHealthy = true, UseHttps = false, ServiceName = "HTTP XML/API", LatencyMs = 2 }, null),
            ["fwd-comfy"] = new TunnelRuntimeState(
                "fwd-comfy", "WORKSTATION", 3000, 8188, BridgeState.Disconnected, "Disconnected",
                null, null, null)
        };

        _displaySnapshot = new RemoteDisplaySnapshot
        {
            GpuName = "Intel(R) Arc(TM) A770 Graphics",
            GpuPowerState = "D3",
            TotalVramMb = 16258,
            UsedDedicatedVramMb = 0.0,
            UsedSharedVramMb = 0.0,
            VddDetected = true,
            VddFriendlyName = "Virtual Display Driver",
            VddInstanceId = @"ROOT\DISPLAY\0000",
            VddEnabled = false,
            PhysicalMonitorConnected = false,
            ExplorerRunning = false,
            SunshineInstalled = true,
            SunshineRunning = false,
            SunshineOutputName = @"\\.\DISPLAY8",
            InteractiveSessionActive = true,
            ActiveDisplays = [],
            TopVramProcesses = []
        };

        _sleepPolicy = new RemoteSleepPolicy
        {
            ActiveSchemeName = "Balanced",
            UnattendedSleepSeconds = 1800,
            NormalSleepSeconds = 0,
            ActiveSystemRequests = ["[PROCESS] PC Control Desktop remote session"]
        };

        ApplyProfileToUi();
        ApplyPowerStateVisuals();
        RenderPinnedServicesOnHome();
        RenderWindowsServiceCards();
        RenderRemoteBrowserResults();
        RenderScriptServiceCards();
        RenderRemoteKeysPanel();
        RefreshBridgeUi();
        RenderDisplayUi();
        RenderSleepGuardUi();

        AppendLog(new LogEntry(DateTime.Now, LogLevel.Success, "Bridge", "[InferZero LLM] Active: 127.0.0.1:18080 → WORKSTATION:127.0.0.1:18080"));
        AppendLog(new LogEntry(DateTime.Now, LogLevel.Success, "Bridge", "[Sunshine] Active: https://127.0.0.1:47990 → WORKSTATION:127.0.0.1:47990"));
        AppendLog(new LogEntry(DateTime.Now, LogLevel.Success, "Display", "Headless Server mode active (14.5 MB / 15.88 GB VRAM used)."));

        if (!string.IsNullOrWhiteSpace(_demoCaptureDir))
        {
            Directory.CreateDirectory(_demoCaptureDir);
            await Task.Delay(350);

            SwitchTab(0);
            await CaptureCurrentViewAsync(System.IO.Path.Combine(_demoCaptureDir, "screen-power.png"));

            SwitchTab(1);
            await CaptureCurrentViewAsync(System.IO.Path.Combine(_demoCaptureDir, "screen-display.png"));

            SwitchTab(2);
            SwitchServicesSubTab(1); // Showcase Apps & Scripts with InferZero model selector!
            await CaptureCurrentViewAsync(System.IO.Path.Combine(_demoCaptureDir, "screen-services.png"));

            SwitchTab(3);
            await CaptureCurrentViewAsync(System.IO.Path.Combine(_demoCaptureDir, "screen-bridge.png"));

            SwitchTab(4);
            await CaptureCurrentViewAsync(System.IO.Path.Combine(_demoCaptureDir, "screen-settings.png"));

            _isQuitting = true;
            Application.Current.Shutdown(0);
        }
    }

    private async Task CaptureCurrentViewAsync(string outputPath)
    {
        UpdateLayout();
        await Task.Delay(250);

        const double scale = 2.0; // Crisp 2× Retina render
        int pixelW = (int)Math.Round(ActualWidth * scale);
        int pixelH = (int)Math.Round(ActualHeight * scale);
        var rtb = new RenderTargetBitmap(pixelW, pixelH, 96.0 * scale, 96.0 * scale, PixelFormats.Pbgra32);

        // Render with crisp rounded Midnight window backdrop so captured screenshots match Windows 11 chrome cleanly
        var dv = new DrawingVisual();
        using (DrawingContext dc = dv.RenderOpen())
        {
            var clip = new RectangleGeometry(new Rect(0, 0, ActualWidth, ActualHeight), 12, 12);
            dc.PushClip(clip);
            dc.DrawRectangle(BrushFromHex("#070B14"), null, new Rect(0, 0, ActualWidth, ActualHeight));
            dc.DrawRectangle(new VisualBrush(Content as Visual), null, new Rect(0, 0, ActualWidth, ActualHeight));

            // Draw native Windows 11 caption button glyphs on top-right for realistic window screenshots
            var capPen = new Pen(BrushFromHex("#AA94A3B8"), 1.0);
            double cy = 20.0;
            // Minimize
            dc.DrawLine(capPen, new Point(ActualWidth - 115, cy), new Point(ActualWidth - 105, cy));
            // Maximize
            dc.DrawRectangle(null, capPen, new Rect(ActualWidth - 70, cy - 4.5, 9, 9));
            // Close
            dc.DrawLine(capPen, new Point(ActualWidth - 26, cy - 4.5), new Point(ActualWidth - 17, cy + 4.5));
            dc.DrawLine(capPen, new Point(ActualWidth - 17, cy - 4.5), new Point(ActualWidth - 26, cy + 4.5));

            dc.DrawRoundedRectangle(null, new Pen(BrushFromHex("#337DD3FC"), 1.0), new Rect(0.5, 0.5, ActualWidth - 1, ActualHeight - 1), 12, 12);
            dc.Pop();
        }

        rtb.Render(dv);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using FileStream fs = File.Create(outputPath);
        encoder.Save(fs);
    }
}
