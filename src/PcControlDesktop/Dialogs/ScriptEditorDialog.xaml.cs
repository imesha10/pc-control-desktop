using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using PcControlDesktop.Interop;
using PcControlDesktop.Models;
using PcControlDesktop.Services;

namespace PcControlDesktop.Dialogs;

public partial class ScriptEditorDialog : Window
{
    private readonly ManagedScriptService _source;
    private readonly PcProfile? _profile;
    private readonly RemoteServicesController? _controller;
    private readonly CancellationTokenSource _cts = new();
    private string _selectedScript;
    private string? _lastPickedRemotePath;
    private List<ScriptOptionDefinition> _detectedOptions;
    private Dictionary<string, string> _optionValues;
    private bool _advancedExpanded;
    private bool _isBusy;

    public ManagedScriptService? Result { get; private set; }

    public ScriptEditorDialog(
        ManagedScriptService initial,
        bool isEdit,
        PcProfile? profile = null,
        RemoteServicesController? controller = null,
        bool openFileBrowserOnLoad = false)
    {
        InitializeComponent();
        _source = initial;
        _profile = profile;
        _controller = controller;
        _selectedScript = initial.SelectedScript;
        _detectedOptions = initial.DetectedOptions?.ToList() ?? [];
        _optionValues = initial.OptionValues is not null
            ? new Dictionary<string, string>(initial.OptionValues, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        DialogTitleText.Text = isEdit ? $"Edit {initial.DisplayName}" : "Add App / Script Launcher";
        DisplayNameBox.Text = initial.DisplayName;
        WorkDirBox.Text = initial.WorkingDirectory;
        StartCommandBox.Text = initial.StartCommand;
        ProcessNameBox.Text = initial.ProcessName;
        CmdMatchBox.Text = initial.ProcessCommandMatch;
        ScriptGlobBox.Text = initial.ScriptGlob;
        StopCmdBox.Text = initial.StopCommand;
        HealthUrlBox.Text = initial.LocalHealthUrl;
        PropsUrlBox.Text = initial.LocalPropsUrl;
        PinToHomeCheck.IsChecked = initial.PinnedToHome;

        bool canUseSsh = _profile is { IsSshConfigured: true } && _controller is not null;
        BrowseRemoteFileBtn.IsEnabled = canUseSsh;
        AutoDetectBtn.IsEnabled = canUseSsh;
        BrowseFolderBtn.IsEnabled = canUseSsh;

        bool hasAdvanced = !string.IsNullOrWhiteSpace(initial.ScriptGlob)
            || !string.IsNullOrWhiteSpace(initial.StopCommand)
            || !string.IsNullOrWhiteSpace(initial.LocalHealthUrl)
            || !string.IsNullOrWhiteSpace(initial.LocalPropsUrl);
        SetAdvancedExpanded(hasAdvanced);

        if (_detectedOptions.Count > 0)
        {
            string labels = string.Join(", ", _detectedOptions.Select(o => o.EffectiveLabel));
            ShowDetectStatus($"⚙ Auto-detected script options: {labels}", isError: false);
        }

        if (openFileBrowserOnLoad && canUseSsh)
        {
            Loaded += async (_, _) => await BrowseAndAutoDetectAsync();
        }

        Closed += (_, _) => _cts.Cancel();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource hs && hs.CompositionTarget is not null)
            hs.CompositionTarget.BackgroundColor = Colors.Transparent;
        NativeMethods.ApplyWindows11Backdrop(this, ThemeManager.IsDarkMode, useAcrylic: false, midnightOled: ThemeManager.IsMidnightOled);
    }

    private void OnToggleAdvancedClick(object sender, MouseButtonEventArgs e)
        => SetAdvancedExpanded(!_advancedExpanded);

    private void SetAdvancedExpanded(bool expanded)
    {
        _advancedExpanded = expanded;
        AdvancedPanel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        AdvancedChevronRotate.Angle = expanded ? 90 : 0;
    }

    private async void OnBrowseRemoteFileClick(object sender, RoutedEventArgs e)
        => await BrowseAndAutoDetectAsync();

    private async Task BrowseAndAutoDetectAsync()
    {
        if (_profile is null || _controller is null || _isBusy) return;

        string startDir = string.IsNullOrWhiteSpace(WorkDirBox.Text) ? "~" : WorkDirBox.Text.Trim();
        var browser = new RemoteFileBrowserDialog(_profile, _controller, startDir, pickFolderOnly: false) { Owner = this };
        if (browser.ShowDialog() != true || string.IsNullOrWhiteSpace(browser.SelectedRemotePath))
            return;

        _lastPickedRemotePath = browser.SelectedRemotePath;
        await RunAutoDetectAsync(_lastPickedRemotePath);
    }

    private void OnBrowseFolderClick(object sender, RoutedEventArgs e)
    {
        if (_profile is null || _controller is null || _isBusy) return;

        string startDir = string.IsNullOrWhiteSpace(WorkDirBox.Text) ? "~" : WorkDirBox.Text.Trim();
        var browser = new RemoteFileBrowserDialog(_profile, _controller, startDir, pickFolderOnly: true) { Owner = this };
        if (browser.ShowDialog() == true && !string.IsNullOrWhiteSpace(browser.SelectedRemotePath))
        {
            WorkDirBox.Text = browser.SelectedRemotePath;
            _lastPickedRemotePath = browser.SelectedRemotePath;
        }
    }

