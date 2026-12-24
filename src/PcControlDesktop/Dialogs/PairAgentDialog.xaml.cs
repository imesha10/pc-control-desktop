using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using PcControl.Protocol;
using PcControlDesktop.Interop;
using PcControlDesktop.Models;
using PcControlDesktop.Services;

namespace PcControlDesktop.Dialogs;

public partial class PairAgentDialog : Window
{
    private readonly AppConfig _config;
    private readonly AgentDiscoveryService _discovery;
    private readonly Action _saveConfig;
    private readonly CancellationTokenSource _dialogCts = new();

    private string _selectedIp = string.Empty;
    private int _selectedPort = ProtocolConstants.DefaultAgentPort;
    private string _selectedThumbprint = string.Empty;
    private string _selectedDisplayName = string.Empty;
    private RemoteOsKind _selectedOsKind = RemoteOsKind.Auto;
    private bool _selectedPairingActive;
    private bool _isScanning;
    private bool _isBusy;
    private bool _suppressCodeFormatting;

    public HostWorkspace? PairedWorkspace { get; private set; }
    public bool SshConfigured { get; private set; }

    public PairAgentDialog(
        AppConfig config,
        AgentDiscoveryService discovery,
        Action saveConfig,
        PcProfile? prefillProfile = null)
    {
        InitializeComponent();
        _config = config;
        _discovery = discovery;
        _saveConfig = saveConfig;

        if (prefillProfile is not null)
        {
            if (!string.IsNullOrWhiteSpace(prefillProfile.HostIp))
                ManualIpBox.Text = prefillProfile.HostIp.Trim();
            ManualPortBox.Text = prefillProfile.EffectiveAgentPort.ToString();
        }

        _discovery.AgentsChanged += OnDiscoveryAgentsChanged;
        Loaded += async (_, _) =>
        {
            RenderDiscoveredAgents();
            await RunLanScanAsync();
        };
        Closed += (_, _) =>
        {
            _discovery.AgentsChanged -= OnDiscoveryAgentsChanged;
            _dialogCts.Cancel();
            _dialogCts.Dispose();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource hs && hs.CompositionTarget is not null)
            hs.CompositionTarget.BackgroundColor = Colors.Transparent;
        NativeMethods.ApplyWindows11Backdrop(this, ThemeManager.IsDarkMode, useAcrylic: false, midnightOled: ThemeManager.IsMidnightOled);
    }

