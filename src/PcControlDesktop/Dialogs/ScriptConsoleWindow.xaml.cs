using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using PcControlDesktop.Interop;
using PcControlDesktop.Models;
using PcControlDesktop.Services;

namespace PcControlDesktop.Dialogs;

public partial class ScriptConsoleWindow : Window
{
    private const int MaxStoredLines = 3000;

    private sealed class ConsoleLineEntry
    {
        public string RawText { get; set; } = string.Empty;
        public string PlainText { get; set; } = string.Empty;
        public bool IsNotice { get; set; }
        public bool IsWarning { get; set; }
    }

    private static readonly Dictionary<string, SolidColorBrush> BrushCache = new(StringComparer.OrdinalIgnoreCase);

    private readonly PcProfile _profile;
    private readonly ConsoleTargetRequest _target;
    private readonly RemoteConsoleStreamService _streamService;
    private readonly Func<ManagedScriptService, bool, Task<bool>>? _restartCallback;

    private readonly ConcurrentQueue<ConsoleStreamEvent> _pendingEvents = new();
    private readonly List<ConsoleLineEntry> _allLines = [];
    private readonly List<ConsoleLineEntry> _pausedBuffer = [];
    private readonly DispatcherTimer _flushTimer;

    private CancellationTokenSource? _streamCts;
    private RemoteConsoleSource? _activeSource;
    private string _activeFilter = string.Empty;
    private bool _isPaused;
    private bool _autoScroll = true;
    private bool _wordWrap = true;
    private bool _suppressScrollDetect;
    private bool _isClosing;

    public string TargetKey => _target.Key;

    public ScriptConsoleWindow(
        PcProfile profile,
        ConsoleTargetRequest target,
        RemoteConsoleStreamService streamService,
        Func<ManagedScriptService, bool, Task<bool>>? restartCallback = null)
    {
        InitializeComponent();

        _profile = profile;
        _target = target;
        _streamService = streamService;
        _restartCallback = restartCallback;

        Title = $"{target.DisplayName} — Remote Console";
        TitleAppText.Text = target.DisplayName;

        _flushTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _flushTimer.Tick += (_, _) => FlushPendingEvents();

        ApplyWrapMode();

        StateChanged += (_, _) => UpdateMaximizedFrameMargin();
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        Loaded += async (_, _) =>
        {
            UpdateMaximizedFrameMargin();
            _flushTimer.Start();
            await ConnectAndStreamAsync();
        };

        Closed += (_, _) =>
        {
            _isClosing = true;
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            _flushTimer.Stop();
            CancelActiveStream();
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
        if (_isClosing) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_isClosing) return;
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
        if (_activeSource is not null)
            ApplySourceBadge(_activeSource.Kind, _activeSource.IsRunning);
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

    private void CancelActiveStream()
    {
        var old = Interlocked.Exchange(ref _streamCts, null);
        if (old is not null)
        {
            try { old.Cancel(); } catch { }
            old.Dispose();
        }
    }

    private async Task ConnectAndStreamAsync()
    {
        if (_isClosing) return;

        CancelActiveStream();
        while (_pendingEvents.TryDequeue(out _)) { }
        _pausedBuffer.Clear();
        _isPaused = false;
        UpdatePauseButtonUi();

        var cts = new CancellationTokenSource();
        _streamCts = cts;

        ConnectingOverlay.Visibility = Visibility.Visible;
        UnavailableOverlay.Visibility = Visibility.Collapsed;
        ConnectingTitleText.Text = $"Probing {_target.DisplayName} over SSH…";
        ConnectingSubText.Text = "Inspecting captured launcher logs, stdout/stderr handles, and active console buffers.";
        FooterStatusText.Text = "Probing remote console source…";
        ApplyConnectingBadge();
        PidPill.Visibility = Visibility.Collapsed;
        ReconnectBtn.IsEnabled = false;

        try
        {
            var probe = await _streamService.ResolveConsoleSourceAsync(_profile, _target, cts.Token);
            if (cts.IsCancellationRequested || _isClosing) return;

            if (!probe.Success || probe.Source is null)
            {
                ConnectingOverlay.Visibility = Visibility.Collapsed;
                ShowUnavailableOverlay(
                    "Could not inspect remote console",
                    probe.Message,
                    showRestartButton: false,
                    isRunning: false);
                ApplySourceBadge(ConsoleSourceKind.Unavailable, false);
                FooterStatusText.Text = probe.Message;
                return;
            }

            _activeSource = probe.Source;
            ApplySourceBadge(_activeSource.Kind, _activeSource.IsRunning);

            if (_activeSource.TargetPid > 0 && _activeSource.IsRunning)
            {
                PidPillText.Text = $"PID {_activeSource.TargetPid}";
                PidPill.Visibility = Visibility.Visible;
            }
            else
            {
                PidPill.Visibility = Visibility.Collapsed;
            }

            FooterStatusText.Text = !string.IsNullOrWhiteSpace(_activeSource.LogFilePath)
                ? $"{_activeSource.Detail} · {_activeSource.LogFilePath}"
                : _activeSource.Detail;
            FooterStatusText.ToolTip = FooterStatusText.Text;

            if (_activeSource.Kind == ConsoleSourceKind.Unavailable)
            {
                ConnectingOverlay.Visibility = Visibility.Collapsed;
                ShowUnavailableOverlay(
                    _activeSource.IsRunning ? "External app has no console or log file" : "No captured output yet",
                    _activeSource.Detail,
                    showRestartButton: _target.ScriptService is not null && _restartCallback is not null,
                    isRunning: _activeSource.IsRunning);
                return;
            }

            // Clear old lines for a fresh reconnect & show subtle connection header
            ClearLocalBuffer();
            ConnectingOverlay.Visibility = Visibility.Collapsed;
            AppendSystemNotice($"── {_activeSource.Detail} ──", isWarning: false);

            // Launch long-lived background streaming task bound ONLY to this window's CTS
            RemoteConsoleSource capturedSource = _activeSource;
            _ = Task.Run(async () =>
            {
                await _streamService.RunStreamAsync(
                    _profile,
                    capturedSource,
                    evt => _pendingEvents.Enqueue(evt),
                    cts.Token);
            }, CancellationToken.None);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_isClosing)
            {
                ConnectingOverlay.Visibility = Visibility.Collapsed;
                ShowUnavailableOverlay("Connection error", ex.Message, false, false);
            }
        }
        finally
        {
            if (!_isClosing) ReconnectBtn.IsEnabled = true;
        }
    }

