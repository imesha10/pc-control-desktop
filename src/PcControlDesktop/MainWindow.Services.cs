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
    private void OnServicesSubTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out int idx))
            SwitchServicesSubTab(idx);
    }

    private void SwitchServicesSubTab(int index)
    {
        _servicesSubTab = index;
        WinServicesSubPanel.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        ScriptServicesSubPanel.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        UpdateServicesSubTabStyles();
    }

    private void UpdateServicesSubTabStyles()
    {
        bool isLinux = _config.Profile.IsLinux;
        string svcLabel = isLinux ? "Systemd Services" : "Windows Services";
        string via = _config.Profile.UseAgent ? "via Agent TLS 1.3" : "over SSH";
        ServicesSubtitleText.Text = isLinux
            ? $"Manage systemd services and local AI/app servers {via}"
            : $"Manage Windows services and local AI/app servers {via}";
        SubTabWinText.Text = $"{svcLabel} ({_config.WindowsServices.Count})";
        SubTabAppsText.Text = $"Apps & Scripts ({_config.ScriptServices.Count})";

        SubTabWinBtn.Background = _servicesSubTab == 0 ? GetBrush("NavPillActiveBgBrush") : Brushes.Transparent;
        SubTabWinBtn.BorderBrush = _servicesSubTab == 0 ? GetBrush("NavPillActiveBorderBrush") : Brushes.Transparent;
        SubTabWinBtn.Foreground = _servicesSubTab == 0 ? GetBrush("TextPrimaryBrush") : GetBrush("TextSecondaryBrush");

        SubTabAppsBtn.Background = _servicesSubTab == 1 ? GetBrush("NavPillActiveBgBrush") : Brushes.Transparent;
        SubTabAppsBtn.BorderBrush = _servicesSubTab == 1 ? GetBrush("NavPillActiveBorderBrush") : Brushes.Transparent;
        SubTabAppsBtn.Foreground = _servicesSubTab == 1 ? GetBrush("TextPrimaryBrush") : GetBrush("TextSecondaryBrush");
    }

    private async void OnRefreshServicesClick(object sender, RoutedEventArgs e)
        => await RefreshAllServicesAsync(quiet: false);

    private async Task RefreshAllServicesAsync(bool quiet)
    {
        if (_isServicesBusy || !_config.Profile.IsControlConfigured)
        {
            if (!quiet && !_config.Profile.IsControlConfigured)
                ShowBanner(BannerKind.Warning, "Host not configured", "Pair with PC Control Agent or configure SSH in Settings first.");
            return;
        }

        _isServicesBusy = true;
        RefreshServicesBtn.IsEnabled = false;
        string? firstErr = null;

        try
        {
            if (_config.WindowsServices.Count > 0)
            {
                var winRes = await _servicesController.GetWindowsServicesStatusAsync(
                    _config.Profile, _config.WindowsServices, _windowCts.Token);
                if (winRes.Success)
                    _winStatuses = winRes.Services.ToDictionary(s => s.RequestedName, s => s, StringComparer.OrdinalIgnoreCase);
                else
                    firstErr = winRes.Message;
            }

            if (_config.ScriptServices.Count > 0)
            {
                var scRes = await _servicesController.GetScriptServicesStatusAsync(
                    _config.Profile, _config.ScriptServices, _windowCts.Token);
                if (scRes.Success)
                {
                    _scriptStatuses = scRes.Scripts.ToDictionary(s => s.Id, s => s, StringComparer.OrdinalIgnoreCase);

                    // Auto-select first discovered script and sync any @pccontrol script options
                    bool updatedSelection = false;
                    foreach (var sc in _config.ScriptServices)
                    {
                        if (_scriptStatuses.TryGetValue(sc.Id, out var live))
                        {
                            if (string.IsNullOrWhiteSpace(sc.SelectedScript) && live.DiscoveredScripts.Count > 0)
                            {
                                sc.SelectedScript = live.DiscoveredScripts[0];
                                updatedSelection = true;
                            }

                            if (ScriptOptionParser.SyncDetectedOptions(sc, live))
                                updatedSelection = true;

                            if (live.Running && sc.DetectedOptions.Count > 0)
                            {
                                if (!_scriptSessionOptionBaselines.ContainsKey(sc.Id))
                                {
                                    var baseline = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                                    foreach (var opt in sc.DetectedOptions)
                                    {
                                        baseline[opt.Name] = ScriptOptionParser.TryInferRunningOptionValue(opt, live)
                                            ?? ScriptOptionParser.GetEffectiveOptionValue(sc, opt);
                                    }
                                    _scriptSessionOptionBaselines[sc.Id] = baseline;
                                }
                            }
                            else
                            {
                                _scriptSessionOptionBaselines.Remove(sc.Id);
                            }
                        }
                    }
                    if (updatedSelection) SaveConfigSafe();
                }
                else
                {
                    firstErr ??= scRes.Message;
                }
            }

            _servicesLoadedOnce = true;

            if (!quiet)
            {
                if (firstErr is not null)
                    ShowBanner(BannerKind.Error, "Service refresh failed", firstErr);
                else
                    ShowBanner(BannerKind.Success, $"Refreshed {_config.WindowsServices.Count + _config.ScriptServices.Count} service(s).");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!quiet) ShowBanner(BannerKind.Error, "Error refreshing services", ex.Message);
        }
        finally
        {
            _isServicesBusy = false;
            RefreshServicesBtn.IsEnabled = true;
            UpdateServicesSubTabStyles();
            RenderPinnedServicesOnHome();
            RenderWindowsServiceCards();
            RenderScriptServiceCards();
        }
    }

    // -------------------------------------------------------------------------
    // Pinned Services Quick Glance (Rendered on Power Home Page)
    // -------------------------------------------------------------------------

    private void RenderPinnedServicesOnHome()
    {
        PinnedServicesListPanel.Children.Clear();

        var pinnedWin = _config.WindowsServices.Where(w => w.PinnedToHome).ToList();
        var pinnedScripts = _config.ScriptServices.Where(s => s.PinnedToHome).ToList();

        if (pinnedWin.Count == 0 && pinnedScripts.Count == 0)
        {
            PinnedServicesSection.Visibility = Visibility.Collapsed;
            return;
        }

        PinnedServicesSection.Visibility = Visibility.Visible;
        int total = pinnedWin.Count + pinnedScripts.Count;
        int idx = 0;

        foreach (var svc in pinnedWin)
        {
            _winStatuses.TryGetValue(svc.ServiceName, out var live);
            bool running = live?.IsRunning == true;
            var (pillBg, pillFg, pillText) = ResolveWinBadge(live);
            string sub = live is not null ? $"{live.ActualName} · {live.StartType}" : svc.ServiceName;

            PinnedServicesListPanel.Children.Add(BuildPinnedRow(
                iconGlyph: "\uE9E9",
                title: svc.EffectiveLabel,
                subtitle: sub,
                pillBg: pillBg,
                pillFg: pillFg,
                pillText: pillText,
                isRunning: running,
                enabled: !_isServicesBusy && !_isPowerBusy && _config.Profile.IsControlConfigured,
                onToggle: () => _ = ToggleWindowsServiceAsync(svc, enable: !running),
                onOpenConsole: () => OpenConsolePopup(new ConsoleTargetRequest(
                    Key: $"svc:{svc.ServiceName}",
                    DisplayName: svc.EffectiveLabel,
                    WindowsServiceName: svc.ServiceName))));

            idx++;
            if (idx < total) PinnedServicesListPanel.Children.Add(CreateRowDivider());
        }

        foreach (var sc in pinnedScripts)
        {
            _scriptStatuses.TryGetValue(sc.Id, out var live);
            bool running = live?.Running == true;
            var (pillBg, pillFg, pillText) = ResolveScriptBadge(live);

            string sub;
            if (live is not null && !string.IsNullOrWhiteSpace(live.LoadedModel))
            {
                string ctx = live.ContextLength > 0 ? $" · {live.ContextLength / 1024}K ctx" : string.Empty;
                sub = $"{live.LoadedModel}{ctx}";
            }
            else if (!string.IsNullOrWhiteSpace(sc.SelectedScript))
            {
                sub = sc.SelectedScript;
            }
            else if (sc.DetectedOptions is { Count: > 0 })
            {
                var firstOpt = sc.DetectedOptions[0];
                string valLbl = firstOpt.FormatValueLabel(ScriptOptionParser.GetEffectiveOptionValue(sc, firstOpt));
                sub = $"{firstOpt.EffectiveLabel}: {valLbl}";
            }
            else
            {
                sub = sc.ProcessName;
            }

            UIElement? optionsPill = sc.DetectedOptions is { Count: > 0 }
                ? BuildScriptOptionsControl(sc, live, compact: true)
                : null;

            PinnedServicesListPanel.Children.Add(BuildPinnedRow(
                iconGlyph: !string.IsNullOrWhiteSpace(sc.LocalPropsUrl) ? "\uE734" : "\uE756",
                title: sc.DisplayName,
                subtitle: sub,
                pillBg: pillBg,
                pillFg: pillFg,
                pillText: pillText,
                isRunning: running,
                enabled: !_isServicesBusy && !_isPowerBusy && _config.Profile.IsControlConfigured,
                onToggle: () => _ = (running ? StopScriptAsync(sc) : StartScriptAsync(sc)),
                onOpenConsole: () => OpenConsolePopup(new ConsoleTargetRequest(
                    Key: $"script:{sc.Id}",
                    DisplayName: sc.DisplayName,
                    ScriptService: sc,
                    ProcessName: sc.ProcessName,
                    ProcessCommandMatch: sc.ProcessCommandMatch,
                    WorkingDirectory: sc.WorkingDirectory)),
                extraControl: optionsPill));

            idx++;
            if (idx < total) PinnedServicesListPanel.Children.Add(CreateRowDivider());
        }
    }

    private Grid BuildPinnedRow(
        string iconGlyph,
        string title,
        string subtitle,
        Brush pillBg,
        Brush pillFg,
        string pillText,
        bool isRunning,
        bool enabled,
        Action onToggle,
        Action onOpenConsole,
        UIElement? extraControl = null)
    {
        var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var iconBox = new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = new CornerRadius(9),
            Background = pillBg,
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                Text = iconGlyph,
                FontSize = 13.5,
                Foreground = pillFg,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        Grid.SetColumn(iconBox, 0);
        row.Children.Add(iconBox);

        var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = GetBrush("TextPrimaryBrush"),
            VerticalAlignment = VerticalAlignment.Center
        });
        titleRow.Children.Add(CreateStatusPill(pillBg, pillFg, pillText, marginLeft: 7));
        textStack.Children.Add(titleRow);

        textStack.Children.Add(new TextBlock
        {
            Text = subtitle,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 10.5,
            Foreground = GetBrush("TextSecondaryBrush"),
            Margin = new Thickness(0, 2, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        Grid.SetColumn(textStack, 1);
        row.Children.Add(textStack);

        if (extraControl is not null)
        {
            Grid.SetColumn(extraControl, 2);
            row.Children.Add(extraControl);
        }

        var consoleBtn = new Button
        {
            Style = (Style)Application.Current.Resources["SubtleButton"],
            Padding = new Thickness(6, 5, 6, 5),
            Margin = new Thickness(0, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = enabled,
            ToolTip = "Open live console popup (closing does not stop the app)",
            Content = new TextBlock
            {
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                Text = "\uE756",
                FontSize = 11.5,
                Foreground = isRunning ? GetBrush("ChipTextBrush") : GetBrush("TextSecondaryBrush")
            }
        };
        consoleBtn.Click += (_, _) => onOpenConsole();
        Grid.SetColumn(consoleBtn, 3);
        row.Children.Add(consoleBtn);

        var actionBtn = new Button
        {
            Style = (Style)Application.Current.Resources["SecondaryButton"],
            Padding = new Thickness(10, 5, 10, 5),
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = enabled,
            Background = isRunning ? GetBrush("DangerBgBrush") : GetBrush("OnlineBgBrush"),
            BorderBrush = isRunning ? GetBrush("DangerBorderBrush") : GetBrush("OnlineBorderBrush"),
            Foreground = isRunning ? GetBrush("DangerAccentBrush") : GetBrush("OnlineAccentBrush"),
            Content = isRunning ? "Stop" : "Start"
        };
        actionBtn.Click += (_, _) => onToggle();
        Grid.SetColumn(actionBtn, 4);
        row.Children.Add(actionBtn);

        return row;
    }

    // -------------------------------------------------------------------------
    // Windows Services Cards & Remote Browser
    // -------------------------------------------------------------------------

    private void RenderWindowsServiceCards()
    {
        WinServicesCardsPanel.Children.Clear();
        UpdateServicesSubTabStyles();

        if (_config.WindowsServices.Count == 0)
        {
            WinServicesCardsPanel.Children.Add(CreateEmptyCard(
                "No Windows services tracked yet.",
                "Click Browse PC Services to search every service on your remote PC, or add one manually (e.g. SunshineService)."));
            return;
        }

        foreach (var entry in _config.WindowsServices)
        {
            _winStatuses.TryGetValue(entry.ServiceName, out var live);
            WinServicesCardsPanel.Children.Add(BuildWindowsServiceCard(entry, live));
        }
    }

    private Border BuildWindowsServiceCard(ManagedWindowsService entry, RemoteServiceStatus? live)
    {
        bool knownMissing = live is not null && !live.Exists;
        bool isRunning = live?.IsRunning == true;
        bool isDisabled = live?.IsDisabled == true;
        bool sshReady = !_isServicesBusy && _config.Profile.IsControlConfigured;

        var (pillBg, pillFg, pillText) = ResolveWinBadge(live);

        var card = new Border
        {
            Background = GetBrush("CardFillBrush"),
            BorderBrush = isRunning ? GetBrush("OnlineBorderBrush") : GetBrush("CardBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(13, 11, 13, 11),
            Margin = new Thickness(0, 0, 0, 9)
        };

        var root = new StackPanel();
        var top = new Grid();
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var iconTile = new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(10),
            Background = pillBg,
            Margin = new Thickness(0, 0, 11, 0),
            Child = new TextBlock
            {
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                Text = "\uE9E9",
                FontSize = 15,
                Foreground = pillFg,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        Grid.SetColumn(iconTile, 0);
        top.Children.Add(iconTile);

        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        titleRow.Children.Add(new TextBlock
        {
            Text = entry.EffectiveLabel,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = GetBrush("TextPrimaryBrush")
        });
        titleRow.Children.Add(CreateStatusPill(pillBg, pillFg, pillText, marginLeft: 8));
        info.Children.Add(titleRow);

        string meta = live is null
            ? $"{entry.ServiceName} · Click Refresh to query"
            : (!live.Exists ? $"{entry.ServiceName} · Not found on remote PC" : $"{live.ActualName} · Startup: {live.StartType}");
        info.Children.Add(new TextBlock
        {
            Text = meta,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 10.5,
            Foreground = GetBrush("TextSecondaryBrush"),
            Margin = new Thickness(0, 2, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        Grid.SetColumn(info, 1);
        top.Children.Add(info);

        var svcConsoleBtn = new Button
        {
            Style = (Style)Application.Current.Resources["SubtleButton"],
            Padding = new Thickness(6, 5, 6, 5),
            IsEnabled = sshReady,
            ToolTip = "Open live service log popup (closing does not stop the service)",
            Content = new TextBlock
            {
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                Text = "\uE756",
                FontSize = 12,
                Foreground = isRunning ? GetBrush("ChipTextBrush") : GetBrush("TextSecondaryBrush")
            }
        };
        var capturedSvc = entry;
        svcConsoleBtn.Click += (_, _) => OpenConsolePopup(new ConsoleTargetRequest(
            Key: $"svc:{capturedSvc.ServiceName}",
            DisplayName: capturedSvc.EffectiveLabel,
            WindowsServiceName: capturedSvc.ServiceName));
        Grid.SetColumn(svcConsoleBtn, 2);
        top.Children.Add(svcConsoleBtn);

        var pinBtn = new Button
        {
            Style = (Style)Application.Current.Resources["SubtleButton"],
            Padding = new Thickness(6, 5, 6, 5),
            ToolTip = entry.PinnedToHome ? "Unpin from Power Home" : "Pin quick toggle to Power Home",
            Content = new TextBlock
            {
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                Text = "\uE718",
                FontSize = 12,
                Foreground = entry.PinnedToHome ? GetBrush("ChipTextBrush") : GetBrush("TextMutedBrush")
            }
        };
        pinBtn.Click += (_, _) =>
        {
            entry.PinnedToHome = !entry.PinnedToHome;
            SaveConfigSafe();
            RenderPinnedServicesOnHome();
            RenderWindowsServiceCards();
        };
        Grid.SetColumn(pinBtn, 3);
        top.Children.Add(pinBtn);

        var removeBtn = new Button
        {
            Style = (Style)Application.Current.Resources["DangerSubtleButton"],
            Padding = new Thickness(6, 5, 6, 5),
            ToolTip = "Remove from managed list",
            Content = new TextBlock
            {
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                Text = "\uE74D",
                FontSize = 12
            }
        };
        removeBtn.Click += (_, _) =>
        {
            _config.WindowsServices.RemoveAll(w => w.ServiceName.Equals(entry.ServiceName, StringComparison.OrdinalIgnoreCase));
            _winStatuses.Remove(entry.ServiceName);
            SaveConfigSafe();
            RenderPinnedServicesOnHome();
            RenderWindowsServiceCards();
        };
        Grid.SetColumn(removeBtn, 4);
        top.Children.Add(removeBtn);

        root.Children.Add(top);

        // Action pills row
        var actions = new Grid { Margin = new Thickness(0, 11, 0, 0) };
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(7) });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(7) });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var enableBtn = new Button
        {
            Style = (Style)Application.Current.Resources["SecondaryButton"],
            Content = isRunning && !isDisabled ? "Enabled" : "Enable & Start",
            IsEnabled = sshReady && !knownMissing && !(isRunning && !isDisabled),
            Background = !(isRunning && !isDisabled) ? GetBrush("OnlineBgBrush") : GetBrush("SecondaryBtnFillBrush"),
            BorderBrush = !(isRunning && !isDisabled) ? GetBrush("OnlineBorderBrush") : GetBrush("SecondaryBtnBorderBrush"),
            Foreground = !(isRunning && !isDisabled) ? GetBrush("OnlineAccentBrush") : GetBrush("TextSecondaryBrush")
        };
        enableBtn.Click += (_, _) => _ = ToggleWindowsServiceAsync(entry, enable: true);
        Grid.SetColumn(enableBtn, 0);
        actions.Children.Add(enableBtn);

        var disableBtn = new Button
        {
            Style = (Style)Application.Current.Resources["SecondaryButton"],
            Content = !isRunning && isDisabled ? "Disabled" : "Stop & Disable",
            IsEnabled = sshReady && !knownMissing && !(!isRunning && isDisabled),
            Background = GetBrush("DangerBgBrush"),
            BorderBrush = GetBrush("DangerBorderBrush"),
            Foreground = GetBrush("DangerAccentBrush")
        };
        disableBtn.Click += (_, _) => _ = ToggleWindowsServiceAsync(entry, enable: false);
        Grid.SetColumn(disableBtn, 2);
        actions.Children.Add(disableBtn);

        var restartBtn = new Button
        {
            Style = (Style)Application.Current.Resources["SecondaryButton"],
            Padding = new Thickness(11, 7, 11, 7),
            Content = "Restart",
            IsEnabled = sshReady && !knownMissing
        };
        restartBtn.Click += (_, _) => _ = RestartWindowsServiceAsync(entry);
        Grid.SetColumn(restartBtn, 4);
        actions.Children.Add(restartBtn);

        root.Children.Add(actions);
        card.Child = root;
        return card;
    }

    private async Task ToggleWindowsServiceAsync(ManagedWindowsService entry, bool enable)
    {
        if (_isServicesBusy) return;
        _isServicesBusy = true;
        RenderPinnedServicesOnHome();
        RenderWindowsServiceCards();

        try
        {
            CommandResult res = enable
                ? await _servicesController.EnableServiceAsync(_config.Profile, entry.ServiceName, _windowCts.Token)
                : await _servicesController.DisableServiceAsync(_config.Profile, entry.ServiceName, _windowCts.Token);

            AppendLog(new LogEntry(DateTime.Now, res.Success ? LogLevel.Success : LogLevel.Error, "Services", res.Message));
            ShowBanner(res.Success ? BannerKind.Success : BannerKind.Error, res.Message);
        }
        finally
        {
            _isServicesBusy = false;
            await RefreshAllServicesAsync(quiet: true);
        }
    }

    private async Task RestartWindowsServiceAsync(ManagedWindowsService entry)
    {
        if (_isServicesBusy) return;
        _isServicesBusy = true;
        RenderWindowsServiceCards();

        try
        {
            CommandResult res = await _servicesController.RestartServiceAsync(_config.Profile, entry.ServiceName, _windowCts.Token);
            AppendLog(new LogEntry(DateTime.Now, res.Success ? LogLevel.Success : LogLevel.Error, "Services", res.Message));
            ShowBanner(res.Success ? BannerKind.Success : BannerKind.Error, res.Message);
        }
        finally
        {
            _isServicesBusy = false;
            await RefreshAllServicesAsync(quiet: true);
        }
    }

    private void OnToggleManualWinAddClick(object sender, RoutedEventArgs e)
    {
        ManualWinAddPanel.Visibility = ManualWinAddPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
        if (ManualWinAddPanel.Visibility == Visibility.Visible) ManualSvcNameBox.Focus();
    }

    private void OnManualSvcKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) AddManualWindowsService();
    }

    private void OnAddManualServiceClick(object sender, RoutedEventArgs e) => AddManualWindowsService();

    private void AddManualWindowsService()
    {
        string svc = ManualSvcNameBox.Text.Trim();
        string label = ManualSvcLabelBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(svc))
        {
            ShowBanner(BannerKind.Warning, "Enter a Windows service name first.");
            return;
        }
        AddManagedWindowsService(svc, string.IsNullOrWhiteSpace(label) ? svc : label);
        ManualSvcNameBox.Clear();
        ManualSvcLabelBox.Clear();
        ManualWinAddPanel.Visibility = Visibility.Collapsed;
    }

    private void AddManagedWindowsService(string serviceName, string displayName)
    {
        if (_config.WindowsServices.Any(s => s.ServiceName.Equals(serviceName, StringComparison.OrdinalIgnoreCase)))
        {
            ShowBanner(BannerKind.Info, $"'{serviceName}' is already in your managed list.");
            return;
        }

        _config.WindowsServices.Add(new ManagedWindowsService
        {
            ServiceName = serviceName.Trim(),
            DisplayName = displayName.Trim(),
            PinnedToHome = true
        });
        SaveConfigSafe();
        RenderPinnedServicesOnHome();
        RenderWindowsServiceCards();
        RenderRemoteBrowserResults();
        ShowBanner(BannerKind.Success, $"Added '{displayName}' to managed services.");
        if (_pcState == PcState.Online && !_demoMode)
            _ = RefreshAllServicesAsync(quiet: true);
    }

    private async void OnBrowseRemoteServicesClick(object sender, RoutedEventArgs e)
    {
        if (RemoteServicesBrowserPanel.Visibility == Visibility.Visible)
        {
            RemoteServicesBrowserPanel.Visibility = Visibility.Collapsed;
            BrowseRemoteServicesBtnText.Text = "Browse PC Services";
            return;
        }

        RemoteServicesBrowserPanel.Visibility = Visibility.Visible;
        BrowseRemoteServicesBtnText.Text = "Hide Browser";

        if (!_remoteBrowserLoaded && !_demoMode)
            await LoadRemoteServicesBrowserAsync();
        else
            RenderRemoteBrowserResults();
    }

    private async void OnReloadRemoteBrowserClick(object sender, RoutedEventArgs e)
        => await LoadRemoteServicesBrowserAsync();

    private async Task LoadRemoteServicesBrowserAsync()
    {
        if (!_config.Profile.IsControlConfigured)
        {
            ShowBanner(BannerKind.Warning, "Pair an Agent or configure SSH in Settings before browsing remote services.");
            return;
        }

        RemoteBrowserTitleText.Text = _config.Profile.UseAgent
            ? "Querying remote PC services via Agent…"
            : "Querying remote PC services over SSH…";
        var res = await _servicesController.ListAllRemoteServicesAsync(_config.Profile, _windowCts.Token);
        if (!res.Success)
        {
            RemoteBrowserTitleText.Text = "Remote PC Services";
            ShowBanner(BannerKind.Error, "Could not browse remote services", res.Message);
            return;
        }

        _allRemoteServices = res.Services;
        _remoteBrowserLoaded = true;
        RemoteBrowserTitleText.Text = $"Remote PC Services ({_allRemoteServices.Count})";
        RenderRemoteBrowserResults();
    }

    private void OnRemoteBrowserSearchChanged(object sender, TextChangedEventArgs e) => RenderRemoteBrowserResults();

    private sealed class RemoteBrowserItem
    {
        public required string ActualName { get; init; }
        public required string DisplayName { get; init; }
        public required string MetaLine { get; init; }
        public required Brush DotBrush { get; init; }
        public required string ActionLabel { get; init; }
        public required bool CanAdd { get; init; }
    }

    private void OnAddFromRemoteBrowserClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: RemoteBrowserItem item })
            AddManagedWindowsService(item.ActualName, item.DisplayName);
    }

    private void RenderRemoteBrowserResults()
    {
        if (_allRemoteServices.Count == 0)
        {
            RemoteBrowserListBox.ItemsSource = null;
            RemoteBrowserEmptyText.Visibility = Visibility.Collapsed;
            return;
        }

        string query = RemoteBrowserSearchBox.Text.Trim();
        IEnumerable<RemoteServiceStatus> matches = string.IsNullOrWhiteSpace(query)
            ? _allRemoteServices
            : _allRemoteServices.Where(s =>
                s.ActualName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                s.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase));

        var managedSet = new HashSet<string>(
            _config.WindowsServices.Select(m => m.ServiceName),
            StringComparer.OrdinalIgnoreCase);

        Brush onlineBrush = GetBrush("OnlineAccentBrush");
        Brush dangerBrush = GetBrush("DangerAccentBrush");
        Brush offlineBrush = GetBrush("OfflineAccentBrush");

        var items = new List<RemoteBrowserItem>();
        foreach (var svc in matches)
        {
            bool added = managedSet.Contains(svc.ActualName);
            items.Add(new RemoteBrowserItem
            {
                ActualName = svc.ActualName,
                DisplayName = svc.DisplayName,
                MetaLine = $"{svc.ActualName} · {svc.Status} ({svc.StartType})",
                DotBrush = svc.IsRunning ? onlineBrush : (svc.IsDisabled ? dangerBrush : offlineBrush),
                ActionLabel = added ? "Added" : "+ Add",
                CanAdd = !added
            });
        }

        RemoteBrowserTitleText.Text = string.IsNullOrWhiteSpace(query)
            ? $"Remote PC Services ({_allRemoteServices.Count})"
            : $"Remote PC Services ({items.Count} / {_allRemoteServices.Count})";

        RemoteBrowserListBox.ItemsSource = items;

        if (items.Count == 0)
        {
            RemoteBrowserEmptyText.Text = $"No services matching '{query}'.";
            RemoteBrowserEmptyText.Visibility = Visibility.Visible;
        }
        else
        {
            RemoteBrowserEmptyText.Visibility = Visibility.Collapsed;
        }
    }

    // -------------------------------------------------------------------------
    // Apps & Background Script Servers (InferZero, SillyTavern, Custom Scripts)
    // -------------------------------------------------------------------------

    private void OnScriptTemplatesMenuClick(object sender, RoutedEventArgs e)
        => ScriptTemplatesPopup.IsOpen = !ScriptTemplatesPopup.IsOpen;

    private void OnAddInferZeroTemplateClick(object sender, RoutedEventArgs e)
    {
        ScriptTemplatesPopup.IsOpen = false;
        OpenScriptEditor(ConfigImportExport.InferZeroTemplate(), isEdit: false);
    }

    private void OnAddSillyTavernTemplateClick(object sender, RoutedEventArgs e)
    {
        ScriptTemplatesPopup.IsOpen = false;
        OpenScriptEditor(ConfigImportExport.SillyTavernTemplate(), isEdit: false);
    }

    private void OnAddXeDeekTemplateClick(object sender, RoutedEventArgs e)
    {
        ScriptTemplatesPopup.IsOpen = false;
        OpenScriptEditor(ConfigImportExport.XeDeekTemplate(), isEdit: false);
    }

    private void OnAddManualBlankScriptClick(object sender, RoutedEventArgs e)
    {
        ScriptTemplatesPopup.IsOpen = false;
        OpenScriptEditor(ConfigImportExport.CustomScriptTemplate(), isEdit: false, openFileBrowserOnLoad: false);
    }

    private void OnAddCustomScriptTemplateClick(object sender, RoutedEventArgs e)
    {
        ScriptTemplatesPopup.IsOpen = false;
        var blank = new ManagedScriptService
        {
            Id = $"script-{Guid.NewGuid():N}"[..15],
            DisplayName = "",
            WorkingDirectory = "~",
            StartCommand = "",
            ProcessName = "",
            PinnedToHome = false
        };
        OpenScriptEditor(blank, isEdit: false, openFileBrowserOnLoad: _config.Profile.IsControlConfigured && !_demoMode);
    }

    private async void OnDetectRunningAppsClick(object sender, RoutedEventArgs e)
    {
        if (RunningAppsDrawerPanel.Visibility == Visibility.Visible && _detectedRunningApps.Count > 0 && !_isScanningRunningApps)
        {
            RunningAppsDrawerPanel.Visibility = Visibility.Collapsed;
            return;
        }

        RunningAppsDrawerPanel.Visibility = Visibility.Visible;
        await ScanRunningUserAppsAsync();
    }

    private async void OnRescanRunningAppsClick(object sender, RoutedEventArgs e)
        => await ScanRunningUserAppsAsync();

    private void OnHideRunningAppsClick(object sender, RoutedEventArgs e)
        => RunningAppsDrawerPanel.Visibility = Visibility.Collapsed;

    private async Task ScanRunningUserAppsAsync()
    {
        if (_isScanningRunningApps || _demoMode) return;
        if (!_config.Profile.IsControlConfigured)
        {
            ShowBanner(BannerKind.Warning, "Host not configured", "Pair with PC Control Agent or configure SSH in Settings before detecting running apps.");
            return;
        }

        _isScanningRunningApps = true;
        DetectRunningAppsBtn.IsEnabled = false;
        RunningAppsTitleText.Text = _config.Profile.UseAgent
            ? "Scanning live user apps via Agent…"
            : "Scanning live user apps over SSH…";
        RunningAppsResultsPanel.Children.Clear();
        RunningAppsResultsPanel.Children.Add(new TextBlock
        {
            Text = "Inspecting non-OS processes, scripts, working folders & listening ports…",
            FontSize = 11,
            Foreground = GetBrush("TextSecondaryBrush"),
            Margin = new Thickness(2, 4, 2, 4)
        });

        try
        {
            var res = await _servicesController.DetectRunningUserAppsAsync(_config.Profile, _windowCts.Token);
            if (!res.Success)
            {
                RunningAppsTitleText.Text = "Detection Failed";
                RunningAppsResultsPanel.Children.Clear();
                ShowBanner(BannerKind.Error, "Could not detect running apps", res.Message);
                return;
            }

            _detectedRunningApps = res.Apps;
            RunningAppsTitleText.Text = $"Running User Apps ({_detectedRunningApps.Count})";
            RenderRunningAppsResults();
        }
        catch (OperationCanceledException) { }
        finally
        {
            _isScanningRunningApps = false;
            DetectRunningAppsBtn.IsEnabled = true;
        }
    }

    private void RenderRunningAppsResults()
    {
        RunningAppsResultsPanel.Children.Clear();
        if (_detectedRunningApps.Count == 0)
        {
            RunningAppsResultsPanel.Children.Add(new TextBlock
            {
                Text = "No running user apps or script servers detected right now. Start your app on the remote PC and click Rescan, or click Browse Script to pick a file.",
                FontSize = 11,
                Foreground = GetBrush("TextSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(2, 4, 2, 2)
            });
            return;
        }

        foreach (var app in _detectedRunningApps)
        {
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
                Text = app.DisplayName,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = GetBrush("TextPrimaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            if (app.Port > 0)
            {
                head.Children.Add(CreateStatusPill(GetBrush("OnlineBgBrush"), GetBrush("OnlineAccentBrush"), $":{app.Port}", marginLeft: 7));
            }
            stack.Children.Add(head);

            stack.Children.Add(new TextBlock
            {
                Text = $"{app.Detail} · {app.WorkingDirectory}",
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 10,
                Foreground = GetBrush("TextSecondaryBrush"),
                Margin = new Thickness(0, 2, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            Grid.SetColumn(stack, 0);
            g.Children.Add(stack);

            var rowActions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var captured = app;

            var consoleBtn = new Button
            {
                Style = (Style)Application.Current.Resources["SecondaryButton"],
                Padding = new Thickness(7, 4, 7, 4),
                Margin = new Thickness(0, 0, 6, 0),
                ToolTip = "Open live console popup for this running process (closing does not stop it)",
                Content = new TextBlock
                {
                    FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                    Text = "\uE756",
                    FontSize = 11.5,
                    Foreground = GetBrush("ChipTextBrush")
                }
            };
            consoleBtn.Click += (_, _) => OpenConsolePopup(new ConsoleTargetRequest(
                Key: $"pid:{captured.Pid}",
                DisplayName: captured.DisplayName,
                TargetPid: captured.Pid,
                ProcessName: captured.ProcessName,
                ProcessCommandMatch: captured.ProcessCommandMatch,
                WorkingDirectory: captured.WorkingDirectory));
            rowActions.Children.Add(consoleBtn);

            var addBtn = new Button
            {
                Style = (Style)Application.Current.Resources["SecondaryButton"],
                Padding = new Thickness(9, 4, 9, 4),
                Content = "+ Add",
                VerticalAlignment = VerticalAlignment.Center
            };
            addBtn.Click += (_, _) =>
            {
                var template = new ManagedScriptService
                {
                    Id = $"script-{Guid.NewGuid():N}"[..15],
                    DisplayName = captured.DisplayName,
                    WorkingDirectory = captured.WorkingDirectory,
                    StartCommand = captured.StartCommand,
                    ProcessName = captured.ProcessName,
                    ProcessCommandMatch = captured.ProcessCommandMatch,
                    LocalHealthUrl = captured.LocalHealthUrl,
                    LocalPropsUrl = captured.LocalPropsUrl,
                    PinnedToHome = false
                };
                OpenScriptEditor(template, isEdit: false, openFileBrowserOnLoad: false);
            };
            rowActions.Children.Add(addBtn);

            Grid.SetColumn(rowActions, 1);
            g.Children.Add(rowActions);

            rowBox.Child = g;
            RunningAppsResultsPanel.Children.Add(rowBox);
        }
    }

    private void OpenScriptEditor(ManagedScriptService template, bool isEdit, bool openFileBrowserOnLoad = false)
    {
        var dlg = new ScriptEditorDialog(
            template,
            isEdit,
            _demoMode ? null : _config.Profile,
            _demoMode ? null : _servicesController,
            openFileBrowserOnLoad) { Owner = this };

        if (dlg.ShowDialog() == true && dlg.Result is ManagedScriptService saved)
        {
            int idx = _config.ScriptServices.FindIndex(s => s.Id == saved.Id);
            if (idx >= 0) _config.ScriptServices[idx] = saved;
            else _config.ScriptServices.Add(saved);

            SaveConfigSafe();
            RenderPinnedServicesOnHome();
            RenderScriptServiceCards();
            ShowBanner(BannerKind.Success, isEdit ? $"Updated '{saved.DisplayName}'." : $"Added '{saved.DisplayName}'.");
            if (_pcState == PcState.Online && !_demoMode)
                _ = RefreshAllServicesAsync(quiet: true);
        }
    }

    private void RenderScriptServiceCards()
    {
        ScriptServicesCardsPanel.Children.Clear();
        UpdateServicesSubTabStyles();

        if (_config.ScriptServices.Count == 0)
        {
            ScriptServicesCardsPanel.Children.Add(CreateEmptyCard(
                "No App / Script launchers added yet.",
                "Click Browse Script to navigate your remote PC's folders & auto-detect settings, click Detect Running to capture live servers, or pick a starter Template."));
            return;
        }

        foreach (var sc in _config.ScriptServices)
        {
            _scriptStatuses.TryGetValue(sc.Id, out var live);
            ScriptServicesCardsPanel.Children.Add(BuildScriptServiceCard(sc, live));
        }
    }

    private Border BuildScriptServiceCard(ManagedScriptService sc, RemoteScriptServiceStatus? live)
    {
        bool running = live?.Running == true;
        bool sshReady = !_isServicesBusy && _config.Profile.IsControlConfigured;
        var (pillBg, pillFg, pillText) = ResolveScriptBadge(live);

        var card = new Border
        {
            Background = GetBrush("CardFillBrush"),
            BorderBrush = running ? GetBrush("OnlineBorderBrush") : GetBrush("CardBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(13, 11, 13, 11),
            Margin = new Thickness(0, 0, 0, 9)
        };

        var root = new StackPanel();
        var top = new Grid();
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var iconTile = new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(10),
            Background = pillBg,
            Margin = new Thickness(0, 0, 11, 0),
            Child = new TextBlock
            {
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                Text = !string.IsNullOrWhiteSpace(sc.LocalPropsUrl) ? "\uE734" : "\uE756",
                FontSize = 15,
                Foreground = pillFg,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        Grid.SetColumn(iconTile, 0);
        top.Children.Add(iconTile);

        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        titleRow.Children.Add(new TextBlock
        {
            Text = sc.DisplayName,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = GetBrush("TextPrimaryBrush")
        });
        titleRow.Children.Add(CreateStatusPill(pillBg, pillFg, pillText, marginLeft: 8));
        info.Children.Add(titleRow);

        string pidMeta = live is not null && live.Pids.Count > 0
            ? $"{sc.ProcessName} · PID {string.Join(",", live.Pids)}"
            : $"{sc.ProcessName} · {sc.WorkingDirectory}";
        info.Children.Add(new TextBlock
        {
            Text = pidMeta,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 10.5,
            Foreground = GetBrush("TextSecondaryBrush"),
            Margin = new Thickness(0, 2, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        Grid.SetColumn(info, 1);
        top.Children.Add(info);

        var logBtn = new Button
        {
            Style = (Style)Application.Current.Resources["SubtleButton"],
            Padding = new Thickness(6, 5, 6, 5),
            IsEnabled = sshReady,
            ToolTip = "Open live console popup (works for PC Control & external apps; closing does not stop the app)",
            Content = new TextBlock
            {
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                Text = "\uE756",
                FontSize = 12,
                Foreground = running ? GetBrush("ChipTextBrush") : GetBrush("TextSecondaryBrush")
            }
        };
        var capturedForLog = sc;
        logBtn.Click += (_, _) => OpenConsolePopup(new ConsoleTargetRequest(
            Key: $"script:{capturedForLog.Id}",
            DisplayName: capturedForLog.DisplayName,
            ScriptService: capturedForLog,
            ProcessName: capturedForLog.ProcessName,
            ProcessCommandMatch: capturedForLog.ProcessCommandMatch,
            WorkingDirectory: capturedForLog.WorkingDirectory));
        Grid.SetColumn(logBtn, 2);
        top.Children.Add(logBtn);

        var pinBtn = new Button
        {
            Style = (Style)Application.Current.Resources["SubtleButton"],
            Padding = new Thickness(6, 5, 6, 5),
            ToolTip = sc.PinnedToHome ? "Unpin from Power Home" : "Pin quick toggle to Power Home",
            Content = new TextBlock
            {
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                Text = "\uE718",
                FontSize = 12,
                Foreground = sc.PinnedToHome ? GetBrush("ChipTextBrush") : GetBrush("TextMutedBrush")
            }
        };
        pinBtn.Click += (_, _) =>
        {
            sc.PinnedToHome = !sc.PinnedToHome;
            SaveConfigSafe();
            RenderPinnedServicesOnHome();
            RenderScriptServiceCards();
        };
        Grid.SetColumn(pinBtn, 3);
        top.Children.Add(pinBtn);

        var editBtn = new Button
        {
            Style = (Style)Application.Current.Resources["SubtleButton"],
            Padding = new Thickness(6, 5, 6, 5),
            ToolTip = "Edit launcher settings",
            Content = new TextBlock
            {
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                Text = "\uE70F",
                FontSize = 12
            }
        };
        editBtn.Click += (_, _) => OpenScriptEditor(sc, isEdit: true);
        Grid.SetColumn(editBtn, 4);
        top.Children.Add(editBtn);

        var delBtn = new Button
        {
            Style = (Style)Application.Current.Resources["DangerSubtleButton"],
            Padding = new Thickness(6, 5, 6, 5),
            ToolTip = "Delete launcher",
            Content = new TextBlock
            {
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                Text = "\uE74D",
                FontSize = 12
            }
        };
        delBtn.Click += (_, _) =>
        {
            _config.ScriptServices.RemoveAll(x => x.Id == sc.Id);
            _scriptStatuses.Remove(sc.Id);
            SaveConfigSafe();
            RenderPinnedServicesOnHome();
            RenderScriptServiceCards();
        };
        Grid.SetColumn(delBtn, 5);
        top.Children.Add(delBtn);

        root.Children.Add(top);

        // Loaded Model & Context Telemetry Pill (e.g. InferZero / llama.cpp /props)
        if (live is not null && !string.IsNullOrWhiteSpace(live.LoadedModel))
        {
            var modelBanner = new Border
            {
                Margin = new Thickness(0, 9, 0, 0),
                Padding = new Thickness(10, 6, 10, 6),
                CornerRadius = new CornerRadius(8),
                Background = GetBrush("OnlineBgBrush"),
                BorderBrush = GetBrush("OnlineBorderBrush"),
                BorderThickness = new Thickness(1)
            };
            var mg = new Grid();
            mg.Children.Add(new TextBlock
            {
                Text = $"✦  {live.LoadedModel}",
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = GetBrush("OnlineAccentBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            if (live.ContextLength > 0)
            {
                mg.Children.Add(new TextBlock
                {
                    Text = $"{live.ContextLength / 1024}K CTX",
                    FontSize = 10,
                    FontWeight = FontWeights.Bold,
                    Foreground = GetBrush("OnlineAccentBrush"),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            modelBanner.Child = mg;
            root.Children.Add(modelBanner);
        }

        // Model Script Variant Selector (discovered via ScriptGlob e.g. start-*.ps1)
        if (live is { DiscoveredScripts.Count: > 0 } || !string.IsNullOrWhiteSpace(sc.SelectedScript))
        {
            var variants = live?.DiscoveredScripts.Count > 0
                ? live.DiscoveredScripts
                : [sc.SelectedScript];

            string activeScript = variants.Contains(sc.SelectedScript) ? sc.SelectedScript : variants[0];

            var variantContainer = new Grid { Margin = new Thickness(0, 8, 0, 0) };
            var selectorBtn = new Button
            {
                Style = (Style)Application.Current.Resources["SecondaryButton"],
                Background = GetBrush("InputFillBrush"),
                BorderBrush = GetBrush("InputBorderBrush"),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(10, 6, 10, 6),
                ToolTip = "Select model startup script variant"
            };

            var btnGrid = new Grid();
            btnGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            btnGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            btnGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            btnGrid.Children.Add(new TextBlock
            {
                Text = ">_ ",
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 11.5,
                Foreground = GetBrush("ChipTextBrush"),
                VerticalAlignment = VerticalAlignment.Center
            });

            var selectedLabel = new TextBlock
            {
                Text = activeScript,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 11.5,
                Foreground = GetBrush("TextPrimaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(selectedLabel, 1);
            btnGrid.Children.Add(selectedLabel);

            var chevron = new TextBlock
            {
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                Text = "\uE70D",
                FontSize = 9.5,
                Foreground = GetBrush("TextSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0)
            };
            Grid.SetColumn(chevron, 2);
            btnGrid.Children.Add(chevron);
            selectorBtn.Content = btnGrid;

            var popupItems = new StackPanel();
            var popup = new System.Windows.Controls.Primitives.Popup
            {
                PlacementTarget = selectorBtn,
                Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
                StaysOpen = false,
                AllowsTransparency = true,
                Child = new Border
                {
                    Background = GetBrush("MenuBackgroundBrush"),
                    BorderBrush = GetBrush("MenuBorderBrush"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(9),
                    Padding = new Thickness(4),
                    MinWidth = 240,
                    Margin = new Thickness(0, 4, 0, 0),
                    Child = popupItems
                }
            };

            foreach (string variant in variants)
            {
                string capturedVariant = variant;
                var itemBtn = new Button
                {
                    Style = (Style)Application.Current.Resources["TrayMenuItemStyle"],
                    Content = capturedVariant,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                    FontSize = 11.5,
                    Padding = new Thickness(9, 6, 9, 6)
                };
                itemBtn.Click += (_, _) =>
                {
                    popup.IsOpen = false;
                    sc.SelectedScript = capturedVariant;
                    selectedLabel.Text = capturedVariant;
                    SaveConfigSafe();
                    RenderPinnedServicesOnHome();
                    if (_pcState == PcState.Online && !_demoMode)
                        _ = RefreshAllServicesAsync(quiet: true);
                };
                popupItems.Children.Add(itemBtn);
            }

            selectorBtn.Click += (_, _) => popup.IsOpen = !popup.IsOpen;
            variantContainer.Children.Add(selectorBtn);
            variantContainer.Children.Add(popup);
            root.Children.Add(variantContainer);
        }

        // Auto-detected @pccontrol Script Options selector + popup menu (e.g. Context Size)
        if (sc.DetectedOptions is { Count: > 0 })
        {
            root.Children.Add(BuildScriptOptionsControl(sc, live, compact: false));
        }

        // Start / Stop / Restart + Optional Quick Bridge Port Link (uses live listening port OR configured health/props port)
        int? detectedPort = (live is { ListeningPort: > 0 } ? live.ListeningPort : (int?)null)
            ?? RemoteServicesController.TryExtractLocalPort(sc.LocalHealthUrl)
            ?? RemoteServicesController.TryExtractLocalPort(sc.LocalPropsUrl);

        var actions = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(7) });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(7) });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (detectedPort.HasValue)
        {
            actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(7) });
            actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        }

        var startBtn = new Button
        {
            Style = (Style)Application.Current.Resources["SecondaryButton"],
            Content = running ? "Running" : "Start",
            IsEnabled = sshReady && !running,
            Background = !running ? GetBrush("OnlineBgBrush") : GetBrush("SecondaryBtnFillBrush"),
            BorderBrush = !running ? GetBrush("OnlineBorderBrush") : GetBrush("SecondaryBtnBorderBrush"),
            Foreground = !running ? GetBrush("OnlineAccentBrush") : GetBrush("TextSecondaryBrush")
        };
        startBtn.Click += (_, _) => _ = StartScriptAsync(sc);
        Grid.SetColumn(startBtn, 0);
        actions.Children.Add(startBtn);

        var stopBtn = new Button
        {
            Style = (Style)Application.Current.Resources["SecondaryButton"],
            Content = "Stop",
            IsEnabled = sshReady && running,
            Background = GetBrush("DangerBgBrush"),
            BorderBrush = GetBrush("DangerBorderBrush"),
            Foreground = GetBrush("DangerAccentBrush")
        };
        stopBtn.Click += (_, _) => _ = StopScriptAsync(sc);
        Grid.SetColumn(stopBtn, 2);
        actions.Children.Add(stopBtn);

        var restartBtn = new Button
        {
            Style = (Style)Application.Current.Resources["SecondaryButton"],
            Padding = new Thickness(10, 7, 10, 7),
            Content = "Restart",
            IsEnabled = sshReady
        };
        restartBtn.Click += (_, _) => _ = RestartScriptAsync(sc);
        Grid.SetColumn(restartBtn, 4);
        actions.Children.Add(restartBtn);

        if (detectedPort.HasValue)
        {
            int portVal = detectedPort.Value;
            bool alreadyBridged = _config.Bridge.Forwards.Any(f => f.RemotePort == portVal);
            bool useHttps = (sc.LocalHealthUrl ?? string.Empty).StartsWith("https://", StringComparison.OrdinalIgnoreCase);

            var bridgeBtn = new Button
            {
                Style = (Style)Application.Current.Resources["ChipButton"],
                Padding = new Thickness(9, 7, 9, 7),
                BorderBrush = GetBrush("NavPillActiveBorderBrush"),
                BorderThickness = new Thickness(1),
                ToolTip = alreadyBridged
                    ? $"Open Bridge tab (:{portVal} is already configured)"
                    : $"Add 127.0.0.1:{portVal} forward to Bridge tab",
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children =
                    {
                        new TextBlock
                        {
                            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                            Text = "\uE71B",
                            FontSize = 11,
                            VerticalAlignment = VerticalAlignment.Center,
                            Margin = new Thickness(0, 0, 4, 0)
                        },
                        new TextBlock
                        {
                            Text = alreadyBridged ? $":{portVal}" : $"+ :{portVal}",
                            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                            FontSize = 11,
                            FontWeight = FontWeights.SemiBold,
                            VerticalAlignment = VerticalAlignment.Center
                        }
                    }
                }
            };
            var capturedSc = sc;
            bridgeBtn.Click += async (_, _) => await OpenOrAddScriptBridgePortAsync(capturedSc, portVal, useHttps);
            Grid.SetColumn(bridgeBtn, 6);
            actions.Children.Add(bridgeBtn);
        }

        root.Children.Add(actions);
        card.Child = root;
        return card;
    }

    private void OpenConsolePopup(ConsoleTargetRequest target)
    {
        if (!_config.Profile.IsControlConfigured || _demoMode)
        {
            if (!_demoMode)
                ShowBanner(BannerKind.Warning, "Host not configured", "Pair with PC Control Agent or configure SSH in Settings first.");
            return;
        }

        if (_openConsoleWindows.TryGetValue(target.Key, out var existing))
        {
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            existing.Activate();
            existing.Focus();
            return;
        }

        var win = new ScriptConsoleWindow(
            _config.Profile,
            target,
            _consoleStreamService,
            RestartScriptForConsoleAsync);

        // Cascade cleanly beside/offset from MainWindow without binding Owner,
        // so hiding MainWindow to tray keeps open popup terminals visible!
        int offset = (_openConsoleWindows.Count % 5) * 28;
        win.WindowStartupLocation = WindowStartupLocation.Manual;
        win.Left = Math.Max(40, Left + 48 + offset);
        win.Top = Math.Max(40, Top + 42 + offset);

        _openConsoleWindows[target.Key] = win;
        win.Closed += (_, _) => _openConsoleWindows.Remove(target.Key);
        win.Show();
    }

    private async Task<bool> RestartScriptForConsoleAsync(ManagedScriptService sc, bool wasRunning)
    {
        if (_isServicesBusy) return false;
        _isServicesBusy = true;
        RenderPinnedServicesOnHome();
        RenderScriptServiceCards();

        try
        {
            if (wasRunning)
            {
                await _servicesController.StopScriptServiceAsync(_config.Profile, sc, _windowCts.Token);
                await Task.Delay(800, _windowCts.Token);
            }

            CommandResult res = await _servicesController.StartScriptServiceAsync(
                _config.Profile, sc, sc.SelectedScript, _windowCts.Token);
            if (res.Success)
                _scriptSessionOptionBaselines[sc.Id] = ScriptOptionParser.ResolveLaunchOptions(sc);
            AppendLog(new LogEntry(DateTime.Now, res.Success ? LogLevel.Success : LogLevel.Error, "Apps", res.Message));
            ShowBanner(res.Success ? BannerKind.Success : BannerKind.Error,
                res.Success ? (wasRunning ? $"Restarted {sc.DisplayName} via PC Control." : $"Started {sc.DisplayName}.") : res.Message);
            if (res.Success) await Task.Delay(1200, _windowCts.Token);
            return res.Success;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            _isServicesBusy = false;
            await RefreshAllServicesAsync(quiet: true);
        }
    }

    private async Task OpenOrAddScriptBridgePortAsync(ManagedScriptService sc, int remotePort, bool useHttps)
    {
        if (!_config.Bridge.Forwards.Any(f => f.RemotePort == remotePort))
        {
            int localPort = remotePort >= 1024 && SshTunnelService.FindLocalPortConflict(_config.Bridge.Forwards, remotePort) is null
                ? remotePort
                : SuggestNextFreePort(Math.Max(1024, remotePort));

            var rule = new PortForwardRule
            {
                Name = sc.DisplayName,
                LocalPort = localPort,
                RemotePort = remotePort,
                UseHttps = useHttps,
                Enabled = true
            };
            _config.Bridge.Forwards.Add(rule);
            SaveConfigSafe();
            RefreshBridgeUi();
            RenderScriptServiceCards();

            if (!_demoMode && _tunnel.AnyRunningOrBusy && (_config.Profile.UseAgent || !string.IsNullOrWhiteSpace(GetDisplayBridgeHost())))
                await _tunnel.ConnectRuleAsync(_config.Profile, GetDisplayBridgeHost(), rule, _config.Bridge.AutoReconnect);

            ShowBanner(BannerKind.Success, $"Added '{rule.Name}' to Port Bridge", rule.RouteLabel);
        }

        SwitchTab(3);
    }

    private async Task StartScriptAsync(ManagedScriptService sc)
    {
        if (_isServicesBusy) return;
        _isServicesBusy = true;
        RenderPinnedServicesOnHome();
        RenderScriptServiceCards();

        try
        {
            CommandResult res = await _servicesController.StartScriptServiceAsync(
                _config.Profile, sc, sc.SelectedScript, _windowCts.Token);
            if (res.Success)
                _scriptSessionOptionBaselines[sc.Id] = ScriptOptionParser.ResolveLaunchOptions(sc);
            AppendLog(new LogEntry(DateTime.Now, res.Success ? LogLevel.Success : LogLevel.Error, "Apps", res.Message));
            ShowBanner(res.Success ? BannerKind.Success : BannerKind.Error, res.Message);
            if (res.Success) await Task.Delay(1600, _windowCts.Token);
        }
        catch (OperationCanceledException) { }
        finally
        {
            _isServicesBusy = false;
            await RefreshAllServicesAsync(quiet: true);
        }
    }

    private async Task StopScriptAsync(ManagedScriptService sc)
    {
        if (_isServicesBusy) return;
        _isServicesBusy = true;
        RenderPinnedServicesOnHome();
        RenderScriptServiceCards();

        try
        {
            CommandResult res = await _servicesController.StopScriptServiceAsync(_config.Profile, sc, _windowCts.Token);
            if (res.Success)
                _scriptSessionOptionBaselines.Remove(sc.Id);
            AppendLog(new LogEntry(DateTime.Now, res.Success ? LogLevel.Success : LogLevel.Error, "Apps", res.Message));
            ShowBanner(res.Success ? BannerKind.Success : BannerKind.Error, res.Message);
            if (res.Success) await Task.Delay(1000, _windowCts.Token);
        }
        catch (OperationCanceledException) { }
        finally
        {
            _isServicesBusy = false;
            await RefreshAllServicesAsync(quiet: true);
        }
    }

    private async Task RestartScriptAsync(ManagedScriptService sc)
    {
        if (_isServicesBusy) return;
        _isServicesBusy = true;
        RenderPinnedServicesOnHome();
        RenderScriptServiceCards();

        try
        {
            await _servicesController.StopScriptServiceAsync(_config.Profile, sc, _windowCts.Token);
            _scriptSessionOptionBaselines.Remove(sc.Id);
            await Task.Delay(900, _windowCts.Token);
            CommandResult res = await _servicesController.StartScriptServiceAsync(
                _config.Profile, sc, sc.SelectedScript, _windowCts.Token);
            if (res.Success)
                _scriptSessionOptionBaselines[sc.Id] = ScriptOptionParser.ResolveLaunchOptions(sc);
            AppendLog(new LogEntry(DateTime.Now, res.Success ? LogLevel.Success : LogLevel.Error, "Apps", res.Message));
            ShowBanner(res.Success ? BannerKind.Success : BannerKind.Error,
                res.Success ? $"Restarted {sc.DisplayName}." : res.Message);
            if (res.Success) await Task.Delay(1600, _windowCts.Token);
        }
        catch (OperationCanceledException) { }
        finally
        {
            _isServicesBusy = false;
            await RefreshAllServicesAsync(quiet: true);
        }
    }

    // -------------------------------------------------------------------------
    // Auto-Detected Script Options Button & Fluent Popup Menu (@pccontrol)
    // -------------------------------------------------------------------------

    private UIElement BuildScriptOptionsControl(ManagedScriptService sc, RemoteScriptServiceStatus? live, bool compact)
    {
        var container = new Grid
        {
            Margin = compact ? new Thickness(0, 0, 5, 0) : new Thickness(0, 8, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        var triggerBtn = new Button
        {
            Style = (Style)Application.Current.Resources[compact ? "ChipButton" : "SecondaryButton"],
            HorizontalContentAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Stretch,
            Padding = compact ? new Thickness(8, 4.5, 8, 4.5) : new Thickness(10, 6.5, 10, 6.5),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center
        };

        var popupRootStack = new StackPanel();
        var popupBorder = new Border
        {
            Background = GetBrush("MenuBackgroundBrush"),
            BorderBrush = GetBrush("MenuBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(11),
            MinWidth = 322,
            MaxWidth = 374,
            Margin = new Thickness(0, 5, 0, 0),
            Child = popupRootStack
        };

        var popup = new System.Windows.Controls.Primitives.Popup
        {
            PlacementTarget = triggerBtn,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
            StaysOpen = false,
            AllowsTransparency = true,
            Child = popupBorder
        };

        popupBorder.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                popup.IsOpen = false;
                e.Handled = true;
            }
        };

        bool changedWhileOpen = false;
        bool suppressCloseRerender = false;

        bool IsPendingRestart()
        {
            _scriptSessionOptionBaselines.TryGetValue(sc.Id, out var baseline);
            return ScriptOptionParser.HasPendingOptionChanges(sc, live, baseline);
        }

        void UpdateTriggerVisual()
        {
            bool pending = IsPendingRestart();
            var opts = sc.DetectedOptions;

            var tipLines = opts.Select(o => $"{o.EffectiveLabel}: {o.FormatValueLabel(ScriptOptionParser.GetEffectiveOptionValue(sc, o))}").ToList();
            if (pending) tipLines.Add("Restart required to apply changes.");
            tipLines.Add("Click to change script options or restart.");
            triggerBtn.ToolTip = string.Join("\n", tipLines);

            if (compact)
            {
                triggerBtn.Background = pending ? GetBrush("BootingBgBrush") : GetBrush("ChipFillBrush");
                triggerBtn.BorderBrush = pending ? GetBrush("BootingBorderBrush") : GetBrush("NavPillActiveBorderBrush");
                Brush fg = pending ? GetBrush("BootingAccentBrush") : GetBrush("ChipTextBrush");

                string label = opts.Count == 1
                    ? opts[0].FormatValueLabel(ScriptOptionParser.GetEffectiveOptionValue(sc, opts[0]))
                    : "Options";
                if (pending) label += " •";

                var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                sp.Children.Add(new TextBlock
                {
                    FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                    Text = "\uE713",
                    FontSize = 10.5,
                    Foreground = fg,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 4.5, 0)
                });
                sp.Children.Add(new TextBlock
                {
                    Text = label,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = fg,
                    VerticalAlignment = VerticalAlignment.Center
                });
                sp.Children.Add(new TextBlock
                {
                    FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                    Text = "\uE70D",
                    FontSize = 8.5,
                    Foreground = fg,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(4, 1, 0, 0)
                });
                triggerBtn.Content = sp;
                return;
            }

            triggerBtn.Background = pending ? GetBrush("BootingBgBrush") : GetBrush("InputFillBrush");
            triggerBtn.BorderBrush = pending ? GetBrush("BootingBorderBrush") : GetBrush("InputBorderBrush");

            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            g.Children.Add(new TextBlock
            {
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                Text = "\uE713",
                FontSize = 12,
                Foreground = pending ? GetBrush("BootingAccentBrush") : GetBrush("ChipTextBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 7, 0)
            });

            var mid = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };

            if (opts.Count == 1)
            {
                var o = opts[0];
                string valLabel = o.FormatValueLabel(ScriptOptionParser.GetEffectiveOptionValue(sc, o));
                mid.Children.Add(new TextBlock
                {
                    Text = o.EffectiveLabel,
                    FontSize = 11.5,
                    FontWeight = FontWeights.Medium,
                    Foreground = GetBrush("TextSecondaryBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 7, 0)
                });
                mid.Children.Add(CreateOptionValueChip(valLabel, highlightPending: pending));
                if (pending)
                {
                    mid.Children.Add(new TextBlock
                    {
                        Text = "· Restart to apply",
                        FontSize = 10.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = GetBrush("BootingAccentBrush"),
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(7, 0, 0, 0)
                    });
                }
            }
            else
            {
                mid.Children.Add(new TextBlock
                {
                    Text = "Options",
                    FontSize = 11.5,
                    FontWeight = FontWeights.Medium,
                    Foreground = GetBrush("TextSecondaryBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 6, 0)
                });

                int shown = Math.Min(2, opts.Count);
                for (int i = 0; i < shown; i++)
                {
                    var o = opts[i];
                    string valLabel = o.FormatValueLabel(ScriptOptionParser.GetEffectiveOptionValue(sc, o));
                    var chip = CreateOptionValueChip($"{o.EffectiveLabel}: {valLabel}", highlightPending: pending);
                    if (i > 0) chip.Margin = new Thickness(5, 0, 0, 0);
                    mid.Children.Add(chip);
                }
                if (opts.Count > shown)
                {
                    mid.Children.Add(new TextBlock
                    {
                        Text = $"+{opts.Count - shown}",
                        FontSize = 10.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = GetBrush("TextMutedBrush"),
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(5, 0, 0, 0)
                    });
                }
                if (pending)
                {
                    mid.Children.Add(new TextBlock
                    {
                        Text = "· Restart",
                        FontSize = 10.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = GetBrush("BootingAccentBrush"),
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(6, 0, 0, 0)
                    });
                }
            }

            Grid.SetColumn(mid, 1);
            g.Children.Add(mid);

            var chev = new TextBlock
            {
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                Text = "\uE70D",
                FontSize = 9.5,
                Foreground = pending ? GetBrush("BootingAccentBrush") : GetBrush("TextSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0)
            };
            Grid.SetColumn(chev, 2);
            g.Children.Add(chev);

            triggerBtn.Content = g;
        }

        void RebuildPopupContent()
        {
            popupRootStack.Children.Clear();

            bool running = live?.Running == true;
            bool pending = IsPendingRestart();
            bool sshReady = !_isServicesBusy && !_isPowerBusy && _config.Profile.IsControlConfigured && !_demoMode;

            // Header bar
            var headerGrid = new Grid { Margin = new Thickness(2, 0, 2, 8) };
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            headerGrid.Children.Add(new TextBlock
            {
                Text = $"SCRIPT OPTIONS · {sc.DisplayName.ToUpperInvariant()}",
                FontSize = 9.5,
                FontWeight = FontWeights.Bold,
                Foreground = GetBrush("TextMutedBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            var statusPill = CreateStatusPill(
                running ? GetBrush("OnlineBgBrush") : GetBrush("OfflineBgBrush"),
                running ? GetBrush("OnlineAccentBrush") : GetBrush("OfflineAccentBrush"),
                running ? "Running" : "Stopped");
            Grid.SetColumn(statusPill, 1);
            headerGrid.Children.Add(statusPill);
            popupRootStack.Children.Add(headerGrid);

            var optionsScroll = new ScrollViewer
            {
                MaxHeight = 350,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            var optionsStack = new StackPanel();

            for (int optIdx = 0; optIdx < sc.DetectedOptions.Count; optIdx++)
            {
                var opt = sc.DetectedOptions[optIdx];
                if (optIdx > 0)
                {
                    optionsStack.Children.Add(new Border
                    {
                        Height = 1,
                        Background = GetBrush("DividerBrush"),
                        Margin = new Thickness(0, 9, 0, 9)
                    });
                }

                string selectedVal = ScriptOptionParser.GetEffectiveOptionValue(sc, opt);
                string? liveVal = ScriptOptionParser.TryInferRunningOptionValue(opt, live);

                // Option Title + Active Chip
                var optHeader = new Grid { Margin = new Thickness(2, 0, 2, 3) };
                optHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                optHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                optHeader.Children.Add(new TextBlock
                {
                    Text = opt.EffectiveLabel,
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = GetBrush("TextPrimaryBrush"),
                    VerticalAlignment = VerticalAlignment.Center
                });

                bool optPending = running && liveVal is not null && !ScriptOptionParser.ValuesEquivalent(opt, selectedVal, liveVal);
                var activeChip = CreateOptionValueChip(opt.FormatValueLabel(selectedVal), highlightPending: optPending);
                Grid.SetColumn(activeChip, 1);
                optHeader.Children.Add(activeChip);
                optionsStack.Children.Add(optHeader);

                if (!string.IsNullOrWhiteSpace(opt.Description))
                {
                    optionsStack.Children.Add(new TextBlock
                    {
                        Text = opt.Description,
                        FontSize = 10.5,
                        Foreground = GetBrush("TextSecondaryBrush"),
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(2, 0, 2, 7)
                    });
                }

                if (opt.Kind == ScriptOptionKind.Bool)
                {
                    bool isOn = ScriptOptionDefinition.IsTruthy(selectedVal);
                    var toggleRow = new Border
                    {
                        Background = GetBrush("SubtleSurfaceBrush"),
                        BorderBrush = GetBrush("DividerBrush"),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(8),
                        Padding = new Thickness(10, 7, 10, 7),
                        Margin = new Thickness(0, 2, 0, 0)
                    };
                    var tg = new Grid();
                    tg.Children.Add(new TextBlock
                    {
                        Text = isOn ? "Enabled" : "Disabled",
                        FontSize = 11.5,
                        FontWeight = FontWeights.Medium,
                        Foreground = isOn ? GetBrush("ChipTextBrush") : GetBrush("TextSecondaryBrush"),
                        VerticalAlignment = VerticalAlignment.Center
                    });
                    var cb = new CheckBox
                    {
                        Style = (Style)Application.Current.Resources["ToggleSwitchStyle"],
                        IsChecked = isOn,
                        HorizontalAlignment = HorizontalAlignment.Right
                    };
                    var capturedOpt = opt;
                    cb.Click += (_, _) =>
                    {
                        string nextVal = cb.IsChecked == true ? "true" : "false";
                        ScriptOptionParser.SetOptionValue(sc, capturedOpt.Name, nextVal);
                        SaveConfigSafe();
                        changedWhileOpen = true;
                        UpdateTriggerVisual();
                        RebuildPopupContent();
                    };
                    tg.Children.Add(cb);
                    toggleRow.Child = tg;
                    optionsStack.Children.Add(toggleRow);
                }
                else if (opt.Kind == ScriptOptionKind.Choice && opt.Choices.Count > 0)
                {
                    var choicesPanel = new StackPanel();
                    bool matchedPreset = false;

                    foreach (var choice in opt.Choices)
                    {
                        bool isSelected = ScriptOptionParser.ValuesEquivalent(opt, selectedVal, choice.Value);
                        if (isSelected) matchedPreset = true;
                        bool isLiveNow = running && liveVal is not null && ScriptOptionParser.ValuesEquivalent(opt, liveVal, choice.Value);

                        var rowGrid = new Grid();
                        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                        // Radio indicator
                        var radioOuter = new Border
                        {
                            Width = 14,
                            Height = 14,
                            CornerRadius = new CornerRadius(7),
                            BorderBrush = isSelected ? GetBrush("ChipTextBrush") : GetBrush("TextMutedBrush"),
                            BorderThickness = new Thickness(isSelected ? 1.5 : 1.2),
                            Margin = new Thickness(0, 2, 9, 0),
                            VerticalAlignment = VerticalAlignment.Top,
                            Child = isSelected
                                ? new Ellipse
                                {
                                    Width = 6,
                                    Height = 6,
                                    Fill = GetBrush("ChipTextBrush"),
                                    HorizontalAlignment = HorizontalAlignment.Center,
                                    VerticalAlignment = VerticalAlignment.Center
                                }
                                : null
                        };
                        Grid.SetColumn(radioOuter, 0);
                        rowGrid.Children.Add(radioOuter);

                        var txtStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                        var lblLine = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                        lblLine.Children.Add(new TextBlock
                        {
                            Text = choice.EffectiveLabel,
                            FontSize = 12,
                            FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Medium,
                            Foreground = isSelected ? GetBrush("TextPrimaryBrush") : GetBrush("TextPrimaryBrush"),
                            VerticalAlignment = VerticalAlignment.Center
                        });

                        if (isLiveNow)
                        {
                            lblLine.Children.Add(new Border
                            {
                                Background = GetBrush("OnlineBgBrush"),
                                BorderBrush = GetBrush("OnlineBorderBrush"),
                                BorderThickness = new Thickness(1),
                                CornerRadius = new CornerRadius(6),
                                Padding = new Thickness(5, 0.5, 5, 0.5),
                                Margin = new Thickness(6, 0, 0, 0),
                                VerticalAlignment = VerticalAlignment.Center,
                                Child = new TextBlock
                                {
                                    Text = "live",
                                    FontSize = 9.5,
                                    FontWeight = FontWeights.SemiBold,
                                    Foreground = GetBrush("OnlineAccentBrush")
                                }
                            });
                        }
                        txtStack.Children.Add(lblLine);

                        if (!string.IsNullOrWhiteSpace(choice.Description))
                        {
                            txtStack.Children.Add(new TextBlock
                            {
                                Text = choice.Description,
                                FontSize = 10.5,
                                Foreground = GetBrush("TextSecondaryBrush"),
                                TextWrapping = TextWrapping.Wrap,
                                Margin = new Thickness(0, 1.5, 0, 0)
                            });
                        }

                        Grid.SetColumn(txtStack, 1);
                        rowGrid.Children.Add(txtStack);

                        if (isSelected)
                        {
                            var checkGlyph = new TextBlock
                            {
                                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                                Text = "\uE73E",
                                FontSize = 11.5,
                                Foreground = GetBrush("ChipTextBrush"),
                                VerticalAlignment = VerticalAlignment.Center,
                                Margin = new Thickness(8, 0, 0, 0)
                            };
                            Grid.SetColumn(checkGlyph, 2);
                            rowGrid.Children.Add(checkGlyph);
                        }

                        var choiceBtn = new Button
                        {
                            Style = (Style)Application.Current.Resources["TrayMenuItemStyle"],
                            HorizontalContentAlignment = HorizontalAlignment.Stretch,
                            Padding = new Thickness(8, 6.5, 8, 6.5),
                            Margin = new Thickness(0, 0, 0, 3),
                            Background = isSelected ? GetBrush("NavPillActiveBgBrush") : Brushes.Transparent,
                            Content = rowGrid
                        };

                        var capturedOpt = opt;
                        var capturedVal = choice.Value;
                        choiceBtn.Click += (_, _) =>
                        {
                            ScriptOptionParser.SetOptionValue(sc, capturedOpt.Name, capturedVal);
                            SaveConfigSafe();
                            changedWhileOpen = true;
                            UpdateTriggerVisual();
                            RebuildPopupContent();
                        };

                        var choiceWrap = new Border
                        {
                            BorderBrush = isSelected ? GetBrush("NavPillActiveBorderBrush") : Brushes.Transparent,
                            BorderThickness = new Thickness(1),
                            CornerRadius = new CornerRadius(8),
                            Margin = new Thickness(0, 0, 0, 3),
                            Child = choiceBtn
                        };
                        choiceBtn.Margin = new Thickness(0);
                        choicesPanel.Children.Add(choiceWrap);
                    }

                    optionsStack.Children.Add(choicesPanel);

                    if (opt.AllowCustom)
                    {
                        var customRow = new Grid { Margin = new Thickness(0, 4, 0, 0) };
                        customRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                        customRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
                        customRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                        var customBox = new TextBox
                        {
                            Style = (Style)Application.Current.Resources["ModernTextBox"],
                            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                            FontSize = 11.5,
                            MinHeight = 29,
                            Padding = new Thickness(8, 4, 8, 4),
                            Text = !matchedPreset ? selectedVal : string.Empty,
                            ToolTip = "Enter a custom value (e.g. 48k, 96k, or exact integer)"
                        };

                        // Clean subtle watermark when empty
                        var boxHost = new Grid();
                        boxHost.Children.Add(customBox);
                        var placeholder = new TextBlock
                        {
                            Text = ScriptOptionParser.IsContextLikeOption(opt)
                                ? "Custom value (e.g. 48k, 96k)…"
                                : "Custom value…",
                            FontSize = 11,
                            Foreground = GetBrush("TextMutedBrush"),
                            IsHitTestVisible = false,
                            VerticalAlignment = VerticalAlignment.Center,
                            Margin = new Thickness(10, 0, 8, 0),
                            Visibility = string.IsNullOrEmpty(customBox.Text) ? Visibility.Visible : Visibility.Collapsed
                        };
                        customBox.TextChanged += (_, _) =>
                            placeholder.Visibility = string.IsNullOrEmpty(customBox.Text) ? Visibility.Visible : Visibility.Collapsed;
                        boxHost.Children.Add(placeholder);

                        Grid.SetColumn(boxHost, 0);
                        customRow.Children.Add(boxHost);

                        var setBtn = new Button
                        {
                            Style = (Style)Application.Current.Resources["SecondaryButton"],
                            Content = "Set",
                            Padding = new Thickness(10, 5, 10, 5),
                            FontSize = 11.5
                        };

                        var capturedOpt = opt;
                        void ApplyCustom()
                        {
                            string raw = ScriptOptionParser.SanitizeOptionValue(customBox.Text);
                            if (string.IsNullOrWhiteSpace(raw)) return;
                            ScriptOptionParser.SetOptionValue(sc, capturedOpt.Name, raw);
                            SaveConfigSafe();
                            changedWhileOpen = true;
                            UpdateTriggerVisual();
                            RebuildPopupContent();
                        }

                        setBtn.Click += (_, _) => ApplyCustom();
                        customBox.KeyDown += (_, e) =>
                        {
                            if (e.Key == Key.Enter)
                            {
                                ApplyCustom();
                                e.Handled = true;
                            }
                        };

                        Grid.SetColumn(setBtn, 2);
                        customRow.Children.Add(setBtn);
                        optionsStack.Children.Add(customRow);
                    }
                }
                else
                {
                    var textRow = new Grid { Margin = new Thickness(0, 2, 0, 0) };
                    textRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    textRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
                    textRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var valBox = new TextBox
                    {
                        Style = (Style)Application.Current.Resources["ModernTextBox"],
                        FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                        FontSize = 11.5,
                        MinHeight = 29,
                        Padding = new Thickness(8, 4, 8, 4),
                        Text = selectedVal
                    };
                    Grid.SetColumn(valBox, 0);
                    textRow.Children.Add(valBox);

                    var setBtn = new Button
                    {
                        Style = (Style)Application.Current.Resources["SecondaryButton"],
                        Content = "Set",
                        Padding = new Thickness(10, 5, 10, 5),
                        FontSize = 11.5
                    };

                    var capturedOpt = opt;
                    void ApplyText()
                    {
                        string raw = ScriptOptionParser.SanitizeOptionValue(valBox.Text);
                        ScriptOptionParser.SetOptionValue(sc, capturedOpt.Name, raw);
                        SaveConfigSafe();
                        changedWhileOpen = true;
                        UpdateTriggerVisual();
                        RebuildPopupContent();
                    }

                    setBtn.Click += (_, _) => ApplyText();
                    valBox.KeyDown += (_, e) =>
                    {
                        if (e.Key == Key.Enter)
                        {
                            ApplyText();
                            e.Handled = true;
                        }
                    };

                    Grid.SetColumn(setBtn, 2);
                    textRow.Children.Add(setBtn);
                    optionsStack.Children.Add(textRow);
                }
            }

            optionsScroll.Content = optionsStack;
            popupRootStack.Children.Add(optionsScroll);

            // Pending restart callout when running and changed
            if (running && pending)
            {
                popupRootStack.Children.Add(new Border
                {
                    Background = GetBrush("BootingBgBrush"),
                    BorderBrush = GetBrush("BootingBorderBrush"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(9, 6, 9, 6),
                    Margin = new Thickness(0, 8, 0, 0),
                    Child = new TextBlock
                    {
                        Text = "Saved — restart now or stop/start manually to apply.",
                        FontSize = 10.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = GetBrush("BootingAccentBrush"),
                        TextWrapping = TextWrapping.Wrap
                    }
                });
            }

            popupRootStack.Children.Add(new Border
            {
                Height = 1,
                Background = GetBrush("DividerBrush"),
                Margin = new Thickness(0, 9, 0, 8)
            });

            // Footer: Done (keep queued for manual stop/restart) + Restart / Start action
            var footer = new Grid();
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var closeBtn = new Button
            {
                Style = (Style)Application.Current.Resources["SubtleButton"],
                Content = "Done",
                Padding = new Thickness(10, 5, 10, 5),
                FontSize = 11.5
            };
            closeBtn.Click += (_, _) => popup.IsOpen = false;
            Grid.SetColumn(closeBtn, 0);
            footer.Children.Add(closeBtn);

            if (running)
            {
                var restartMenuBtn = new Button
                {
                    Style = (Style)Application.Current.Resources[pending ? "PrimaryGradientButton" : "SecondaryButton"],
                    Padding = new Thickness(11, 5.5, 11, 5.5),
                    FontSize = 11.5,
                    IsEnabled = sshReady,
                    ToolTip = "Stop and relaunch this script with the selected options",
                    Content = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Children =
                        {
                            new TextBlock
                            {
                                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                                Text = "\uE72C",
                                FontSize = 11,
                                VerticalAlignment = VerticalAlignment.Center,
                                Margin = new Thickness(0, 0, 5, 0)
                            },
                            new TextBlock
                            {
                                Text = pending ? "Restart to Apply" : "Restart",
                                FontWeight = FontWeights.SemiBold,
                                VerticalAlignment = VerticalAlignment.Center
                            }
                        }
                    }
                };
                restartMenuBtn.Click += (_, _) =>
                {
                    suppressCloseRerender = true;
                    popup.IsOpen = false;
                    _ = RestartScriptAsync(sc);
                };
                Grid.SetColumn(restartMenuBtn, 2);
                footer.Children.Add(restartMenuBtn);
            }
            else
            {
                var startMenuBtn = new Button
                {
                    Style = (Style)Application.Current.Resources["SecondaryButton"],
                    Padding = new Thickness(11, 5.5, 11, 5.5),
                    FontSize = 11.5,
                    IsEnabled = sshReady,
                    Background = GetBrush("OnlineBgBrush"),
                    BorderBrush = GetBrush("OnlineBorderBrush"),
                    Foreground = GetBrush("OnlineAccentBrush"),
                    ToolTip = "Launch this script now with the selected options",
                    Content = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Children =
                        {
                            new TextBlock
                            {
                                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                                Text = "\uE768",
                                FontSize = 10.5,
                                VerticalAlignment = VerticalAlignment.Center,
                                Margin = new Thickness(0, 0, 5, 0)
                            },
                            new TextBlock
                            {
                                Text = "Start Now",
                                FontWeight = FontWeights.SemiBold,
                                VerticalAlignment = VerticalAlignment.Center
                            }
                        }
                    }
                };
                startMenuBtn.Click += (_, _) =>
                {
                    suppressCloseRerender = true;
                    popup.IsOpen = false;
                    _ = StartScriptAsync(sc);
                };
                Grid.SetColumn(startMenuBtn, 2);
                footer.Children.Add(startMenuBtn);
            }

            popupRootStack.Children.Add(footer);
        }

        UpdateTriggerVisual();

        triggerBtn.Click += (_, _) =>
        {
            if (!popup.IsOpen)
            {
                changedWhileOpen = false;
                suppressCloseRerender = false;
                RebuildPopupContent();
            }
            popup.IsOpen = !popup.IsOpen;
        };

        popup.Closed += (_, _) =>
        {
            if (changedWhileOpen && !suppressCloseRerender)
            {
                RenderPinnedServicesOnHome();
                RenderScriptServiceCards();
            }
        };

        container.Children.Add(triggerBtn);
        container.Children.Add(popup);
        return container;
    }

    private Border CreateOptionValueChip(string text, bool highlightPending = false) => new()
    {
        Background = highlightPending ? GetBrush("BootingBgBrush") : GetBrush("ChipFillBrush"),
        BorderBrush = highlightPending ? GetBrush("BootingBorderBrush") : GetBrush("NavPillActiveBorderBrush"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(6, 1, 6, 1),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock
        {
            Text = text,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = highlightPending ? GetBrush("BootingAccentBrush") : GetBrush("ChipTextBrush"),
            VerticalAlignment = VerticalAlignment.Center
        }
    };

    // -------------------------------------------------------------------------
    // UI Builders
    // -------------------------------------------------------------------------

    private (Brush Bg, Brush Fg, string Label) ResolveWinBadge(RemoteServiceStatus? live)
    {
        if (live is null) return (GetBrush("OfflineBgBrush"), GetBrush("OfflineAccentBrush"), "Unknown");
        if (!live.Exists) return (GetBrush("BootingBgBrush"), GetBrush("BootingAccentBrush"), "Not Found");
        if (live.IsRunning) return (GetBrush("OnlineBgBrush"), GetBrush("OnlineAccentBrush"), "Running");
        if (live.IsDisabled) return (GetBrush("DangerBgBrush"), GetBrush("DangerAccentBrush"), "Disabled");
        return (GetBrush("OfflineBgBrush"), GetBrush("OfflineAccentBrush"), live.Status);
    }

    private (Brush Bg, Brush Fg, string Label) ResolveScriptBadge(RemoteScriptServiceStatus? live)
    {
        if (live is null) return (GetBrush("OfflineBgBrush"), GetBrush("OfflineAccentBrush"), "Unknown");
        if (live.Running && live.HealthOk == true) return (GetBrush("OnlineBgBrush"), GetBrush("OnlineAccentBrush"), "Ready");
        if (live.Running) return (GetBrush("ChipFillBrush"), GetBrush("ChipTextBrush"), "Running");
        return (GetBrush("OfflineBgBrush"), GetBrush("OfflineAccentBrush"), "Stopped");
    }

    private static Border CreateStatusPill(Brush bg, Brush fg, string text, double marginLeft = 0)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(new Ellipse { Width = 6, Height = 6, Fill = fg, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center });
        sp.Children.Add(new TextBlock { Text = text, FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = fg, VerticalAlignment = VerticalAlignment.Center });

        return new Border
        {
            Background = bg,
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(7, 2, 7, 2),
            Margin = new Thickness(marginLeft, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = sp
        };
    }

    private Border CreateRowDivider() => new()
    {
        Height = 1,
        Background = GetBrush("DividerBrush"),
        Margin = new Thickness(0, 8, 0, 8)
    };

    private Border CreateEmptyCard(string title, string body) => new()
    {
        Background = GetBrush("CardFillBrush"),
        BorderBrush = GetBrush("CardBorderBrush"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(12),
        Padding = new Thickness(15),
        Child = new StackPanel
        {
            Children =
            {
                new TextBlock { Text = title, FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = GetBrush("TextPrimaryBrush") },
                new TextBlock { Text = body, FontSize = 11.5, Foreground = GetBrush("TextSecondaryBrush"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) }
            }
        }
    };
}
