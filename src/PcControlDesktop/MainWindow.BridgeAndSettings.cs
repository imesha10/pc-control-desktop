using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using PcControlDesktop.Dialogs;
using PcControlDesktop.Models;
using PcControlDesktop.Services;

namespace PcControlDesktop;

public partial class MainWindow
{
    // =========================================================================
    // BRIDGE TAB (MULTI-PORT SSH LOOPBACK FORWARDING + NON-HARDCODED AUTO-SCAN)
    // =========================================================================

    private void PopulateBridgeInputs()
    {
        _config.Bridge.EnsureMigrated();
        string host = !string.IsNullOrWhiteSpace(_config.Bridge.SshHost)
            ? _config.Bridge.SshHost
            : _config.Profile.EffectiveSshTarget;

        BridgeHostBox.Text = host;
        AutoReconnectCheck.IsChecked = _config.Bridge.AutoReconnect;
        AutoConnectOnOnlineCheck.IsChecked = _config.Bridge.AutoConnectOnOnline;
        AutoConnectCheck.IsChecked = _config.Bridge.AutoConnectOnLaunch;
    }

    private bool IsBridgeUsingAgentTransport()
        => _demoMode ? _config.Profile.UseAgent : (_tunnel.AnyRunningOrBusy ? _tunnel.IsUsingAgentTunnel : _config.Profile.UseAgent);

    private string GetBridgeTransportDisplayLabel()
    {
        if (_demoMode)
            return _config.Profile.UseAgent ? "Agent TLS 1.3" : "Encrypted OpenSSH";

        if (_tunnel.AnyRunningOrBusy)
        {
            string raw = _tunnel.ActiveTransportLabel;
            return raw.Equals("OpenSSH", StringComparison.OrdinalIgnoreCase) ? "Encrypted OpenSSH" : raw;
        }

        return _config.Profile.UseAgent ? "Agent TLS 1.3" : "Encrypted OpenSSH";
    }

    private async Task AutoConnectBridgeIfDesiredAsync(bool forceBecauseWasActive)
    {
        if (_demoMode || _isQuitting || _tunnel.AnyRunningOrBusy) return;
        if (!forceBecauseWasActive && !_config.Bridge.AutoConnectOnOnline) return;
        if (!_config.Bridge.Forwards.Any(f => f.Enabled)) return;

        string host = GetDisplayBridgeHost();
        if (!_config.Profile.UseAgent && string.IsNullOrWhiteSpace(host)) return;

        await _tunnel.ConnectAllEnabledAsync(_config.Profile, host, _config.Bridge.Forwards, _config.Bridge.AutoReconnect);
        RefreshBridgeUi();
    }

    private IReadOnlyDictionary<string, TunnelRuntimeState> GetCurrentTunnelStates()
        => _demoTunnelStates ?? _tunnel.GetSnapshot();

    private string GetDisplayBridgeHost()
        => string.IsNullOrWhiteSpace(BridgeHostBox.Text) ? _config.Profile.EffectiveSshTarget : BridgeHostBox.Text.Trim();

    private (BridgeState AggState, string Headline, string Subtitle, bool AnyRunning) GetBridgeSummaryForTray()
    {
        var states = GetCurrentTunnelStates();
        int total = _config.Bridge.Forwards.Count;
        int active = states.Values.Count(s => s.IsActive);
        int ready = states.Values.Count(s => s.State == BridgeState.Ready);
        int busy = states.Values.Count(s => s.IsBusy);
        int errors = states.Values.Count(s => s.State == BridgeState.Error);

        BridgeState agg = ready > 0 ? BridgeState.Ready
            : (active > 0 ? BridgeState.TunnelOnly
            : (busy > 0 ? BridgeState.Connecting
            : (errors > 0 ? BridgeState.Error : BridgeState.Disconnected)));

        string transportPrefix = IsBridgeUsingAgentTransport() ? "Agent Bridge" : "SSH Bridge";
        string headline = active > 0
            ? $"{transportPrefix} · {active}/{total} Active" + (ready > 0 ? $" ({ready} Ready)" : "")
            : (busy > 0 ? $"{transportPrefix} · Connecting ({busy})…"
            : (errors > 0 ? $"{transportPrefix} · Error" : $"{transportPrefix} · Off"));

        var activePorts = _config.Bridge.Forwards
            .Where(f => states.TryGetValue(f.Id, out var st) && st.IsActive)
            .Select(f => f.IsRedirected ? $":{f.LocalPort}⇢:{f.RemotePort}" : $":{f.LocalPort}")
            .ToList();

        string subtitle = activePorts.Count > 0
            ? string.Join("  ·  ", activePorts)
            : $"{total} port rule(s) configured";

        return (agg, headline, subtitle, active > 0 || busy > 0);
    }

    private string GetPrimaryOpenAiUrl()
    {
        var primary = GetPrimaryTunnelRule();
        int port = primary?.LocalPort ?? 18080;
        bool useHttps = primary is not null && IsRuleEffectiveHttps(primary, GetCurrentTunnelStates().GetValueOrDefault(primary.Id));
        return $"{(useHttps ? "https" : "http")}://127.0.0.1:{port}/v1";
    }

    private string GetPrimaryOpenCodeSnippet()
    {
        var primary = GetPrimaryTunnelRule();
        int port = primary?.LocalPort ?? 18080;
        TunnelRuntimeState? st = primary is not null ? GetCurrentTunnelStates().GetValueOrDefault(primary.Id) : null;
        string? model = st?.EndpointStatus?.ModelName;
        bool useHttps = primary is not null && IsRuleEffectiveHttps(primary, st);
        return SshTunnelService.BuildOpenCodeSnippet(port, model, useHttps);
    }

    private static bool IsRuleEffectiveHttps(PortForwardRule rule, TunnelRuntimeState? runtime)
        => rule.UseHttps || runtime?.EndpointStatus?.UseHttps == true;

    private PortForwardRule? GetPrimaryTunnelRule()
    {
        var states = GetCurrentTunnelStates();
        return _config.Bridge.Forwards
            .OrderBy(f => states.TryGetValue(f.Id, out var st) && st.State == BridgeState.Ready && !string.IsNullOrWhiteSpace(st.EndpointStatus?.ModelName) ? 0
                : (states.TryGetValue(f.Id, out var st2) && st2.IsActive ? 1 : (f.Enabled ? 2 : 3)))
            .FirstOrDefault();
    }

    private async void OnBridgeMasterActionClick(object sender, RoutedEventArgs e)
        => await ToggleBridgeMasterAsync();

    private async Task ToggleBridgeMasterAsync()
    {
        if (_demoMode) return;

        if (_tunnel.AnyRunningOrBusy)
        {
            await _tunnel.DisconnectAllAsync("Turned all Port Bridge tunnels off.");
            RefreshBridgeUi();
            return;
        }

        string host = GetDisplayBridgeHost();
        if (!_config.Profile.UseAgent && string.IsNullOrWhiteSpace(host))
        {
            ShowBanner(BannerKind.Warning, "Host required", "Pair with PC Control Agent or enter an SSH host alias first.");
            return;
        }

        if (_config.Bridge.Forwards.Count == 0)
        {
            ShowBanner(BannerKind.Info, "No port rules yet", "Click Add Port or Auto-Scan to add a port forward.");
            return;
        }

        // If every rule is toggled off, enable all rules when the user clicks Connect All
        if (!_config.Bridge.Forwards.Any(f => f.Enabled))
        {
            foreach (var f in _config.Bridge.Forwards) f.Enabled = true;
            SaveConfigSafe();
        }

        PersistBridgeSettings();
        await _tunnel.ConnectAllEnabledAsync(_config.Profile, host, _config.Bridge.Forwards, _config.Bridge.AutoReconnect);
        RefreshBridgeUi();
    }

    private async void OnBridgeRefreshAllProbesClick(object sender, RoutedEventArgs e)
        => await _tunnel.ProbeAllActiveAsync();