    private void FlushPendingEvents()
    {
        if (_isClosing || _pendingEvents.IsEmpty) return;

        bool changedDisplay = false;
        int processed = 0;

        while (processed < 250 && _pendingEvents.TryDequeue(out var evt))
        {
            processed++;
            switch (evt.Kind)
            {
                case ConsoleStreamEventKind.Clear:
                    ClearLocalBuffer();
                    changedDisplay = true;
                    break;

                case ConsoleStreamEventKind.AppendLine:
                    HandleIncomingLine(evt.Text, replaceLast: false, isNotice: false, isWarning: false);
                    changedDisplay = true;
                    break;

                case ConsoleStreamEventKind.ReplaceLastLine:
                    HandleIncomingLine(evt.Text, replaceLast: true, isNotice: false, isWarning: false);
                    changedDisplay = true;
                    break;

                case ConsoleStreamEventKind.StatusMessage:
                    FooterStatusText.Text = evt.Text;
                    HandleIncomingLine($"── {evt.Text} ──", replaceLast: false, isNotice: true, isWarning: false);
                    changedDisplay = true;
                    break;

                case ConsoleStreamEventKind.Warning:
                    FooterStatusText.Text = evt.Text;
                    HandleIncomingLine($"[!] {evt.Text}", replaceLast: false, isNotice: true, isWarning: true);
                    changedDisplay = true;
                    break;

                case ConsoleStreamEventKind.SourceSwitched:
                    if (evt.NewSourceKind.HasValue)
                    {
                        if (_activeSource is not null) _activeSource.SourceKind = evt.NewSourceKind.Value.ToString();
                        ApplySourceBadge(evt.NewSourceKind.Value, _activeSource?.IsRunning ?? true);
                    }
                    break;

                case ConsoleStreamEventKind.StreamEnded:
                    if (!string.IsNullOrWhiteSpace(evt.Text))
                        FooterStatusText.Text = evt.Text;
                    SourceDot.Fill = GetBrush("OfflineAccentBrush");
                    break;
            }
        }

        if (changedDisplay)
        {
            LineCountText.Text = _allLines.Count == 1 ? "1 line" : $"{_allLines.Count:N0} lines";
            if (_isPaused)
            {
                UpdatePauseButtonUi();
            }
            else if (_autoScroll)
            {
                ScrollToEndSafe();
            }
        }
    }

