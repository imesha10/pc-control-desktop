using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PcControlDesktop.Dialogs;
using PcControlDesktop.Models;
using PcControlDesktop.Services;

namespace PcControlDesktop;

public partial class MainWindow
{
    // =========================================================================
    // BRIDGE TAB (SSH LOOPBACK PORT FORWARDING)
    // =========================================================================

    private void PopulateBridgeInputs()
    {
        string host = !string.IsNullOrWhiteSpace(_config.Bridge.SshHost)
            ? _config.Bridge.SshHost
            : _config.Profile.EffectiveSshTarget;

        BridgeHostBox.Text = host;
        LocalPortBox.Text = _config.Bridge.LocalPort.ToString();
        RemotePortBox.Text = _config.Bridge.RemotePort.ToString();
        AutoReconnectCheck.IsChecked = _config.Bridge.AutoReconnect;
        AutoConnectCheck.IsChecked = _config.Bridge.AutoConnectOnLaunch;
        UpdateSyncPortsVisual();
        UpdateBridgeEndpointLabels();
    }

    private async void OnBridgePrimaryActionClick(object sender, RoutedEventArgs e)
        => await ToggleBridgeConnectAsync();

    private async void OnBridgeRefreshProbeClick(object sender, RoutedEventArgs e)
        => await _tunnel.ProbeEndpointNowAsync();

    private async Task ToggleBridgeConnectAsync()
    {
        if (_tunnel.IsActive || _tunnel.IsBusy)
        {
            await _tunnel.DisconnectAsync();
            return;
        }

        string host = GetDisplayBridgeHost();
        if (!int.TryParse(LocalPortBox.Text.Trim(), out int localPort)) localPort = _config.Bridge.LocalPort;
        if (!int.TryParse(RemotePortBox.Text.Trim(), out int remotePort)) remotePort = _config.Bridge.RemotePort;

        if (!SshTunnelService.ValidateInputs(host, localPort, remotePort, out string error))
        {
            ShowBanner(BannerKind.Error, "Invalid tunnel settings", error);
            ApplyBridgeStateToUi(BridgeState.Error, error, null);
            return;
        }

        PersistBridgeSettings();
        await _tunnel.ConnectAsync(host, localPort, remotePort, _config.Bridge.AutoReconnect);
    }