    private void RefreshBridgeUi()
    {
        var states = GetCurrentTunnelStates();
        int total = _config.Bridge.Forwards.Count;
        int enabledCount = _config.Bridge.Forwards.Count(f => f.Enabled);
        int active = states.Values.Count(s => s.IsActive);
        int ready = states.Values.Count(s => s.State == BridgeState.Ready);
        int busy = states.Values.Count(s => s.IsBusy);
        int errors = states.Values.Count(s => s.State == BridgeState.Error);

        BridgeState agg = ready > 0 ? BridgeState.Ready
            : (active > 0 ? BridgeState.TunnelOnly
            : (busy > 0 ? BridgeState.Connecting
            : (errors > 0 ? BridgeState.Error : BridgeState.Disconnected)));

        bool anyRunning = active > 0 || busy > 0;
        string hostDisplay = string.IsNullOrWhiteSpace(GetDisplayBridgeHost()) ? "not set" : GetDisplayBridgeHost();

        string glowHex;
        string headline;

        switch (agg)
        {
            case BridgeState.Ready:
                glowHex = "#10B981";
                headline = active == 1 ? "1 Tunnel Active · Ready" : $"{active} / {total} Tunnels Active";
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
                headline = active == 1 ? "1 Tunnel Active" : $"{active} / {total} Tunnels Active";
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
                headline = $"Connecting ({busy})…";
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
                headline = errors == 1 ? "1 Tunnel Error" : $"{errors} Tunnel Errors";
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
                headline = "Bridge Off";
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

        bool usingAgent = IsBridgeUsingAgentTransport();
        string transportLabel = GetBridgeTransportDisplayLabel();

        BridgeHeadlineText.Text = headline;
        BridgeTransportPillText.Text = transportLabel;
        BridgeTransportPill.Background = GetBrush(usingAgent ? "OnlineBgBrush" : "ChipFillBrush");
        BridgeTransportPillText.Foreground = GetBrush(usingAgent ? "OnlineAccentBrush" : "ChipTextBrush");

        BridgeRouteSummaryText.Text = usingAgent
            ? $"Agent: {_config.Profile.HostIp}:{_config.Profile.EffectiveAgentPort}  •  127.0.0.1 loopback only"
            : $"SSH: {hostDisplay}  •  127.0.0.1 loopback only";
        BridgeMetaText.Text = active > 0
            ? $"{ready} service(s) ready  •  {enabledCount} enabled of {total} rule(s)"
            : $"{enabledCount} of {total} rule(s) armed  •  Toggle below or Connect All";

        BridgeEmblemGlowStop.Color = ColorFromHex(glowHex);
        BridgeEmblemGlow.Opacity = active > 0 ? 0.36 : (busy > 0 ? 0.30 : 0.10);
        NavBridgeDot.Fill = BrushFromHex(glowHex);

        BridgeHeroCard.BorderBrush = agg switch
        {
            BridgeState.Ready => GetBrush("OnlineBorderBrush"),
            BridgeState.TunnelOnly => GetBrush("NavPillActiveBorderBrush"),
            BridgeState.Error => GetBrush("DangerBorderBrush"),
            _ => GetBrush("CardBorderBrush")
        };

        if (anyRunning)
        {
            BridgePrimaryBtnText.Text = active > 0 ? "Turn All Off" : "Cancel All";
            BridgePrimaryBtn.Foreground = GetBrush("DangerAccentBrush");
            BridgePrimaryBtn.Background = GetBrush("DangerBgBrush");
            BridgePrimaryBtn.BorderBrush = GetBrush("DangerBorderBrush");
            BridgePrimaryBtn.BorderThickness = new Thickness(1);
        }
        else
        {
            BridgePrimaryBtnText.Text = "Connect All";
            BridgePrimaryBtn.Foreground = Brushes.White;
            BridgePrimaryBtn.Background = CreateGrad("#0EA5E9", "#10B981");
            BridgePrimaryBtn.BorderBrush = Brushes.Transparent;
            BridgePrimaryBtn.BorderThickness = new Thickness(0);
        }

        BridgeHostBox.IsEnabled = !anyRunning;
        BridgeHostPickerBtn.IsEnabled = !anyRunning;

        if (active > 0 && !_uptimeTimer.IsEnabled && !_demoMode) _uptimeTimer.Start();
        else if (active == 0) _uptimeTimer.Stop();

        PortForwardsHeaderText.Text = $"PORT FORWARDS ({total})";
        RenderPortForwardCards(states);
        SyncHomeBridgeCard(agg, states, active, ready, busy, total);
        UpdateTraySnapshot();
    }

    private void RenderPortForwardCards(IReadOnlyDictionary<string, TunnelRuntimeState> states)
    {
        PortForwardsListPanel.Children.Clear();

        if (_config.Bridge.Forwards.Count == 0)
        {
            PortForwardsListPanel.Children.Add(CreateEmptyCard(
                "No port forwards configured.",
                "Click Auto-Scan to discover live services on your remote PC (InferZero, Sunshine, SillyTavern, ComfyUI, web UIs), or click + Add Port to map any port."));
            return;
        }

        var groups = BridgeSettings.GroupForwardsByAppName(_config.Bridge.Forwards);
        foreach (var group in groups)
        {
            if (group.IsMultiPort)
            {
                PortForwardsListPanel.Children.Add(BuildGroupedPortForwardCard(group, states));
            }
            else
            {
                var rule = group.Rules[0];
                states.TryGetValue(rule.Id, out var runtime);
                PortForwardsListPanel.Children.Add(BuildPortForwardCard(rule, runtime));
            }
        }
    }

    private Border BuildGroupedPortForwardCard(PortForwardGroup group, IReadOnlyDictionary<string, TunnelRuntimeState> states)
    {
        bool anyGlobalRunning = states.Values.Any(s => s.IsActive || s.IsBusy);
        int activeCount = group.Rules.Count(r => states.TryGetValue(r.Id, out var st) && st.IsActive);
        int readyCount = group.Rules.Count(r => states.TryGetValue(r.Id, out var st) && st.State == BridgeState.Ready);
        int busyCount = group.Rules.Count(r => states.TryGetValue(r.Id, out var st) && st.IsBusy);
        int errorCount = group.Rules.Count(r => states.TryGetValue(r.Id, out var st) && st.State == BridgeState.Error);
        int enabledCount = group.Rules.Count(r => r.Enabled);
        bool isCollapsed = !_expandedForwardGroups.Contains(group.GroupName);

        BridgeState groupState = readyCount > 0 ? BridgeState.Ready
            : (activeCount > 0 ? BridgeState.TunnelOnly
            : (busyCount > 0 ? BridgeState.Connecting
            : (errorCount > 0 ? BridgeState.Error : BridgeState.Disconnected)));

        bool groupToggleChecked = anyGlobalRunning
            ? (activeCount > 0 || busyCount > 0)
            : enabledCount > 0;

        var (summaryBg, summaryFg, summaryText) = groupState switch
        {
            BridgeState.Ready => (GetBrush("OnlineBgBrush"), GetBrush("OnlineAccentBrush"), $"{activeCount}/{group.Rules.Count} active"),
            BridgeState.TunnelOnly => (GetBrush("ChipFillBrush"), GetBrush("ChipTextBrush"), $"{activeCount}/{group.Rules.Count} active"),
            BridgeState.Connecting => (GetBrush("BootingBgBrush"), GetBrush("BootingAccentBrush"), "Connecting…"),
            BridgeState.Error => (GetBrush("DangerBgBrush"), GetBrush("DangerAccentBrush"), $"{errorCount} error"),
            _ => enabledCount > 0
                ? (GetBrush("OfflineBgBrush"), GetBrush("OfflineAccentBrush"), $"{group.Rules.Count} ports")
                : (GetBrush("OfflineBgBrush"), GetBrush("TextMutedBrush"), $"{group.Rules.Count} ports · Off")
        };

        var outer = new Border
        {
            Background = GetBrush("CardFillBrush"),
            BorderBrush = groupState switch
            {
                BridgeState.Ready => GetBrush("OnlineBorderBrush"),
                BridgeState.TunnelOnly => GetBrush("NavPillActiveBorderBrush"),
                BridgeState.Error => GetBrush("DangerBorderBrush"),
                _ => GetBrush("CardBorderBrush")
            },
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(13, 10, 13, 10),
            Margin = new Thickness(0, 0, 0, 9)
        };

        var root = new StackPanel();

        // Group Header: Chevron + App Name + Count Pill | Group Master Toggle
        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var headerLeft = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            Margin = new Thickness(0, 0, 8, 0),
            ToolTip = isCollapsed ? "Click to expand ports in this group" : "Click to collapse ports in this group"
        };
        string capturedGroupKey = group.GroupName;
        headerLeft.MouseLeftButtonUp += (_, _) =>
        {
            if (!_expandedForwardGroups.Add(capturedGroupKey))
                _expandedForwardGroups.Remove(capturedGroupKey);
            RefreshBridgeUi();
        };

        var chevron = new TextBlock
        {
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            Text = "\uE76C",
            FontSize = 10,
            Foreground = GetBrush("TextSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new RotateTransform(isCollapsed ? 0 : 90)
        };
        headerLeft.Children.Add(chevron);

        headerLeft.Children.Add(new TextBlock
        {
            Text = group.GroupName,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = GetBrush("TextPrimaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        headerLeft.Children.Add(CreateStatusPill(summaryBg, summaryFg, summaryText, marginLeft: 8));
        Grid.SetColumn(headerLeft, 0);
        headerGrid.Children.Add(headerLeft);

        var groupToggle = new CheckBox
        {
            Style = (Style)Application.Current.Resources["ToggleSwitchStyle"],
            IsChecked = groupToggleChecked,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = groupToggleChecked
                ? $"Turn off all {group.Rules.Count} ports for {group.GroupName}"
                : $"Enable & connect all {group.Rules.Count} ports for {group.GroupName}"
        };
        var capturedGroupRules = group.Rules.ToList();
        groupToggle.Click += async (_, _) =>
        {
            if (_demoMode) return;
            bool wantOn = groupToggle.IsChecked == true;
            await SetGroupForwardsEnabledAsync(capturedGroupRules, wantOn);
        };
        Grid.SetColumn(groupToggle, 1);
        headerGrid.Children.Add(groupToggle);

        root.Children.Add(headerGrid);

        if (isCollapsed)
        {
            // Compact summary line of ports when collapsed
            string portsList = string.Join("  ·  ", group.Rules.Select(r =>
            {
                bool https = IsRuleEffectiveHttps(r, states.GetValueOrDefault(r.Id));
                string portTag = r.IsRedirected ? $":{r.LocalPort}⇢:{r.RemotePort}" : $":{r.LocalPort}";
                return https ? $"{portTag} (HTTPS)" : portTag;
            }));
            root.Children.Add(new TextBlock
            {
                Text = portsList,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 10.5,
                Foreground = GetBrush("TextSecondaryBrush"),
                Margin = new Thickness(17, 4, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            outer.Child = root;
            return outer;
        }

        // Expanded Nested Port Sub-Rows
        root.Children.Add(new Border
        {
            Height = 1,
            Background = GetBrush("DividerBrush"),
            Margin = new Thickness(0, 9, 0, 8)
        });

        for (int i = 0; i < group.Rules.Count; i++)
        {
            var rule = group.Rules[i];
            states.TryGetValue(rule.Id, out var runtime);
            bool isLast = i == group.Rules.Count - 1;
            root.Children.Add(BuildGroupedPortSubRow(rule, runtime, anyGlobalRunning, isLast));
        }

        outer.Child = root;
        return outer;
    }

    private Border BuildGroupedPortSubRow(PortForwardRule rule, TunnelRuntimeState? runtime, bool anyGlobalRunning, bool isLast)
    {
        BridgeState state = runtime?.State ?? BridgeState.Disconnected;
        bool isActive = state is BridgeState.TunnelOnly or BridgeState.Ready;
        bool isBusy = state is BridgeState.Connecting or BridgeState.Reconnecting;
        bool toggleChecked = anyGlobalRunning ? (isActive || isBusy) : rule.Enabled;
        bool effectiveHttps = IsRuleEffectiveHttps(rule, runtime);

        var (pillBg, pillFg, pillText) = GetForwardStatusPill(rule, runtime, state);

        var subCard = new Border
        {
            Background = GetBrush("SubtleSurfaceBrush"),
            BorderBrush = state switch
            {
                BridgeState.Ready => GetBrush("OnlineBorderBrush"),
                BridgeState.TunnelOnly => GetBrush("NavPillActiveBorderBrush"),
                BridgeState.Error => GetBrush("DangerBorderBrush"),
                _ => GetBrush("DividerBrush")
            },
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = isLast ? new Thickness(0) : new Thickness(0, 0, 0, 6)
        };

        var stack = new StackPanel();

        // Line 1: Port Route + HTTPS/Redirect/Status Badges | Edit, Delete, Individual Toggle
        var top = new Grid();
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftInfo = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        leftInfo.Children.Add(new TextBlock
        {
            Text = rule.IsRedirected ? $":{rule.LocalPort} ⇢ remote:{rule.RemotePort}" : $":{rule.LocalPort} → :{rule.RemotePort}",
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = GetBrush("TextPrimaryBrush"),
            VerticalAlignment = VerticalAlignment.Center
        });

        if (effectiveHttps)
            leftInfo.Children.Add(CreateHttpsBadge(marginLeft: 6));

        if (rule.IsRedirected)
            leftInfo.Children.Add(CreateRedirectBadge(marginLeft: 5));

        leftInfo.Children.Add(CreateStatusPill(pillBg, pillFg, pillText, marginLeft: 6));
        Grid.SetColumn(leftInfo, 0);
        top.Children.Add(leftInfo);

        var editBtn = new Button
        {
            Style = (Style)Application.Current.Resources["SubtleButton"],
            Padding = new Thickness(5, 4, 5, 4),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Edit port mapping, HTTPS & redirect",
            Content = new TextBlock { FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), Text = "\uE70F", FontSize = 11 }
        };
        editBtn.Click += async (_, _) => await EditPortForwardAsync(rule);
        Grid.SetColumn(editBtn, 1);
        top.Children.Add(editBtn);

        var delBtn = new Button
        {
            Style = (Style)Application.Current.Resources["DangerSubtleButton"],
            Padding = new Thickness(5, 4, 5, 4),
            Margin = new Thickness(0, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Remove this port from group",
            Content = new TextBlock { FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), Text = "\uE74D", FontSize = 11 }
        };
        delBtn.Click += async (_, _) => await DeletePortForwardAsync(rule);
        Grid.SetColumn(delBtn, 2);
        top.Children.Add(delBtn);

        var toggle = new CheckBox
        {
            Style = (Style)Application.Current.Resources["ToggleSwitchStyle"],
            IsChecked = toggleChecked,
            VerticalAlignment = VerticalAlignment.Center,
            LayoutTransform = new ScaleTransform(0.86, 0.86),
            ToolTip = toggleChecked ? "Disable & disconnect this port" : "Enable & connect this port"
        };
        var capturedRule = rule;
        toggle.Click += async (_, _) =>
        {
            if (_demoMode) return;
            bool wantOn = toggle.IsChecked == true;
            await SetIndividualForwardEnabledAsync(capturedRule, wantOn);
        };
        Grid.SetColumn(toggle, 3);
        top.Children.Add(toggle);

        stack.Children.Add(top);

        // Optional Telemetry or Error Strip
        AppendTelemetryOrErrorStrip(stack, state, runtime, compact: true);

        // Compact Actions Row (Copy URL + Browser; plus Copy /v1 & OpenCode if LLM endpoint)
        string baseUrl = rule.BuildLocalUrl(effectiveHttps);
        string? detectedModel = runtime?.EndpointStatus?.ModelName;
        bool showLlmActions = !string.IsNullOrWhiteSpace(detectedModel)
            || rule.RemotePort is 18080 or 8090 or 11434;

        var actionsRow = new WrapPanel { Margin = new Thickness(0, 7, 0, 0), Orientation = Orientation.Horizontal };

        var copyUrlBtn = CreateMiniActionButton(effectiveHttps ? "Copy HTTPS" : "Copy URL", "\uE8C8");
        copyUrlBtn.ToolTip = $"Copy {baseUrl}";
        copyUrlBtn.Click += (_, _) => CopyToClipboard(baseUrl, copyUrlBtn);
        actionsRow.Children.Add(copyUrlBtn);

        if (showLlmActions)
        {
            var copyV1Btn = CreateMiniActionButton("Copy /v1", "\uE8C8");
            copyV1Btn.Click += (_, _) => CopyToClipboard($"{baseUrl}/v1", copyV1Btn);
            actionsRow.Children.Add(copyV1Btn);

            var copyOcBtn = CreateMiniActionButton("OpenCode", "\uE943");
            copyOcBtn.Click += (_, _) => CopyToClipboard(SshTunnelService.BuildOpenCodeSnippet(rule.LocalPort, detectedModel, effectiveHttps), copyOcBtn);
            actionsRow.Children.Add(copyOcBtn);
        }

        var openBrowserBtn = CreateMiniActionButton("Browser", "\uE8A7");
        openBrowserBtn.IsEnabled = isActive;
        openBrowserBtn.ToolTip = isActive ? $"Open {baseUrl}/ in default browser" : "Enable this tunnel first to open in browser";
        openBrowserBtn.Click += (_, _) => OpenUrlInBrowser(baseUrl + "/");
        actionsRow.Children.Add(openBrowserBtn);

        stack.Children.Add(actionsRow);
        subCard.Child = stack;
        return subCard;
    }

    private Border BuildPortForwardCard(PortForwardRule rule, TunnelRuntimeState? runtime)
    {
        BridgeState state = runtime?.State ?? BridgeState.Disconnected;
        bool isActive = state is BridgeState.TunnelOnly or BridgeState.Ready;
        bool isBusy = state is BridgeState.Connecting or BridgeState.Reconnecting;
        // When master bridge is completely off, the individual toggle still reflects rule.Enabled so user can arm/disarm rules cleanly!
        bool anyGlobalRunning = GetCurrentTunnelStates().Values.Any(s => s.IsActive || s.IsBusy);
        bool toggleChecked = anyGlobalRunning ? (isActive || isBusy) : rule.Enabled;
        bool effectiveHttps = IsRuleEffectiveHttps(rule, runtime);

        var (pillBg, pillFg, pillText) = GetForwardStatusPill(rule, runtime, state);

        var card = new Border
        {
            Background = GetBrush("CardFillBrush"),
            BorderBrush = state switch
            {
                BridgeState.Ready => GetBrush("OnlineBorderBrush"),
                BridgeState.TunnelOnly => GetBrush("NavPillActiveBorderBrush"),
                BridgeState.Error => GetBrush("DangerBorderBrush"),
                _ => GetBrush("CardBorderBrush")
            },
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(13, 10, 13, 10),
            Margin = new Thickness(0, 0, 0, 8)
        };

        var root = new StackPanel();

        // Top Row: Name + Status Pill + Individual Toggle + Edit + Delete
        var top = new Grid();
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(new TextBlock
        {
            Text = rule.Name,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = GetBrush("TextPrimaryBrush"),
            VerticalAlignment = VerticalAlignment.Center
        });
        if (effectiveHttps)
            titleRow.Children.Add(CreateHttpsBadge(marginLeft: 6));
        titleRow.Children.Add(CreateStatusPill(pillBg, pillFg, pillText, marginLeft: 7));
        info.Children.Add(titleRow);

        var routeRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 0) };
        routeRow.Children.Add(new TextBlock
        {
            Text = rule.RouteLabel,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 11,
            Foreground = GetBrush("TextSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center
        });
        if (rule.IsRedirected)
            routeRow.Children.Add(CreateRedirectBadge(marginLeft: 6));
        info.Children.Add(routeRow);
        Grid.SetColumn(info, 0);
        top.Children.Add(info);

        var editBtn = new Button
        {
            Style = (Style)Application.Current.Resources["SubtleButton"],
            Padding = new Thickness(6, 5, 6, 5),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Edit port mapping, HTTPS & redirect",
            Content = new TextBlock { FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), Text = "\uE70F", FontSize = 11.5 }
        };
        editBtn.Click += async (_, _) => await EditPortForwardAsync(rule);
        Grid.SetColumn(editBtn, 1);
        top.Children.Add(editBtn);

        var delBtn = new Button
        {
            Style = (Style)Application.Current.Resources["DangerSubtleButton"],
            Padding = new Thickness(6, 5, 6, 5),
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Remove port forward",
            Content = new TextBlock { FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), Text = "\uE74D", FontSize = 11.5 }
        };
        delBtn.Click += async (_, _) => await DeletePortForwardAsync(rule);
        Grid.SetColumn(delBtn, 2);
        top.Children.Add(delBtn);

        var toggle = new CheckBox
        {
            Style = (Style)Application.Current.Resources["ToggleSwitchStyle"],
            IsChecked = toggleChecked,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = toggleChecked ? "Disable & disconnect this port forward" : "Enable & connect this port forward"
        };
        var capturedRule = rule;
        toggle.Click += async (_, _) =>
        {
            if (_demoMode) return;
            bool wantOn = toggle.IsChecked == true;
            await SetIndividualForwardEnabledAsync(capturedRule, wantOn);
        };
        Grid.SetColumn(toggle, 3);
        top.Children.Add(toggle);

        root.Children.Add(top);

        // Optional Live LLM / HTTP / HTTPS Telemetry or Error Strip
        AppendTelemetryOrErrorStrip(root, state, runtime, compact: false);

        // Compact Endpoint Quick Actions Row (Copy URL, Copy /v1, OpenCode, Browser)
        var actionsRow = new WrapPanel { Margin = new Thickness(0, 9, 0, 0), Orientation = Orientation.Horizontal };

        string baseUrl = rule.BuildLocalUrl(effectiveHttps);
        string openAiUrl = $"{baseUrl}/v1";
        string? detectedModel = runtime?.EndpointStatus?.ModelName;

        var copyUrlBtn = CreateMiniActionButton(effectiveHttps ? "Copy HTTPS" : "Copy URL", "\uE8C8");
        copyUrlBtn.ToolTip = $"Copy {baseUrl}";
        copyUrlBtn.Click += (_, _) => CopyToClipboard(baseUrl, copyUrlBtn);
        actionsRow.Children.Add(copyUrlBtn);

        var copyV1Btn = CreateMiniActionButton("Copy /v1", "\uE8C8");
        copyV1Btn.Click += (_, _) => CopyToClipboard(openAiUrl, copyV1Btn);
        actionsRow.Children.Add(copyV1Btn);

        var copyOcBtn = CreateMiniActionButton("OpenCode", "\uE943");
        copyOcBtn.Click += (_, _) => CopyToClipboard(SshTunnelService.BuildOpenCodeSnippet(rule.LocalPort, detectedModel, effectiveHttps), copyOcBtn);
        actionsRow.Children.Add(copyOcBtn);

        var openBrowserBtn = CreateMiniActionButton("Browser", "\uE8A7");
        openBrowserBtn.IsEnabled = isActive;
        openBrowserBtn.ToolTip = isActive ? $"Open {baseUrl}/ in default browser" : "Enable this tunnel first to open in browser";
        openBrowserBtn.Click += (_, _) => OpenUrlInBrowser(baseUrl + "/");
        actionsRow.Children.Add(openBrowserBtn);

        root.Children.Add(actionsRow);
        card.Child = root;
        return card;
    }

    private (Brush Bg, Brush Fg, string Text) GetForwardStatusPill(PortForwardRule rule, TunnelRuntimeState? runtime, BridgeState state)
        => state switch
        {
            BridgeState.Ready => (GetBrush("OnlineBgBrush"), GetBrush("OnlineAccentBrush"),
                runtime?.EndpointStatus is { LatencyMs: > 0 } ep ? $"Ready · {ep.LatencyMs} ms" : "Ready"),
            BridgeState.TunnelOnly => (GetBrush("ChipFillBrush"), GetBrush("ChipTextBrush"), "Tunnel On"),
            BridgeState.Connecting => (GetBrush("BootingBgBrush"), GetBrush("BootingAccentBrush"), "Connecting…"),
            BridgeState.Reconnecting => (GetBrush("BootingBgBrush"), GetBrush("BootingAccentBrush"), "Reconnecting…"),
            BridgeState.Error => (GetBrush("DangerBgBrush"), GetBrush("DangerAccentBrush"), "Error"),
            _ => rule.Enabled
                ? (GetBrush("OfflineBgBrush"), GetBrush("OfflineAccentBrush"), "Armed · Off")
                : (GetBrush("OfflineBgBrush"), GetBrush("TextMutedBrush"), "Disabled")
        };

    private Border CreateHttpsBadge(double marginLeft) => new()
    {
        Margin = new Thickness(marginLeft, 0, 0, 0),
        Padding = new Thickness(5.5, 1.5, 5.5, 1.5),
        CornerRadius = new CornerRadius(5),
        Background = GetBrush("SleepBgBrush"),
        BorderBrush = GetBrush("SleepBorderBrush"),
        BorderThickness = new Thickness(0.8),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children =
            {
                new TextBlock
                {
                    FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                    Text = "\uE72E",
                    FontSize = 8.5,
                    Foreground = GetBrush("SleepAccentBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 3, 0)
                },
                new TextBlock
                {
                    Text = "HTTPS",
                    FontSize = 9,
                    FontWeight = FontWeights.Bold,
                    Foreground = GetBrush("SleepAccentBrush"),
                    VerticalAlignment = VerticalAlignment.Center
                }
            }
        }
    };

    private Border CreateRedirectBadge(double marginLeft) => new()
    {
        Margin = new Thickness(marginLeft, 0, 0, 0),
        Padding = new Thickness(5, 1.5, 5, 1.5),
        CornerRadius = new CornerRadius(5),
        Background = GetBrush("BootingBgBrush"),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock
        {
            Text = "Redirect",
            FontSize = 9.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = GetBrush("BootingAccentBrush")
        }
    };

    private void AppendTelemetryOrErrorStrip(StackPanel container, BridgeState state, TunnelRuntimeState? runtime, bool compact)
    {
        if (state == BridgeState.Ready && runtime?.EndpointStatus is EndpointStatus epStatus)
        {
            var specs = new List<string>();
            if (!string.IsNullOrWhiteSpace(epStatus.ModelName))
                specs.Add($"✦ {epStatus.ModelName}");
            else if (!string.IsNullOrWhiteSpace(epStatus.ServiceName))
                specs.Add(epStatus.ServiceName);

            if (epStatus.ContextLength > 0)
                specs.Add(epStatus.ContextLength >= 1024 ? $"{epStatus.ContextLength / 1024}K ctx" : $"{epStatus.ContextLength} ctx");
            if (epStatus.TotalSlots > 0)
                specs.Add($"{epStatus.BusySlots}/{epStatus.TotalSlots} slots");
            if (epStatus.HasVision)
                specs.Add("Vision");

            if (specs.Count > 0)
            {
                container.Children.Add(new Border
                {
                    Margin = new Thickness(0, compact ? 6 : 8, 0, 0),
                    Padding = compact ? new Thickness(8, 4, 8, 4) : new Thickness(9, 5, 9, 5),
                    CornerRadius = new CornerRadius(7),
                    Background = GetBrush("OnlineBgBrush"),
                    BorderBrush = GetBrush("OnlineBorderBrush"),
                    BorderThickness = new Thickness(1),
                    Child = new TextBlock
                    {
                        Text = string.Join(" · ", specs),
                        FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                        FontSize = compact ? 10 : 10.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = GetBrush("OnlineAccentBrush"),
                        TextTrimming = TextTrimming.CharacterEllipsis
                    }
                });
            }
        }
        else if (state == BridgeState.Error && !string.IsNullOrWhiteSpace(runtime?.LastError))
        {
            container.Children.Add(new Border
            {
                Margin = new Thickness(0, 6, 0, 0),
                Padding = new Thickness(8, 4, 8, 4),
                CornerRadius = new CornerRadius(7),
                Background = GetBrush("DangerBgBrush"),
                Child = new TextBlock
                {
                    Text = runtime.LastError,
                    FontSize = 10,
                    Foreground = GetBrush("DangerAccentBrush"),
                    TextWrapping = TextWrapping.Wrap
                }
            });
        }
    }

    private Button CreateMiniActionButton(string label, string iconGlyph) => new()
    {
        Style = (Style)Application.Current.Resources["SecondaryButton"],
        Padding = new Thickness(8, 4, 8, 4),
        Margin = new Thickness(0, 0, 6, 2),
        FontSize = 11,
        Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children =
            {
                new TextBlock
                {
                    FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                    Text = iconGlyph,
                    FontSize = 10.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 4, 0),
                    Foreground = GetBrush("ChipTextBrush")
                },
                new TextBlock { Text = label, FontSize = 11, VerticalAlignment = VerticalAlignment.Center }
            }
        }
    };

    private async Task SetIndividualForwardEnabledAsync(PortForwardRule rule, bool enable)
    {
        rule.Enabled = enable;
        SaveConfigSafe();

        if (enable)
        {
            string host = GetDisplayBridgeHost();
            if (!_config.Profile.UseAgent && string.IsNullOrWhiteSpace(host))
            {
                ShowBanner(BannerKind.Warning, "Host required", "Pair with PC Control Agent or enter an SSH host alias before enabling tunnels.");
                RefreshBridgeUi();
                return;
            }
            PersistBridgeSettings();
            await _tunnel.ConnectRuleAsync(_config.Profile, host, rule, _config.Bridge.AutoReconnect);
        }
        else
        {
            await _tunnel.DisconnectRuleAsync(rule.Id, "Disabled individually.");
        }

        RefreshBridgeUi();
    }

    private async Task SetGroupForwardsEnabledAsync(IReadOnlyList<PortForwardRule> groupRules, bool enable)
    {
        foreach (var r in groupRules) r.Enabled = enable;
        SaveConfigSafe();

        if (enable)
        {
            string host = GetDisplayBridgeHost();
            if (!_config.Profile.UseAgent && string.IsNullOrWhiteSpace(host))
            {
                ShowBanner(BannerKind.Warning, "Host required", "Pair with PC Control Agent or enter an SSH host alias before enabling tunnels.");
                RefreshBridgeUi();
                return;
            }
            PersistBridgeSettings();
            await Task.WhenAll(groupRules.Select(r => _tunnel.ConnectRuleAsync(_config.Profile, host, r, _config.Bridge.AutoReconnect)));
        }
        else
        {
            await Task.WhenAll(groupRules.Select(r => _tunnel.DisconnectRuleAsync(r.Id, "Disabled with app group.")));
        }

        RefreshBridgeUi();
    }

    private async void OnAddPortForwardClick(object sender, RoutedEventArgs e)
    {
        int suggestedLocal = SuggestNextFreePort(18080);
        var template = new PortForwardRule
        {
            Name = $"Port {suggestedLocal}",
            LocalPort = suggestedLocal,
            RemotePort = suggestedLocal,
            Enabled = true
        };

        var dlg = new PortForwardDialog(template, _config.Bridge.Forwards, isEdit: false) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.Result is not PortForwardRule added) return;

        _config.Bridge.Forwards.Add(added);
        SaveConfigSafe();
        RefreshBridgeUi();
        RenderRemotePortScanResults();

        if (added.Enabled && _tunnel.AnyRunningOrBusy && (_config.Profile.UseAgent || !string.IsNullOrWhiteSpace(GetDisplayBridgeHost())))
            await _tunnel.ConnectRuleAsync(_config.Profile, GetDisplayBridgeHost(), added, _config.Bridge.AutoReconnect);

        ShowBanner(BannerKind.Success, $"Added port forward '{added.Name}' ({added.RouteLabel}).");
    }

