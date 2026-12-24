using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using PcControlDesktop.Models;
using PcControlDesktop.Services;

namespace PcControlDesktop;

public partial class MainWindow
{
    // =========================================================================
    // DISPLAY & GPU MODES TAB (MONITOR / MOONLIGHT VDD / HEADLESS SERVER VRAM)
    // =========================================================================

    private void PopulateDisplayOptions()
    {
        _config.Display ??= new DisplaySettings();
        DispManageSunshineCheck.IsChecked = _config.Display.ManageSunshine;
        DispSyncSunshineCheck.IsChecked = _config.Display.SyncSunshineOutput;
        DispSuspendShellCheck.IsChecked = _config.Display.SuspendShellInServerMode;
        DispTrimOverlaysCheck.IsChecked = _config.Display.TrimOverlaysInServerMode;
        DispRecycleDwmCheck.IsChecked = _config.Display.RecycleDwmInServerMode;
    }

    private void OnDisplayOptionChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressInputEvents) return;
        _config.Display.ManageSunshine = DispManageSunshineCheck.IsChecked == true;
        _config.Display.SyncSunshineOutput = DispSyncSunshineCheck.IsChecked == true;
        _config.Display.SuspendShellInServerMode = DispSuspendShellCheck.IsChecked == true;
        _config.Display.TrimOverlaysInServerMode = DispTrimOverlaysCheck.IsChecked == true;
        _config.Display.RecycleDwmInServerMode = DispRecycleDwmCheck.IsChecked == true;
        SaveConfigSafe();
    }

    private async void OnRefreshDisplayClick(object sender, RoutedEventArgs e)
        => await RefreshDisplayStatusAsync(quiet: false);

    internal enum DisplayLivePollMode
    {
        Every5Seconds,
        Every1Second,
        Every100Ms,
        Paused
    }

    private void OnToggleDisplayLivePollClick(object sender, RoutedEventArgs e)
    {
        _displayLiveMode = _displayLiveMode switch
        {
            DisplayLivePollMode.Every5Seconds => DisplayLivePollMode.Every1Second,
            DisplayLivePollMode.Every1Second => DisplayLivePollMode.Every100Ms,
            DisplayLivePollMode.Every100Ms => DisplayLivePollMode.Paused,
            _ => DisplayLivePollMode.Every5Seconds
        };

        // Restart stream cleanly when switching between streaming intervals (1s <-> 0.1s)
        StopDisplayStream();
        UpdateDisplayPollingState();

        if (_displayLiveMode == DisplayLivePollMode.Every5Seconds && !_demoMode)
            _ = OnDisplayLivePollTickAsync();
    }

    private void UpdateDisplayPollingState()
    {
        bool eligible = !_demoMode
            && !_isQuitting
            && !_isDisplayBusy
            && _displayLiveMode != DisplayLivePollMode.Paused
            && _activeTab == 1
            && IsVisible
            && WindowState != WindowState.Minimized
            && _config.Profile.IsControlConfigured;

        bool useTimer5s = eligible && _displayLiveMode == DisplayLivePollMode.Every5Seconds;
        bool useStream = eligible && _displayLiveMode is DisplayLivePollMode.Every1Second or DisplayLivePollMode.Every100Ms;

        if (useTimer5s)
        {
            if (!_displayPollTimer.IsEnabled) _displayPollTimer.Start();
        }
        else
        {
            if (_displayPollTimer.IsEnabled) _displayPollTimer.Stop();
        }

        if (useStream)
            StartDisplayStreamIfNeeded();
        else
            StopDisplayStream();

        UpdateLivePollPillVisual();
    }

    private void StartDisplayStreamIfNeeded()
    {
        if (_displayStreamCts is not null) return;
        if (_pcState != PcState.Online) return;

        int intervalMs = _displayLiveMode == DisplayLivePollMode.Every100Ms ? 100 : 1000;
        var cts = new CancellationTokenSource();
        _displayStreamCts = cts;
        int gen = ++_displayStreamGeneration;
        var profile = _config.Profile;
        var settings = _config.Display;

        _ = Task.Run(async () =>
        {
            // Ensure full baseline (GPU name, total VRAM, active displays) is loaded once before streaming deltas
            if (_displaySnapshot is null && !cts.IsCancellationRequested)
            {
                try
                {
                    var init = await _displayController.QueryDisplaySnapshotAsync(profile, settings, cts.Token);
                    if (init.Success && init.Snapshot is not null && !cts.IsCancellationRequested)
                    {
                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (gen != _displayStreamGeneration || _isQuitting) return;
                            _displayLoadedOnce = true;
                            _displaySnapshot = init.Snapshot;
                            RenderDisplayUi();
                        });
                    }
                }
                catch { }
            }

            if (cts.IsCancellationRequested) return;

            try
            {
                await _displayController.StreamGpuVramLiveAsync(
                    profile,
                    settings,
                    intervalMs,
                    getBaseline: () => _displaySnapshot,
                    onSample: sample =>
                    {
                        if (cts.IsCancellationRequested || _isQuitting) return;
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (gen != _displayStreamGeneration || _isQuitting || _isDisplayBusy) return;
                            _displaySnapshot = sample;
                            RenderDisplayUi();

                            var now = DateTime.UtcNow;
                            int minPulseGapMs = _displayLiveMode == DisplayLivePollMode.Every100Ms ? 900 : 400;
                            if ((now - _lastLiveDotPulseUtc).TotalMilliseconds >= minPulseGapMs)
                            {
                                _lastLiveDotPulseUtc = now;
                                PulseLiveDot();
                            }
                        });
                    },
                    cts.Token);
            }
            catch { }
            finally
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (gen == _displayStreamGeneration)
                    {
                        _displayStreamCts?.Dispose();
                        _displayStreamCts = null;
                    }
                });
            }
        }, CancellationToken.None);
    }

    private void StopDisplayStream()
    {
        _displayStreamGeneration++;
        var old = _displayStreamCts;
        _displayStreamCts = null;
        if (old is not null)
        {
            try { old.Cancel(); } catch { }
            old.Dispose();
        }
    }

    private void UpdateLivePollPillVisual()
    {
        switch (_displayLiveMode)
        {
            case DisplayLivePollMode.Every5Seconds:
                DisplayLiveDot.Fill = GetBrush("OnlineAccentBrush");
                DisplayLiveText.Text = "Live · 5s";
                DisplayLiveText.Foreground = GetBrush("OnlineAccentBrush");
                DisplayLivePillBtn.BorderBrush = GetBrush("OnlineBorderBrush");
                DisplayLivePillBtn.ToolTip = "Live GPU VRAM polling every 5s — click for 1s (cycles 5s → 1s → 0.1s → Paused)";
                break;

            case DisplayLivePollMode.Every1Second:
                DisplayLiveDot.Fill = GetBrush("ChipTextBrush");
                DisplayLiveText.Text = "Live · 1s";
                DisplayLiveText.Foreground = GetBrush("ChipTextBrush");
                DisplayLivePillBtn.BorderBrush = GetBrush("NavPillActiveBorderBrush");
                DisplayLivePillBtn.ToolTip = "Live GPU VRAM streaming every 1s — click for 0.1s (10 Hz)";
                break;

            case DisplayLivePollMode.Every100Ms:
                DisplayLiveDot.Fill = GetBrush("BootingAccentBrush");
                DisplayLiveText.Text = "Live · 0.1s";
                DisplayLiveText.Foreground = GetBrush("BootingAccentBrush");
                DisplayLivePillBtn.BorderBrush = GetBrush("BootingBorderBrush");
                DisplayLivePillBtn.ToolTip = "Real-time GPU VRAM streaming every 0.1s (10 Hz) — click to pause";
                break;

            default:
                DisplayLiveDot.Fill = GetBrush("TextMutedBrush");
                DisplayLiveText.Text = "Paused";
                DisplayLiveText.Foreground = GetBrush("TextSecondaryBrush");
                DisplayLivePillBtn.BorderBrush = GetBrush("SecondaryBtnBorderBrush");
                DisplayLivePillBtn.ToolTip = "Live GPU VRAM polling paused — click to resume at 5s";
                break;
        }
    }

    private void PulseLiveDot()
    {
        var pulse = new DoubleAnimation(1.0, 0.25, TimeSpan.FromMilliseconds(220))
        {
            AutoReverse = true,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        DisplayLiveDot.BeginAnimation(OpacityProperty, pulse);
    }

    private async Task OnDisplayLivePollTickAsync()
    {
        if (_demoMode || _displayLiveMode != DisplayLivePollMode.Every5Seconds || _activeTab != 1 || !IsVisible || WindowState == WindowState.Minimized)
            return;
        if (_isDisplayBusy || _isDisplayLivePolling || _pcState != PcState.Online || !_config.Profile.IsControlConfigured)
            return;

        // First scan does full display topology + GPU info; subsequent 5s ticks use ultra-fast VRAM poll
        if (_displaySnapshot is null)
        {
            await RefreshDisplayStatusAsync(quiet: true);
            return;
        }

        _isDisplayLivePolling = true;
        try
        {
            var res = await _displayController.QueryGpuVramFastAsync(
                _config.Profile, _config.Display, _displaySnapshot, _windowCts.Token);
            if (res.Success && res.Snapshot is not null)
            {
                _displaySnapshot = res.Snapshot;
                RenderDisplayUi();
                PulseLiveDot();
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            _isDisplayLivePolling = false;
        }
    }

    private async Task RefreshDisplayStatusAsync(bool quiet)
    {
        if (_isDisplayBusy || _demoMode) return;
        if (!_config.Profile.IsControlConfigured)
        {
            if (!quiet) ShowBanner(BannerKind.Warning, "Host not configured", "Pair with PC Control Agent or configure SSH in Settings first.");
            return;
        }

        SetDisplayBusy(true, "Querying remote displays, VDD driver & GPU VRAM…");
        try
        {
            var res = await _displayController.QueryDisplaySnapshotAsync(_config.Profile, _config.Display, _windowCts.Token);
            if (!res.Success || res.Snapshot is null)
            {
                if (!quiet) ShowBanner(BannerKind.Error, "Could not query display status", res.Message);
                AppendLog(new LogEntry(DateTime.Now, LogLevel.Warning, "Display", res.Message));
                return;
            }

            _displayLoadedOnce = true;
            _displaySnapshot = res.Snapshot;
            RenderDisplayUi();
            if (!quiet)
                ShowBanner(BannerKind.Success, "Display & GPU status refreshed",
                    $"{RemoteDisplayController.FormatVram(res.Snapshot.UsedDedicatedVramMb)} dedicated VRAM used");
        }
        catch (OperationCanceledException) { }
        finally
        {
            SetDisplayBusy(false, string.Empty);
        }
    }

    private async void OnSwitchDisplayModeClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        DisplayModePreset target = tag switch
        {
            "Desk" => DisplayModePreset.DeskMonitor,
            "Moonlight" => DisplayModePreset.MoonlightVdd,
            "Server" => DisplayModePreset.HeadlessServer,
            _ => DisplayModePreset.Unknown
        };
        if (target == DisplayModePreset.Unknown) return;
        await ExecuteSwitchDisplayModeAsync(target);
    }

    private async Task ExecuteSwitchDisplayModeAsync(DisplayModePreset target)
    {
        if (_isDisplayBusy || _demoMode) return;
        if (!_config.Profile.IsControlConfigured)
        {
            ShowBanner(BannerKind.Warning, "Host not configured", "Pair with PC Control Agent or configure SSH in Settings first.");
            return;
        }

        string busyText = target switch
        {
            DisplayModePreset.DeskMonitor => "Switching to Desk Monitor — disabling VDD & restoring desktop…",
            DisplayModePreset.MoonlightVdd => "Switching to Moonlight / VDD — enabling virtual display & syncing Sunshine…",
            DisplayModePreset.HeadlessServer => "Switching to Headless Server — disabling displays, suspending shell & trimming VRAM…",
            _ => "Applying display mode…"
        };

        SetDisplayBusy(true, busyText);
        try
        {
            var res = await _displayController.SwitchDisplayModeAsync(_config.Profile, target, _config.Display, _windowCts.Token);
            if (!res.Success || res.Snapshot is null)
            {
                ShowBanner(BannerKind.Error, "Display mode switch failed", res.Message);
                AppendLog(new LogEntry(DateTime.Now, LogLevel.Error, "Display", res.Message));
                return;
            }

            _displayLoadedOnce = true;
            _displaySnapshot = res.Snapshot;
            RenderDisplayUi();

            string detail = $"{res.Snapshot.GpuName} · {RemoteDisplayController.FormatVram(res.Snapshot.UsedDedicatedVramMb)} dedicated VRAM";
            ShowBanner(BannerKind.Success, res.Message, detail);
            AppendLog(new LogEntry(DateTime.Now, LogLevel.Success, "Display", $"{res.Message} ({detail})"));

            // Also keep Services tab Sunshine status in sync silently
            _ = RefreshAllServicesAsync(quiet: true);
        }
        catch (OperationCanceledException) { }
        finally
        {
            SetDisplayBusy(false, string.Empty);
        }
    }

    private async void OnDisplayWakeScreenClick(object sender, RoutedEventArgs e)
        => await ExecuteDisplayQuickToolAsync(
            "Sending wake signal to monitor…",
            ct => _displayController.SendMonitorPowerAsync(_config.Profile, turnOn: true, ct));

    private async void OnDisplayMonitorOffClick(object sender, RoutedEventArgs e)
        => await ExecuteDisplayQuickToolAsync(
            "Powering off physical monitor (DPMS)…",
            ct => _displayController.SendMonitorPowerAsync(_config.Profile, turnOn: false, ct));

    private async void OnDisplayRestartExplorerClick(object sender, RoutedEventArgs e)
        => await ExecuteDisplayQuickToolAsync(
            "Starting desktop shell (explorer.exe) in console session…",
            ct => _displayController.RestartExplorerAsync(_config.Profile, ct));

    private async Task ExecuteDisplayQuickToolAsync(string busyMsg, Func<CancellationToken, Task<CommandResult>> action)
    {
        if (_isDisplayBusy || _demoMode) return;
        if (!_config.Profile.IsControlConfigured)
        {
            ShowBanner(BannerKind.Warning, "Host not configured", "Pair with PC Control Agent or configure SSH in Settings first.");
            return;
        }

        SetDisplayBusy(true, busyMsg);
        try
        {
            CommandResult res = await action(_windowCts.Token);
            ShowBanner(res.Success ? BannerKind.Success : BannerKind.Error, res.Message);
            AppendLog(new LogEntry(DateTime.Now, res.Success ? LogLevel.Success : LogLevel.Error, "Display", res.Message));
        }
        catch (OperationCanceledException) { }
        finally
        {
            SetDisplayBusy(false, string.Empty);
        }

        await RefreshDisplayStatusAsync(quiet: true);
    }

    private void SetDisplayBusy(bool busy, string message)
    {
        _isDisplayBusy = busy;
        RefreshDisplayBtn.IsEnabled = !busy;
        ModeDeskBtn.IsEnabled = !busy;
        ModeMoonlightBtn.IsEnabled = !busy;
        ModeServerBtn.IsEnabled = !busy;
        DispWakeScreenBtn.IsEnabled = !busy;
        DispMonitorOffBtn.IsEnabled = !busy;
        DispRestartExplorerBtn.IsEnabled = !busy;

        if (busy && !string.IsNullOrWhiteSpace(message))
        {
            DisplayBusyText.Text = message;
            DisplayBusyStrip.Visibility = Visibility.Visible;
        }
        else
        {
            DisplayBusyStrip.Visibility = Visibility.Collapsed;
        }

        UpdateDisplayPollingState();
    }

    private void RenderDisplayUi()
    {
        var snap = _displaySnapshot;
        bool isLinux = _config.Profile.IsLinux || snap?.IsLinux == true;
        DisplayModePreset mode = RemoteDisplayController.InferDisplayMode(snap);

        // Adapt labels & toggles dynamically for Linux (gdm3 / systemd target) vs Windows (VDD / Explorer / DWM)
        if (isLinux)
        {
            string dm = !string.IsNullOrWhiteSpace(snap?.DisplayManagerName) ? snap.DisplayManagerName : "gdm3";
            DisplaySubtitleText.Text = $"Desktop ({dm}), headless boot target, Sunshine & live VRAM";
            ModeDeskTitleText.Text = "Desktop Session";
            ModeDeskSubText.Text = $"Local PC · Starts {dm} desktop & stops Sunshine streaming";
            ModeMoonlightTitleText.Text = "Desktop + Sunshine Stream";
            ModeMoonlightSubText.Text = $"Remote stream · Starts {dm} and Sunshine service (if installed)";
            ModeServerTitleText.Text = "Headless Server (Min VRAM)";
            ModeServerSubText.Text = $"No GUI · Stops Sunshine & {dm} to free 100% of GPU VRAM for compute/LLMs";
            DispWakeScreenText.Text = $"Start {dm}";
            DispMonitorOffText.Text = $"Stop {dm}";
            DispRestartExplorerText.Text = $"Restart {dm}";
            DispSyncSunshineRow.Visibility = Visibility.Collapsed;
            DispSuspendShellRow.Visibility = Visibility.Collapsed;
            DispTrimOverlaysRow.Visibility = Visibility.Collapsed;
            DispRecycleDwmRow.Visibility = Visibility.Collapsed;
            DispLinuxHeadlessBootRow.Visibility = Visibility.Visible;
            if (!string.IsNullOrWhiteSpace(snap?.SystemdDefaultTarget))
            {
                bool isMulti = snap.SystemdDefaultTarget.Contains("multi-user", StringComparison.OrdinalIgnoreCase);
                _suppressInputEvents = true;
                DispLinuxHeadlessBootCheck.IsChecked = isMulti;
                _suppressInputEvents = false;
            }
        }
        else
        {
            DisplaySubtitleText.Text = "Physical monitor, Virtual Display (VDD), Sunshine & live VRAM";
            ModeDeskTitleText.Text = "Desk Monitor Only";
            ModeDeskSubText.Text = "Local PC · Disables VDD, restores desktop shell, wakes physical monitor & stops Sunshine";
            ModeMoonlightTitleText.Text = "Moonlight / Sunshine (VDD)";
            ModeMoonlightSubText.Text = "Remote stream · Enables VDD, isolates virtual display, syncs Sunshine output & starts streaming";
            ModeServerTitleText.Text = "Headless Server (Min VRAM)";
            ModeServerSubText.Text = "No desktop · Stops Sunshine, disables VDD, powers off monitor, suspends Explorer & recycles DWM";
            DispWakeScreenText.Text = "Wake Screen";
            DispMonitorOffText.Text = "Monitor Off";
            DispRestartExplorerText.Text = "Restore Desktop";
            DispSyncSunshineRow.Visibility = Visibility.Visible;
            DispSuspendShellRow.Visibility = Visibility.Visible;
            DispTrimOverlaysRow.Visibility = Visibility.Visible;
            DispRecycleDwmRow.Visibility = Visibility.Visible;
            DispLinuxHeadlessBootRow.Visibility = Visibility.Collapsed;
        }

        var (modeBgKey, modeBorderKey, modeFgKey, modeLabel) = mode switch
        {
            DisplayModePreset.DeskMonitor => ("ChipFillBrush", "NavPillActiveBorderBrush", "ChipTextBrush", "Desk Monitor"),
            DisplayModePreset.MoonlightVdd => ("SleepBgBrush", "SleepBorderBrush", "SleepAccentBrush", "Moonlight · VDD"),
            DisplayModePreset.HeadlessServer => ("OnlineBgBrush", "OnlineBorderBrush", "OnlineAccentBrush", "Headless Server"),
            DisplayModePreset.Hybrid => ("BootingBgBrush", "BootingBorderBrush", "BootingAccentBrush", "Hybrid (Dual)"),
            _ => ("OfflineBgBrush", "OfflineBorderBrush", "OfflineAccentBrush", "Not Scanned")
        };

        DisplayModeBadge.Background = GetBrush(modeBgKey);
        DisplayModeBadge.BorderBrush = GetBrush(modeBorderKey);
        DisplayModeBadgeDot.Fill = GetBrush(modeFgKey);
        DisplayModeBadgeText.Foreground = GetBrush(modeFgKey);
        DisplayModeBadgeText.Text = modeLabel;

        NavDisplayIcon.Foreground = mode == DisplayModePreset.Unknown
            ? GetBrush(_activeTab == 1 ? "TextPrimaryBrush" : "TextSecondaryBrush")
            : GetBrush(modeFgKey);

        DisplayHeroCard.BorderBrush = mode == DisplayModePreset.Unknown
            ? GetBrush("CardBorderBrush")
            : GetBrush(modeBorderKey);

        // Highlight active mode switcher card
        ApplyModeCardStyle(ModeDeskCard, ModeDeskActivePill, mode == DisplayModePreset.DeskMonitor, "NavPillActiveBorderBrush", "ChipFillBrush", "ChipTextBrush");
        ApplyModeCardStyle(ModeMoonlightCard, ModeMoonlightActivePill, mode == DisplayModePreset.MoonlightVdd, "SleepBorderBrush", "SleepBgBrush", "SleepAccentBrush");
        ApplyModeCardStyle(ModeServerCard, ModeServerActivePill, mode == DisplayModePreset.HeadlessServer, "OnlineBorderBrush", "OnlineBgBrush", "OnlineAccentBrush");

        if (snap is null)
        {
            DisplayGpuNameText.Text = "Click Refresh to inspect GPU & displays";
            DisplayVramSummaryText.Text = _config.Profile.UseAgent
                ? "Reads live VRAM usage, display topology & Sunshine via Agent TLS 1.3"
                : "Reads live VRAM usage, Virtual Display Driver, Explorer & Sunshine over SSH";
            DisplayVramPctText.Text = "—";
            DisplayVramBar.Value = 0;
            DisplayVramUpdatedText.Text = "Dedicated · Sorted";
            DisplayHardwareChipsPanel.Children.Clear();
            UpdateLivePollPillVisual();
            DisplayOutputsPanel.Children.Clear();
            DisplayOutputsPanel.Children.Add(new TextBlock
            {
                Text = "No scan data yet. Click Refresh or select a mode above.",
                FontSize = 11.5,
                Foreground = GetBrush("TextSecondaryBrush")
            });
            DisplayVramProcsPanel.Children.Clear();
            DisplayVramProcsPanel.Children.Add(new TextBlock
            {
                Text = "Per-process GPU VRAM usage (like htop) will appear here once scanned.",
                FontSize = 11.5,
                Foreground = GetBrush("TextSecondaryBrush")
            });
            return;
        }

        // GPU Name & Dedicated VRAM Bar
        DisplayGpuNameText.Text = string.IsNullOrWhiteSpace(snap.GpuName) ? "Remote GPU" : snap.GpuName;
        string usedStr = RemoteDisplayController.FormatVram(snap.UsedDedicatedVramMb);
        string totalStr = snap.TotalVramMb > 0 ? RemoteDisplayController.FormatVram(snap.TotalVramMb) : "Unknown";
        string sharedStr = snap.UsedSharedVramMb > 0.5 ? $" · {RemoteDisplayController.FormatVram(snap.UsedSharedVramMb)} shared" : "";
        DisplayVramSummaryText.Text = $"{usedStr} / {totalStr} dedicated{sharedStr}";

        double pct = snap.TotalVramMb > 0
            ? Math.Clamp(snap.UsedDedicatedVramMb * 100.0 / snap.TotalVramMb, 0, 100)
            : 0;
        DisplayVramPctText.Text = snap.TotalVramMb > 0 ? $"{pct:0.0}%" : usedStr;
        DisplayVramBar.Value = Math.Max(pct, snap.UsedDedicatedVramMb > 0 ? 1.5 : 0);
        DisplayVramBar.Foreground = snap.UsedDedicatedVramMb < 85
            ? GetBrush("OnlineAccentBrush")
            : (pct > 70 ? GetBrush("BootingAccentBrush") : GetBrush("ChipTextBrush"));
        DisplayVramUpdatedText.Text = _displayLiveMode switch
        {
            DisplayLivePollMode.Every100Ms => $"Live · {snap.CapturedAt:h:mm:ss.f tt}",
            DisplayLivePollMode.Every1Second or DisplayLivePollMode.Every5Seconds => $"Live · {snap.CapturedAt:h:mm:ss tt}",
            _ => $"Snapshot · {snap.CapturedAt:h:mm:ss tt}"
        };
        UpdateLivePollPillVisual();

        // Hardware Status Chips
        DisplayHardwareChipsPanel.Children.Clear();
        bool firstChip = true;
        if (!string.IsNullOrWhiteSpace(snap.GpuPowerState))
        {
            bool isD3 = snap.GpuPowerState.Equals("D3", StringComparison.OrdinalIgnoreCase);
            DisplayHardwareChipsPanel.Children.Add(CreateStatusPill(
                isD3 ? GetBrush("OnlineBgBrush") : GetBrush("ChipFillBrush"),
                isD3 ? GetBrush("OnlineAccentBrush") : GetBrush("ChipTextBrush"),
                isD3 ? "GPU: D3 Sleep" : $"GPU: {snap.GpuPowerState} Active",
                marginLeft: 0));
            firstChip = false;
        }

        if (snap.ConsoleDisplayState.HasValue)
        {
            string screenLabel = snap.ConsoleDisplayState.Value switch
            {
                0 => "Screen: Off",
                2 => "Screen: Dimmed",
                _ => "Screen: On"
            };
            bool isOff = snap.ConsoleDisplayState.Value == 0;
            DisplayHardwareChipsPanel.Children.Add(CreateStatusPill(
                isOff ? GetBrush("OnlineBgBrush") : GetBrush("ChipFillBrush"),
                isOff ? GetBrush("OnlineAccentBrush") : GetBrush("ChipTextBrush"),
                screenLabel,
                marginLeft: firstChip ? 0 : 6));
            firstChip = false;
        }

        if (isLinux)
        {
            string dm = string.IsNullOrWhiteSpace(snap.DisplayManagerName) ? "gdm3" : snap.DisplayManagerName;
            DisplayHardwareChipsPanel.Children.Add(CreateStatusPill(
                snap.DisplayManagerRunning ? GetBrush("ChipFillBrush") : GetBrush("OnlineBgBrush"),
                snap.DisplayManagerRunning ? GetBrush("ChipTextBrush") : GetBrush("OnlineAccentBrush"),
                snap.DisplayManagerRunning ? $"{dm}: Running" : $"{dm}: Stopped",
                marginLeft: firstChip ? 0 : 6));
            if (!string.IsNullOrWhiteSpace(snap.SystemdDefaultTarget))
            {
                bool isMulti = snap.SystemdDefaultTarget.Contains("multi-user", StringComparison.OrdinalIgnoreCase);
                DisplayHardwareChipsPanel.Children.Add(CreateStatusPill(
                    isMulti ? GetBrush("OnlineBgBrush") : GetBrush("OfflineBgBrush"),
                    isMulti ? GetBrush("OnlineAccentBrush") : GetBrush("OfflineAccentBrush"),
                    isMulti ? "Boot: Headless" : "Boot: GUI",
                    marginLeft: 6));
            }
        }
        else
        {
            string vddLabel = !snap.VddDetected ? "VDD: Not found" : (snap.VddEnabled ? "VDD: Active" : "VDD: Disabled");
            DisplayHardwareChipsPanel.Children.Add(CreateStatusPill(
                snap.VddEnabled ? GetBrush("SleepBgBrush") : GetBrush("OfflineBgBrush"),
                snap.VddEnabled ? GetBrush("SleepAccentBrush") : GetBrush("OfflineAccentBrush"),
                vddLabel, marginLeft: firstChip ? 0 : 6));

            DisplayHardwareChipsPanel.Children.Add(CreateStatusPill(
                snap.ExplorerRunning ? GetBrush("ChipFillBrush") : GetBrush("OnlineBgBrush"),
                snap.ExplorerRunning ? GetBrush("ChipTextBrush") : GetBrush("OnlineAccentBrush"),
                snap.ExplorerRunning ? "Shell: Running" : "Shell: Suspended", marginLeft: 6));
        }

        if (snap.SunshineInstalled)
        {
            string sunLabel = snap.SunshineRunning
                ? (string.IsNullOrWhiteSpace(snap.SunshineOutputName) ? "Sunshine: On" : $"Sunshine: {snap.SunshineOutputName}")
                : "Sunshine: Off";
            DisplayHardwareChipsPanel.Children.Add(CreateStatusPill(
                snap.SunshineRunning ? GetBrush("OnlineBgBrush") : GetBrush("OfflineBgBrush"),
                snap.SunshineRunning ? GetBrush("OnlineAccentBrush") : GetBrush("OfflineAccentBrush"),
                sunLabel, marginLeft: 6));
        }

        // Active Displays List
        DisplayOutputsPanel.Children.Clear();
        if (snap.ActiveDisplays.Count == 0)
        {
            DisplayOutputsPanel.Children.Add(new Border
            {
                Background = GetBrush("OnlineBgBrush"),
                BorderBrush = GetBrush("OnlineBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 7, 10, 7),
                Child = new TextBlock
                {
                    Text = "0 active displays — Headless mode (no virtual or desktop outputs rendering)",
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = GetBrush("OnlineAccentBrush"),
                    TextWrapping = TextWrapping.Wrap
                }
            });
        }
        else
        {
            foreach (var disp in snap.ActiveDisplays)
            {
                var row = new Border
                {
                    Background = GetBrush("SubtleSurfaceBrush"),
                    BorderBrush = GetBrush("DividerBrush"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(9),
                    Padding = new Thickness(10, 7, 10, 7),
                    Margin = new Thickness(0, 0, 0, 6)
                };

                var g = new Grid();
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                var titleLine = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                titleLine.Children.Add(new TextBlock
                {
                    Text = disp.DisplayTitle,
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = GetBrush("TextPrimaryBrush"),
                    VerticalAlignment = VerticalAlignment.Center
                });
                titleLine.Children.Add(CreateStatusPill(
                    disp.IsVirtual ? GetBrush("SleepBgBrush") : GetBrush("ChipFillBrush"),
                    disp.IsVirtual ? GetBrush("SleepAccentBrush") : GetBrush("ChipTextBrush"),
                    disp.IsVirtual ? "Virtual VDD" : "Physical",
                    marginLeft: 6));
                if (disp.Primary)
                {
                    titleLine.Children.Add(CreateStatusPill(
                        GetBrush("OnlineBgBrush"), GetBrush("OnlineAccentBrush"), "Primary", marginLeft: 5));
                }
                left.Children.Add(titleLine);

                left.Children.Add(new TextBlock
                {
                    Text = $"{disp.GdiName}  •  {disp.ResolutionSummary}",
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                    FontSize = 10.5,
                    Foreground = GetBrush("TextSecondaryBrush"),
                    Margin = new Thickness(0, 2, 0, 0)
                });
                Grid.SetColumn(left, 0);
                g.Children.Add(left);

                row.Child = g;
                DisplayOutputsPanel.Children.Add(row);
            }
        }

        // Top GPU VRAM Consumers (htop-style sorted descending)
        DisplayVramProcsPanel.Children.Clear();
        if (snap.TopVramProcesses.Count == 0)
        {
            bool isD3 = snap.GpuPowerState.Equals("D3", StringComparison.OrdinalIgnoreCase);
            DisplayVramProcsPanel.Children.Add(new TextBlock
            {
                Text = isD3
                    ? "0 MB VRAM — GPU is in D3 low-power sleep (wakes automatically on demand)"
                    : "0 MB dedicated GPU VRAM in use across processes!",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = GetBrush("OnlineAccentBrush"),
                TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        double maxProcMb = Math.Max(snap.TopVramProcesses.Max(p => p.DedicatedMb), 50.0);
        foreach (var proc in snap.TopVramProcesses.Take(8))
        {
            var item = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            item.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            item.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(95) });
            item.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(74) });

            var nameStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            nameStack.Children.Add(new TextBlock
            {
                Text = proc.Name,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = GetBrush("TextPrimaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            nameStack.Children.Add(new TextBlock
            {
                Text = $" ({proc.Pid})",
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 10,
                Foreground = GetBrush("TextMutedBrush"),
                VerticalAlignment = VerticalAlignment.Center
            });
            Grid.SetColumn(nameStack, 0);
            item.Children.Add(nameStack);

            var bar = new ProgressBar
            {
                Height = 5,
                Minimum = 0,
                Maximum = maxProcMb,
                Value = proc.DedicatedMb,
                VerticalAlignment = VerticalAlignment.Center,
                Background = GetBrush("DividerBrush"),
                BorderThickness = new Thickness(0),
                Foreground = proc.DedicatedMb >= 100
                    ? GetBrush("BootingAccentBrush")
                    : (proc.DedicatedMb >= 25 ? GetBrush("ChipTextBrush") : GetBrush("OnlineAccentBrush"))
            };
            Grid.SetColumn(bar, 1);
            item.Children.Add(bar);

            var mbText = new TextBlock
            {
                Text = RemoteDisplayController.FormatVram(proc.DedicatedMb),
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = proc.DedicatedMb >= 100 ? GetBrush("BootingAccentBrush") : GetBrush("TextSecondaryBrush")
            };
            Grid.SetColumn(mbText, 2);
            item.Children.Add(mbText);

            DisplayVramProcsPanel.Children.Add(item);
        }
    }

    private async void OnLinuxHeadlessBootToggleClick(object sender, RoutedEventArgs e)
    {
        if (_suppressInputEvents || _demoMode || _isDisplayBusy || !_config.Profile.IsControlConfigured) return;
        bool wantHeadless = DispLinuxHeadlessBootCheck.IsChecked == true;
        await ExecuteDisplayQuickToolAsync(
            wantHeadless ? "Setting default boot to multi-user.target…" : "Setting default boot to graphical.target…",
            ct => _displayController.SetLinuxBootTargetAsync(_config.Profile, wantHeadless, ct));
    }

    private void ApplyModeCardStyle(Border card, Border activePill, bool isActive, string borderKey, string pillBgKey, string pillFgKey)
    {
        card.BorderBrush = isActive ? GetBrush(borderKey) : GetBrush("CardBorderBrush");
        card.BorderThickness = new Thickness(isActive ? 1.5 : 1.0);
        activePill.Visibility = isActive ? Visibility.Visible : Visibility.Collapsed;
        if (isActive)
        {
            activePill.Background = GetBrush(pillBgKey);
            if (activePill.Child is TextBlock tb) tb.Foreground = GetBrush(pillFgKey);
        }
    }
}