    private void OnDiscoveryAgentsChanged()
    {
        if (_dialogCts.IsCancellationRequested) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (!_dialogCts.IsCancellationRequested && StepDiscoverPanel.Visibility == Visibility.Visible)
                RenderDiscoveredAgents();
        });
    }

    private async Task RunLanScanAsync()
    {
        if (_isScanning || _dialogCts.IsCancellationRequested) return;
        _isScanning = true;
        RescanLanBtn.IsEnabled = false;
        RescanLanBtnText.Text = "Scanning…";
        ScanProgressBar.Visibility = Visibility.Visible;
        ScanStatusText.Text = $"Scanning local network (UDP {ProtocolConstants.DiscoveryUdpPort})…";
        DiscoverErrorBorder.Visibility = Visibility.Collapsed;

        try
        {
            await _discovery.ScanLanAsync(_dialogCts.Token, waitMs: 950);
            RenderDiscoveredAgents();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ScanStatusText.Text = $"LAN scan warning: {ex.Message}";
        }
        finally
        {
            _isScanning = false;
            if (!_dialogCts.IsCancellationRequested)
            {
                RescanLanBtn.IsEnabled = true;
                RescanLanBtnText.Text = "Rescan";
                ScanProgressBar.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void RenderDiscoveredAgents()
    {
        var agents = _discovery.GetDiscoveredAgents(includeStale: false);
        DiscoveredAgentsListPanel.Children.Clear();

        if (agents.Count == 0)
        {
            ScanStatusText.Text = _isScanning
                ? $"Scanning local network (UDP {ProtocolConstants.DiscoveryUdpPort})…"
                : "No LAN agents detected yet — start PcControlAgent or enter an IP below.";

            DiscoveredAgentsListPanel.Children.Add(new Border
            {
                Background = GetBrush("SubtleSurfaceBrush"),
                BorderBrush = GetBrush("DividerBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(12, 11, 12, 11),
                Child = new StackPanel
                {
                    Children =
                    {
                        new TextBlock
                        {
                            Text = "No PcControlAgent beacons found on this subnet.",
                            FontSize = 12,
                            FontWeight = FontWeights.SemiBold,
                            Foreground = GetBrush("TextPrimaryBrush")
                        },
                        new TextBlock
                        {
                            Text = "Install & run PcControlAgent on your remote Windows or Linux PC, then click Rescan — or enter its IP & port below.",
                            FontSize = 10.8,
                            Foreground = GetBrush("TextSecondaryBrush"),
                            TextWrapping = TextWrapping.Wrap,
                            Margin = new Thickness(0, 3, 0, 0)
                        }
                    }
                }
            });
            return;
        }

        ScanStatusText.Text = $"Found {agents.Count} PcControlAgent instance(s) on LAN — click one to pair";

        foreach (var agent in agents)
        {
            DiscoveredAgentsListPanel.Children.Add(BuildAgentRowCard(agent));
        }
    }

    private Border BuildAgentRowCard(DiscoveredAgent agent)
    {
        bool isLinux = agent.OsKind == RemoteOsKind.Linux;
        string osLabel = isLinux ? "Linux" : (agent.OsKind == RemoteOsKind.Windows ? "Windows" : "Host");

        HostWorkspace? existingPaired = _config.Hosts.FirstOrDefault(h =>
            h.Profile.Agent is { Enabled: true, HasCredentials: true } a &&
            ((!string.IsNullOrWhiteSpace(agent.OsId) && !string.IsNullOrWhiteSpace(a.OsId) &&
              a.OsId.Equals(agent.OsId, StringComparison.OrdinalIgnoreCase)) ||
             (!string.IsNullOrWhiteSpace(agent.TlsThumbprint) &&
              a.NormalizedThumbprint.Equals(agent.TlsThumbprint, StringComparison.OrdinalIgnoreCase))));

        var incomingIdentity = new HostIdentity(
            Id: null,
            MachineId: agent.MachineId,
            MacAddress: agent.MacAddress,
            HostIp: agent.IpAddress,
            OsKind: agent.OsKind == RemoteOsKind.Auto ? string.Empty : agent.OsKind.ToString(),
            OsId: agent.OsId);

        HostWorkspace? dualBootPartner = _config.Hosts.FirstOrDefault(h =>
            DualBootMatcher.AreDualBootSiblings(incomingIdentity, h.Profile.ToHostIdentity(h.Id)));

        var (statusBg, statusFg, statusLabel) = existingPaired is not null
            ? (GetBrush("OnlineBgBrush"), GetBrush("OnlineAccentBrush"), agent.PairingActive ? "Paired · Code Ready" : "Already Paired")
            : (agent.PairingActive
                ? (GetBrush("ChipFillBrush"), GetBrush("ChipTextBrush"), "Code Ready")
                : (GetBrush("BootingBgBrush"), GetBrush("BootingAccentBrush"), "Run 'PcControlAgent pair' on host"));

        var cardBorder = new Border
        {
            Background = GetBrush("SubtleSurfaceBrush"),
            BorderBrush = agent.PairingActive ? GetBrush("NavPillActiveBorderBrush") : GetBrush("DividerBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Margin = new Thickness(0, 0, 0, 7)
        };

        var btn = new Button
        {
            Style = (Style)Application.Current.Resources["TrayMenuItemStyle"],
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(11, 9, 11, 9)
        };

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var iconBox = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(9),
            Background = isLinux ? GetBrush("SleepBgBrush") : GetBrush("ChipFillBrush"),
            BorderBrush = isLinux ? GetBrush("SleepBorderBrush") : GetBrush("NavPillActiveBorderBrush"),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                Text = isLinux ? "\uE756" : "\uE7F4",
                FontSize = 15,
                Foreground = isLinux ? GetBrush("SleepAccentBrush") : GetBrush("ChipTextBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        Grid.SetColumn(iconBox, 0);
        row.Children.Add(iconBox);

        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };

        var titleWrap = new WrapPanel { Orientation = Orientation.Horizontal };
        titleWrap.Children.Add(new TextBlock
        {
            Text = agent.DisplayName,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = GetBrush("TextPrimaryBrush"),
            VerticalAlignment = VerticalAlignment.Center
        });
        titleWrap.Children.Add(CreatePill(
            isLinux ? GetBrush("SleepBgBrush") : GetBrush("ChipFillBrush"),
            isLinux ? GetBrush("SleepAccentBrush") : GetBrush("ChipTextBrush"),
            osLabel,
            marginLeft: 6));

        if (dualBootPartner is not null)
        {
            titleWrap.Children.Add(CreatePill(
                GetBrush("BootingBgBrush"),
                GetBrush("BootingAccentBrush"),
                $"Dual-Boot Partner of {dualBootPartner.Profile.DisplayName}",
                marginLeft: 5));
        }
        info.Children.Add(titleWrap);

        string endpointMeta = string.IsNullOrWhiteSpace(agent.MacAddress)
            ? $"{agent.IpAddress}:{agent.AgentPort}"
            : $"{agent.IpAddress}:{agent.AgentPort}  ·  {agent.MacAddress}";
        info.Children.Add(new TextBlock
        {
            Text = endpointMeta,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 10,
            Foreground = GetBrush("TextSecondaryBrush"),
            Margin = new Thickness(0, 2.5, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        var statusRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        statusRow.Children.Add(CreatePill(statusBg, statusFg, statusLabel, marginLeft: 0, showDot: true));
        info.Children.Add(statusRow);

        Grid.SetColumn(info, 1);
        row.Children.Add(info);

        var chevron = new TextBlock
        {
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            Text = "\uE76C",
            FontSize = 10.5,
            Foreground = GetBrush("TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(chevron, 2);
        row.Children.Add(chevron);

        btn.Content = row;
        var captured = agent;
        btn.Click += async (_, _) => await SelectDiscoveredAgentAsync(captured);
        cardBorder.Child = btn;
        return cardBorder;
    }

    private async Task SelectDiscoveredAgentAsync(DiscoveredAgent agent)
    {
        if (_isBusy) return;
        _selectedIp = agent.IpAddress;
        _selectedPort = agent.AgentPort;
        _selectedThumbprint = agent.TlsThumbprint;
        _selectedDisplayName = agent.DisplayName;
        _selectedOsKind = agent.OsKind;
        _selectedPairingActive = agent.PairingActive;

        EnterStepCode();
        await RefreshSelectedHostPairingStatusAsync(quiet: true);
    }

    private async void OnManualConnectClick(object sender, RoutedEventArgs e)
        => await ConnectManualTargetAsync();

    private async void OnManualBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await ConnectManualTargetAsync();
        }
    }

    private async Task ConnectManualTargetAsync()
    {
        if (_isBusy) return;
        string ip = ManualIpBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(ip))
        {
            ShowDiscoverError("Enter the remote PC's IP address or hostname.");
            return;
        }

        int port = int.TryParse(ManualPortBox.Text.Trim(), out int p) && p is >= 1 and <= 65535
            ? p
            : ProtocolConstants.DefaultAgentPort;

        _isBusy = true;
        ManualConnectBtn.IsEnabled = false;
        ManualConnectBtnText.Text = "Probing…";
        DiscoverErrorBorder.Visibility = Visibility.Collapsed;

        try
        {
            var res = await AgentClient.Shared.GetPairingStatusAsync(ip, port, expectedThumbprint: null, _dialogCts.Token);
            if (!res.Success || res.Status is null)
            {
                ShowDiscoverError(string.IsNullOrWhiteSpace(res.Error)
                    ? $"Could not reach PcControlAgent at {ip}:{port}."
                    : res.Error);
                return;
            }

            string thumb = AgentConnectionConfig.NormalizeThumbprint(res.ObservedThumbprint ?? res.Status.TlsThumbprint);
            if (string.IsNullOrEmpty(thumb))
            {
                ShowDiscoverError("Agent did not present a valid TLS certificate thumbprint.");
                return;
            }

            _selectedIp = ip;
            _selectedPort = port;
            _selectedThumbprint = thumb;
            _selectedDisplayName = !string.IsNullOrWhiteSpace(res.Status.DisplayName)
                ? res.Status.DisplayName
                : (!string.IsNullOrWhiteSpace(res.Status.Hostname) ? res.Status.Hostname : ip);
            _selectedOsKind = PcProfile.ParseOsKind(res.Status.OsKind);
            _selectedPairingActive = res.Status.PairingActive;

            EnterStepCode();
        }
        catch (OperationCanceledException) { }
        finally
        {
            _isBusy = false;
            if (!_dialogCts.IsCancellationRequested)
            {
                ManualConnectBtn.IsEnabled = true;
                ManualConnectBtnText.Text = "Connect";
            }
        }
    }

    private void EnterStepCode()
    {
        StepDiscoverPanel.Visibility = Visibility.Collapsed;
        StepSuccessPanel.Visibility = Visibility.Collapsed;
        StepCodePanel.Visibility = Visibility.Visible;
        PairErrorBorder.Visibility = Visibility.Collapsed;

        UpdateSelectedHostHeader();

        _suppressCodeFormatting = true;
        PairingCodeBox.Text = string.Empty;
        _suppressCodeFormatting = false;
        PairingCodeBox.Focus();
    }

    private void UpdateSelectedHostHeader()
    {
        bool isLinux = _selectedOsKind == RemoteOsKind.Linux;
        SelectedHostOsGlyph.Text = isLinux ? "\uE756" : "\uE7F4";
        SelectedHostNameText.Text = string.IsNullOrWhiteSpace(_selectedDisplayName) ? _selectedIp : _selectedDisplayName;
        SelectedHostOsText.Text = isLinux ? "Linux" : (_selectedOsKind == RemoteOsKind.Windows ? "Windows" : "Agent");
        SelectedHostOsPill.Background = isLinux ? GetBrush("SleepBgBrush") : GetBrush("ChipFillBrush");
        SelectedHostOsText.Foreground = isLinux ? GetBrush("SleepAccentBrush") : GetBrush("ChipTextBrush");
        SelectedHostEndpointText.Text = $"{_selectedIp}:{_selectedPort}";
        SelectedHostThumbprintText.Text = $"TLS SHA-256: {FormatShortThumbprint(_selectedThumbprint)}";

        if (_selectedPairingActive)
        {
            SelectedHostPairPill.Background = GetBrush("OnlineBgBrush");
            SelectedHostPairPillText.Foreground = GetBrush("OnlineAccentBrush");
            SelectedHostPairPillText.Text = "Code Ready";
            PairWindowHintCard.Visibility = Visibility.Collapsed;
        }
        else
        {
            SelectedHostPairPill.Background = GetBrush("BootingBgBrush");
            SelectedHostPairPillText.Foreground = GetBrush("BootingAccentBrush");
            SelectedHostPairPillText.Text = "Not Pairing";
            PairWindowHintText.Text = isLinux
                ? "Run 'sudo pccontrol-agent pair' on the Linux host to display a 6-digit code, then enter it below."
                : "Run 'PcControlAgent pair' on the Windows PC to display a 6-digit code, then enter it below.";
            PairWindowHintCard.Visibility = Visibility.Visible;
        }
    }

    private async void OnRefreshPairStatusClick(object sender, RoutedEventArgs e)
        => await RefreshSelectedHostPairingStatusAsync(quiet: false);

    private async Task RefreshSelectedHostPairingStatusAsync(bool quiet)
    {
        if (string.IsNullOrWhiteSpace(_selectedIp)) return;
        RefreshPairStatusBtn.IsEnabled = false;
        try
        {
            string? pin = string.IsNullOrWhiteSpace(_selectedThumbprint) ? null : _selectedThumbprint;
            var res = await AgentClient.Shared.GetPairingStatusAsync(_selectedIp, _selectedPort, pin, _dialogCts.Token);
            if (res.Success && res.Status is not null)
            {
                _selectedPairingActive = res.Status.PairingActive;
                if (string.IsNullOrWhiteSpace(_selectedThumbprint))
                    _selectedThumbprint = AgentConnectionConfig.NormalizeThumbprint(res.ObservedThumbprint ?? res.Status.TlsThumbprint);
                if (!string.IsNullOrWhiteSpace(res.Status.DisplayName))
                    _selectedDisplayName = res.Status.DisplayName;
                var parsedOs = PcProfile.ParseOsKind(res.Status.OsKind);
                if (parsedOs != RemoteOsKind.Auto)
                    _selectedOsKind = parsedOs;
                UpdateSelectedHostHeader();
                PairErrorBorder.Visibility = Visibility.Collapsed;
            }
            else if (!quiet)
            {
                ShowPairError(res.Error);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (!_dialogCts.IsCancellationRequested)
                RefreshPairStatusBtn.IsEnabled = true;
        }
    }

    private void OnBackToDiscoverClick(object sender, RoutedEventArgs e)
    {
        StepCodePanel.Visibility = Visibility.Collapsed;
        StepSuccessPanel.Visibility = Visibility.Collapsed;
        StepDiscoverPanel.Visibility = Visibility.Visible;
        RenderDiscoveredAgents();
    }

    private void OnNumericPreviewTextInput(object sender, TextCompositionEventArgs e)
        => e.Handled = !e.Text.All(char.IsDigit);

    private void OnCodePreviewTextInput(object sender, TextCompositionEventArgs e)
        => e.Handled = !e.Text.All(c => char.IsDigit(c) || c == '-');

    private void OnPairingCodeChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressCodeFormatting) return;
        string digits = new(PairingCodeBox.Text.Where(char.IsDigit).Take(6).ToArray());
        string formatted = digits.Length > 3 ? $"{digits[..3]}-{digits[3..]}" : digits;
        if (!string.Equals(PairingCodeBox.Text, formatted, StringComparison.Ordinal))
        {
            _suppressCodeFormatting = true;
            PairingCodeBox.Text = formatted;
            PairingCodeBox.CaretIndex = formatted.Length;
            _suppressCodeFormatting = false;
        }
    }

    private async void OnPairingCodeKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await CompletePairingAsync();
        }
    }

    private async void OnCompletePairClick(object sender, RoutedEventArgs e)
        => await CompletePairingAsync();

    private async Task CompletePairingAsync()
    {
        if (_isBusy) return;
        string digits = new(PairingCodeBox.Text.Where(char.IsDigit).ToArray());
        if (digits.Length != 6)
        {
            ShowPairError("Enter all 6 digits of the pairing code shown on the remote host.");
            PairingCodeBox.Focus();
            return;
        }

        if (string.IsNullOrWhiteSpace(_selectedThumbprint))
        {
            ShowPairError("Missing TLS certificate fingerprint. Click Check Status and try again.");
            return;
        }

        _isBusy = true;
        CompletePairBtn.IsEnabled = false;
        CompletePairBtnText.Text = "Pairing…";
        PairErrorBorder.Visibility = Visibility.Collapsed;

        try
        {
            PairingCompleteResponse resp = await AgentClient.Shared.CompletePairingAsync(
                _selectedIp,
                _selectedPort,
                _selectedThumbprint,
                digits,
                clientName: Environment.MachineName,
                clientId: null,
                ct: _dialogCts.Token);

            if (!resp.Success || resp.AgentInfo is null)
            {
                ShowPairError(string.IsNullOrWhiteSpace(resp.Message)
                    ? "Pairing failed. Verify the 6-digit code hasn't expired."
                    : resp.Message);
                return;
            }

            if (string.IsNullOrWhiteSpace(resp.AgentInfo.TlsThumbprint))
                resp.AgentInfo.TlsThumbprint = _selectedThumbprint;
            if (resp.AgentInfo.AgentPort <= 0)
                resp.AgentInfo.AgentPort = _selectedPort;

            HostWorkspace ws = _config.AddOrUpdatePairedAgentHost(_selectedIp, resp, makeActive: true);
            _saveConfig();
            PairedWorkspace = ws;

            EnterStepSuccess(ws);
        }
        catch (OperationCanceledException) { }
        finally
        {
            _isBusy = false;
            if (!_dialogCts.IsCancellationRequested)
            {
                CompletePairBtn.IsEnabled = true;
                CompletePairBtnText.Text = "Pair & Pin Certificate";
            }
        }
    }

    private void EnterStepSuccess(HostWorkspace ws)
    {
        StepDiscoverPanel.Visibility = Visibility.Collapsed;
        StepCodePanel.Visibility = Visibility.Collapsed;
        StepSuccessPanel.Visibility = Visibility.Visible;

        string osStr = ws.Profile.EffectiveOsKind == RemoteOsKind.Linux ? "Linux" : "Windows";
        string macNote = ws.Profile.IsWakeConfigured ? $" · WoL MAC {ws.Profile.MacAddress}" : string.Empty;
        SuccessTitleText.Text = $"Paired with {ws.Profile.DisplayName}!";
        SuccessDetailText.Text = $"{osStr} Agent pinned via TLS 1.3 ({ws.Profile.HostIp}:{ws.Profile.EffectiveAgentPort}){macNote}.";

        var sibling = _config.FindDualBootSibling(ws);
        if (sibling is not null)
        {
            SuccessDualBootLinkedText.Text = $"Dual-boot partner linked with '{sibling.Profile.DisplayName}' — sticky UEFI switching & auto-switch are ready!";
            SuccessDualBootLinkedBanner.Visibility = Visibility.Visible;
        }
        else
        {
            SuccessDualBootLinkedBanner.Visibility = Visibility.Collapsed;
        }

        SshSetupResultBanner.Visibility = Visibility.Collapsed;
        AutoSetupSshBtn.IsEnabled = true;
        AutoSetupSshBtnText.Text = "Also Auto-Setup SSH for Terminal";
    }

    private async void OnAutoSetupSshClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy || PairedWorkspace is null) return;

        _isBusy = true;
        AutoSetupSshBtn.IsEnabled = false;
        AutoSetupSshBtnText.Text = "Deploying Ed25519 key & updating ~/.ssh/config…";
        SshSetupResultBanner.Visibility = Visibility.Collapsed;

        try
        {
            CommandResult res = await AgentClient.Shared.AutoConfigureLocalSshAsync(
                PairedWorkspace.Profile,
                preferredAlias: null,
                ct: _dialogCts.Token);

            SshSetupResultBanner.Visibility = Visibility.Visible;
            if (res.Success)
            {
                _saveConfig();
                SshConfigured = true;
                SshSetupResultBanner.Background = GetBrush("OnlineBgBrush");
                SshSetupResultBanner.BorderBrush = GetBrush("OnlineBorderBrush");
                SshSetupResultText.Foreground = GetBrush("OnlineAccentBrush");
                SshSetupResultText.Text = string.IsNullOrWhiteSpace(res.Detail) ? res.Message : $"{res.Message} {res.Detail}";
                AutoSetupSshBtnText.Text = "SSH Configured ✓";
            }
            else
            {
                SshSetupResultBanner.Background = GetBrush("DangerBgBrush");
                SshSetupResultBanner.BorderBrush = GetBrush("DangerBorderBrush");
                SshSetupResultText.Foreground = GetBrush("DangerAccentBrush");
                SshSetupResultText.Text = res.Message;
                AutoSetupSshBtn.IsEnabled = true;
                AutoSetupSshBtnText.Text = "Retry Auto-Setup SSH";
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            _isBusy = false;
        }
    }

    private async void OnRescanLanClick(object sender, RoutedEventArgs e)
        => await RunLanScanAsync();

    private void OnDoneClick(object sender, RoutedEventArgs e)
    {
        DialogResult = PairedWorkspace is not null;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = PairedWorkspace is not null;
        Close();
    }

    private void OnDialogKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            DialogResult = PairedWorkspace is not null;
            Close();
        }
    }

    private void ShowDiscoverError(string msg)
    {
        DiscoverErrorText.Text = msg;
        DiscoverErrorBorder.Visibility = Visibility.Visible;
    }

    private void ShowPairError(string msg)
    {
        PairErrorText.Text = msg;
        PairErrorBorder.Visibility = Visibility.Visible;
    }

    private static string FormatShortThumbprint(string raw)
    {
        string norm = AgentConnectionConfig.NormalizeThumbprint(raw);
        if (norm.Length <= 16) return string.IsNullOrEmpty(norm) ? "—" : norm;
        return $"{norm[..8]}…{norm[^8..]}";
    }

    private static Border CreatePill(Brush bg, Brush fg, string text, double marginLeft, bool showDot = false)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (showDot)
        {
            sp.Children.Add(new Ellipse
            {
                Width = 5.5,
                Height = 5.5,
                Fill = fg,
                Margin = new Thickness(0, 0, 4.5, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        sp.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 9.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = fg,
            VerticalAlignment = VerticalAlignment.Center
        });

        return new Border
        {
            Background = bg,
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(6.5, 1.5, 6.5, 1.5),
            Margin = new Thickness(marginLeft, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = sp
        };
    }

    private Brush GetBrush(string key) => (Brush)Application.Current.Resources[key];
}
