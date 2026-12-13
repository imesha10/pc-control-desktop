using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using PcControlDesktop.Interop;
using PcControlDesktop.Models;
using PcControlDesktop.Services;

namespace PcControlDesktop.Dialogs;

public partial class PortForwardDialog : Window
{
    private readonly PortForwardRule _source;
    private readonly IReadOnlyList<PortForwardRule> _existingRules;
    private bool _syncPorts;
    private bool _suppress;

    public PortForwardRule? Result { get; private set; }

    public PortForwardDialog(PortForwardRule initial, IReadOnlyList<PortForwardRule> existingRules, bool isEdit)
    {
        InitializeComponent();
        _source = initial;
        _existingRules = existingRules;
        _syncPorts = initial.LocalPort == initial.RemotePort;

        DialogTitleText.Text = isEdit ? $"Edit Port Forward — {initial.Name}" : "Add Port Forward";

        _suppress = true;
        NameBox.Text = initial.Name;
        LocalPortBox.Text = initial.LocalPort.ToString();
        RemotePortBox.Text = initial.RemotePort.ToString();
        UseHttpsCheck.IsChecked = initial.UseHttps;
        EnabledCheck.IsChecked = initial.Enabled;
        _suppress = false;

        UpdateSyncVisual();
        UpdateRoutePreview();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource hs && hs.CompositionTarget is not null)
            hs.CompositionTarget.BackgroundColor = Colors.Transparent;
        NativeMethods.ApplyWindows11Backdrop(this, ThemeManager.IsDarkMode, useAcrylic: false, midnightOled: ThemeManager.IsMidnightOled);
    }

    private void OnNumericPreviewTextInput(object sender, TextCompositionEventArgs e)
        => e.Handled = !e.Text.All(char.IsDigit);

    private void OnLocalPortChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppress) return;
        if (_syncPorts)
        {
            _suppress = true;
            RemotePortBox.Text = LocalPortBox.Text;
            _suppress = false;
        }
        UpdateRoutePreview();
    }

    private void OnRemotePortChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppress) return;
        if (_syncPorts)
        {
            _suppress = true;
            LocalPortBox.Text = RemotePortBox.Text;
            _suppress = false;
        }
        UpdateRoutePreview();
    }

    private void OnToggleSyncClick(object sender, RoutedEventArgs e)
    {
        _syncPorts = !_syncPorts;
        if (_syncPorts)
        {
            _suppress = true;
            LocalPortBox.Text = RemotePortBox.Text;
            _suppress = false;
        }
        UpdateSyncVisual();
        UpdateRoutePreview();
    }

    private void OnPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag })
        {
            _suppress = true;
            LocalPortBox.Text = tag;
            RemotePortBox.Text = tag;
            if (string.IsNullOrWhiteSpace(NameBox.Text) || NameBox.Text.StartsWith("Port ", StringComparison.OrdinalIgnoreCase))
            {
                NameBox.Text = tag switch
                {
                    "18080" => "InferZero LLM",
                    "8090" => "LLM Server",
                    "11434" => "Ollama",
                    "8000" => "SillyTavern",
                    "8188" => "ComfyUI",
                    _ => $"Port {tag}"
                };
            }
            _suppress = false;
            UpdateRoutePreview();
        }
    }

    private void UpdateSyncVisual()
    {
        SyncPortsIcon.Foreground = (Brush)Application.Current.Resources[_syncPorts ? "ChipTextBrush" : "TextMutedBrush"];
        SyncPortsBtn.ToolTip = _syncPorts
            ? "Synced (local = remote) — click to redirect to a different local port"
            : "Redirected (independent local & remote ports) — click to sync";
    }

    private void OnSchemeChanged(object sender, RoutedEventArgs e)
    {
        if (_suppress) return;
        UpdateRoutePreview();
    }

    private void UpdateRoutePreview()
    {
        string scheme = UseHttpsCheck.IsChecked == true ? "https" : "http";
        string lp = string.IsNullOrWhiteSpace(LocalPortBox.Text) ? "?" : LocalPortBox.Text.Trim();
        string rp = string.IsNullOrWhiteSpace(RemotePortBox.Text) ? "?" : RemotePortBox.Text.Trim();
        RoutePreviewText.Text = lp == rp
            ? $"{scheme}://127.0.0.1:{lp}  →  remote 127.0.0.1:{rp}"
            : $"{scheme}://127.0.0.1:{lp}  ⇢  redirected to remote 127.0.0.1:{rp}";
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(LocalPortBox.Text.Trim(), out int localPort) || localPort is < 1024 or > 65535)
        {
            MessageBox.Show(this, "Local port must be between 1024 and 65535.", "Invalid Local Port",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!int.TryParse(RemotePortBox.Text.Trim(), out int remotePort) || remotePort is < 1 or > 65535)
        {
            MessageBox.Show(this, "Remote port must be between 1 and 65535.", "Invalid Remote Port",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string? conflict = SshTunnelService.FindLocalPortConflict(_existingRules, localPort, _source.Id);
        if (conflict is not null)
        {
            MessageBox.Show(this, conflict, "Port Conflict", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string name = string.IsNullOrWhiteSpace(NameBox.Text) ? $"Port {remotePort}" : NameBox.Text.Trim();
        Result = new PortForwardRule
        {
            Id = string.IsNullOrWhiteSpace(_source.Id) ? $"fwd-{Guid.NewGuid():N}"[..12] : _source.Id,
            Name = name,
            LocalPort = localPort,
            RemotePort = remotePort,
            UseHttps = UseHttpsCheck.IsChecked == true,
            Enabled = EnabledCheck.IsChecked == true
        };

        DialogResult = true;
        Close();
    }
}
