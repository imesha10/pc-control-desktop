using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using PcControl.Protocol;
using PcControlDesktop.Dialogs;
using PcControlDesktop.Models;
using PcControlDesktop.Services;

namespace PcControlDesktop;

public partial class MainWindow
{
    private bool _showSshActionShortcuts;
    private BootStateInfo? _bootState;
    private bool _bootStateLoadedOnce;
    private bool _isBootStateBusy;

    private string? _peekingOfflineHostId;
    private string? _bootedSiblingHostId;
    private RemoteOsKind _bootedSiblingOs = RemoteOsKind.Auto;
    private string _bootedSiblingIp = string.Empty;
    private string _bootedSiblingName = string.Empty;
    private SshConfigService.SshHostEntry? _bootedSiblingSshEntry;
    private bool _isAutoSwitchingHost;

    // =========================================================================
    // LAN DISCOVERY (DHCP IP RECONCILIATION, STICKY BOOT SYNC, LIVE AUTO-SWITCH)
    // =========================================================================

    private void OnLanAgentDiscovered(DiscoveredAgent agent)
    {
        if (_isQuitting || _demoMode) return;
        Dispatcher.BeginInvoke(async () =>
        {
            if (_isQuitting || _demoMode) return;

            bool reconciled = AgentDiscoveryService.TryReconcilePairedHost(
                _config, agent, out HostWorkspace? matchedHost, out string? oldIp);

            if (reconciled && matchedHost is not null)
            {
                SaveConfigSafe();
                if (!string.IsNullOrWhiteSpace(oldIp))
                {
                    AppendLog(new LogEntry(DateTime.Now, LogLevel.Info, "Discovery",
                        $"Auto-updated IP for '{matchedHost.Profile.DisplayName}': {oldIp} → {matchedHost.Profile.HostIp}"));

                    if (matchedHost.Id.Equals(_config.ActiveHostId, StringComparison.OrdinalIgnoreCase))
                    {
                        _suppressInputEvents = true;
                        SetHostIpBox.Text = matchedHost.Profile.HostIp;
                        _suppressInputEvents = false;
                        ApplyProfileToUi();
                    }
                }
                RenderDualBootSwitcherUi();
            }

            if (matchedHost is null)
                return;

            var active = _config.GetActiveHost();
            if (active is null)
                return;

            if (matchedHost.Id.Equals(active.Id, StringComparison.OrdinalIgnoreCase))
            {
                if (_peekingOfflineHostId?.Equals(active.Id, StringComparison.OrdinalIgnoreCase) == true)
                    _peekingOfflineHostId = null;

                if (_pcState == PcState.Offline && !_isPowerBusy)
                    _ = RefreshPowerStatusAsync(quiet: true, alsoRefreshServices: true);
                return;
            }

            // Did a paired dual-boot sibling on the same physical machine just announce itself live?
            bool isSiblingOfActive = _config.FindAllSiblingsOnSameMachine(active)
                .Any(s => s.Id.Equals(matchedHost.Id, StringComparison.OrdinalIgnoreCase));
            if (!isSiblingOfActive || _isPowerBusy || _isAutoSwitchingHost)
                return;

            RemoteOsKind detectedOs = agent.OsKind != RemoteOsKind.Auto
                ? agent.OsKind
                : matchedHost.Profile.EffectiveOsKind;

            if (_config.AutoSwitchDualBoot && !IsPeekingActiveWorkspace())
            {
                await AutoSwitchToBootedSiblingAsync(
                    matchedHost,
                    detectedOs,
                    probeLatencyMs: null,
                    bootStateFromProbe: null,
                    bridgeWasActiveOverride: null,
                    keepAwakeFromWake: false,
                    toastDetail: $"Detected via LAN discovery ({agent.IpAddress})");
            }
            else
            {
                SetDualBootRibbonState(
                    matchedHost.Id,
                    matchedHost.Profile.DisplayName,
                    detectedOs,
                    agent.IpAddress,
                    sshFallbackEntry: null);
            }
        });
    }