    private void HandleIncomingLine(string rawText, bool replaceLast, bool isNotice, bool isWarning)
    {
        var entry = new ConsoleLineEntry
        {
            RawText = rawText,
            PlainText = RemoteConsoleStreamService.StripAnsiCodes(rawText),
            IsNotice = isNotice,
            IsWarning = isWarning
        };

        if (_isPaused)
        {
            if (replaceLast && _pausedBuffer.Count > 0 && !_pausedBuffer[^1].IsNotice)
                _pausedBuffer[^1] = entry;
            else
            {
                _pausedBuffer.Add(entry);
                if (_pausedBuffer.Count > MaxStoredLines)
                    _pausedBuffer.RemoveAt(0);
            }
            return;
        }

        if (replaceLast && _allLines.Count > 0 && !_allLines[^1].IsNotice)
        {
            bool prevMatched = MatchesFilter(_allLines[^1]);
            _allLines[^1] = entry;
            bool nowMatched = MatchesFilter(entry);

            if (prevMatched && nowMatched && ConsoleDoc.Blocks.LastBlock is Paragraph lastPara)
            {
                PopulateParagraphInlines(lastPara, entry);
            }
            else if (prevMatched && !nowMatched && ConsoleDoc.Blocks.LastBlock is not null)
            {
                ConsoleDoc.Blocks.Remove(ConsoleDoc.Blocks.LastBlock);
            }
            else if (!prevMatched && nowMatched)
            {
                ConsoleDoc.Blocks.Add(BuildParagraph(entry));
            }
            return;
        }

        _allLines.Add(entry);
        if (_allLines.Count > MaxStoredLines)
        {
            bool removedVisible = MatchesFilter(_allLines[0]);
            _allLines.RemoveAt(0);
            if (removedVisible && ConsoleDoc.Blocks.FirstBlock is not null)
                ConsoleDoc.Blocks.Remove(ConsoleDoc.Blocks.FirstBlock);
        }

        if (MatchesFilter(entry))
        {
            ConsoleDoc.Blocks.Add(BuildParagraph(entry));
        }
    }

    private void AppendSystemNotice(string text, bool isWarning)
    {
        HandleIncomingLine(text, replaceLast: false, isNotice: true, isWarning: isWarning);
        LineCountText.Text = _allLines.Count == 1 ? "1 line" : $"{_allLines.Count:N0} lines";
        if (_autoScroll) ScrollToEndSafe();
    }

    private bool MatchesFilter(ConsoleLineEntry entry)
    {
        if (string.IsNullOrEmpty(_activeFilter)) return true;
        return entry.PlainText.Contains(_activeFilter, StringComparison.OrdinalIgnoreCase);
    }

    private void RebuildDocumentForFilter()
    {
        ConsoleDoc.Blocks.Clear();
        foreach (var entry in _allLines)
        {
            if (MatchesFilter(entry))
                ConsoleDoc.Blocks.Add(BuildParagraph(entry));
        }
        if (_autoScroll) ScrollToEndSafe();
    }

    private Paragraph BuildParagraph(ConsoleLineEntry entry)
    {
        var para = new Paragraph
        {
            Margin = new Thickness(0, 0, 0, 1)
        };
        PopulateParagraphInlines(para, entry);
        return para;
    }