    private void ApplyBridgeStateToUi(BridgeState state, string detail, EndpointStatus? status)
    {
        bool isActive = state is BridgeState.TunnelOnly or BridgeState.Ready;
        bool isBusy = state is BridgeState.Connecting or BridgeState.Reconnecting;
        bool editable = state is BridgeState.Disconnected or BridgeState.Error;

        BridgeHostBox.IsEnabled = editable;
        BridgeHostPickerBtn.IsEnabled = editable;
        LocalPortBox.IsEnabled = editable;
        RemotePortBox.IsEnabled = editable;
        SyncPortsBtn.IsEnabled = editable;
        Preset18080Btn.IsEnabled = editable;
        Preset8090Btn.IsEnabled = editable;
        Preset11434Btn.IsEnabled = editable;
        Preset8000Btn.IsEnabled = editable;
        OpenBrowserBtn.IsEnabled = isActive;

        string routeShort = GetBridgeRouteShort();
        BridgeRouteSummaryText.Text = routeShort;
        UpdateBridgeEndpointLabels();

        string glowHex;
        string headline;

        switch (state)
        {
            case BridgeState.Ready:
                glowHex = "#10B981";
                headline = "Tunnel On · Service Ready";
                BridgeEmblemBadge.Background = CreateGrad("#34D399", "#059669");
                BridgeEmblemBadge.BorderBrush = BrushFromHex("#A7F3D0");
                BridgeBrokenRing.Visibility = Visibility.Collapsed;
                BridgeSolidRing.Visibility = Visibility.Visible;
                BridgeBeam.Visibility = Visibility.Visible;
                BridgeSpark.Visibility = Visibility.Visible;
                BridgeStandbyHub.Visibility = Visibility.Collapsed;
                BridgeCenterDot.Visibility = Visibility.Collapsed;
                BridgeErrorX.Visibility = Visibility.Collapsed;
                StopBridgeSpin();
                break;

            case BridgeState.TunnelOnly:
                glowHex = "#0EA5E9";
                headline = "SSH Tunnel On";
                BridgeEmblemBadge.Background = CreateGrad("#38BDF8", "#0284C7");
                BridgeEmblemBadge.BorderBrush = BrushFromHex("#BAE6FD");
                BridgeBrokenRing.Visibility = Visibility.Collapsed;
                BridgeSolidRing.Visibility = Visibility.Visible;
                BridgeBeam.Visibility = Visibility.Visible;
                BridgeSpark.Visibility = Visibility.Collapsed;
                BridgeStandbyHub.Visibility = Visibility.Visible;
                BridgeCenterDot.Visibility = Visibility.Collapsed;
                BridgeErrorX.Visibility = Visibility.Collapsed;
                StopBridgeSpin();
                break;

            case BridgeState.Connecting:
            case BridgeState.Reconnecting:
                glowHex = "#F59E0B";
                headline = state == BridgeState.Reconnecting ? "Reconnecting SSH…" : "Connecting SSH…";
                BridgeEmblemBadge.Background = CreateGrad("#FBBF24", "#D97706");
                BridgeEmblemBadge.BorderBrush = BrushFromHex("#FEF08A");
                BridgeBrokenRing.Visibility = Visibility.Visible;
                BridgeBrokenRing.Stroke = BrushFromHex("#1C1304");
                BridgeSolidRing.Visibility = Visibility.Collapsed;
                BridgeBeam.Visibility = Visibility.Collapsed;
                BridgeSpark.Visibility = Visibility.Collapsed;
                BridgeStandbyHub.Visibility = Visibility.Collapsed;
                BridgeCenterDot.Visibility = Visibility.Visible;
                BridgeErrorX.Visibility = Visibility.Collapsed;
                StartBridgeSpin();
                break;

            case BridgeState.Error:
                glowHex = "#EF4444";
                headline = "Connection Error";
                BridgeEmblemBadge.Background = CreateGrad("#FB7185", "#DC2626");
                BridgeEmblemBadge.BorderBrush = BrushFromHex("#FECDD3");
                BridgeBrokenRing.Visibility = Visibility.Collapsed;
                BridgeSolidRing.Visibility = Visibility.Collapsed;
                BridgeBeam.Visibility = Visibility.Collapsed;
                BridgeSpark.Visibility = Visibility.Collapsed;
                BridgeStandbyHub.Visibility = Visibility.Collapsed;
                BridgeCenterDot.Visibility = Visibility.Collapsed;
                BridgeErrorX.Visibility = Visibility.Visible;
                StopBridgeSpin();
                break;

            default:
                glowHex = "#64748B";
                headline = "Disconnected";
                BridgeEmblemBadge.Background = BrushFromHex("#2464748B");
                BridgeEmblemBadge.BorderBrush = BrushFromHex("#8894A3B8");
                BridgeBrokenRing.Visibility = Visibility.Visible;
                BridgeBrokenRing.Stroke = BrushFromHex("#94A3B8");
                BridgeSolidRing.Visibility = Visibility.Collapsed;
                BridgeBeam.Visibility = Visibility.Collapsed;
                BridgeSpark.Visibility = Visibility.Collapsed;
                BridgeStandbyHub.Visibility = Visibility.Collapsed;
                BridgeCenterDot.Visibility = Visibility.Collapsed;
                BridgeErrorX.Visibility = Visibility.Collapsed;
                StopBridgeSpin();
                break;
        }

        BridgeHeadlineText.Text = headline;
        BridgeEmblemGlowStop.Color = ColorFromHex(glowHex);
        BridgeEmblemGlow.Opacity = isActive ? 0.36 : (isBusy ? 0.30 : 0.10);
        NavBridgeDot.Fill = BrushFromHex(glowHex);

        BridgeHeroCard.BorderBrush = state switch
        {
            BridgeState.Ready => GetBrush("OnlineBorderBrush"),
            BridgeState.TunnelOnly => GetBrush("NavPillActiveBorderBrush"),
            BridgeState.Error => GetBrush("DangerBorderBrush"),
            _ => GetBrush("CardBorderBrush")
        };

        if (isActive)
        {
            BridgePrimaryBtnText.Text = "Disconnect";
            BridgePrimaryBtn.Foreground = GetBrush("DangerAccentBrush");
            BridgePrimaryBtn.Background = GetBrush("DangerBgBrush");
            BridgePrimaryBtn.BorderBrush = GetBrush("DangerBorderBrush");
            BridgePrimaryBtn.BorderThickness = new Thickness(1);
        }
        else if (isBusy)
        {
            BridgePrimaryBtnText.Text = "Cancel";
            BridgePrimaryBtn.Foreground = GetBrush("BootingAccentBrush");
            BridgePrimaryBtn.Background = GetBrush("BootingBgBrush");
            BridgePrimaryBtn.BorderBrush = GetBrush("BootingBorderBrush");
            BridgePrimaryBtn.BorderThickness = new Thickness(1);
        }
        else
        {
            BridgePrimaryBtnText.Text = "Connect";
            BridgePrimaryBtn.Foreground = Brushes.White;
            BridgePrimaryBtn.Background = CreateGrad("#0EA5E9", "#10B981");
            BridgePrimaryBtn.BorderBrush = Brushes.Transparent;
            BridgePrimaryBtn.BorderThickness = new Thickness(0);
        }

        if (isActive)
        {
            if (!_uptimeTimer.IsEnabled && !_demoMode) _uptimeTimer.Start();
            if (!_demoMode) UpdateBridgeUptimeText();
        }
        else
        {
            _uptimeTimer.Stop();
            BridgeMetaText.Text = state == BridgeState.Disconnected
                ? "Encrypted OpenSSH • Ready to connect"
                : detail;
        }

        if (state == BridgeState.Ready && status is not null)
        {
            BridgeTelemetryBanner.Visibility = Visibility.Visible;
            BridgeReadyMetricsPanel.Visibility = Visibility.Visible;
            BridgeBannerMessageText.Visibility = Visibility.Collapsed;
            BridgeRefreshProbeBtn.Visibility = Visibility.Visible;

            BridgeModelHeadlineText.Text = !string.IsNullOrWhiteSpace(status.ModelName)
                ? status.ModelName
                : $"{status.ServiceName ?? "Remote Service"} Ready";

            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(status.ModelName) && !string.IsNullOrWhiteSpace(status.ServiceName))
                parts.Add(status.ServiceName);
            if (status.ContextLength > 0)
                parts.Add(status.ContextLength >= 1024 ? $"{status.ContextLength / 1024}K ctx" : $"{status.ContextLength} ctx");
            if (status.TotalSlots > 0) parts.Add($"{status.BusySlots}/{status.TotalSlots} slots");
            if (status.HasVision) parts.Add("Vision");
            parts.Add($"{status.LatencyMs} ms");
            BridgeModelSpecsText.Text = string.Join(" · ", parts);
        }
        else if (state == BridgeState.TunnelOnly)
        {
            BridgeTelemetryBanner.Visibility = Visibility.Visible;
            BridgeReadyMetricsPanel.Visibility = Visibility.Collapsed;
            BridgeBannerMessageText.Visibility = Visibility.Visible;
            BridgeRefreshProbeBtn.Visibility = Visibility.Visible;
            BridgeBannerMessageText.Foreground = GetBrush("ChipTextBrush");
            BridgeBannerMessageText.Text = status is { IsReachable: true }
                ? $"Tunnel on • Service warning: {status.StatusMessage}"
                : $"Tunnel secured & listening — waiting for service on {GetDisplayBridgeHost()}:{GetDisplayRemotePort()}.";
        }
        else if (state == BridgeState.Error)
        {
            BridgeTelemetryBanner.Visibility = Visibility.Visible;
            BridgeReadyMetricsPanel.Visibility = Visibility.Collapsed;
            BridgeBannerMessageText.Visibility = Visibility.Visible;
            BridgeRefreshProbeBtn.Visibility = Visibility.Collapsed;
            BridgeBannerMessageText.Foreground = GetBrush("DangerAccentBrush");
            BridgeBannerMessageText.Text = detail;
        }
        else
        {
            BridgeTelemetryBanner.Visibility = Visibility.Collapsed;
        }

