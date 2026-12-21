using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PcControlDesktop.Models;
using PcControlDesktop.Services;

namespace PcControlDesktop;

public partial class MainWindow
{
    private bool _showSshActionShortcuts;
    private SshConfigService.SshHostEntry? _dualBootOfferEntry;
    private string? _dualBootOfferHostId;

    // =========================================================================
    // MULTI-HOST SWITCHER (FOOTER POPUP + ~/.SSH/CONFIG AUTO-DISCOVERY)
    // =========================================================================

    private void RefreshHostSwitcherButton()
    {
        var p = _config.Profile;
        RemoteOsKind os = p.EffectiveOsKind;

        HostSwitcherLabel.Text = string.IsNullOrWhiteSpace(p.DisplayName) ? "Remote Host" : p.DisplayName;
        HostSwitcherAliasTag.Text = !string.IsNullOrWhiteSpace(p.SshHost) &&
                                    !p.SshHost.Equals(p.DisplayName, StringComparison.OrdinalIgnoreCase)
            ? p.SshHost
            : string.Empty;

        HostSwitcherOsGlyph.Text = os == RemoteOsKind.Linux ? "\uE756" : "\uE7F4";
        HostSwitcherDot.Fill = _pcState switch
        {
            PcState.Online => GetBrush("OnlineAccentBrush"),
            PcState.Booting or PcState.Checking => GetBrush("BootingAccentBrush"),
            PcState.Offline => GetBrush("OfflineAccentBrush"),
            _ => GetBrush("TextMutedBrush")
        };

        TitleBarOsBadgeText.Text = os switch
        {
            RemoteOsKind.Linux => "Linux · SSH",
            RemoteOsKind.Windows => "Windows · SSH",
            _ => "LAN · SSH"
        };

        UpdateOsPlatformButtons();
        DeleteHostBtn.IsEnabled = _config.Hosts.Count > 1;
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

    private void OnOsPlatformSelectClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !Enum.TryParse<RemoteOsKind>(tag, out var kind))
            return;

        _config.Profile.OsKind = kind;
        PowerController.ClearOsCache(_config.Profile.EffectiveSshTarget);
        SaveConfigSafe();
        RefreshHostSwitcherButton();
        RenderDisplayUi();
        RenderSleepGuardUi();
        UpdateServicesSubTabStyles();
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