    private async void OnAutoDetectClick(object sender, RoutedEventArgs e)
    {
        if (_profile is null || _controller is null || _isBusy) return;

        string target = !string.IsNullOrWhiteSpace(_lastPickedRemotePath)
            ? _lastPickedRemotePath
            : InferTargetPathFromFields();

        if (string.IsNullOrWhiteSpace(target))
        {
            await BrowseAndAutoDetectAsync();
            return;
        }

        await RunAutoDetectAsync(target);
    }

    private string InferTargetPathFromFields()
    {
        string dir = WorkDirBox.Text.Trim();
        string cmd = StartCommandBox.Text.Trim();

        // Try to extract a referenced script filename from StartCommand (e.g. -File "start.ps1")
        var m = System.Text.RegularExpressions.Regex.Match(
            cmd,
            @"""([^""]+\.(?:ps1|bat|cmd|sh|py|js|mjs|exe|lnk))""|([^\s""]+\.(?:ps1|bat|cmd|sh|py|js|mjs|exe|lnk))",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        if (m.Success)
        {
            string file = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            if (!file.Contains("{script}", StringComparison.OrdinalIgnoreCase))
            {
                if (file.Contains(":\\") || file.StartsWith("~/", StringComparison.Ordinal))
                    return file;
                string cleaned = file.TrimStart('.', '\\', '/');
                if (!string.IsNullOrWhiteSpace(dir))
                    return dir.TrimEnd('\\', '/') + "/" + cleaned;
            }
        }

        return dir;
    }

    private async Task RunAutoDetectAsync(string remotePath)
    {
        if (_profile is null || _controller is null) return;

        _isBusy = true;
        BrowseRemoteFileBtn.IsEnabled = false;
        AutoDetectBtn.IsEnabled = false;
        AutoDetectBtnText.Text = "Analyzing…";
        ShowDetectStatus("Inspecting remote script, folder & live ports over SSH…", isError: false);

        try
        {
            var res = await _controller.AnalyzeRemoteScriptAsync(_profile, remotePath, _cts.Token);
            if (!res.Success || res.Analysis is null)
            {
                ShowDetectStatus($"Auto-detect failed: {res.Message}", isError: true);
                return;
            }

            var a = res.Analysis;
            if (!string.IsNullOrWhiteSpace(a.DisplayName)) DisplayNameBox.Text = a.DisplayName;
            if (!string.IsNullOrWhiteSpace(a.WorkingDirectory)) WorkDirBox.Text = a.WorkingDirectory;
            if (!string.IsNullOrWhiteSpace(a.StartCommand)) StartCommandBox.Text = a.StartCommand;
            if (!string.IsNullOrWhiteSpace(a.ProcessName)) ProcessNameBox.Text = a.ProcessName;
            CmdMatchBox.Text = a.ProcessCommandMatch;
            ScriptGlobBox.Text = a.ScriptGlob;
            _selectedScript = a.SelectedScript;
            _detectedOptions = a.DetectedOptions?.ToList() ?? [];
            HealthUrlBox.Text = a.LocalHealthUrl;
            PropsUrlBox.Text = a.LocalPropsUrl;

            if (!string.IsNullOrWhiteSpace(a.ScriptGlob) ||
                !string.IsNullOrWhiteSpace(a.LocalHealthUrl) ||
                !string.IsNullOrWhiteSpace(a.LocalPropsUrl))
            {
                SetAdvancedExpanded(true);
            }

            ShowDetectStatus($"✨ Auto-detected — {res.Message}", isError: false);
        }
        catch (OperationCanceledException) { }
        finally
        {
            _isBusy = false;
            BrowseRemoteFileBtn.IsEnabled = true;
            AutoDetectBtn.IsEnabled = true;
            AutoDetectBtnText.Text = "Auto-Detect";
        }
    }

    private void ShowDetectStatus(string text, bool isError)
    {
        AutoDetectStatusBanner.Visibility = Visibility.Visible;
        AutoDetectStatusBanner.Background = (Brush)Application.Current.Resources[isError ? "DangerBgBrush" : "OnlineBgBrush"];
        AutoDetectStatusBanner.BorderBrush = (Brush)Application.Current.Resources[isError ? "DangerBorderBrush" : "OnlineBorderBrush"];
        AutoDetectStatusText.Foreground = (Brush)Application.Current.Resources[isError ? "DangerAccentBrush" : "OnlineAccentBrush"];
        AutoDetectStatusText.Text = text;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        string name = DisplayNameBox.Text.Trim();
        string start = StartCommandBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(start))
        {
            MessageBox.Show(this, "Display Name and Start Command are required.", "Missing Fields",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        Result = new ManagedScriptService
        {
            Id = string.IsNullOrWhiteSpace(_source.Id) ? $"script-{Guid.NewGuid():N}"[..15] : _source.Id,
            DisplayName = name,
            WorkingDirectory = string.IsNullOrWhiteSpace(WorkDirBox.Text) ? "~" : WorkDirBox.Text.Trim(),
            StartCommand = start,
            ScriptGlob = ScriptGlobBox.Text.Trim(),
            SelectedScript = _selectedScript,
            ProcessName = ProcessNameBox.Text.Trim(),
            ProcessCommandMatch = CmdMatchBox.Text.Trim(),
            StopCommand = StopCmdBox.Text.Trim(),
            LocalHealthUrl = HealthUrlBox.Text.Trim(),
            LocalPropsUrl = PropsUrlBox.Text.Trim(),
            PinnedToHome = PinToHomeCheck.IsChecked == true,
            OptionValues = new Dictionary<string, string>(_optionValues, StringComparer.OrdinalIgnoreCase),
            DetectedOptions = _detectedOptions.ToList()
        };

        DialogResult = true;
        Close();
    }
}