    private async Task EditPortForwardAsync(PortForwardRule rule)
    {
        var dlg = new PortForwardDialog(rule, _config.Bridge.Forwards, isEdit: true) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.Result is not PortForwardRule updated) return;

        bool wasRunning = _tunnel.GetRuleState(rule.Id)?.IsActive == true || _tunnel.GetRuleState(rule.Id)?.IsBusy == true;
        bool mappingChanged = rule.LocalPort != updated.LocalPort
            || rule.RemotePort != updated.RemotePort
            || rule.UseHttps != updated.UseHttps;

        rule.Name = updated.Name;
        rule.LocalPort = updated.LocalPort;
        rule.RemotePort = updated.RemotePort;
        rule.UseHttps = updated.UseHttps;
        rule.Enabled = updated.Enabled;
        SaveConfigSafe();

        if (wasRunning && (!rule.Enabled || mappingChanged))
            await _tunnel.DisconnectRuleAsync(rule.Id, "Reconfiguring rule…");

        if (rule.Enabled && (wasRunning || _tunnel.AnyRunningOrBusy) && (_config.Profile.UseAgent || !string.IsNullOrWhiteSpace(GetDisplayBridgeHost())))
            await _tunnel.ConnectRuleAsync(_config.Profile, GetDisplayBridgeHost(), rule, _config.Bridge.AutoReconnect);