        foreach (var ws in _config.Hosts)
        {
            bool isActive = ws.Id.Equals(_config.ActiveHostId, StringComparison.OrdinalIgnoreCase);
            var os = ws.Profile.EffectiveOsKind;
            string osTag = os == RemoteOsKind.Linux ? "Linux" : (os == RemoteOsKind.Windows ? "Win" : "Auto");
            string sub = string.Join(" · ", new[] { ws.Profile.SshHost, ws.Profile.HostIp }.Where(s => !string.IsNullOrWhiteSpace(s)));

            var btn = new Button
            {
                Style = (Style)Application.Current.Resources["TrayMenuItemStyle"],
                Padding = new Thickness(8, 6, 8, 6),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Background = isActive ? GetBrush("NavPillActiveBgBrush") : Brushes.Transparent
            };

            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var glyph = new TextBlock
            {
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                Text = os == RemoteOsKind.Linux ? "\uE756" : "\uE7F4",
                FontSize = 13,
                Foreground = isActive ? GetBrush("OnlineAccentBrush") : GetBrush("TextSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 9, 0)
            };
            Grid.SetColumn(glyph, 0);
            row.Children.Add(glyph);

            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            var titleLine = new StackPanel { Orientation = Orientation.Horizontal };
            titleLine.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(ws.Profile.DisplayName) ? "Remote Host" : ws.Profile.DisplayName,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = GetBrush("TextPrimaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            titleLine.Children.Add(CreateStatusPill(
                os == RemoteOsKind.Linux ? GetBrush("SleepBgBrush") : GetBrush("ChipFillBrush"),
                os == RemoteOsKind.Linux ? GetBrush("SleepAccentBrush") : GetBrush("ChipTextBrush"),
                osTag,
                marginLeft: 6));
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
                    await SwitchActiveHostAsync(capturedId);
            };
            HostSwitcherSavedPanel.Children.Add(btn);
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
        _config.RemoveHost(_config.ActiveHostId);
        SaveConfigSafe();
        ApplySwitchedHostUi();
        ShowBanner(BannerKind.Info, $"Removed '{name}'.", $"Active host is now '{_config.Profile.DisplayName}'.");
        _ = RefreshPowerStatusAsync(quiet: false, alsoRefreshServices: true);
    }

    private async Task SwitchActiveHostAsync(string hostId)
    {
        if (_demoMode)
        {
            _config.SwitchToHost(hostId);
            ApplySwitchedHostUi();
            return;
        }

        await PrepareForHostSwitchAsync();
        if (!_config.SwitchToHost(hostId)) return;
        SaveConfigSafe();
        ApplySwitchedHostUi();
        ShowBanner(BannerKind.Info, $"Switched to {_config.Profile.DisplayName}");
        _ = RefreshPowerStatusAsync(quiet: false, alsoRefreshServices: true);
    }

    private async Task SwitchToSshConfigEntryAsync(SshConfigService.SshHostEntry entry, RemoteOsKind osHint = RemoteOsKind.Auto)
    {
        if (_demoMode) return;
        await PrepareForHostSwitchAsync();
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
        _dualBootOfferEntry = null;
        _dualBootOfferHostId = null;

        _manualKeepAwake = false;
        _wakeKeepAwake = false;
        _bridgeKeepAwakeMuted = false;
        if (_keepAwake.IsRequested)
            await _keepAwake.StopAsync("Host switched.", releaseRemote: false);

        if (_tunnel.AnyRunningOrBusy)
            await _tunnel.DisconnectAllAsync("Closed SSH tunnels while switching host.");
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
        _servicesLoadedOnce = false;
        _displayLoadedOnce = false;
        _sleepPolicyLoadedOnce = false;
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

    private bool HandleDualBootMismatchIfDetected(ProbeResult probe)
    {
        if (probe.BannerOs == RemoteOsKind.Auto ||
            _config.Profile.OsKind == RemoteOsKind.Auto ||
            _config.Profile.OsKind == probe.BannerOs)
        {
            _dualBootOfferEntry = null;
            _dualBootOfferHostId = null;
            return false;
        }

        string osLabel = probe.BannerOs == RemoteOsKind.Linux ? "Linux / Ubuntu" : "Windows";
        string ip = _config.Profile.HostIp;

        // Look for a saved sibling host on the same IP matching the booted OS
        var savedSibling = _config.Hosts.FirstOrDefault(h =>
            !h.Id.Equals(_config.ActiveHostId, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(ip) &&
            h.Profile.HostIp.Equals(ip, StringComparison.OrdinalIgnoreCase) &&
            (h.Profile.OsKind == probe.BannerOs || h.Profile.OsKind == RemoteOsKind.Auto));

        _dualBootOfferHostId = savedSibling?.Id;
        _dualBootOfferEntry = savedSibling is null
            ? SshConfigService.DiscoverPrimaryHosts(includeActionShortcuts: false)
                .FirstOrDefault(e =>
                    !e.Alias.Equals(_config.Profile.SshHost, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(ip) &&
                    string.Equals(e.HostName, ip, StringComparison.OrdinalIgnoreCase))
            : null;

        SetupCalloutCard.Visibility = Visibility.Visible;
        SetupCalloutTitle.Text = $"{osLabel} is currently booted on {ip}";
        if (savedSibling is not null)
        {
            SetupCalloutBody.Text = $"This IP is responding as {osLabel} instead of {_config.Profile.OsKind}. Switch to your saved '{savedSibling.Profile.DisplayName}' workspace?";
            SetupCalloutBtn.Content = $"Switch to {savedSibling.Profile.DisplayName}";
            SetupCalloutBtn.Tag = "switchdualboot";
        }
        else if (_dualBootOfferEntry is not null)
        {
            SetupCalloutBody.Text = $"Found SSH alias '{_dualBootOfferEntry.Alias}' pointing to {ip}. Switch now?";
            SetupCalloutBtn.Content = $"Switch to {_dualBootOfferEntry.Alias}";
            SetupCalloutBtn.Tag = "switchdualboot";
        }
        else
        {
            SetupCalloutBody.Text = $"This IP is responding as {osLabel}. Use the host switcher below or pick the matching SSH alias in Settings.";
            SetupCalloutBtn.Content = "Open Settings";
            SetupCalloutBtn.Tag = "settings";
        }

        return true;
    }

    private async void OnRebootToWindowsClick(object sender, RoutedEventArgs e)
    {
        if (_demoMode || _isPowerBusy || _sleepPolicy is null || string.IsNullOrWhiteSpace(_sleepPolicy.DualBootTargetEntry))
            return;

        string targetEntry = _sleepPolicy.DualBootTargetEntry;
        if (_config.Profile.ConfirmShutdown)
        {
            var ans = MessageBox.Show(
                this,
                $"Reboot {_config.Profile.DisplayName} into:\n\n{targetEntry}\n\nRuns grub-reboot + systemctl reboot.",
                "Reboot to Windows",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question,
                MessageBoxResult.No);
            if (ans != MessageBoxResult.Yes) return;
        }

        await RunBusyPowerActionAsync("Rebooting to Win…", showBootTracker: false, async ct =>
        {
            Task keepAwakeTask = ReleaseKeepAwakeForPowerTransitionAsync("Released Keep-Awake before dual-boot reboot.", releaseRemote: false);
            Task tunnelTask = _tunnel.AnyRunningOrBusy
                ? _tunnel.DisconnectAllAsync("Closed SSH tunnels before dual-boot reboot.")
                : Task.CompletedTask;
            await Task.WhenAll(keepAwakeTask, tunnelTask);

            PowerBusyText.Text = $"Setting GRUB next boot to '{targetEntry}'…";
            var res = await _powerController.RebootToBootEntryAsync(_config.Profile, targetEntry, ct);
            if (!res.Success)
            {
                ShowBanner(BannerKind.Error, "Dual-boot reboot failed", res.Message);
                return;
            }

            AppendLog(new LogEntry(DateTime.Now, LogLevel.Success, "Power", res.Message));
            PowerBusyText.Text = "Rebooting — waiting for host to go offline…";
            _ = await WaitForOfflineAsync(28, ct);
            _pcState = PcState.Booting;
            ApplyPowerStateVisuals();

            var sw = System.Diagnostics.Stopwatch.StartNew();
            int timeoutSec = Math.Max(45, _config.Profile.WakeTimeoutSeconds) + 30;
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
                    if (probe.BannerOs == RemoteOsKind.Windows)
                    {
                        var winSibling = _config.Hosts.FirstOrDefault(h =>
                            !h.Id.Equals(_config.ActiveHostId, StringComparison.OrdinalIgnoreCase) &&
                            h.Profile.HostIp.Equals(_config.Profile.HostIp, StringComparison.OrdinalIgnoreCase) &&
                            h.Profile.OsKind == RemoteOsKind.Windows);
                        if (winSibling is not null)
                        {
                            await SwitchActiveHostAsync(winSibling.Id);
                            ShowBanner(BannerKind.Success, $"Windows booted — switched to {winSibling.Profile.DisplayName}!");
                            return;
                        }
                        HandleDualBootMismatchIfDetected(probe);
                    }
                    ShowBanner(BannerKind.Success, "Host is back online!", $"Returned in {(int)sw.Elapsed.TotalSeconds}s.");
                    return;
                }
                PowerBusyText.Text = $"Waiting for Windows to boot… {(int)sw.Elapsed.TotalSeconds}s";
            }

            ShowBanner(BannerKind.Info, "Reboot command sent", "Still waiting for SSH to come back online.");
        });
    }
}