    private void PopulateParagraphInlines(Paragraph para, ConsoleLineEntry entry)
    {
        para.Inlines.Clear();

        if (entry.IsNotice)
        {
            para.Inlines.Add(new Run(entry.PlainText)
            {
                Foreground = GetCachedBrush(entry.IsWarning ? "#FFFBBF24" : "#FF64748B"),
                FontStyle = FontStyles.Italic
            });
            return;
        }

        if (string.IsNullOrEmpty(entry.RawText))
        {
            para.Inlines.Add(new Run(" "));
            return;
        }

        var segments = RemoteConsoleStreamService.ParseAnsiLine(entry.RawText);
        if (segments.Count == 0)
        {
            para.Inlines.Add(new Run(" "));
            return;
        }

        // Subtle automatic semantic tint when line has no explicit ANSI colors
        bool hasExplicitColor = segments.Any(s => s.ForegroundHex is not null);
        string? semanticFallback = hasExplicitColor ? null : ResolveSemanticLineHex(entry.PlainText);

        foreach (var seg in segments)
        {
            var run = new Run(seg.Text);
            string hex = seg.ForegroundHex ?? semanticFallback ?? (seg.IsDim ? "#FF94A3B8" : "#FFE2E8F0");
            run.Foreground = GetCachedBrush(hex);
            if (seg.IsBold) run.FontWeight = FontWeights.SemiBold;
            para.Inlines.Add(run);
        }
    }

    private static string? ResolveSemanticLineHex(string plain)
    {
        if (plain.Contains("Traceback", StringComparison.Ordinal) ||
            plain.Contains("ERROR", StringComparison.OrdinalIgnoreCase) ||
            plain.Contains("Exception:", StringComparison.OrdinalIgnoreCase) ||
            plain.Contains("FATAL", StringComparison.OrdinalIgnoreCase))
        {
            return "#FFFCA5A5";
        }
        if (plain.Contains("WARN", StringComparison.OrdinalIgnoreCase))
        {
            return "#FFFDE68A";
        }
        if (plain.Contains("http://127.0.0.1:", StringComparison.OrdinalIgnoreCase) ||
            plain.Contains("https://127.0.0.1:", StringComparison.OrdinalIgnoreCase) ||
            plain.Contains("http://localhost:", StringComparison.OrdinalIgnoreCase) ||
            plain.Contains("To see the GUI go to:", StringComparison.OrdinalIgnoreCase))
        {
            return "#FF67E8F9";
        }
        return null;
    }

    private void ClearLocalBuffer()
    {
        _allLines.Clear();
        _pausedBuffer.Clear();
        ConsoleDoc.Blocks.Clear();
        LineCountText.Text = "0 lines";
    }

    private void ShowUnavailableOverlay(string title, string body, bool showRestartButton, bool isRunning)
    {
        UnavailableTitleText.Text = title;
        UnavailableBodyText.Text = body;
        RestartViaPcControlBtn.Visibility = showRestartButton ? Visibility.Visible : Visibility.Collapsed;
        RestartViaPcControlBtn.Content = isRunning
            ? "Restart via PC Control to Stream Live"
            : "Start via PC Control";
        UnavailableOverlay.Visibility = Visibility.Visible;
    }

    private void ApplyConnectingBadge()
    {
        SourcePill.Background = GetBrush("ChipFillBrush");
        SourceDot.Fill = GetBrush("ChipTextBrush");
        SourcePillText.Foreground = GetBrush("ChipTextBrush");
        SourcePillText.Text = "Connecting…";
    }