        RefreshBridgeUi();
        RenderRemotePortScanResults();
    }

    private async Task DeletePortForwardAsync(PortForwardRule rule)
    {
        await _tunnel.RemoveRuleAsync(rule.Id);
        _config.Bridge.Forwards.RemoveAll(r => r.Id.Equals(rule.Id, StringComparison.OrdinalIgnoreCase));
        SaveConfigSafe();
        RefreshBridgeUi();
        RenderRemotePortScanResults();
    }

    private int SuggestNextFreePort(int preferred)
    {
        int candidate = preferred;
        var used = _config.Bridge.Forwards.Select(f => f.LocalPort).ToHashSet();
        if (!used.Contains(candidate)) return candidate;
        foreach (int common in new[] { 8000, 8188, 8090, 11434, 3000, 7860, 8080 })
        {
            if (!used.Contains(common)) return common;
        }
        while (used.Contains(candidate) && candidate < 65000) candidate++;
        return candidate;
    }

    // -------------------------------------------------------------------------
    // Non-Hardcoded Auto-Scan Remote Listening Ports Drawer
    // -------------------------------------------------------------------------

    private async void OnScanRemotePortsClick(object sender, RoutedEventArgs e)
    {
        if (RemotePortScanPanel.Visibility == Visibility.Visible && _scannedRemotePorts.Count > 0 && !_isScanningPorts)
        {
            RemotePortScanPanel.Visibility = Visibility.Collapsed;
            return;
        }

        RemotePortScanPanel.Visibility = Visibility.Visible;
        await RunRemotePortScanAsync();
    }

    private async void OnRescanRemotePortsClick(object sender, RoutedEventArgs e)
    {
        if (RemotePortScanPanel.Visibility != Visibility.Visible) return;
        await RunRemotePortScanAsync();
    }

    private void OnHidePortScanClick(object sender, RoutedEventArgs e)
        => RemotePortScanPanel.Visibility = Visibility.Collapsed;

    private async Task RunRemotePortScanAsync()
    {
        if (_isScanningPorts || _demoMode) return;
        if (!_config.Profile.IsControlConfigured && string.IsNullOrWhiteSpace(GetDisplayBridgeHost()))
        {
            ShowBanner(BannerKind.Warning, "Host required", "Pair with PC Control Agent or configure an SSH host before scanning remote ports.");
            return;
        }

        _isScanningPorts = true;
        ScanRemotePortsBtn.IsEnabled = false;
        RemotePortScanTitle.Text = _config.Profile.UseAgent
            ? "Scanning non-system ports via Agent…"
            : "Scanning non-system ports over SSH…";
        RemotePortScanResultsPanel.Children.Clear();
        RemotePortScanResultsPanel.Children.Add(new TextBlock
        {
            Text = "Inspecting remote TCP listeners, process metadata & local HTTP/LLM headers…",
            FontSize = 11,
            Foreground = GetBrush("TextSecondaryBrush"),
            Margin = new Thickness(2, 4, 2, 4)
        });

        try
        {
            PcProfile scanProfile = _config.Profile.UseAgent
                ? _config.Profile
                : new PcProfile
                {
                    SshHost = !string.IsNullOrWhiteSpace(GetDisplayBridgeHost()) ? GetDisplayBridgeHost() : _config.Profile.SshHost,
                    HostIp = _config.Profile.HostIp,
                    SshUsername = _config.Profile.SshUsername,
                    SshPort = _config.Profile.SshPort,
                    OsKind = _config.Profile.OsKind,
                    RuntimeDetectedOs = _config.Profile.RuntimeDetectedOs,
                    ConnectionMode = _config.Profile.ConnectionMode,
                    Agent = _config.Profile.Agent
                };

            bool includeHigh = IncludeHighPortsCheck.IsChecked == true;
            var res = await _servicesController.ScanRemoteListeningPortsAsync(scanProfile, includeHigh, _windowCts.Token);
            if (!res.Success)
            {
                RemotePortScanTitle.Text = "Auto-Scan Failed";
                RemotePortScanResultsPanel.Children.Clear();
                ShowBanner(BannerKind.Error, "Port auto-scan failed", res.Message);
                return;
            }

            _scannedRemotePorts = res.Ports;
            RemotePortScanTitle.Text = $"Discovered Remote Ports ({_scannedRemotePorts.Count})";
            AppendLog(new LogEntry(DateTime.Now, LogLevel.Success, "Scanner", res.Message));
            RenderRemotePortScanResults();
        }
        catch (OperationCanceledException) { }
        finally
        {
            _isScanningPorts = false;
            ScanRemotePortsBtn.IsEnabled = true;
        }
    }

    private void RenderRemotePortScanResults()
    {
        RemotePortScanResultsPanel.Children.Clear();
        if (_scannedRemotePorts.Count == 0)
        {
            RemotePortScanResultsPanel.Children.Add(new TextBlock
            {
                Text = "No non-system listening ports found right now. Start your app/server on the remote PC and click Rescan (or check 49152+).",
                FontSize = 11,
                Foreground = GetBrush("TextSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(2, 4, 2, 2)
            });
            return;
        }

        foreach (var item in _scannedRemotePorts)
        {
            bool alreadyAdded = _config.Bridge.Forwards.Any(f => f.RemotePort == item.Port);
            var (protoBg, protoFg) = item.Protocol switch
            {
                "LLM API" => (GetBrush("OnlineBgBrush"), GetBrush("OnlineAccentBrush")),
                "HTTPS" => (GetBrush("SleepBgBrush"), GetBrush("SleepAccentBrush")),
                "HTTP" => (GetBrush("ChipFillBrush"), GetBrush("ChipTextBrush")),
                _ => (GetBrush("OfflineBgBrush"), GetBrush("OfflineAccentBrush"))
            };

            var rowBox = new Border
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
            var head = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            head.Children.Add(new TextBlock
            {
                Text = $":{item.Port}",
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 12,
                FontWeight = FontWeights.Bold,
                Foreground = GetBrush("ChipTextBrush"),
                VerticalAlignment = VerticalAlignment.Center
            });
            head.Children.Add(new TextBlock
            {
                Text = $"  {item.SuggestedName}",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = GetBrush("TextPrimaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            head.Children.Add(new Border
            {
                Margin = new Thickness(7, 0, 0, 0),
                Padding = new Thickness(6, 1.5, 6, 1.5),
                CornerRadius = new CornerRadius(6),
                Background = protoBg,
                Child = new TextBlock { Text = item.Protocol, FontSize = 9.5, FontWeight = FontWeights.SemiBold, Foreground = protoFg }
            });
            stack.Children.Add(head);

            string scope = item.LoopbackOnly ? "127.0.0.1" : item.BindAddress;
            string meta = $"{scope} · {item.Detail}";
            stack.Children.Add(new TextBlock
            {
                Text = meta,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 10,
                Foreground = GetBrush("TextSecondaryBrush"),
                Margin = new Thickness(0, 2, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            Grid.SetColumn(stack, 0);
            g.Children.Add(stack);

            var addBtn = new Button
            {
                Style = (Style)Application.Current.Resources["SecondaryButton"],
                Padding = new Thickness(9, 4, 9, 4),
                Content = alreadyAdded ? "Added" : "+ Add",
                IsEnabled = !alreadyAdded,
                VerticalAlignment = VerticalAlignment.Center
            };
            var captured = item;
            addBtn.Click += async (_, _) => await AddDiscoveredPortAsync(captured);
            Grid.SetColumn(addBtn, 1);
            g.Children.Add(addBtn);

            rowBox.Child = g;
            RemotePortScanResultsPanel.Children.Add(rowBox);
        }
    }

    private async Task AddDiscoveredPortAsync(DiscoveredRemotePort port)
    {
        int localPort = port.Port >= 1024 && SshTunnelService.FindLocalPortConflict(_config.Bridge.Forwards, port.Port) is null
            ? port.Port
            : SuggestNextFreePort(Math.Max(1024, port.Port));

        var rule = new PortForwardRule
        {
            Name = string.IsNullOrWhiteSpace(port.SuggestedName) ? $"Port {port.Port}" : port.SuggestedName.Trim(),
            LocalPort = localPort,
            RemotePort = port.Port,
            UseHttps = port.UseHttps || port.Protocol.Equals("HTTPS", StringComparison.OrdinalIgnoreCase),
            Enabled = true
        };

        _config.Bridge.Forwards.Add(rule);
        SaveConfigSafe();
        RefreshBridgeUi();
        RenderRemotePortScanResults();

        if (_tunnel.AnyRunningOrBusy && (_config.Profile.UseAgent || !string.IsNullOrWhiteSpace(GetDisplayBridgeHost())))
            await _tunnel.ConnectRuleAsync(_config.Profile, GetDisplayBridgeHost(), rule, _config.Bridge.AutoReconnect);

        string schemeTag = rule.UseHttps ? "HTTPS · " : "";
        ShowBanner(BannerKind.Success, $"Added '{rule.Name}' ({schemeTag}{rule.RouteLabel}).");
    }

    private void SyncHomeBridgeCard(
        BridgeState aggState,
        IReadOnlyDictionary<string, TunnelRuntimeState> states,
        int active,
        int ready,
        int busy,
        int total)
    {
        bool anyRunning = active > 0 || busy > 0;

        var (bgKey, borderKey, fgKey, badgeText) = aggState switch
        {
            BridgeState.Ready => ("OnlineBgBrush", "OnlineBorderBrush", "OnlineAccentBrush", active == 1 ? "Ready" : $"{active} Active"),
            BridgeState.TunnelOnly => ("ChipFillBrush", "NavPillActiveBorderBrush", "ChipTextBrush", $"{active} On"),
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
        HomeBridgeCard.BorderBrush = active > 0 ? GetBrush(borderKey) : GetBrush("CardBorderBrush");

        bool usingAgent = IsBridgeUsingAgentTransport();
        HomeBridgeTransportText.Text = GetBridgeTransportDisplayLabel();
        HomeBridgeTransportBadge.Background = GetBrush(usingAgent ? "OnlineBgBrush" : "ChipFillBrush");
        HomeBridgeTransportText.Foreground = GetBrush(usingAgent ? "OnlineAccentBrush" : "ChipTextBrush");

        var activeChips = _config.Bridge.Forwards
            .Where(f => states.TryGetValue(f.Id, out var st) && st.IsActive)
            .Select(f =>
            {
                var st = states[f.Id];
                string tag = !string.IsNullOrWhiteSpace(st.EndpointStatus?.ModelName)
                    ? $":{f.LocalPort} ({f.Name})"
                    : (f.IsRedirected ? $":{f.LocalPort}⇢:{f.RemotePort}" : $":{f.LocalPort} ({f.Name})");
                return tag;
            })
            .ToList();

        HomeBridgeSubText.Text = activeChips.Count > 0
            ? string.Join("  ·  ", activeChips)
            : $"{_config.Bridge.Forwards.Count(f => f.Enabled)} of {total} port rule(s) armed · 127.0.0.1";

        HomeBridgeToggleBtn.Content = anyRunning ? "All Off" : "Connect All";
        HomeBridgeToggleBtn.Background = anyRunning ? GetBrush("DangerBgBrush") : GetBrush("SecondaryBtnFillBrush");
        HomeBridgeToggleBtn.BorderBrush = anyRunning ? GetBrush("DangerBorderBrush") : GetBrush("SecondaryBtnBorderBrush");
        HomeBridgeToggleBtn.Foreground = anyRunning ? GetBrush("DangerAccentBrush") : GetBrush("TextPrimaryBrush");
    }

    private void UpdateBridgeUptimeText()
    {
        var states = GetCurrentTunnelStates();
        int active = states.Values.Count(s => s.IsActive);
        int ready = states.Values.Count(s => s.State == BridgeState.Ready);
        DateTime? earliest = states.Values.Where(s => s.ConnectedSince.HasValue).Select(s => s.ConnectedSince!.Value).OrderBy(d => d).FirstOrDefault();
        if (active == 0 || earliest is null || earliest == default) return;

        TimeSpan up = DateTime.Now - earliest.Value;
        string upStr = up.TotalHours >= 1
            ? $"{(int)up.TotalHours:D2}:{up.Minutes:D2}:{up.Seconds:D2}"
            : $"{up.Minutes:D2}:{up.Seconds:D2}";
        BridgeMetaText.Text = $"{GetBridgeTransportDisplayLabel()}  •  {ready}/{active} ready  •  Uptime {upStr}";
    }

    private void StartBridgeSpin() => _bridgeSpinStoryboard.Begin(this, isControllable: true);

    private void StopBridgeSpin()
    {
        _bridgeSpinStoryboard.Stop(this);
        BridgeSpinTransform.Angle = 0;
    }

    private void PersistBridgeSettings()
    {
        _config.Bridge.SshHost = GetDisplayBridgeHost();
        _config.Bridge.AutoReconnect = AutoReconnectCheck.IsChecked == true;
        _config.Bridge.AutoConnectOnOnline = AutoConnectOnOnlineCheck.IsChecked == true;
        _config.Bridge.AutoConnectOnLaunch = AutoConnectCheck.IsChecked == true;

        _suppressInputEvents = true;
        SettingsAutoConnectOnOnlineCheck.IsChecked = _config.Bridge.AutoConnectOnOnline;
        _suppressInputEvents = false;

        SaveConfigSafe();
    }

    private void OpenUrlInBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowBanner(BannerKind.Error, "Failed to open browser", ex.Message);
        }
    }

    private void OnBridgeHostPickerClick(object sender, RoutedEventArgs e)
        => ToggleSshHostPopup(BridgeHostPopup, BridgeHostPickerItems, entry =>
        {
            BridgeHostBox.Text = entry.Alias;
            PersistBridgeSettings();
            RefreshBridgeUi();
        });

    private void OnNumericPreviewTextInput(object sender, TextCompositionEventArgs e)
        => e.Handled = !e.Text.All(char.IsDigit);

    private void OnBridgeInputChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressInputEvents) return;
        PersistBridgeSettings();
        RefreshBridgeUi();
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
        AutoSwitchDualBootCheck.IsChecked = _config.AutoSwitchDualBoot;
        SettingsAutoConnectOnOnlineCheck.IsChecked = _config.Bridge.AutoConnectOnOnline;
        AutoKeepAwakeOnWakeCheck.IsChecked = _config.KeepAwake.AutoKeepAwakeOnWake;
        AutoKeepAwakeWithBridgeCheck.IsChecked = _config.KeepAwake.AutoKeepAwakeWithBridge;
        UnloadVramBeforeLinuxSleepCheck.IsChecked = _config.KeepAwake.UnloadVramBeforeLinuxSleep;
        ConfirmShutdownCheck.IsChecked = p.ConfirmShutdown;
        StartWithWindowsCheck.IsChecked = _config.StartWithWindows;
    }

    private void OnDualBootAndBridgePrefsChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressInputEvents || _demoMode) return;
        _config.AutoSwitchDualBoot = AutoSwitchDualBootCheck.IsChecked == true;
        _config.Bridge.AutoConnectOnOnline = SettingsAutoConnectOnOnlineCheck.IsChecked == true;

        _suppressInputEvents = true;
        AutoConnectOnOnlineCheck.IsChecked = _config.Bridge.AutoConnectOnOnline;
        _suppressInputEvents = false;

        SaveConfigSafe();
    }

    private void OnKeepAwakePrefsChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressInputEvents || _demoMode) return;
        _config.KeepAwake.AutoKeepAwakeOnWake = AutoKeepAwakeOnWakeCheck.IsChecked == true;
        _config.KeepAwake.AutoKeepAwakeWithBridge = AutoKeepAwakeWithBridgeCheck.IsChecked == true;
        _config.KeepAwake.UnloadVramBeforeLinuxSleep = UnloadVramBeforeLinuxSleepCheck.IsChecked == true;
        SaveConfigSafe();
        _ = SyncKeepAwakeAsync();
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
        _config.AutoSwitchDualBoot = AutoSwitchDualBootCheck.IsChecked == true;
        _config.Bridge.AutoConnectOnOnline = SettingsAutoConnectOnOnlineCheck.IsChecked == true;
        _config.KeepAwake.AutoKeepAwakeOnWake = AutoKeepAwakeOnWakeCheck.IsChecked == true;
        _config.KeepAwake.AutoKeepAwakeWithBridge = AutoKeepAwakeWithBridgeCheck.IsChecked == true;

        if ((string.IsNullOrWhiteSpace(_config.Bridge.SshHost) || _config.Bridge.SshHost == prevSshHost) &&
            !string.IsNullOrWhiteSpace(p.EffectiveSshTarget))
        {
            _config.Bridge.SshHost = p.EffectiveSshTarget;
            _suppressInputEvents = true;
            BridgeHostBox.Text = _config.Bridge.SshHost;
            _suppressInputEvents = false;
            RefreshBridgeUi();
        }

        SaveConfigSafe();
        PopulateSettingsInputs();
        ApplyProfileToUi();
        RefreshHostSwitcherButton();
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
        var probeProfile = new PcProfile
        {
            SshHost = string.IsNullOrWhiteSpace(SetSshHostBox.Text) ? _config.Profile.SshHost : SetSshHostBox.Text.Trim(),
            HostIp = string.IsNullOrWhiteSpace(SetHostIpBox.Text) ? _config.Profile.HostIp : SetHostIpBox.Text.Trim(),
            SshUsername = string.IsNullOrWhiteSpace(SetSshUserBox.Text) ? _config.Profile.SshUsername : SetSshUserBox.Text.Trim(),
            SshPort = int.TryParse(SetSshPortBox.Text.Trim(), out int p) && p is > 0 and <= 65535 ? p : _config.Profile.SshPort,
            OsKind = _config.Profile.OsKind,
            RuntimeDetectedOs = _config.Profile.RuntimeDetectedOs,
            ConnectionMode = _config.Profile.ConnectionMode,
            Agent = _config.Profile.Agent
        };

        if (!probeProfile.IsControlConfigured)
        {
            ShowBanner(BannerKind.Warning, "Pair an Agent or enter your SSH Host Alias (or IP + Username) first.");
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
        if (_config.Profile.IsWakeConfigured || !_config.Profile.IsControlConfigured) return;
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
    // Agent Diagnostics, One-Click SSH Auto-Setup & Remote Authorized Keys
    // -------------------------------------------------------------------------

    private async void OnTestAgentClick(object sender, RoutedEventArgs e)
    {
        if (_demoMode) return;
        TestAgentBtn.IsEnabled = false;
        try
        {
            CommandResult res = await _powerController.TestAgentConnectionAsync(_config.Profile, _windowCts.Token);
            ShowBanner(res.Success ? BannerKind.Success : BannerKind.Error, res.Message, res.Detail);
            AppendLog(new LogEntry(DateTime.Now, res.Success ? LogLevel.Success : LogLevel.Error, "Agent", res.Message));
        }
        finally
        {
            TestAgentBtn.IsEnabled = _config.Profile.IsAgentPaired;
        }
    }

    private async void OnAutoSetupSshFromSettingsClick(object sender, RoutedEventArgs e)
    {
        if (_demoMode) return;
        if (!_config.Profile.IsAgentPaired)
        {
            ShowBanner(BannerKind.Warning, "Pair Agent first", "Pair this PC with PC Control Agent before running one-click SSH setup.");
            return;
        }

        AutoSetupSshSettingsBtn.IsEnabled = false;
        AutoSetupSshSettingsBtnText.Text = "Setting up SSH…";
        try
        {
            CommandResult res = await AgentClient.Shared.AutoConfigureLocalSshAsync(
                _config.Profile,
                preferredAlias: string.IsNullOrWhiteSpace(SetSshHostBox.Text) ? null : SetSshHostBox.Text.Trim(),
                ct: _windowCts.Token);

            if (res.Success)
            {
                if (string.IsNullOrWhiteSpace(_config.Bridge.SshHost) && !string.IsNullOrWhiteSpace(_config.Profile.SshHost))
                    _config.Bridge.SshHost = _config.Profile.SshHost;
                SaveConfigSafe();
                _suppressInputEvents = true;
                PopulateSettingsInputs();
                PopulateBridgeInputs();
                _suppressInputEvents = false;
                ApplyProfileToUi();
                RefreshBridgeUi();
            }

            ShowBanner(res.Success ? BannerKind.Success : BannerKind.Error, res.Message, res.Detail);
            AppendLog(new LogEntry(DateTime.Now, res.Success ? LogLevel.Success : LogLevel.Error, "SSH",
                string.IsNullOrWhiteSpace(res.Detail) ? res.Message : $"{res.Message} {res.Detail}"));
        }
        finally
        {
            AutoSetupSshSettingsBtn.IsEnabled = _config.Profile.IsAgentPaired;
            AutoSetupSshSettingsBtnText.Text = "Auto-Setup SSH";
        }
    }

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
            PopulateDisplayOptions();
            _suppressInputEvents = false;

            ApplyProfileToUi();
            RefreshWindowTheme();
            ShowBanner(BannerKind.Success, $"Imported config for '{_config.Profile.DisplayName}'.",
                $"{_config.WindowsServices.Count} Windows service(s), {_config.ScriptServices.Count} app launcher(s), {_config.Bridge.Forwards.Count} port forward(s).");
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