    private void OnLanAgentsChanged()
    {
        if (_isQuitting || _demoMode) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_isQuitting || _demoMode) return;
            if (HostSwitcherPopup.IsOpen)
                PopulateHostSwitcherPopup();
        });
    }

    // =========================================================================
    // TRUE AUTO-DETECT & AUTO-SWITCH ENGINE (GLOBAL RIBBON + ZERO WRONG-OS OPS)
    // =========================================================================

    private bool IsPeekingActiveWorkspace()
        => !string.IsNullOrWhiteSpace(_peekingOfflineHostId) &&
           _peekingOfflineHostId.Equals(_config.ActiveHostId, StringComparison.OrdinalIgnoreCase);

    private bool IsProbeMismatchForActiveHost(
        ProbeResult probe,
        out RemoteOsKind detectedOs,
        out HostWorkspace? matchedSibling)
    {
        detectedOs = RemoteOsKind.Auto;
        matchedSibling = null;

        var active = _config.GetActiveHost();
        if (active is null)
            return false;

        // 1. Check Agent OsId mismatch first (authoritative even when OsKind is Auto)
        if (!string.IsNullOrWhiteSpace(probe.AgentOsId) &&
            !string.IsNullOrWhiteSpace(active.Profile.Agent?.OsId) &&
            !active.Profile.Agent.OsId.Equals(probe.AgentOsId, StringComparison.OrdinalIgnoreCase))
        {
            matchedSibling = _config.Hosts.FirstOrDefault(h =>
                !h.Id.Equals(active.Id, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(h.Profile.Agent?.OsId) &&
                h.Profile.Agent.OsId.Equals(probe.AgentOsId, StringComparison.OrdinalIgnoreCase));

            detectedOs = probe.BannerOs != RemoteOsKind.Auto
                ? probe.BannerOs
                : (matchedSibling?.Profile.EffectiveOsKind ?? RemoteOsKind.Auto);

            matchedSibling ??= FindBestDualBootSiblingForOs(active, detectedOs);
            return true;
        }

        // 2. Check OS kind mismatch against configured profile OS
        if (probe.BannerOs != RemoteOsKind.Auto &&
            active.Profile.OsKind != RemoteOsKind.Auto &&
            probe.BannerOs != active.Profile.OsKind)
        {
            detectedOs = probe.BannerOs;
            matchedSibling = FindBestDualBootSiblingForOs(active, detectedOs);
            return true;
        }

        return false;
    }

    private HostWorkspace? FindBestDualBootSiblingForOs(HostWorkspace active, RemoteOsKind targetOs)
    {
        var primary = _config.FindDualBootSibling(active);
        if (primary is not null &&
            (targetOs == RemoteOsKind.Auto ||
             primary.Profile.EffectiveOsKind == targetOs ||
             primary.Profile.OsKind == RemoteOsKind.Auto))
        {
            return primary;
        }

        var allSiblings = _config.FindAllSiblingsOnSameMachine(active);
        return allSiblings.FirstOrDefault(h =>
                   targetOs == RemoteOsKind.Auto ||
                   h.Profile.EffectiveOsKind == targetOs ||
                   h.Profile.OsKind == RemoteOsKind.Auto)
               ?? primary;
    }

    private async Task<bool> HandleDetectedOtherOsAsync(
        ProbeResult probe,
        bool allowAutoSwitch,
        bool? bridgeWasActiveOverride = null,
        bool keepAwakeFromWake = false,
        string? customToastDetail = null)
    {
        if (!IsProbeMismatchForActiveHost(probe, out RemoteOsKind detectedOs, out HostWorkspace? sibling))
        {
            ClearDualBootRibbonState();
            return false;
        }

        var active = _config.GetActiveHost();
        string ip = active?.Profile.HostIp ?? _config.Profile.HostIp;
        string osLabel = FormatOsLabel(detectedOs);

        // Stop any wrong-OS live streams or Keep-Awake locally without sending wrong-OS commands
        StopDisplayStream();
        if (_keepAwake.IsRequested)
            await _keepAwake.StopAsync("Different OS detected on host.", releaseRemote: false);

        if (sibling is not null && allowAutoSwitch && _config.AutoSwitchDualBoot && !IsPeekingActiveWorkspace())
        {
            await AutoSwitchToBootedSiblingAsync(
                sibling,
                detectedOs,
                probe.LatencyMs,
                probe.BootState,
                bridgeWasActiveOverride,
                keepAwakeFromWake,
                customToastDetail);
            return true;
        }

        // User intentionally peeked offline workspace, AutoSwitchDualBoot is off, or no saved sibling exists yet
        SshConfigService.SshHostEntry? sshEntry = sibling is null && !string.IsNullOrWhiteSpace(ip)
            ? SshConfigService.DiscoverPrimaryHosts(includeActionShortcuts: false)
                .FirstOrDefault(e =>
                    !e.Alias.Equals(_config.Profile.SshHost, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(e.HostName, ip, StringComparison.OrdinalIgnoreCase))
            : null;

        string displayName = sibling?.Profile.DisplayName ?? sshEntry?.Alias ?? osLabel;
        SetDualBootRibbonState(sibling?.Id, displayName, detectedOs, ip, sshEntry);

        // Mark this workspace as offline while the sibling OS is running so wrong-OS power/display ops aren't confused
        _pcState = PcState.Online;
        _lastLatencyMs = probe.LatencyMs;
        ApplyPowerStateVisuals();
        RenderDualBootSwitcherUi();
        RefreshHostSwitcherButton();
        return true;
    }

    private async Task AutoSwitchToBootedSiblingAsync(
        HostWorkspace sibling,
        RemoteOsKind detectedOs,
        long? probeLatencyMs,
        BootStateInfo? bootStateFromProbe,
        bool? bridgeWasActiveOverride,
        bool keepAwakeFromWake,
        string? toastDetail)
    {
        if (_isAutoSwitchingHost) return;
        _isAutoSwitchingHost = true;

        try
        {
            bool bridgeWasActive = bridgeWasActiveOverride ?? _tunnel.AnyRunningOrBusy;
            bool shouldArmWakeKeep = keepAwakeFromWake || _wakeKeepAwake;

            await PrepareForHostSwitchAsync();

            if (!_config.SwitchToHost(sibling.Id))
                return;

            _peekingOfflineHostId = null;
            ClearDualBootRibbonState();
            SaveConfigSafe();
            ApplySwitchedHostUi();

            _pcState = PcState.Online;
            _lastLatencyMs = probeLatencyMs;

            if (bootStateFromProbe is not null)
            {
                _bootState = bootStateFromProbe;
                _bootStateLoadedOnce = true;
                _config.PropagateStickyBootState(sibling, bootStateFromProbe);
                SaveConfigSafe();
            }

            ApplyPowerStateVisuals();
            RenderDualBootSwitcherUi();
            RefreshHostSwitcherButton();

            string osLabel = FormatOsLabel(detectedOs != RemoteOsKind.Auto ? detectedOs : _config.Profile.EffectiveOsKind);
            string title = $"Auto-switched to {_config.Profile.DisplayName} ({osLabel} detected)";
            ShowBanner(BannerKind.Success, title, toastDetail ?? string.Empty);
            AppendLog(new LogEntry(DateTime.Now, LogLevel.Success, "DualBoot", title));

            if (shouldArmWakeKeep && _config.KeepAwake.AutoKeepAwakeOnWake)
            {
                _wakeKeepAwake = true;
                _bridgeKeepAwakeMuted = false;
                _ = _keepAwake.StartAsync(_config.Profile, "auto after OS switch");
            }

            if (!_bootStateLoadedOnce)
                _ = RefreshBootStateAsync(quiet: true);
            _ = RefreshSleepPolicyAsync(quiet: true);
            _ = RefreshAllServicesAsync(quiet: true);
            UpdateDisplayPollingState();

            if (bridgeWasActive || _config.Bridge.AutoConnectOnOnline)
                _ = AutoConnectBridgeIfDesiredAsync(forceBecauseWasActive: bridgeWasActive);
        }
        finally
        {
            _isAutoSwitchingHost = false;
        }
    }

    private void SetDualBootRibbonState(
        string? bootedHostId,
        string bootedName,
        RemoteOsKind bootedOs,
        string ip,
        SshConfigService.SshHostEntry? sshFallbackEntry)
    {
        _bootedSiblingHostId = bootedHostId;
        _bootedSiblingName = bootedName;
        _bootedSiblingOs = bootedOs;
        _bootedSiblingIp = ip;
        _bootedSiblingSshEntry = sshFallbackEntry;
        UpdateGlobalDualBootRibbon();
    }

    private void ClearDualBootRibbonState()
    {
        _bootedSiblingHostId = null;
        _bootedSiblingName = string.Empty;
        _bootedSiblingOs = RemoteOsKind.Auto;
        _bootedSiblingIp = string.Empty;
        _bootedSiblingSshEntry = null;
        UpdateGlobalDualBootRibbon();
    }

    private void UpdateGlobalDualBootRibbon()
    {
        if (_bootedSiblingOs == RemoteOsKind.Auto && string.IsNullOrWhiteSpace(_bootedSiblingHostId))
        {
            GlobalDualBootRibbon.Visibility = Visibility.Collapsed;
            return;
        }

        string name = string.IsNullOrWhiteSpace(_bootedSiblingName) ? FormatOsLabel(_bootedSiblingOs) : _bootedSiblingName;
        string osShort = FormatOsLabel(_bootedSiblingOs);
        string ipPart = string.IsNullOrWhiteSpace(_bootedSiblingIp) ? string.Empty : $" on {_bootedSiblingIp}";

        GlobalDualBootRibbonText.Text = $"{name} ({osShort}) is currently running{ipPart}";

        if (!string.IsNullOrWhiteSpace(_bootedSiblingHostId) || _bootedSiblingSshEntry is not null)
        {
            GlobalDualBootSwitchBtnText.Text = $"Switch to {name}";
            GlobalDualBootSwitchBtn.Tag = "switch";
        }
        else
        {
            GlobalDualBootSwitchBtnText.Text = "Pair / Settings";
            GlobalDualBootSwitchBtn.Tag = "settings";
        }

        GlobalDualBootRibbon.Visibility = Visibility.Visible;
    }

    private async void OnGlobalDualBootSwitchClick(object sender, RoutedEventArgs e)
    {
        string tag = GlobalDualBootSwitchBtn.Tag as string ?? string.Empty;
        if (tag == "switch")
        {
            string? targetId = _bootedSiblingHostId;
            var targetEntry = _bootedSiblingSshEntry;
            RemoteOsKind targetOs = _bootedSiblingOs;
            _peekingOfflineHostId = null;
            ClearDualBootRibbonState();

            if (!string.IsNullOrWhiteSpace(targetId))
                await SwitchActiveHostAsync(targetId, userInitiatedPeek: false);
            else if (targetEntry is not null)
                await SwitchToSshConfigEntryAsync(targetEntry, targetOs);
        }
        else
        {
            SwitchTab(4);
        }
    }

    // =========================================================================
    // UNIFIED DUAL-BOOT OS SWITCHER INSIDE POWER HERO CARD
    // =========================================================================

    private sealed record DualBootUiContext(
        bool Visible,
        HostWorkspace? ActiveHost,
        HostWorkspace? SiblingHost,
        RemoteOsKind ActiveOs,
        RemoteOsKind BootedOs,
        RemoteOsKind StickyOs,
        string WindowsLabel,
        string LinuxLabel,
        bool IsPeekingOffline);

    private DualBootUiContext ResolveDualBootUiContext()
    {
        var active = _config.GetActiveHost();
        var sibling = active is not null ? _config.FindDualBootSibling(active) : null;

        RemoteOsKind activeOs = _config.Profile.EffectiveOsKind;
        if (activeOs == RemoteOsKind.Auto && _bootState is not null)
            activeOs = PcProfile.ParseOsKind(_bootState.CurrentOs);
        if (activeOs == RemoteOsKind.Auto && sibling is not null && sibling.Profile.EffectiveOsKind != RemoteOsKind.Auto)
            activeOs = sibling.Profile.EffectiveOsKind == RemoteOsKind.Linux ? RemoteOsKind.Windows : RemoteOsKind.Linux;

        bool bootStateHasAlternate = _bootState is { IsUefi: true, Entries.Count: > 0 } &&
            _bootState.Entries.Any(e =>
            {
                var os = PcProfile.ParseOsKind(e.OsKind);
                return os is RemoteOsKind.Windows or RemoteOsKind.Linux &&
                       (activeOs == RemoteOsKind.Auto || os != activeOs);
            });

        bool hasGrubFallback = !string.IsNullOrWhiteSpace(_sleepPolicy?.DualBootTargetEntry);
        bool visible = sibling is not null || bootStateHasAlternate || hasGrubFallback;

        bool isPeekingOffline = _bootedSiblingOs != RemoteOsKind.Auto &&
                                activeOs != RemoteOsKind.Auto &&
                                _bootedSiblingOs != activeOs;

        RemoteOsKind bootedOs = _pcState == PcState.Online || _demoMode
            ? (isPeekingOffline ? _bootedSiblingOs : activeOs)
            : RemoteOsKind.Auto;

        RemoteOsKind stickyOs = _bootState is not null
            ? PcProfile.ParseOsKind(_bootState.StickyDefaultOs)
            : RemoteOsKind.Auto;
        if (stickyOs == RemoteOsKind.Auto)
            stickyOs = _config.Profile.LastKnownStickyOs;
        if (stickyOs == RemoteOsKind.Auto && sibling is not null)
            stickyOs = sibling.Profile.LastKnownStickyOs;

        string linuxLabel = ResolveLinuxFriendlyLabel(active, sibling);
        return new DualBootUiContext(
            Visible: visible,
            ActiveHost: active,
            SiblingHost: sibling,
            ActiveOs: activeOs,
            BootedOs: bootedOs,
            StickyOs: stickyOs,
            WindowsLabel: "Windows",
            LinuxLabel: linuxLabel,
            IsPeekingOffline: isPeekingOffline);
    }

    private string ResolveLinuxFriendlyLabel(HostWorkspace? active, HostWorkspace? sibling)
    {
        var linuxEntry = _bootState?.Entries.FirstOrDefault(e =>
            PcProfile.ParseOsKind(e.OsKind) == RemoteOsKind.Linux);
        string? distro = DetectDistroFromText(linuxEntry?.Label);
        if (!string.IsNullOrWhiteSpace(distro))
            return distro;

        HostWorkspace? linuxWs = active?.Profile.EffectiveOsKind == RemoteOsKind.Linux
            ? active
            : (sibling?.Profile.EffectiveOsKind == RemoteOsKind.Linux ? sibling : null);

        distro = DetectDistroFromText(linuxWs?.Profile.DisplayName);
        if (!string.IsNullOrWhiteSpace(distro))
            return distro;

        return "Linux";
    }

    private static string? DetectDistroFromText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (raw.Contains("ubuntu", StringComparison.OrdinalIgnoreCase)) return "Ubuntu";
        if (raw.Contains("fedora", StringComparison.OrdinalIgnoreCase)) return "Fedora";
        if (raw.Contains("debian", StringComparison.OrdinalIgnoreCase)) return "Debian";
        if (raw.Contains("arch", StringComparison.OrdinalIgnoreCase)) return "Arch";
        if (raw.Contains("pop", StringComparison.OrdinalIgnoreCase)) return "Pop!_OS";
        if (raw.Contains("manjaro", StringComparison.OrdinalIgnoreCase)) return "Manjaro";
        if (raw.Contains("suse", StringComparison.OrdinalIgnoreCase)) return "openSUSE";
        return null;
    }

    private void RenderDualBootSwitcherUi()
    {
        var ctx = ResolveDualBootUiContext();
        if (!ctx.Visible)
        {
            DualBootSwitcherPanel.Visibility = Visibility.Collapsed;
            return;
        }

        DualBootSwitcherPanel.Visibility = Visibility.Visible;
        bool online = _pcState == PcState.Online || _demoMode;

        DualBootWinLabel.Text = ctx.WindowsLabel;
        DualBootLinuxLabel.Text = ctx.LinuxLabel;

        // Header text: Offline shows "NEXT WAKE → <StickyOS> ★", Online shows UEFI Sticky Boot
        if (!online)
        {
            string stickyName = ctx.StickyOs switch
            {
                RemoteOsKind.Windows => ctx.WindowsLabel,
                RemoteOsKind.Linux => ctx.LinuxLabel,
                _ => "Last UEFI Default"
            };
            DualBootHeaderLabel.Text = "DUAL-BOOT";
            DualBootHeaderHintText.Text = ctx.StickyOs != RemoteOsKind.Auto
                ? $"Next Wake → {stickyName} ★"
                : "Offline · Click to inspect workspace";
            DualBootHeaderHintText.Foreground = ctx.StickyOs != RemoteOsKind.Auto
                ? GetBrush("BootingAccentBrush")
                : GetBrush("TextSecondaryBrush");
        }
        else if (ctx.IsPeekingOffline)
        {
            string runningName = ctx.BootedOs == RemoteOsKind.Linux ? ctx.LinuxLabel : ctx.WindowsLabel;
            DualBootHeaderLabel.Text = "DUAL-BOOT UEFI";
            DualBootHeaderHintText.Text = $"Peeking offline · {runningName} running";
            DualBootHeaderHintText.Foreground = GetBrush("BootingAccentBrush");
        }
        else
        {
            DualBootHeaderLabel.Text = "DUAL-BOOT UEFI";
            DualBootHeaderHintText.Text = "Click other OS to switch & reboot (sticky)";
            DualBootHeaderHintText.Foreground = GetBrush("TextMutedBrush");
        }

        StyleDualBootSegment(
            btn: DualBootWinBtn,
            liveDot: DualBootWinLiveDot,
            glyph: DualBootWinGlyph,
            defaultBadge: DualBootWinDefaultBadge,
            segmentOs: RemoteOsKind.Windows,
            segmentLabel: ctx.WindowsLabel,
            ctx: ctx,
            online: online);

        StyleDualBootSegment(
            btn: DualBootLinuxBtn,
            liveDot: DualBootLinuxLiveDot,
            glyph: DualBootLinuxGlyph,
            defaultBadge: DualBootLinuxDefaultBadge,
            segmentOs: RemoteOsKind.Linux,
            segmentLabel: ctx.LinuxLabel,
            ctx: ctx,
            online: online);

        // Configure secondary overflow menu items
        RemoteOsKind currentBootedOrActive = ctx.BootedOs != RemoteOsKind.Auto ? ctx.BootedOs : ctx.ActiveOs;
        RemoteOsKind otherOs = currentBootedOrActive == RemoteOsKind.Linux ? RemoteOsKind.Windows : RemoteOsKind.Linux;
        string otherLabel = otherOs == RemoteOsKind.Linux ? ctx.LinuxLabel : ctx.WindowsLabel;
        string currentLabel = currentBootedOrActive == RemoteOsKind.Linux ? ctx.LinuxLabel : ctx.WindowsLabel;

        bool canQueryOrMutateBoot = !_demoMode && online && !ctx.IsPeekingOffline && !_isPowerBusy && !_isBootStateBusy && _config.Profile.IsControlConfigured;

        DualBootMenuSetStickyText.Text = $"Set {otherLabel} as Sticky Default (no reboot)";
        DualBootMenuSetStickyBtn.IsEnabled = canQueryOrMutateBoot;

        if (currentBootedOrActive != RemoteOsKind.Auto && ctx.StickyOs != RemoteOsKind.Auto && ctx.StickyOs != currentBootedOrActive)
        {
            DualBootMenuRestoreStickyBtn.Visibility = Visibility.Visible;
            DualBootMenuRestoreStickyText.Text = $"Set {currentLabel} as Sticky Default (no reboot)";
            DualBootMenuRestoreStickyBtn.IsEnabled = canQueryOrMutateBoot;
        }
        else
        {
            DualBootMenuRestoreStickyBtn.Visibility = Visibility.Collapsed;
        }

        if (ctx.SiblingHost is not null)
        {
            DualBootMenuPeekBtn.Visibility = Visibility.Visible;
            DualBootMenuPeekBtn.IsEnabled = !_isPowerBusy;
            DualBootMenuPeekText.Text = ctx.IsPeekingOffline
                ? $"Switch to Running {ctx.SiblingHost.Profile.DisplayName}"
                : $"Peek {ctx.SiblingHost.Profile.DisplayName} Workspace";
        }
        else
        {
            DualBootMenuPeekBtn.Visibility = Visibility.Collapsed;
        }

        DualBootMenuRefreshBtn.IsEnabled = canQueryOrMutateBoot;
        DualBootMenuBtn.IsEnabled = !_isPowerBusy;
    }

    private void StyleDualBootSegment(
        Button btn,
        Ellipse liveDot,
        TextBlock glyph,
        Border defaultBadge,
        RemoteOsKind segmentOs,
        string segmentLabel,
        DualBootUiContext ctx,
        bool online)
    {
        bool isBooted = online && ctx.BootedOs == segmentOs;
        bool isViewed = ctx.ActiveOs == segmentOs;
        bool isSticky = ctx.StickyOs == segmentOs;

        liveDot.Visibility = isBooted ? Visibility.Visible : Visibility.Collapsed;
        defaultBadge.Visibility = isSticky ? Visibility.Visible : Visibility.Collapsed;

        if (isBooted && isViewed)
        {
            btn.Background = GetBrush("OnlineBgBrush");
            btn.BorderBrush = GetBrush("OnlineBorderBrush");
            btn.Foreground = GetBrush("TextPrimaryBrush");
            glyph.Foreground = GetBrush("OnlineAccentBrush");
        }
        else if (isViewed)
        {
            btn.Background = GetBrush("NavPillActiveBgBrush");
            btn.BorderBrush = GetBrush("NavPillActiveBorderBrush");
            btn.Foreground = GetBrush("TextPrimaryBrush");
            glyph.Foreground = GetBrush("ChipTextBrush");
        }
        else if (isBooted)
        {
            btn.Background = GetBrush("OnlineBgBrush");
            btn.BorderBrush = GetBrush("OnlineBorderBrush");
            btn.Foreground = GetBrush("TextPrimaryBrush");
            glyph.Foreground = GetBrush("OnlineAccentBrush");
        }
        else
        {
            btn.Background = Brushes.Transparent;
            btn.BorderBrush = Brushes.Transparent;
            btn.Foreground = GetBrush("TextSecondaryBrush");
            glyph.Foreground = GetBrush("TextSecondaryBrush");
        }

        btn.IsEnabled = !_isPowerBusy;

        if (!online)
        {
            btn.ToolTip = isViewed
                ? $"Currently viewing {segmentLabel} workspace (PC offline)"
                : $"Inspect/edit {segmentLabel} workspace settings while PC is offline";
        }
        else if (ctx.IsPeekingOffline)
        {
            btn.ToolTip = isBooted
                ? $"{segmentLabel} is currently running — click to switch back to its live workspace"
                : $"Click to reboot running OS into {segmentLabel} (Sticky UEFI Default)";
        }
        else
        {
            btn.ToolTip = isBooted
                ? $"{segmentLabel} is currently booted"
                : $"Switch & Reboot to {segmentLabel} (sets persistent UEFI sticky default)";
        }
    }

    private (bool CanSwitch, string Label, RemoteOsKind TargetOs) GetDualBootTrayInfo()
    {
        var ctx = ResolveDualBootUiContext();
        if (!ctx.Visible || (_pcState != PcState.Online && !_demoMode) || ctx.IsPeekingOffline)
            return (false, string.Empty, RemoteOsKind.Auto);

        RemoteOsKind current = ctx.BootedOs != RemoteOsKind.Auto ? ctx.BootedOs : ctx.ActiveOs;
        if (current == RemoteOsKind.Auto)
            return (false, string.Empty, RemoteOsKind.Auto);

        RemoteOsKind target = current == RemoteOsKind.Linux ? RemoteOsKind.Windows : RemoteOsKind.Linux;
        string targetLabel = target == RemoteOsKind.Linux ? ctx.LinuxLabel : ctx.WindowsLabel;
        return (true, $"Switch to {targetLabel} (Sticky)", target);
    }

    private async void OnDualBootSegmentClick(object sender, RoutedEventArgs e)
    {
        if (_isPowerBusy) return;
        if (sender is not Button { Tag: string tag } || !Enum.TryParse<RemoteOsKind>(tag, out var targetOs))
            return;

        var ctx = ResolveDualBootUiContext();
        bool online = _pcState == PcState.Online;

        if (_demoMode)
        {
            if (ctx.SiblingHost is not null && ctx.ActiveOs != targetOs)
            {
                await SwitchActiveHostAsync(ctx.SiblingHost.Id, userInitiatedPeek: false);
                ApplyDemoSwitchedHostState();
            }
            return;
        }

        // Offline: switch workspace freely so user can inspect/edit offline settings
        if (!online)
        {
            if (ctx.ActiveOs == targetOs) return;
            if (ctx.SiblingHost is not null && (ctx.SiblingHost.Profile.EffectiveOsKind == targetOs || ctx.SiblingHost.Profile.OsKind == RemoteOsKind.Auto))
            {
                await SwitchActiveHostAsync(ctx.SiblingHost.Id, userInitiatedPeek: false);
            }
            else
            {
                string lbl = targetOs == RemoteOsKind.Linux ? ctx.LinuxLabel : ctx.WindowsLabel;
                ShowBanner(BannerKind.Info, $"PC is offline", $"Wake the PC first to switch into {lbl}.");
            }
            return;
        }

        // Peeking offline workspace while sibling is booted
        if (ctx.IsPeekingOffline)
        {
            if (targetOs == ctx.BootedOs)
            {
                OnGlobalDualBootSwitchClick(sender, e);
                return;
            }

            // Clicking the offline peeked OS while sibling is booted -> send switch command via the running sibling!
            HostWorkspace? runningSibling = !string.IsNullOrWhiteSpace(_bootedSiblingHostId)
                ? _config.Hosts.FirstOrDefault(h => h.Id.Equals(_bootedSiblingHostId, StringComparison.OrdinalIgnoreCase))
                : ctx.SiblingHost;

            if (runningSibling is not null)
            {
                await ExecuteDualBootSwitchAsync(targetOs, reboot: true, commandProfileOverride: runningSibling.Profile, targetWorkspaceOverride: ctx.ActiveHost);
            }
            return;
        }

        // Already booted into this OS
        if (targetOs == ctx.BootedOs)
            return;

        await ExecuteDualBootSwitchAsync(targetOs, reboot: true);
    }

    private void OnDualBootMenuClick(object sender, RoutedEventArgs e)
        => DualBootMenuPopup.IsOpen = !DualBootMenuPopup.IsOpen;

    private async void OnDualBootSetStickyOnlyClick(object sender, RoutedEventArgs e)
    {
        DualBootMenuPopup.IsOpen = false;
        if (_demoMode || _isPowerBusy) return;
        var ctx = ResolveDualBootUiContext();
        RemoteOsKind current = ctx.BootedOs != RemoteOsKind.Auto ? ctx.BootedOs : ctx.ActiveOs;
        RemoteOsKind target = current == RemoteOsKind.Linux ? RemoteOsKind.Windows : RemoteOsKind.Linux;
        await ExecuteDualBootSwitchAsync(target, reboot: false);
    }

    private async void OnDualBootRestoreCurrentStickyClick(object sender, RoutedEventArgs e)
    {
        DualBootMenuPopup.IsOpen = false;
        if (_demoMode || _isPowerBusy) return;
        var ctx = ResolveDualBootUiContext();
        RemoteOsKind current = ctx.BootedOs != RemoteOsKind.Auto ? ctx.BootedOs : ctx.ActiveOs;
        if (current != RemoteOsKind.Auto)
            await ExecuteDualBootSwitchAsync(current, reboot: false);
    }

    private async void OnDualBootPeekOtherWorkspaceClick(object sender, RoutedEventArgs e)
    {
        DualBootMenuPopup.IsOpen = false;
        if (_isPowerBusy) return;
        var ctx = ResolveDualBootUiContext();
        if (ctx.SiblingHost is null) return;

        if (ctx.IsPeekingOffline)
        {
            _peekingOfflineHostId = null;
            ClearDualBootRibbonState();
            await SwitchActiveHostAsync(ctx.SiblingHost.Id, userInitiatedPeek: false);
        }
        else
        {
            await SwitchActiveHostAsync(ctx.SiblingHost.Id, userInitiatedPeek: _pcState == PcState.Online);
        }
    }

    private async void OnDualBootRefreshBootOrderClick(object sender, RoutedEventArgs e)
    {
        DualBootMenuPopup.IsOpen = false;
        await RefreshBootStateAsync(quiet: false);
    }

    private async Task RefreshBootStateAsync(bool quiet)
    {
        if (_demoMode || _isBootStateBusy || !_config.Profile.IsControlConfigured || _pcState != PcState.Online)
            return;

        // Avoid sending UEFI queries when peeking an offline OS while the sibling is booted
        if (_bootedSiblingOs != RemoteOsKind.Auto)
            return;

        _isBootStateBusy = true;
        RenderDualBootSwitcherUi();
        try
        {
            var res = await _powerController.QueryBootStateAsync(_config.Profile, _windowCts.Token);
            if (res.Success && res.BootState is not null)
            {
                _bootState = res.BootState;
                _bootStateLoadedOnce = true;
                var active = _config.GetActiveHost();
                if (active is not null)
                {
                    RemoteOsKind prevSticky = active.Profile.LastKnownStickyOs;
                    string prevLabel = active.Profile.LastKnownStickyLabel;
                    _config.PropagateStickyBootState(active, res.BootState);
                    if (active.Profile.LastKnownStickyOs != prevSticky ||
                        !string.Equals(active.Profile.LastKnownStickyLabel, prevLabel, StringComparison.Ordinal))
                    {
                        SaveConfigSafe();
                    }
                }

                if (!quiet)
                {
                    if (res.BootState.IsUefi)
                    {
                        string stickyLabel = !string.IsNullOrWhiteSpace(res.BootState.StickyDefaultLabel)
                            ? res.BootState.StickyDefaultLabel
                            : res.BootState.StickyDefaultOs;
                        ShowBanner(BannerKind.Success, "UEFI boot order refreshed",
                            $"Sticky default: {stickyLabel} ({res.BootState.Entries.Count} UEFI entries)");
                    }
                    else
                    {
                        ShowBanner(BannerKind.Warning, "UEFI boot order unavailable",
                            string.IsNullOrWhiteSpace(res.BootState.SetupHint) ? "Legacy BIOS mode detected." : res.BootState.SetupHint);
                    }
                }
            }
            else if (!quiet)
            {
                ShowBanner(BannerKind.Warning, "Could not read UEFI boot order", res.Message);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            _isBootStateBusy = false;
            RenderDualBootSwitcherUi();
            UpdateTraySnapshot();
        }
    }

    private async Task ExecuteDualBootSwitchAsync(
        RemoteOsKind targetOs,
        bool reboot,
        PcProfile? commandProfileOverride = null,
        HostWorkspace? targetWorkspaceOverride = null)
    {
        if (_demoMode || _isPowerBusy) return;

        var ctx = ResolveDualBootUiContext();
        PcProfile cmdProfile = commandProfileOverride ?? _config.Profile;
        if (!cmdProfile.IsControlConfigured)
        {
            ShowBanner(BannerKind.Warning, "Host not configured", "Pair with PC Control Agent or configure SSH in Settings first.");
            return;
        }

        string targetLabel = targetOs == RemoteOsKind.Linux ? ctx.LinuxLabel : ctx.WindowsLabel;
        string targetOsString = targetOs.ToString();
        UefiBootEntry? targetEntry = _bootState is not null
            ? BootOrderParser.ResolveTargetEntry(_bootState, targetOsString, null)
            : null;
        HostWorkspace? targetSibling = targetWorkspaceOverride ??
            (ctx.ActiveHost is not null ? FindBestDualBootSiblingForOs(ctx.ActiveHost, targetOs) : null);

        string mechanismDesc = cmdProfile.UseAgent
            ? "PC Control Agent (UEFI BootOrder — persistent across Sleep/Wake & reboots)"
            : (cmdProfile.IsLinux
                ? "SSH efibootmgr -o (UEFI BootOrder — persistent across Sleep/Wake & reboots)"
                : "SSH bcdedit /set {fwbootmgr} displayorder (UEFI BootOrder — persistent across Sleep/Wake & reboots)");

        if (reboot && _config.Profile.ConfirmShutdown)
        {
            string entryNote = targetEntry is not null ? $"\nUEFI Entry: {targetEntry.Label} ({targetEntry.Id})" : string.Empty;
            var ans = MessageBox.Show(
                this,
                $"Switch {cmdProfile.DisplayName} to {targetLabel} and reboot now?{entryNote}\n\nMethod: {mechanismDesc}\n\nUnsaved work on the currently running OS will be closed.",
                $"Switch & Reboot to {targetLabel}",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question,
                MessageBoxResult.No);
            if (ans != MessageBoxResult.Yes) return;
        }

        // Set Sticky Default Only (no reboot)
        if (!reboot)
        {
            _isBootStateBusy = true;
            RenderDualBootSwitcherUi();
            try
            {
                var res = await _powerController.SwitchBootOsAsync(
                    cmdProfile, targetOs, targetEntry?.Id, sticky: true, reboot: false, _windowCts.Token);
                if (!res.Success)
                {
                    string detail = FormatBootErrorDetail(res.Message, res.BootState?.SetupHint);
                    ShowBanner(BannerKind.Error, $"Could not set sticky default to {targetLabel}", detail);
                    AppendLog(new LogEntry(DateTime.Now, LogLevel.Error, "DualBoot", detail));
                    return;
                }

                ApplyUpdatedStickyState(targetOs, targetEntry?.Label ?? targetLabel, res.BootState);
                ShowBanner(BannerKind.Success, $"Sticky UEFI default set to {targetLabel}",
                    $"Persistent via {(cmdProfile.UseAgent ? "Agent" : "SSH")} — next reboot or Wake-on-LAN will boot {targetLabel}.");
                AppendLog(new LogEntry(DateTime.Now, LogLevel.Success, "DualBoot", res.Message));
            }
            catch (OperationCanceledException) { }
            finally
            {
                _isBootStateBusy = false;
                RenderDualBootSwitcherUi();
                UpdateTraySnapshot();
            }
            return;
        }

        // Switch & Reboot (Sticky) driving the 3-Stage Boot Tracker
        await RunBusyPowerActionAsync($"Switching to {targetLabel}…", showBootTracker: true, async ct =>
        {
            int totalSec = Math.Max(60, _config.Profile.WakeTimeoutSeconds) + 45;
            bool bridgeWasActive = _tunnel.AnyRunningOrBusy;
            bool hadKeepAwake = _manualKeepAwake || _wakeKeepAwake;

            UpdateBootTracker(
                stage: 1,
                elapsedSec: 0,
                totalSec: totalSec,
                headlineOverride: $"Setting sticky UEFI default → {targetLabel}…",
                stage1Label: "UEFI Default Set",
                stage2Label: "Rebooting",
                stage3Label: $"{targetLabel} Ready");

            Task keepAwakeTask = ReleaseKeepAwakeForPowerTransitionAsync(
                "Released Keep-Awake before dual-boot switch.",
                releaseRemote: !cmdProfile.IsLinux || cmdProfile.UseAgent);
            Task tunnelTask = bridgeWasActive
                ? _tunnel.DisconnectAllAsync("Closed Port Bridge before dual-boot switch.")
                : Task.CompletedTask;
            await Task.WhenAll(keepAwakeTask, tunnelTask);

            AppendLog(new LogEntry(DateTime.Now, LogLevel.Info, "DualBoot",
                $"Switching to {targetLabel} via {mechanismDesc}…"));

            BootSwitchResult switchRes = await _powerController.SwitchBootOsAsync(
                cmdProfile, targetOs, targetEntry?.Id, sticky: true, reboot: true, ct);

            // Legacy non-UEFI GRUB fallback if host reported non-UEFI Linux and has a GRUB Windows entry
            if (!switchRes.Success &&
                cmdProfile.IsLinux &&
                targetOs == RemoteOsKind.Windows &&
                switchRes.BootState is { IsUefi: false } &&
                !string.IsNullOrWhiteSpace(_sleepPolicy?.DualBootTargetEntry))
            {
                CommandResult grubRes = await _powerController.RebootToBootEntryAsync(
                    cmdProfile, _sleepPolicy.DualBootTargetEntry, ct);
                switchRes = new BootSwitchResult(grubRes.Success, grubRes.Message, switchRes.BootState);
            }

            if (!switchRes.Success)
            {
                string detail = FormatBootErrorDetail(switchRes.Message, switchRes.BootState?.SetupHint);
                ShowBanner(BannerKind.Error, $"Dual-boot switch to {targetLabel} failed", detail);
                AppendLog(new LogEntry(DateTime.Now, LogLevel.Error, "DualBoot", detail));
                return;
            }

            ApplyUpdatedStickyState(targetOs, targetEntry?.Label ?? targetLabel, switchRes.BootState);
            AppendLog(new LogEntry(DateTime.Now, LogLevel.Success, "DualBoot", switchRes.Message));

            DateTime switchStartUtc = DateTime.UtcNow;
            var sw = Stopwatch.StartNew();
            bool sawOffline = false;

            UpdateBootTracker(
                stage: 2,
                elapsedSec: 1,
                totalSec: totalSec,
                headlineOverride: $"Rebooting into {targetLabel}  •  1s / {totalSec}s",
                stage1Label: "UEFI Default Set",
                stage2Label: "Rebooting",
                stage3Label: $"{targetLabel} Ready");

            while (sw.Elapsed.TotalSeconds < totalSec)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(sawOffline ? 1200 : 800, ct);
                int elapsed = (int)sw.Elapsed.TotalSeconds;

                UpdateBootTracker(
                    stage: 2,
                    elapsedSec: elapsed,
                    totalSec: totalSec,
                    headlineOverride: sawOffline
                        ? $"Booting {targetLabel}  •  {elapsed}s / {totalSec}s"
                        : $"Rebooting into {targetLabel}  •  {elapsed}s / {totalSec}s",
                    stage1Label: "UEFI Default Set",
                    stage2Label: sawOffline ? $"Booting {targetLabel}" : "Rebooting",
                    stage3Label: $"{targetLabel} Ready");

                // 1. Track offline transition (unless direct OS flip already occurred)
                if (!sawOffline)
                {
                    ProbeResult offProbe = await _powerController.CheckStatusAsync(cmdProfile, ct, fastOfflineProbe: true);
                    if (offProbe.State == PcState.Offline)
                    {
                        sawOffline = true;
                        _pcState = PcState.Booting;
                        ApplyPowerStateVisuals();
                        continue;
                    }

                    // Handle fast direct OS flip without missing arrival
                    if (elapsed >= 4 && offProbe.State == PcState.Online && offProbe.BannerOs == targetOs)
                    {
                        sawOffline = true;
                    }
                    else if (elapsed < 6)
                    {
                        continue;
                    }
                }

                // 2. Check fresh LAN discovery beacon matching target OS
                if (elapsed >= 4)
                {
                    var freshBeacon = _discovery.GetDiscoveredAgents(includeStale: false)
                        .FirstOrDefault(a =>
                            a.LastSeenUtc > switchStartUtc.AddSeconds(3) &&
                            a.OsKind == targetOs &&
                            IsBeaconMatchingTarget(a, targetSibling, cmdProfile));
                    if (freshBeacon is not null && targetSibling is not null)
                    {
                        if (AgentDiscoveryService.TryReconcilePairedHost(_config, freshBeacon, out _, out _))
                            SaveConfigSafe();
                    }
                }

                // 3. Probe target sibling profile (preferred) or original profile
                PcProfile probeProfile = targetSibling?.Profile ?? cmdProfile;
                ProbeResult arrived = await _powerController.CheckStatusAsync(probeProfile, ct);
                if (arrived.State != PcState.Online)
                    continue;

                bool isTargetOsOnline =
                    arrived.BannerOs == targetOs ||
                    (targetSibling is not null &&
                     arrived.ViaAgent &&
                     !string.IsNullOrWhiteSpace(targetSibling.Profile.Agent?.OsId) &&
                     targetSibling.Profile.Agent.OsId.Equals(arrived.AgentOsId, StringComparison.OrdinalIgnoreCase)) ||
                    (arrived.BannerOs == RemoteOsKind.Auto && sawOffline && elapsed >= 10);

                if (!isTargetOsOnline)
                    continue;

                // Stage 3: Target OS Ready!
                UpdateBootTracker(
                    stage: 3,
                    elapsedSec: elapsed,
                    totalSec: totalSec,
                    headlineOverride: $"{targetLabel} Ready  •  {elapsed}s",
                    stage1Label: "UEFI Default Set",
                    stage2Label: "Rebooted",
                    stage3Label: $"{targetLabel} Ready");
                await Task.Delay(380, ct);

                if (targetSibling is not null && !targetSibling.Id.Equals(_config.ActiveHostId, StringComparison.OrdinalIgnoreCase))
                {
                    _config.SwitchToHost(targetSibling.Id);
                    SaveConfigSafe();
                    _peekingOfflineHostId = null;
                    ClearDualBootRibbonState();
                    ApplySwitchedHostUi();
                }
                else
                {
                    _peekingOfflineHostId = null;
                    ClearDualBootRibbonState();
                }

                _pcState = PcState.Online;
                _lastLatencyMs = arrived.LatencyMs;
                if (arrived.BootState is not null)
                    ApplyUpdatedStickyState(targetOs, targetLabel, arrived.BootState);

                ApplyPowerStateVisuals();
                RenderDualBootSwitcherUi();
                RefreshHostSwitcherButton();

                ShowBanner(BannerKind.Success, $"{_config.Profile.DisplayName} is Online!",
                    $"Switched to {targetLabel} in {elapsed}s · Sticky UEFI default active.");
                AppendLog(new LogEntry(DateTime.Now, LogLevel.Success, "DualBoot",
                    $"Switched to {_config.Profile.DisplayName} ({targetLabel}) in {elapsed}s."));

                if (_config.KeepAwake.AutoKeepAwakeOnWake || hadKeepAwake)
                {
                    _wakeKeepAwake = true;
                    _bridgeKeepAwakeMuted = false;
                    _ = _keepAwake.StartAsync(_config.Profile, "after dual-boot switch");
                }

                if (!_bootStateLoadedOnce)
                    _ = RefreshBootStateAsync(quiet: true);
                _ = RefreshSleepPolicyAsync(quiet: true);
                _ = RefreshAllServicesAsync(quiet: true);
                UpdateDisplayPollingState();

                if (bridgeWasActive || _config.Bridge.AutoConnectOnOnline)
                    _ = AutoConnectBridgeIfDesiredAsync(forceBecauseWasActive: bridgeWasActive);

                return;
            }

            ShowBanner(BannerKind.Info, $"Still booting {targetLabel}",
                "UEFI sticky default was updated and reboot triggered — PC Control will auto-switch once online.");
        });
    }

    private void ApplyUpdatedStickyState(RemoteOsKind fallbackStickyOs, string fallbackLabel, BootStateInfo? bootState)
    {
        var active = _config.GetActiveHost();
        if (bootState is not null)
        {
            _bootState = bootState;
            _bootStateLoadedOnce = true;
            if (active is not null)
                _config.PropagateStickyBootState(active, bootState);
        }
        else if (active is not null && fallbackStickyOs != RemoteOsKind.Auto)
        {
            active.Profile.LastKnownStickyOs = fallbackStickyOs;
            if (!string.IsNullOrWhiteSpace(fallbackLabel))
                active.Profile.LastKnownStickyLabel = fallbackLabel;
            foreach (var sib in _config.FindAllSiblingsOnSameMachine(active))
            {
                sib.Profile.LastKnownStickyOs = fallbackStickyOs;
                if (!string.IsNullOrWhiteSpace(fallbackLabel))
                    sib.Profile.LastKnownStickyLabel = fallbackLabel;
            }
        }
        SaveConfigSafe();
    }

    private static bool IsBeaconMatchingTarget(DiscoveredAgent beacon, HostWorkspace? targetSibling, PcProfile fallbackProfile)
    {
        var beaconId = new HostIdentity(
            Id: null,
            MachineId: beacon.MachineId,
            MacAddress: beacon.MacAddress,
            HostIp: beacon.IpAddress,
            OsKind: beacon.OsKind.ToString(),
            OsId: beacon.OsId);

        if (targetSibling is not null)
        {
            if (!string.IsNullOrWhiteSpace(targetSibling.Profile.Agent?.OsId) &&
                targetSibling.Profile.Agent.OsId.Equals(beacon.OsId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return DualBootMatcher.IsSamePhysicalMachine(beaconId, targetSibling.Profile.ToHostIdentity(targetSibling.Id));
        }

        return DualBootMatcher.IsSamePhysicalMachine(beaconId, fallbackProfile.ToHostIdentity());
    }

    private static string FormatBootErrorDetail(string? message, string? setupHint)
    {
        string msg = (message ?? string.Empty).Trim();
        string hint = (setupHint ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(msg)) return hint;
        if (string.IsNullOrEmpty(hint)) return msg;
        if (msg.Contains(hint, StringComparison.OrdinalIgnoreCase)) return msg;
        if (hint.Contains(msg, StringComparison.OrdinalIgnoreCase)) return hint;
        return $"{msg} {hint}";
    }

    private static string FormatOsLabel(RemoteOsKind os) => os switch
    {
        RemoteOsKind.Windows => "Windows",
        RemoteOsKind.Linux => "Linux",
        _ => "Other OS"
    };

    // =========================================================================
    // MULTI-HOST SWITCHER (GROUPED DUAL-BOOT MACHINES + PAIRING + SSH DISCOVERY)
    // =========================================================================

    private void RefreshHostSwitcherButton()
    {
        var p = _config.Profile;
        RemoteOsKind os = p.EffectiveOsKind;
        bool usingAgent = p.UseAgent;

        HostSwitcherLabel.Text = string.IsNullOrWhiteSpace(p.DisplayName) ? "Remote Host" : p.DisplayName;
        HostSwitcherAliasTag.Text = usingAgent
            ? "Agent"
            : (!string.IsNullOrWhiteSpace(p.SshHost) && !p.SshHost.Equals(p.DisplayName, StringComparison.OrdinalIgnoreCase)
                ? p.SshHost
                : string.Empty);

        HostSwitcherOsGlyph.Text = os == RemoteOsKind.Linux ? "\uE756" : "\uE7F4";
        HostSwitcherDot.Fill = _pcState switch
        {
            PcState.Online => GetBrush("OnlineAccentBrush"),
            PcState.Booting or PcState.Checking => GetBrush("BootingAccentBrush"),
            PcState.Offline => GetBrush("OfflineAccentBrush"),
            _ => GetBrush("TextMutedBrush")
        };

        string osBadge = os switch
        {
            RemoteOsKind.Linux => "Linux",
            RemoteOsKind.Windows => "Windows",
            _ => "LAN"
        };
        string transportShort = usingAgent ? "Agent" : "SSH";
        TitleBarOsBadgeText.Text = $"{osBadge} · {transportShort}";
        TitleBarOsBadgeBorder.Background = GetBrush(usingAgent ? "OnlineBgBrush" : "ChipFillBrush");
        TitleBarOsBadgeText.Foreground = GetBrush(usingAgent ? "OnlineAccentBrush" : "ChipTextBrush");

        // Power Controls transport badge
        PowerControlsTransportText.Text = usingAgent ? "Agent TLS 1.3" : "Encrypted SSH";
        PowerControlsTransportBadge.Background = GetBrush(usingAgent ? "OnlineBgBrush" : "ChipFillBrush");
        PowerControlsTransportBadge.BorderBrush = GetBrush(usingAgent ? "OnlineBorderBrush" : "NavPillActiveBorderBrush");
        PowerControlsTransportText.Foreground = GetBrush(usingAgent ? "OnlineAccentBrush" : "ChipTextBrush");

        // Adapt footer quick-launch button: SSH Terminal on Linux (when default mstsc.exe), RDP on Windows
        if (ShouldLaunchSshTerminalForActiveHost())
        {
            RemoteDesktopIcon.Text = "\uE756";
            RemoteDesktopBtn.ToolTip = "Open SSH Terminal";
        }
        else
        {
            RemoteDesktopIcon.Text = "\uE8AF";
            RemoteDesktopBtn.ToolTip = "Launch Remote Desktop connection";
        }

        UpdateOsPlatformButtons();
        UpdateConnectionModeButtons();
        UpdateAgentSettingsStatusUi();
        DeleteHostBtn.IsEnabled = _config.Hosts.Count > 1;
    }

    private bool ShouldLaunchSshTerminalForActiveHost()
    {
        if (!_config.Profile.IsLinux) return false;
        string cmd = (_config.Profile.RemoteDesktopCommand ?? string.Empty).Trim();
        return string.IsNullOrWhiteSpace(cmd) ||
               cmd.Equals("mstsc.exe", StringComparison.OrdinalIgnoreCase) ||
               cmd.Equals("mstsc", StringComparison.OrdinalIgnoreCase);
    }

    private void UpdateOsPlatformButtons()
    {
        RemoteOsKind current = _config.Profile.OsKind;
        (Button Btn, RemoteOsKind Kind)[] btns =
        [
            (OsAutoBtn, RemoteOsKind.Auto),
            (OsWindowsBtn, RemoteOsKind.Windows),
            (OsLinuxBtn, RemoteOsKind.Linux)
        ];
        foreach (var (btn, kind) in btns)
        {
            bool selected = current == kind;
            btn.BorderBrush = selected ? GetBrush("InputFocusBorderBrush") : GetBrush("SecondaryBtnBorderBrush");
            btn.Background = selected ? GetBrush("NavPillActiveBgBrush") : GetBrush("SecondaryBtnFillBrush");
            btn.Foreground = selected ? GetBrush("ChipTextBrush") : GetBrush("TextSecondaryBrush");
        }
    }

    private void UpdateConnectionModeButtons()
    {
        HostConnectionMode current = _config.Profile.ConnectionMode;
        (Button Btn, HostConnectionMode Mode)[] btns =
        [
            (ConnModeAutoBtn, HostConnectionMode.Auto),
            (ConnModeAgentBtn, HostConnectionMode.Agent),
            (ConnModeSshBtn, HostConnectionMode.Ssh)
        ];
        foreach (var (btn, mode) in btns)
        {
            bool selected = current == mode;
            btn.BorderBrush = selected ? GetBrush("InputFocusBorderBrush") : GetBrush("SecondaryBtnBorderBrush");
            btn.Background = selected ? GetBrush("NavPillActiveBgBrush") : GetBrush("SecondaryBtnFillBrush");
            btn.Foreground = selected ? GetBrush("ChipTextBrush") : GetBrush("TextSecondaryBrush");
        }
    }

    private void UpdateAgentSettingsStatusUi()
    {
        var p = _config.Profile;
        bool paired = p.IsAgentPaired;
        bool activeAgent = p.UseAgent;

        if (paired)
        {
            AgentSettingsStatusDot.Fill = GetBrush(activeAgent ? "OnlineAccentBrush" : "BootingAccentBrush");
            AgentSettingsStatusTitle.Text = activeAgent
                ? "Agent Paired · TLS 1.3 Active"
                : "Agent Paired (SSH Mode Selected)";
            string thumb = p.Agent.NormalizedThumbprint;
            string shortThumb = thumb.Length > 12 ? $"{thumb[..6]}…{thumb[^6..]}" : thumb;
            AgentSettingsStatusMeta.Text = $"{p.HostIp}:{p.EffectiveAgentPort}  ·  SHA-256 {shortThumb}";
            AgentPairingStatusCard.BorderBrush = GetBrush(activeAgent ? "OnlineBorderBrush" : "BootingBorderBrush");
            PairAgentSettingsBtnText.Text = "Re-Pair Agent";
        }
        else
        {
            AgentSettingsStatusDot.Fill = GetBrush("OfflineAccentBrush");
            AgentSettingsStatusTitle.Text = "Not Paired · SSH Mode";
            AgentSettingsStatusMeta.Text = "Pair via 6-digit code for zero-config Agent control & TLS 1.3 bridge";
            AgentPairingStatusCard.BorderBrush = GetBrush("DividerBrush");
            PairAgentSettingsBtnText.Text = "Pair Agent";
        }

        TestAgentBtn.IsEnabled = paired && !_demoMode;
        AutoSetupSshSettingsBtn.IsEnabled = paired && !_demoMode;
    }

    private void OnOsPlatformSelectClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !Enum.TryParse<RemoteOsKind>(tag, out var kind))
            return;

        _config.Profile.OsKind = kind;
        PowerController.ClearOsCache(_config.Profile.EffectiveSshTarget);
        SaveConfigSafe();
        RefreshHostSwitcherButton();
        RenderDualBootSwitcherUi();
        RenderDisplayUi();
        RenderSleepGuardUi();
        UpdateServicesSubTabStyles();
    }

    private async void OnConnectionModeSelectClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !Enum.TryParse<HostConnectionMode>(tag, out var mode))
            return;

        if (mode == HostConnectionMode.Agent && !_config.Profile.IsAgentPaired)
        {
            ShowBanner(BannerKind.Warning, "Pair Agent first", "Click 'Pair Agent' below to pair this PC with a 6-digit code before forcing Agent-only mode.");
            return;
        }

        _config.Profile.ConnectionMode = mode;
        SaveConfigSafe();
        RefreshHostSwitcherButton();
        RefreshBridgeUi();
        UpdateTraySnapshot();

        if (!_demoMode)
            await RefreshPowerStatusAsync(quiet: true, alsoRefreshServices: false);
    }

    private async void OnPairAgentClick(object sender, RoutedEventArgs e)
        => await OpenPairAgentDialogAsync(prefillProfile: _config.Profile);

    private async void OnPairAgentFromPopupClick(object sender, RoutedEventArgs e)
    {
        HostSwitcherPopup.IsOpen = false;
        await OpenPairAgentDialogAsync(prefillProfile: null);
    }

    private async Task OpenPairAgentDialogAsync(PcProfile? prefillProfile)
    {
        if (_demoMode)
        {
            ShowBanner(BannerKind.Info, "Demo Mode", "LAN Agent pairing is disabled during interactive Demo Mode.");
            return;
        }

        string prevActiveId = _config.ActiveHostId;
        var dlg = new PairAgentDialog(_config, _discovery, SaveConfigSafe, prefillProfile) { Owner = this };
        bool? ok = dlg.ShowDialog();

        if (ok == true || dlg.PairedWorkspace is not null)
        {
            var paired = dlg.PairedWorkspace ?? _config.GetActiveHost();
            if (paired is not null && !paired.Id.Equals(prevActiveId, StringComparison.OrdinalIgnoreCase))
            {
                await PrepareForHostSwitchAsync();
                _config.SwitchToHost(paired.Id);
            }

            _peekingOfflineHostId = null;
            ClearDualBootRibbonState();
            SaveConfigSafe();
            ApplySwitchedHostUi();
            SwitchTab(0);

            string sshNote = dlg.SshConfigured ? " · SSH terminal ready" : string.Empty;
            ShowBanner(BannerKind.Success, $"Connected to {_config.Profile.DisplayName} via Agent TLS 1.3!",
                $"{_config.Profile.HostIp}:{_config.Profile.EffectiveAgentPort}{sshNote}");
            await RefreshPowerStatusAsync(quiet: false, alsoRefreshServices: true);
        }
    }

    private void OnHostSwitcherClick(object sender, RoutedEventArgs e)
    {
        if (HostSwitcherPopup.IsOpen)
        {
            HostSwitcherPopup.IsOpen = false;
            return;
        }

        PopulateHostSwitcherPopup();
        HostSwitcherPopup.IsOpen = true;
    }

    private void PopulateHostSwitcherPopup()
    {
        _config.SyncActiveHostToCollection();
        HostSwitcherSavedPanel.Children.Clear();
        HostSwitcherDetectedPanel.Children.Clear();

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var ws in _config.Hosts)
        {
            if (!visited.Add(ws.Id))
                continue;

            var siblings = _config.FindAllSiblingsOnSameMachine(ws)
                .Where(s => !visited.Contains(s.Id))
                .ToList();

            if (siblings.Count > 0)
            {
                var groupHosts = new List<HostWorkspace> { ws };
                foreach (var sib in siblings)
                {
                    visited.Add(sib.Id);
                    groupHosts.Add(sib);
                }

                // Order Windows first, then Linux, for consistent left-to-right/top-to-bottom muscle memory
                groupHosts = groupHosts
                    .OrderBy(h => h.Profile.EffectiveOsKind switch
                    {
                        RemoteOsKind.Windows => 0,
                        RemoteOsKind.Linux => 1,
                        _ => 2
                    })
                    .ThenBy(h => h.Profile.DisplayName, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                HostSwitcherSavedPanel.Children.Add(BuildDualBootGroupCard(groupHosts));
            }
            else
            {
                HostSwitcherSavedPanel.Children.Add(BuildHostSwitcherRow(ws, inDualBootGroup: false));
            }
        }

        // Detected hosts from ~/.ssh/config not yet in Saved Hosts
        var savedAliases = new HashSet<string>(
            _config.Hosts.Select(h => h.Profile.SshHost).Where(s => !string.IsNullOrWhiteSpace(s)),
            StringComparer.OrdinalIgnoreCase);

        var allPrimary = SshConfigService.DiscoverPrimaryHosts(includeActionShortcuts: true)
            .Where(h => !savedAliases.Contains(h.Alias))
            .ToList();
        var mainDetected = allPrimary.Where(h => !h.IsActionShortcut).ToList();
        var shortcutDetected = allPrimary.Where(h => h.IsActionShortcut).ToList();

        var toShow = _showSshActionShortcuts ? allPrimary : mainDetected;

        if (toShow.Count == 0 && shortcutDetected.Count == 0)
        {
            HostSwitcherDetectedSection.Visibility = Visibility.Collapsed;
        }
        else
        {
            HostSwitcherDetectedSection.Visibility = Visibility.Visible;
            foreach (var entry in toShow.Take(10))
            {
                var btn = new Button
                {
                    Style = (Style)Application.Current.Resources["TrayMenuItemStyle"],
                    Padding = new Thickness(8, 5, 8, 5),
                    HorizontalContentAlignment = HorizontalAlignment.Stretch
                };

                var g = new Grid();
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                info.Children.Add(new TextBlock
                {
                    Text = entry.Alias,
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = GetBrush("TextPrimaryBrush")
                });
                string meta = string.Join(" · ", new[] { entry.User, entry.HostName }.Where(s => !string.IsNullOrWhiteSpace(s)));
                if (!string.IsNullOrWhiteSpace(meta))
                {
                    info.Children.Add(new TextBlock
                    {
                        Text = meta,
                        FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                        FontSize = 9.5,
                        Foreground = GetBrush("TextMutedBrush"),
                        TextTrimming = TextTrimming.CharacterEllipsis
                    });
                }
                Grid.SetColumn(info, 0);
                g.Children.Add(info);

                var addTag = new TextBlock
                {
                    Text = entry.IsActionShortcut ? "Shortcut" : "+ Switch",
                    FontSize = 10,
                    Foreground = GetBrush(entry.IsActionShortcut ? "TextMutedBrush" : "ChipTextBrush"),
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(addTag, 1);
                g.Children.Add(addTag);

                btn.Content = g;
                var captured = entry;
                btn.Click += async (_, _) =>
                {
                    HostSwitcherPopup.IsOpen = false;
                    await SwitchToSshConfigEntryAsync(captured);
                };
                HostSwitcherDetectedPanel.Children.Add(btn);
            }

            if (shortcutDetected.Count > 0)
            {
                HostSwitcherToggleShortcutsBtn.Visibility = Visibility.Visible;
                HostSwitcherToggleShortcutsText.Text = _showSshActionShortcuts
                    ? "Hide shortcut aliases"
                    : $"Show {shortcutDetected.Count} shortcut alias(es)";
            }
            else
            {
                HostSwitcherToggleShortcutsBtn.Visibility = Visibility.Collapsed;
            }
        }
    }

    private Border BuildDualBootGroupCard(List<HostWorkspace> groupHosts)
    {
        string? ip = groupHosts.Select(h => h.Profile.HostIp).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
        string? mac = groupHosts.Select(h => h.Profile.MacAddress).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
        string headerMeta = string.Join(" · ", new[]
        {
            ip,
            !string.IsNullOrWhiteSpace(mac) ? WakeOnLanMath.FormatMacAddress(mac) : null
        }.Where(s => !string.IsNullOrWhiteSpace(s)));

        var container = new Border
        {
            Background = GetBrush("SubtleSurfaceBrush"),
            BorderBrush = GetBrush("DividerBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(4, 5, 4, 4),
            Margin = new Thickness(0, 0, 0, 5)
        };

        var stack = new StackPanel();
        var headerRow = new Grid { Margin = new Thickness(6, 0, 6, 4) };
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        headerRow.Children.Add(new TextBlock
        {
            Text = "DUAL-BOOT PC",
            FontSize = 9,
            FontWeight = FontWeights.Bold,
            Foreground = GetBrush("ChipTextBrush"),
            VerticalAlignment = VerticalAlignment.Center
        });

        if (!string.IsNullOrWhiteSpace(headerMeta))
        {
            var metaTb = new TextBlock
            {
                Text = headerMeta,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 9,
                Foreground = GetBrush("TextMutedBrush"),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(8, 0, 0, 0)
            };
            Grid.SetColumn(metaTb, 1);
            headerRow.Children.Add(metaTb);
        }

        stack.Children.Add(headerRow);

        foreach (var ws in groupHosts)
        {
            stack.Children.Add(BuildHostSwitcherRow(ws, inDualBootGroup: true));
        }

        container.Child = stack;
        return container;
    }

    private Button BuildHostSwitcherRow(HostWorkspace ws, bool inDualBootGroup)
    {
        bool isActive = ws.Id.Equals(_config.ActiveHostId, StringComparison.OrdinalIgnoreCase);
        var os = ws.Profile.EffectiveOsKind;
        bool usingAgent = ws.Profile.UseAgent;
        string osTag = os == RemoteOsKind.Linux ? "Linux" : (os == RemoteOsKind.Windows ? "Win" : "Auto");

        bool isKnownOnline = IsHostWorkspaceKnownOnline(ws, isActive);
        bool isStickyDefault = IsHostWorkspaceStickyDefault(ws);

        string sub = inDualBootGroup
            ? string.Join(" · ", new[] { ws.Profile.SshHost, usingAgent ? $":{ws.Profile.EffectiveAgentPort}" : null }.Where(s => !string.IsNullOrWhiteSpace(s)))
            : string.Join(" · ", new[] { ws.Profile.SshHost, ws.Profile.HostIp }.Where(s => !string.IsNullOrWhiteSpace(s)));

        var btn = new Button
        {
            Style = (Style)Application.Current.Resources["TrayMenuItemStyle"],
            Padding = new Thickness(7, 6, 7, 6),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = isActive ? GetBrush("NavPillActiveBgBrush") : Brushes.Transparent
        };

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftIcon = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        leftIcon.Children.Add(new Ellipse
        {
            Width = 6.5,
            Height = 6.5,
            Fill = isKnownOnline ? GetBrush("OnlineAccentBrush") : GetBrush("DividerBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        });
        leftIcon.Children.Add(new TextBlock
        {
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            Text = os == RemoteOsKind.Linux ? "\uE756" : "\uE7F4",
            FontSize = 13,
            Foreground = isKnownOnline ? GetBrush("OnlineAccentBrush") : (isActive ? GetBrush("ChipTextBrush") : GetBrush("TextSecondaryBrush")),
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(leftIcon, 0);
        row.Children.Add(leftIcon);

        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        var titleLine = new WrapPanel { Orientation = Orientation.Horizontal };
        titleLine.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(ws.Profile.DisplayName) ? "Remote Host" : ws.Profile.DisplayName,
            FontSize = 11.8,
            FontWeight = FontWeights.SemiBold,
            Foreground = GetBrush("TextPrimaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });

        if (isStickyDefault)
        {
            titleLine.Children.Add(new TextBlock
            {
                Text = " ★",
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Foreground = GetBrush("BootingAccentBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "UEFI Sticky Default OS"
            });
        }

        titleLine.Children.Add(CreateCompactTagPill(
            os == RemoteOsKind.Linux ? GetBrush("SleepBgBrush") : GetBrush("ChipFillBrush"),
            os == RemoteOsKind.Linux ? GetBrush("SleepAccentBrush") : GetBrush("ChipTextBrush"),
            osTag));
        titleLine.Children.Add(CreateCompactTagPill(
            usingAgent ? GetBrush("OnlineBgBrush") : GetBrush("OfflineBgBrush"),
            usingAgent ? GetBrush("OnlineAccentBrush") : GetBrush("OfflineAccentBrush"),
            usingAgent ? "Agent" : "SSH"));
        stack.Children.Add(titleLine);

        if (!string.IsNullOrWhiteSpace(sub))
        {
            stack.Children.Add(new TextBlock
            {
                Text = sub,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 9.5,
                Foreground = GetBrush("TextMutedBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
        }
        Grid.SetColumn(stack, 1);
        row.Children.Add(stack);

        if (isActive)
        {
            var check = new TextBlock
            {
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                Text = "\uE73E",
                FontSize = 11.5,
                Foreground = GetBrush("OnlineAccentBrush"),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(check, 2);
            row.Children.Add(check);
        }

        btn.Content = row;
        string capturedId = ws.Id;
        btn.Click += async (_, _) =>
        {
            HostSwitcherPopup.IsOpen = false;
            if (!capturedId.Equals(_config.ActiveHostId, StringComparison.OrdinalIgnoreCase))
            {
                var currentActive = _config.GetActiveHost();
                bool isSiblingOfOnlineActive = !_demoMode &&
                    _pcState == PcState.Online &&
                    _bootedSiblingOs == RemoteOsKind.Auto &&
                    currentActive is not null &&
                    _config.FindAllSiblingsOnSameMachine(currentActive)
                        .Any(s => s.Id.Equals(capturedId, StringComparison.OrdinalIgnoreCase));

                await SwitchActiveHostAsync(capturedId, userInitiatedPeek: isSiblingOfOnlineActive);
            }
        };
        return btn;
    }

    private bool IsHostWorkspaceKnownOnline(HostWorkspace ws, bool isActive)
    {
        if (_demoMode)
            return isActive;

        if (isActive)
            return _pcState == PcState.Online && _bootedSiblingOs == RemoteOsKind.Auto;

        if (!string.IsNullOrWhiteSpace(_bootedSiblingHostId) &&
            _bootedSiblingHostId.Equals(ws.Id, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (ws.Profile.Agent is { Enabled: true } a)
        {
            if (!string.IsNullOrWhiteSpace(a.OsId) && _discovery.FindByOsId(a.OsId) is not null)
                return true;
            if (!string.IsNullOrWhiteSpace(a.NormalizedThumbprint) && _discovery.FindByThumbprint(a.NormalizedThumbprint) is not null)
                return true;
        }

        return false;
    }

    private bool IsHostWorkspaceStickyDefault(HostWorkspace ws)
    {
        var os = ws.Profile.EffectiveOsKind;
        if (os == RemoteOsKind.Auto) return false;

        RemoteOsKind sticky = ws.Profile.LastKnownStickyOs;
        if (sticky == RemoteOsKind.Auto && ws.Id.Equals(_config.ActiveHostId, StringComparison.OrdinalIgnoreCase) && _bootState is not null)
            sticky = PcProfile.ParseOsKind(_bootState.StickyDefaultOs);

        return sticky == os;
    }

    private static Border CreateCompactTagPill(Brush bg, Brush fg, string text) => new()
    {
        Background = bg,
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(5.5, 1, 5.5, 1),
        Margin = new Thickness(5, 0, 0, 0),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock
        {
            Text = text,
            FontSize = 9.2,
            FontWeight = FontWeights.SemiBold,
            Foreground = fg,
            VerticalAlignment = VerticalAlignment.Center
        }
    };

    private void OnToggleSshShortcutsClick(object sender, RoutedEventArgs e)
    {
        _showSshActionShortcuts = !_showSshActionShortcuts;
        PopulateHostSwitcherPopup();
    }

    private void OnRescanSshHostsClick(object sender, RoutedEventArgs e)
    {
        _discoveredHosts = SshConfigService.DiscoverHosts();
        PopulateHostSwitcherPopup();
    }

    private async void OnAddNewHostFromPopupClick(object sender, RoutedEventArgs e)
    {
        HostSwitcherPopup.IsOpen = false;
        await CreateAndOpenNewHostAsync();
    }

    private async void OnAddNewHostClick(object sender, RoutedEventArgs e)
        => await CreateAndOpenNewHostAsync();

    private async Task CreateAndOpenNewHostAsync()
    {
        if (_demoMode) return;
        await PrepareForHostSwitchAsync();
        _peekingOfflineHostId = null;
        ClearDualBootRibbonState();
        _config.CreateBlankHost("New Host");
        SaveConfigSafe();
        ApplySwitchedHostUi();
        SwitchTab(4);
        SetDisplayNameBox.Focus();
        SetDisplayNameBox.SelectAll();
    }

    private async void OnDeleteActiveHostClick(object sender, RoutedEventArgs e)
    {
        if (_demoMode || _config.Hosts.Count <= 1) return;
        string name = _config.Profile.DisplayName;
        var ans = MessageBox.Show(
            this,
            $"Remove host workspace '{name}' from PC Control Desktop?\n\nYour ~/.ssh/config entry will not be modified.",
            "Remove Host",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (ans != MessageBoxResult.Yes) return;

        await PrepareForHostSwitchAsync();
        _peekingOfflineHostId = null;
        ClearDualBootRibbonState();
        _config.RemoveHost(_config.ActiveHostId);
        SaveConfigSafe();
        ApplySwitchedHostUi();
        ShowBanner(BannerKind.Info, $"Removed '{name}'.", $"Active host is now '{_config.Profile.DisplayName}'.");
        _ = RefreshPowerStatusAsync(quiet: false, alsoRefreshServices: true);
    }

    private async Task SwitchActiveHostAsync(string hostId, bool userInitiatedPeek = false)
    {
        if (_demoMode)
        {
            _config.SwitchToHost(hostId);
            ApplySwitchedHostUi();
            ApplyDemoSwitchedHostState();
            return;
        }

        var prevActive = _config.GetActiveHost();
        bool wasOnline = _pcState == PcState.Online && _bootedSiblingOs == RemoteOsKind.Auto;

        await PrepareForHostSwitchAsync();
        if (!_config.SwitchToHost(hostId)) return;

        if (userInitiatedPeek && prevActive is not null && wasOnline)
        {
            _peekingOfflineHostId = hostId;
            SetDualBootRibbonState(
                prevActive.Id,
                prevActive.Profile.DisplayName,
                prevActive.Profile.EffectiveOsKind,
                prevActive.Profile.HostIp,
                sshFallbackEntry: null);
        }
        else
        {
            _peekingOfflineHostId = null;
            ClearDualBootRibbonState();
        }

        SaveConfigSafe();
        ApplySwitchedHostUi();
        ShowBanner(BannerKind.Info, userInitiatedPeek
            ? $"Peeking offline workspace: {_config.Profile.DisplayName}"
            : $"Switched to {_config.Profile.DisplayName}");
        _ = RefreshPowerStatusAsync(quiet: false, alsoRefreshServices: true);
    }

    private async Task SwitchToSshConfigEntryAsync(SshConfigService.SshHostEntry entry, RemoteOsKind osHint = RemoteOsKind.Auto)
    {
        if (_demoMode) return;
        await PrepareForHostSwitchAsync();
        _peekingOfflineHostId = null;
        ClearDualBootRibbonState();
        var ws = _config.AddOrSwitchSshHost(entry, osHint);
        SaveConfigSafe();
        ApplySwitchedHostUi();
        ShowBanner(BannerKind.Success, $"Switched to {ws.Profile.DisplayName}",
            string.IsNullOrWhiteSpace(ws.Profile.HostIp) ? entry.Alias : $"{entry.Alias} · {ws.Profile.HostIp}");
        _ = RefreshPowerStatusAsync(quiet: false, alsoRefreshServices: true);
    }

    private async Task PrepareForHostSwitchAsync()
    {
        _config.SyncActiveHostToCollection();
        StopDisplayStream();
        _displayPollTimer.Stop();

        _manualKeepAwake = false;
        _wakeKeepAwake = false;
        _bridgeKeepAwakeMuted = false;
        if (_keepAwake.IsRequested)
            await _keepAwake.StopAsync("Host switched.", releaseRemote: false);

        if (_tunnel.AnyRunningOrBusy)
            await _tunnel.DisconnectAllAsync("Closed Port Bridge tunnels while switching host.");
    }

    private void ApplySwitchedHostUi()
    {
        _winStatuses.Clear();
        _scriptStatuses.Clear();
        _scriptSessionOptionBaselines.Clear();
        _allRemoteServices.Clear();
        _detectedRunningApps.Clear();
        _scannedRemotePorts.Clear();
        _expandedForwardGroups.Clear();
        _displaySnapshot = null;
        _sleepPolicy = null;
        _remoteSshdInfo = null;
        _bootState = null;
        _servicesLoadedOnce = false;
        _displayLoadedOnce = false;
        _sleepPolicyLoadedOnce = false;
        _bootStateLoadedOnce = false;
        _remoteBrowserLoaded = false;
        _pcState = _config.Profile.IsNetworkConfigured ? PcState.Checking : PcState.NotConfigured;
        _lastLatencyMs = null;

        _suppressInputEvents = true;
        PopulateSettingsInputs();
        PopulateBridgeInputs();
        PopulateDisplayOptions();
        _suppressInputEvents = false;

        ApplyProfileToUi();
        ApplyPowerStateVisuals();
        RenderDualBootSwitcherUi();
        RenderWindowsServiceCards();
        RenderRemoteBrowserResults();
        RenderScriptServiceCards();
        RenderRemoteKeysPanel();
        RefreshBridgeUi();
        RenderDisplayUi();
        RenderSleepGuardUi();
        RefreshHostSwitcherButton();
        UpdateDisplayPollingState();
    }

    private void ApplyDemoSwitchedHostState()
    {
        _pcState = PcState.Online;
        _lastLatencyMs = 2;
        bool isLinux = _config.Profile.IsLinux;

        _bootState = BuildDemoBootState(currentOs: isLinux ? ProtocolConstants.OsLinux : ProtocolConstants.OsWindows);
        _bootStateLoadedOnce = true;

        ApplyProfileToUi();
        ApplyPowerStateVisuals();
        RenderDualBootSwitcherUi();
        RefreshBridgeUi();
        RenderDisplayUi();
        RenderSleepGuardUi();
        RefreshHostSwitcherButton();
    }
}