    private void ApplySourceBadge(ConsoleSourceKind kind, bool isRunning)
    {
        switch (kind)
        {
            case ConsoleSourceKind.CapturedLog when isRunning:
                SourcePill.Background = GetBrush("OnlineBgBrush");
                SourceDot.Fill = GetBrush("OnlineAccentBrush");
                SourcePillText.Foreground = GetBrush("OnlineAccentBrush");
                SourcePillText.Text = "Live Log";
                break;

            case ConsoleSourceKind.CapturedLog:
                SourcePill.Background = GetBrush("OfflineBgBrush");
                SourceDot.Fill = GetBrush("OfflineAccentBrush");
                SourcePillText.Foreground = GetBrush("OfflineAccentBrush");
                SourcePillText.Text = "Last Log · Stopped";
                break;

            case ConsoleSourceKind.RedirectedLog:
                SourcePill.Background = GetBrush("ChipFillBrush");
                SourceDot.Fill = GetBrush("ChipTextBrush");
                SourcePillText.Foreground = GetBrush("ChipTextBrush");
                SourcePillText.Text = "Redirected Log";
                break;

            case ConsoleSourceKind.LiveConsole:
                SourcePill.Background = GetBrush("SleepBgBrush");
                SourceDot.Fill = GetBrush("SleepAccentBrush");
                SourcePillText.Foreground = GetBrush("SleepAccentBrush");
                SourcePillText.Text = "Live Console Attach";
                break;

            case ConsoleSourceKind.AppLogFile:
                SourcePill.Background = GetBrush("BootingBgBrush");
                SourceDot.Fill = GetBrush("BootingAccentBrush");
                SourcePillText.Foreground = GetBrush("BootingAccentBrush");
                SourcePillText.Text = isRunning ? "App Log · Live" : "App Log · Stopped";
                break;

            case ConsoleSourceKind.ServiceEventLog:
                SourcePill.Background = GetBrush("ChipFillBrush");
                SourceDot.Fill = GetBrush("ChipTextBrush");
                SourcePillText.Foreground = GetBrush("ChipTextBrush");
                SourcePillText.Text = "Event Log";
                break;

            default:
                SourcePill.Background = GetBrush("OfflineBgBrush");
                SourceDot.Fill = GetBrush("OfflineAccentBrush");
                SourcePillText.Foreground = GetBrush("OfflineAccentBrush");
                SourcePillText.Text = "Unavailable";
                break;
        }
    }

    private void ScrollToEndSafe()
    {
        _suppressScrollDetect = true;
        try
        {
            ConsoleBox.ScrollToEnd();
        }
        finally
        {
            _suppressScrollDetect = false;
        }
    }

    private void ApplyWrapMode()
    {
        if (_wordWrap)
        {
            ConsoleDoc.PageWidth = double.NaN;
            ConsoleBox.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            WrapText.Text = "Wrap: On";
        }
        else
        {
            ConsoleDoc.PageWidth = 2600;
            ConsoleBox.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            WrapText.Text = "Wrap: Off";
        }
    }

    private void UpdatePauseButtonUi()
    {
        if (_isPaused)
        {
            PauseIcon.Text = "\uE768"; // Play
            PauseText.Text = _pausedBuffer.Count > 0 ? $"Resume (+{_pausedBuffer.Count})" : "Resume";
            PauseBtn.Background = GetBrush("BootingBgBrush");
            PauseBtn.BorderBrush = GetBrush("BootingBorderBrush");
            PauseBtn.Foreground = GetBrush("BootingAccentBrush");
        }
        else
        {
            PauseIcon.Text = "\uE769"; // Pause
            PauseText.Text = "Pause";
            PauseBtn.ClearValue(BackgroundProperty);
            PauseBtn.ClearValue(BorderBrushProperty);
            PauseBtn.ClearValue(ForegroundProperty);
        }
    }

    // -------------------------------------------------------------------------
    // UI Event Handlers
    // -------------------------------------------------------------------------