        // Sync Home Page Bridge Quick Bar
        SyncHomeBridgeCard(state, status, routeShort);
        UpdateTraySnapshot();
    }

    private void SyncHomeBridgeCard(BridgeState state, EndpointStatus? status, string routeShort)
    {
        bool isActive = state is BridgeState.TunnelOnly or BridgeState.Ready;
        bool isBusy = state is BridgeState.Connecting or BridgeState.Reconnecting;

        var (bgKey, borderKey, fgKey, badgeText) = state switch
        {
            BridgeState.Ready => ("OnlineBgBrush", "OnlineBorderBrush", "OnlineAccentBrush", "Ready"),
            BridgeState.TunnelOnly => ("ChipFillBrush", "NavPillActiveBorderBrush", "ChipTextBrush", "Tunnel On"),
            BridgeState.Connecting or BridgeState.Reconnecting => ("BootingBgBrush", "BootingBorderBrush", "BootingAccentBrush", "Connecting"),
            BridgeState.Error => ("DangerBgBrush", "DangerBorderBrush", "DangerAccentBrush", "Error"),
            _ => ("OfflineBgBrush", "OfflineBorderBrush", "OfflineAccentBrush", "Off")
        };

        HomeBridgeIconBg.Background = GetBrush(bgKey);
        HomeBridgeIconBg.BorderBrush = GetBrush(borderKey);
        HomeBridgeIcon.Foreground = GetBrush(fgKey);
        HomeBridgeBadge.Background = GetBrush(bgKey);
        HomeBridgeBadgeText.Foreground = GetBrush(fgKey);
        HomeBridgeBadgeText.Text = badgeText;
        HomeBridgeCard.BorderBrush = isActive ? GetBrush(borderKey) : GetBrush("CardBorderBrush");

        HomeBridgeSubText.Text = state == BridgeState.Ready && !string.IsNullOrWhiteSpace(status?.ModelName)
            ? $"{routeShort}  •  {status.ModelName}"
            : routeShort;

        HomeBridgeToggleBtn.Content = isActive ? "Disconnect" : (isBusy ? "Cancel" : "Connect");
        HomeBridgeToggleBtn.Background = isActive ? GetBrush("DangerBgBrush") : GetBrush("SecondaryBtnFillBrush");
        HomeBridgeToggleBtn.BorderBrush = isActive ? GetBrush("DangerBorderBrush") : GetBrush("SecondaryBtnBorderBrush");
        HomeBridgeToggleBtn.Foreground = isActive ? GetBrush("DangerAccentBrush") : GetBrush("TextPrimaryBrush");
    }

    private void UpdateBridgeUptimeText()
    {
        if (_tunnel.ConnectedSince is not DateTime since) return;
        TimeSpan up = DateTime.Now - since;
        string upStr = up.TotalHours >= 1
            ? $"{(int)up.TotalHours:D2}:{up.Minutes:D2}:{up.Seconds:D2}"
            : $"{up.Minutes:D2}:{up.Seconds:D2}";

        string latencyPart = _tunnel.LastEndpointStatus is { IsHealthy: true } st
            ? $"  •  {st.LatencyMs} ms"
            : string.Empty;

        BridgeMetaText.Text = $"Encrypted via OpenSSH  •  Uptime {upStr}{latencyPart}";
    }

    private void StartBridgeSpin() => _bridgeSpinStoryboard.Begin(this, isControllable: true);

    private void StopBridgeSpin()
    {
        _bridgeSpinStoryboard.Stop(this);
        BridgeSpinTransform.Angle = 0;
    }

    private int GetDisplayLocalPort()
        => int.TryParse(LocalPortBox.Text, out int p) && p is >= 1 and <= 65535 ? p : _config.Bridge.LocalPort;

    private int GetDisplayRemotePort()
        => int.TryParse(RemotePortBox.Text, out int p) && p is >= 1 and <= 65535 ? p : _config.Bridge.RemotePort;

    private string GetDisplayBridgeHost()
        => string.IsNullOrWhiteSpace(BridgeHostBox.Text) ? _config.Profile.EffectiveSshTarget : BridgeHostBox.Text.Trim();

    private string GetBridgeOpenAiUrl() => $"http://127.0.0.1:{GetDisplayLocalPort()}/v1";
    private string GetBridgeBaseUrl() => $"http://127.0.0.1:{GetDisplayLocalPort()}";
    private string GetBridgeRouteShort() => $"127.0.0.1:{GetDisplayLocalPort()} → {(string.IsNullOrWhiteSpace(GetDisplayBridgeHost()) ? "host" : GetDisplayBridgeHost())}:{GetDisplayRemotePort()}";
    private string GetOpenCodeSnippet() => SshTunnelService.BuildOpenCodeSnippet(GetDisplayLocalPort(), _tunnel.LastEndpointStatus?.ModelName);

    private void UpdateBridgeEndpointLabels()
    {
        OpenAiUrlText.Text = GetBridgeOpenAiUrl();
        BaseUrlText.Text = GetBridgeBaseUrl();
        if (_tunnel.State is BridgeState.Disconnected or BridgeState.Error)
        {
            BridgeRouteSummaryText.Text = GetBridgeRouteShort();
            HomeBridgeSubText.Text = GetBridgeRouteShort();
        }
    }

    private void PersistBridgeSettings()
    {
        _config.Bridge.SshHost = GetDisplayBridgeHost();
        _config.Bridge.LocalPort = GetDisplayLocalPort();
        _config.Bridge.RemotePort = GetDisplayRemotePort();
        _config.Bridge.AutoReconnect = AutoReconnectCheck.IsChecked == true;
        _config.Bridge.AutoConnectOnLaunch = AutoConnectCheck.IsChecked == true;
        SaveConfigSafe();
    }

    private void UpdateSyncPortsVisual()
    {
        SyncPortsIcon.Foreground = _config.Bridge.SyncPorts ? GetBrush("ChipTextBrush") : GetBrush("TextMutedBrush");
        SyncPortsBtn.ToolTip = _config.Bridge.SyncPorts
            ? "Ports synced (local = remote) — click to map different ports"
            : "Independent ports — click to sync local & remote ports";
    }

    private void OnCopyOpenAiUrlClick(object sender, RoutedEventArgs e) => CopyToClipboard(GetBridgeOpenAiUrl(), CopyOpenAiBtn);
    private void OnCopyBaseUrlClick(object sender, RoutedEventArgs e) => CopyToClipboard(GetBridgeBaseUrl(), CopyBaseUrlBtn);
    private void OnCopyOpenCodeClick(object sender, RoutedEventArgs e) => CopyToClipboard(GetOpenCodeSnippet(), null, CopyOpenCodeBtnText);

    private void OnOpenBrowserClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = GetBridgeBaseUrl() + "/", UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowBanner(BannerKind.Error, "Failed to open browser", ex.Message);
        }
    }

    private void OnPortPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out int port))
        {
            _suppressInputEvents = true;
            LocalPortBox.Text = port.ToString();
            RemotePortBox.Text = port.ToString();
            _suppressInputEvents = false;
            PersistBridgeSettings();
            UpdateBridgeEndpointLabels();
        }
    }

    private void OnBridgeHostPickerClick(object sender, RoutedEventArgs e)
        => ToggleSshHostPopup(BridgeHostPopup, BridgeHostPickerItems, entry =>
        {
            BridgeHostBox.Text = entry.Alias;
            PersistBridgeSettings();
            UpdateBridgeEndpointLabels();
        });

    private void OnNumericPreviewTextInput(object sender, TextCompositionEventArgs e)
        => e.Handled = !e.Text.All(char.IsDigit);

    private void OnBridgeInputChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressInputEvents) return;
        PersistBridgeSettings();
        UpdateBridgeEndpointLabels();
    }

    private void OnLocalPortChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressInputEvents) return;
        if (_config.Bridge.SyncPorts)
        {
            _suppressInputEvents = true;
            RemotePortBox.Text = LocalPortBox.Text;
            _suppressInputEvents = false;
        }
        PersistBridgeSettings();
        UpdateBridgeEndpointLabels();
    }

    private void OnRemotePortChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressInputEvents) return;
        if (_config.Bridge.SyncPorts)
        {
            _suppressInputEvents = true;
            LocalPortBox.Text = RemotePortBox.Text;
            _suppressInputEvents = false;
        }
        PersistBridgeSettings();
        UpdateBridgeEndpointLabels();
    }

    private void OnToggleSyncPortsClick(object sender, RoutedEventArgs e)
    {
        _config.Bridge.SyncPorts = !_config.Bridge.SyncPorts;
        if (_config.Bridge.SyncPorts)
        {
            _suppressInputEvents = true;
            LocalPortBox.Text = RemotePortBox.Text;
            _suppressInputEvents = false;
        }
        UpdateSyncPortsVisual();
        PersistBridgeSettings();
        UpdateBridgeEndpointLabels();
    }

    private void OnBridgeOptionChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressInputEvents) return;
        PersistBridgeSettings();
    }

    private void OnToggleLogDrawerClick(object sender, MouseButtonEventArgs e)
    {
        _isLogExpanded = !_isLogExpanded;
        LogDrawerPanel.Visibility = _isLogExpanded ? Visibility.Visible : Visibility.Collapsed;
        LogActionsPanel.Visibility = _isLogExpanded ? Visibility.Visible : Visibility.Collapsed;
        LogChevronRotate.Angle = _isLogExpanded ? 90 : 0;
        if (_isLogExpanded) LogScrollViewer.ScrollToEnd();
    }

    private void OnCopyLogClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (!string.IsNullOrEmpty(LogTextBox.Text))
            CopyToClipboard(LogTextBox.Text, null);
    }

    private void OnClearLogClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _logs.Clear();
        LogTextBox.Clear();
        LogCountText.Text = "0";
    }

    // =========================================================================
    // SETTINGS TAB (THEMES, PROFILE, MAC AUTO-DETECT, REMOTE SSH KEYS, JSON)
    // =========================================================================

    private void PopulateSettingsInputs()
    {
        var p = _config.Profile;
        SetDisplayNameBox.Text = p.DisplayName;
        SetSshHostBox.Text = p.SshHost;
        SetHostIpBox.Text = p.HostIp;
        SetSshPortBox.Text = p.SshPort.ToString();
        SetSshUserBox.Text = p.SshUsername;
        SetMacBox.Text = p.MacAddress;
        SetBroadcastBox.Text = p.BroadcastAddress;
        SetWolPortBox.Text = p.WolPort.ToString();
        SetWakeTimeoutBox.Text = p.WakeTimeoutSeconds.ToString();
        SetRdpCmdBox.Text = p.RemoteDesktopCommand;
        SetRdpArgsBox.Text = p.RemoteDesktopArgs;
        ConfirmShutdownCheck.IsChecked = p.ConfirmShutdown;
        StartWithWindowsCheck.IsChecked = _config.StartWithWindows;
    }

    private void OnThemeSwatchClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && Enum.TryParse<AppThemeMode>(tag, out var mode))
        {
            _config.ThemeMode = mode;
            ThemeManager.ApplyTheme(Application.Current.Resources, mode);
            SaveConfigSafe();
            RefreshWindowTheme();
        }
    }

    private void UpdateThemeSwatchSelection()
    {
        (Button Btn, AppThemeMode Mode)[] swatches =
        [
            (ThemeAutoBtn, AppThemeMode.Auto),
            (ThemeDarkBtn, AppThemeMode.Dark),
            (ThemeMidnightBtn, AppThemeMode.Midnight),
            (ThemeLightBtn, AppThemeMode.Light)
        ];

        foreach (var (btn, mode) in swatches)
        {
            bool selected = _config.ThemeMode == mode;
            btn.BorderBrush = selected ? GetBrush("InputFocusBorderBrush") : GetBrush("SecondaryBtnBorderBrush");
            btn.BorderThickness = new Thickness(selected ? 1.8 : 1);
            btn.Background = selected ? GetBrush("NavPillActiveBgBrush") : GetBrush("SecondaryBtnFillBrush");
        }
    }

    private void OnSettingsHostPickerClick(object sender, RoutedEventArgs e)
        => ToggleSshHostPopup(SettingsHostPopup, SettingsHostPickerItems, entry =>
        {
            SetSshHostBox.Text = entry.Alias;
            if (!string.IsNullOrWhiteSpace(entry.HostName)) SetHostIpBox.Text = entry.HostName;
            if (!string.IsNullOrWhiteSpace(entry.User)) SetSshUserBox.Text = entry.User;
            if (entry.Port is > 0 and <= 65535) SetSshPortBox.Text = entry.Port.Value.ToString();
        });

    private void ToggleSshHostPopup(
        System.Windows.Controls.Primitives.Popup popup,
        StackPanel itemsPanel,
        Action<SshConfigService.SshHostEntry> onSelect)
    {
        if (popup.IsOpen) { popup.IsOpen = false; return; }

        _discoveredHosts = SshConfigService.DiscoverHosts();
        itemsPanel.Children.Clear();

        if (_discoveredHosts.Count == 0)
        {
            itemsPanel.Children.Add(new TextBlock
            {
                Text = "No hosts found in ~/.ssh/config",
                FontSize = 11.5,
                Margin = new Thickness(8, 6, 8, 6),
                Foreground = GetBrush("TextMutedBrush")
            });
        }
        else
        {
            foreach (var entry in _discoveredHosts)
            {
                string label = !string.IsNullOrWhiteSpace(entry.HostName) &&
                               !entry.HostName.Equals(entry.Alias, StringComparison.OrdinalIgnoreCase)
                    ? $"{entry.Alias}  ({entry.HostName})"
                    : entry.Alias;

                var btn = new Button
                {
                    Style = (Style)Application.Current.Resources["TrayMenuItemStyle"],
                    Content = label,
                    FontSize = 12,
                    Padding = new Thickness(9, 6, 9, 6)
                };
                var captured = entry;
                btn.Click += (_, _) =>
                {
                    popup.IsOpen = false;
                    onSelect(captured);
                };
                itemsPanel.Children.Add(btn);
            }
        }

        popup.IsOpen = true;
    }

    private void OnSaveProfileClick(object sender, RoutedEventArgs e)
    {
        string prevSshHost = _config.Profile.SshHost;
        var p = _config.Profile;

        p.DisplayName = string.IsNullOrWhiteSpace(SetDisplayNameBox.Text) ? "Desktop PC" : SetDisplayNameBox.Text.Trim();
        p.SshHost = SetSshHostBox.Text.Trim();
        p.HostIp = SetHostIpBox.Text.Trim();
        p.SshUsername = SetSshUserBox.Text.Trim();
        p.SshPort = int.TryParse(SetSshPortBox.Text.Trim(), out int sp) && sp is > 0 and <= 65535 ? sp : 22;
        p.MacAddress = string.IsNullOrWhiteSpace(SetMacBox.Text) ? string.Empty : WakeOnLanMath.FormatMacAddress(SetMacBox.Text);
        p.BroadcastAddress = SetBroadcastBox.Text.Trim();
        p.WolPort = int.TryParse(SetWolPortBox.Text.Trim(), out int wp) && wp is > 0 and <= 65535 ? wp : 9;
        p.WakeTimeoutSeconds = int.TryParse(SetWakeTimeoutBox.Text.Trim(), out int wt) && wt is >= 10 and <= 300 ? wt : 60;
        p.RemoteDesktopCommand = string.IsNullOrWhiteSpace(SetRdpCmdBox.Text) ? "mstsc.exe" : SetRdpCmdBox.Text.Trim();
        p.RemoteDesktopArgs = string.IsNullOrWhiteSpace(SetRdpArgsBox.Text) ? "/v:{HostIp}" : SetRdpArgsBox.Text.Trim();
        p.ConfirmShutdown = ConfirmShutdownCheck.IsChecked == true;

        // Keep Bridge SSH host synced if it was blank or matched the previous profile host
        if ((string.IsNullOrWhiteSpace(_config.Bridge.SshHost) || _config.Bridge.SshHost == prevSshHost) &&
            !string.IsNullOrWhiteSpace(p.EffectiveSshTarget))
        {
            _config.Bridge.SshHost = p.EffectiveSshTarget;
            _suppressInputEvents = true;
            BridgeHostBox.Text = _config.Bridge.SshHost;
            _suppressInputEvents = false;
            UpdateBridgeEndpointLabels();
        }

        SaveConfigSafe();
        PopulateSettingsInputs();
        ApplyProfileToUi();
        ShowBanner(BannerKind.Success, $"Saved profile for '{p.DisplayName}'.");
        AppendLog(new LogEntry(DateTime.Now, LogLevel.Success, "Settings", $"Saved profile ({p.DisplayName} · {p.HostIp})."));

        if (!_demoMode) _ = RefreshPowerStatusAsync(quiet: false, alsoRefreshServices: true);
    }

    private void OnStartWithWindowsChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressInputEvents || _demoMode) return;
        bool enable = StartWithWindowsCheck.IsChecked == true;
        if (StartupService.SetEnabled(enable))
        {
            _config.StartWithWindows = enable;
            SaveConfigSafe();
            AppendLog(new LogEntry(DateTime.Now, LogLevel.Info, "Settings",
                enable ? "Enabled start minimized at Windows sign-in." : "Disabled Windows startup."));
        }
        else
        {
            _suppressInputEvents = true;
            StartWithWindowsCheck.IsChecked = !enable;
            _suppressInputEvents = false;
            ShowBanner(BannerKind.Warning, "Could not update Windows startup registry entry.");
        }
    }

    private async void OnAutoDetectMacClick(object sender, RoutedEventArgs e) => await ExecuteAutoDetectMacAsync();

    private async Task ExecuteAutoDetectMacAsync()
    {
        // Save any typed SSH target first so Auto-Detect uses the current form inputs
        var probeProfile = new PcProfile
        {
            SshHost = string.IsNullOrWhiteSpace(SetSshHostBox.Text) ? _config.Profile.SshHost : SetSshHostBox.Text.Trim(),
            HostIp = string.IsNullOrWhiteSpace(SetHostIpBox.Text) ? _config.Profile.HostIp : SetHostIpBox.Text.Trim(),
            SshUsername = string.IsNullOrWhiteSpace(SetSshUserBox.Text) ? _config.Profile.SshUsername : SetSshUserBox.Text.Trim(),
            SshPort = int.TryParse(SetSshPortBox.Text.Trim(), out int p) && p is > 0 and <= 65535 ? p : _config.Profile.SshPort
        };

        if (!probeProfile.IsSshConfigured)
        {
            ShowBanner(BannerKind.Warning, "Enter your SSH Host Alias (or IP + Username) first.");
            return;
        }

        AutoDetectMacBtn.IsEnabled = false;
        try
        {
            var (ok, info, msg) = await _powerController.DetectRemoteNetworkInfoAsync(probeProfile, _windowCts.Token);
            if (!ok || info is null)
            {
                ShowBanner(BannerKind.Error, "MAC auto-detect failed", msg);
                return;
            }

            _config.Profile.MacAddress = info.MacAddress;
            if (!string.IsNullOrWhiteSpace(info.BroadcastAddress))
                _config.Profile.BroadcastAddress = info.BroadcastAddress;
            if (string.IsNullOrWhiteSpace(_config.Profile.HostIp) && !string.IsNullOrWhiteSpace(info.IpAddress))
                _config.Profile.HostIp = info.IpAddress;

            SaveConfigSafe();
            PopulateSettingsInputs();
            ApplyProfileToUi();

            string detail = $"{info.AdapterName} ({info.AdapterDescription})" +
                            (!string.IsNullOrWhiteSpace(info.BroadcastAddress) ? $" · Broadcast {info.BroadcastAddress}" : "");
            ShowBanner(BannerKind.Success, $"Auto-detected WoL MAC: {info.MacAddress}", detail);
            AppendLog(new LogEntry(DateTime.Now, LogLevel.Success, "WoL", $"Auto-detected MAC {info.MacAddress} ({info.BroadcastAddress})."));
        }
        finally
        {
            AutoDetectMacBtn.IsEnabled = true;
        }
    }

    private async Task TryAutoFillMacSilentAsync()
    {
        if (_config.Profile.IsWakeConfigured || !_config.Profile.IsSshConfigured) return;
        var (ok, info, _) = await _powerController.DetectRemoteNetworkInfoAsync(_config.Profile, _windowCts.Token);
        if (!ok || info is null || string.IsNullOrWhiteSpace(info.MacAddress)) return;

        _config.Profile.MacAddress = info.MacAddress;
        if (!string.IsNullOrWhiteSpace(info.BroadcastAddress))
            _config.Profile.BroadcastAddress = info.BroadcastAddress;
        SaveConfigSafe();
        PopulateSettingsInputs();
        ApplyProfileToUi();
        ShowBanner(BannerKind.Success, $"Auto-detected Wake-on-LAN MAC: {info.MacAddress}",
            $"Subnet broadcast: {_config.Profile.BroadcastAddress}");
    }

    // -------------------------------------------------------------------------
    // Remote SSH Login Test & Authorized Keys Inspector / Revoker
    // -------------------------------------------------------------------------

    private async void OnTestSshClick(object sender, RoutedEventArgs e)
    {
        TestSshBtn.IsEnabled = false;
        try
        {
            CommandResult res = await _powerController.TestSshConnectionAsync(_config.Profile, _windowCts.Token);
            ShowBanner(res.Success ? BannerKind.Success : BannerKind.Error, res.Message);
            AppendLog(new LogEntry(DateTime.Now, res.Success ? LogLevel.Success : LogLevel.Error, "SSH", res.Message));
        }
        finally
        {
            TestSshBtn.IsEnabled = true;
        }
    }

    private async void OnLoadRemoteKeysClick(object sender, RoutedEventArgs e)
    {
        LoadRemoteKeysBtn.IsEnabled = false;
        try
        {
            var res = await _servicesController.ListRemoteAuthorizedKeysAsync(_config.Profile, _windowCts.Token);
            if (!res.Success || res.Info is null)
            {
                ShowBanner(BannerKind.Error, "Could not inspect remote keys", res.Message);
                return;
            }

            _remoteSshdInfo = res.Info;
            RenderRemoteKeysPanel();
            ShowBanner(BannerKind.Success, res.Message);
        }
        finally
        {
            LoadRemoteKeysBtn.IsEnabled = true;
        }
    }

    private void RenderRemoteKeysPanel()
    {
        if (_remoteSshdInfo is null)
        {
            RemoteKeysContainer.Visibility = Visibility.Collapsed;
            return;
        }

        RemoteKeysContainer.Visibility = Visibility.Visible;
        RemoteKeysPathText.Text = _remoteSshdInfo.AuthorizedKeysPath;
        bool pwDisabled = _remoteSshdInfo.PasswordAuthSetting.Equals("no", StringComparison.OrdinalIgnoreCase);
        PasswordAuthPill.Background = pwDisabled ? GetBrush("OnlineBgBrush") : GetBrush("BootingBgBrush");
        PasswordAuthText.Foreground = pwDisabled ? GetBrush("OnlineAccentBrush") : GetBrush("BootingAccentBrush");
        PasswordAuthText.Text = $"PasswordAuth: {_remoteSshdInfo.PasswordAuthSetting}";

        RemoteKeysListPanel.Children.Clear();
        if (_remoteSshdInfo.Keys.Count == 0)
        {
            RemoteKeysListPanel.Children.Add(new TextBlock
            {
                Text = "No keys found in authorized_keys.",
                FontSize = 11.5,
                Foreground = GetBrush("TextSecondaryBrush")
            });
            return;
        }

        foreach (var key in _remoteSshdInfo.Keys)
        {
            var box = new Border
            {
                Background = GetBrush("SubtleSurfaceBrush"),
                BorderBrush = GetBrush("DividerBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(10, 7, 8, 7),
                Margin = new Thickness(0, 0, 0, 6)
            };
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            stack.Children.Add(new TextBlock
            {
                Text = $"{key.Comment}  ({key.KeyType})",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = GetBrush("TextPrimaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            stack.Children.Add(new TextBlock
            {
                Text = key.FingerprintSha256,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 10,
                Foreground = GetBrush("TextSecondaryBrush"),
                Margin = new Thickness(0, 1, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            Grid.SetColumn(stack, 0);
            g.Children.Add(stack);

            var revokeBtn = new Button
            {
                Style = (Style)Application.Current.Resources["DangerSubtleButton"],
                Content = "Revoke",
                Padding = new Thickness(8, 4, 8, 4),
                VerticalAlignment = VerticalAlignment.Center
            };
            var captured = key;
            revokeBtn.Click += async (_, _) => await RevokeRemoteKeyAsync(captured);
            Grid.SetColumn(revokeBtn, 1);
            g.Children.Add(revokeBtn);

            box.Child = g;
            RemoteKeysListPanel.Children.Add(box);
        }
    }

    private async Task RevokeRemoteKeyAsync(RemoteAuthorizedKeyEntry entry)
    {
        MessageBoxResult ans = MessageBox.Show(
            this,
            $"Revoke SSH key '{entry.Comment}' ({entry.FingerprintSha256}) from {_config.Profile.DisplayName}?\n\nMake sure you do not revoke the key this PC is currently using.",
            "Revoke Remote SSH Key",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (ans != MessageBoxResult.Yes) return;

        CommandResult res = await _servicesController.RevokeRemoteAuthorizedKeyAsync(_config.Profile, entry.KeyBase64, _windowCts.Token);
        ShowBanner(res.Success ? BannerKind.Success : BannerKind.Error, res.Message);
        if (res.Success)
        {
            var refreshed = await _servicesController.ListRemoteAuthorizedKeysAsync(_config.Profile, _windowCts.Token);
            if (refreshed.Success && refreshed.Info is not null)
            {
                _remoteSshdInfo = refreshed.Info;
                RenderRemoteKeysPanel();
            }
        }
    }

    // -------------------------------------------------------------------------
    // Config JSON Export / Import (Android PC Control + Legacy Repos)
    // -------------------------------------------------------------------------

    private void OnExportJsonClick(object sender, RoutedEventArgs e)
    {
        string json = ConfigImportExport.ExportUnifiedJson(_config);
        CopyToClipboard(json, ExportJsonBtn);
        ShowBanner(BannerKind.Success, "Copied unified JSON to clipboard!", "Paste directly into PC Control on Android or another Windows PC.");
    }

    private void OnImportJsonClick(object sender, RoutedEventArgs e)
    {
        var dlg = new JsonImportDialog { Owner = this };
        if (dlg.ShowDialog() != true) return;

        try
        {
            _config = ConfigImportExport.ImportJson(dlg.RawJson, _config);
            ThemeManager.ApplyTheme(Application.Current.Resources, _config.ThemeMode);
            SaveConfigSafe();

            _suppressInputEvents = true;
            PopulateSettingsInputs();
            PopulateBridgeInputs();
            _suppressInputEvents = false;

            ApplyProfileToUi();
            RefreshWindowTheme();
            ShowBanner(BannerKind.Success, $"Imported config for '{_config.Profile.DisplayName}'.",
                $"{_config.WindowsServices.Count} Windows service(s), {_config.ScriptServices.Count} app launcher(s), Bridge port {_config.Bridge.LocalPort}.");
            if (!_demoMode) _ = RefreshPowerStatusAsync(quiet: false, alsoRefreshServices: true);
        }
        catch (Exception ex)
        {
            ShowBanner(BannerKind.Error, "JSON import failed", ex.Message);
        }
    }

    private void OnOpenConfigFileClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!System.IO.File.Exists(_configService.ConfigPath))
                SaveConfigSafe();
            Process.Start(new ProcessStartInfo
            {
                FileName = "notepad.exe",
                Arguments = $"\"{_configService.ConfigPath}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            ShowBanner(BannerKind.Error, "Could not open config.json", ex.Message);
        }
    }
}