    private void OnConsoleScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_suppressScrollDetect) return;

        // Only disable auto-scroll when the user intentionally scrolls up
        if (e.ExtentHeightChange == 0)
        {
            bool atBottom = (e.VerticalOffset + e.ViewportHeight) >= (e.ExtentHeight - 24);
            _autoScroll = atBottom;
            JumpLiveBtn.Visibility = _autoScroll ? Visibility.Collapsed : Visibility.Visible;
        }
        else if (_autoScroll && !_isPaused)
        {
            ScrollToEndSafe();
        }
    }

    private void OnJumpToLiveClick(object sender, RoutedEventArgs e)
    {
        _autoScroll = true;
        JumpLiveBtn.Visibility = Visibility.Collapsed;
        ScrollToEndSafe();
    }

    private void OnFilterTextChanged(object sender, TextChangedEventArgs e)
    {
        _activeFilter = FilterBox.Text.Trim();
        FilterPlaceholder.Visibility = string.IsNullOrEmpty(FilterBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        ClearFilterBtn.Visibility = string.IsNullOrEmpty(FilterBox.Text) ? Visibility.Collapsed : Visibility.Visible;
        RebuildDocumentForFilter();
    }

    private void OnClearFilterClick(object sender, RoutedEventArgs e)
    {
        FilterBox.Clear();
        FilterBox.Focus();
    }

    private void OnPauseToggleClick(object sender, RoutedEventArgs e)
    {
        _isPaused = !_isPaused;
        if (!_isPaused && _pausedBuffer.Count > 0)
        {
            var queued = _pausedBuffer.ToList();
            _pausedBuffer.Clear();
            foreach (var item in queued)
            {
                _allLines.Add(item);
                if (_allLines.Count > MaxStoredLines)
                {
                    bool removedVis = MatchesFilter(_allLines[0]);
                    _allLines.RemoveAt(0);
                    if (removedVis && ConsoleDoc.Blocks.FirstBlock is not null)
                        ConsoleDoc.Blocks.Remove(ConsoleDoc.Blocks.FirstBlock);
                }
                if (MatchesFilter(item))
                    ConsoleDoc.Blocks.Add(BuildParagraph(item));
            }
            LineCountText.Text = _allLines.Count == 1 ? "1 line" : $"{_allLines.Count:N0} lines";
            if (_autoScroll) ScrollToEndSafe();
        }
        UpdatePauseButtonUi();
    }

    private void OnWrapToggleClick(object sender, RoutedEventArgs e)
    {
        _wordWrap = !_wordWrap;
        ApplyWrapMode();
    }

    private void OnPinToggleClick(object sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
        PinIcon.Foreground = Topmost ? GetBrush("ChipTextBrush") : GetBrush("TextPrimaryBrush");
        PinBtn.BorderBrush = Topmost ? GetBrush("NavPillActiveBorderBrush") : GetBrush("SecondaryBtnBorderBrush");
    }

    private async void OnReconnectClick(object sender, RoutedEventArgs e)
        => await ConnectAndStreamAsync();

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        try
        {
            string plain = string.Join(Environment.NewLine, _allLines.Select(l => l.PlainText));
            Clipboard.SetText(plain);
            CopyText.Text = "Copied!";
            var resetTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1400) };
            resetTimer.Tick += (_, _) =>
            {
                resetTimer.Stop();
                CopyText.Text = "Copy";
            };
            resetTimer.Start();
        }
        catch { }
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
        => ClearLocalBuffer();

    private async void OnRestartViaPcControlClick(object sender, RoutedEventArgs e)
    {
        if (_target.ScriptService is null || _restartCallback is null) return;

        RestartViaPcControlBtn.IsEnabled = false;
        UnavailableOverlay.Visibility = Visibility.Collapsed;
        ConnectingOverlay.Visibility = Visibility.Visible;
        bool wasRunning = _activeSource?.IsRunning == true;
        ConnectingTitleText.Text = wasRunning
            ? $"Restarting {_target.DisplayName} via PC Control…"
            : $"Starting {_target.DisplayName} via PC Control…";
        ConnectingSubText.Text = "Launching with unbuffered stdout & stderr capture, then connecting live stream.";

        try
        {
            bool ok = await _restartCallback(_target.ScriptService, wasRunning);
            if (ok && !_isClosing)
            {
                await Task.Delay(700);
                await ConnectAndStreamAsync();
            }
            else if (!_isClosing)
            {
                ConnectingOverlay.Visibility = Visibility.Collapsed;
                ShowUnavailableOverlay(
                    "Could not start app via PC Control",
                    "Check the main window notification for details.",
                    showRestartButton: true,
                    isRunning: wasRunning);
            }
        }
        finally
        {
            if (!_isClosing) RestartViaPcControlBtn.IsEnabled = true;
        }
    }

    private Brush GetBrush(string key) => (Brush)Application.Current.Resources[key];

    private static SolidColorBrush GetCachedBrush(string hex)
    {
        if (BrushCache.TryGetValue(hex, out var cached))
            return cached;
        try
        {
            var color = (Color)ColorConverter.ConvertFromString(hex);
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            BrushCache[hex] = brush;
            return brush;
        }
        catch
        {
            return Brushes.LightGray;
        }
    }
}
