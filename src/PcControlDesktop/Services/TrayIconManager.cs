using System.Drawing;
using System.Windows;
using PcControlDesktop.Models;
using Forms = System.Windows.Forms;

namespace PcControlDesktop.Services;

public sealed class TrayIconManager : IDisposable
{
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Dictionary<TrayVisualState, Icon> _iconCache;
    private TrayVisualState _lastVisual = TrayVisualState.Checking;
    private TraySnapshot _snapshot;
    private TrayMenuWindow? _activeMenu;
    private bool _disposed;

    public event Action? RestoreRequested;
    public event Action? OpenServicesRequested;
    public event Action? WakeRequested;
    public event Action? SleepRequested;
    public event Action? ShutdownRequested;
    public event Action<RemoteOsKind>? SwitchDualBootRequested;
    public event Action? ToggleBridgeRequested;
    public event Action? CopyApiUrlRequested;
    public event Action? CopyOpenCodeRequested;
    public event Action? RemoteDesktopRequested;
    public event Action? QuitRequested;

    public TrayIconManager(string displayName, bool showIcon = true)
    {
        _iconCache = new Dictionary<TrayVisualState, Icon>
        {
            [TrayVisualState.Checking] = TrayIconRenderer.CreateStatusIcon(TrayVisualState.Checking),
            [TrayVisualState.Online] = TrayIconRenderer.CreateStatusIcon(TrayVisualState.Online),
            [TrayVisualState.OnlineBridge] = TrayIconRenderer.CreateStatusIcon(TrayVisualState.OnlineBridge),
            [TrayVisualState.Busy] = TrayIconRenderer.CreateStatusIcon(TrayVisualState.Busy),
            [TrayVisualState.Offline] = TrayIconRenderer.CreateStatusIcon(TrayVisualState.Offline)
        };

        _snapshot = new TraySnapshot(
            displayName, "", PcState.Checking, "Checking…", false,
            BridgeState.Disconnected, "SSH Bridge · Off", "No active tunnels", false);

        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = _iconCache[TrayVisualState.Checking],
            Text = SafeTooltip($"PC Control · {displayName}"),
            Visible = showIcon
        };

        _notifyIcon.MouseUp += OnNotifyIconMouseUp;
        _notifyIcon.DoubleClick += (_, _) => RestoreRequested?.Invoke();
    }

    public void UpdateSnapshot(TraySnapshot snap)
    {
        if (_disposed) return;
        _snapshot = snap;

        TrayVisualState visual;
        if (snap.IsPowerBusy || snap.PcState == PcState.Booting ||
            snap.BridgeState is BridgeState.Connecting or BridgeState.Reconnecting)
        {
            visual = TrayVisualState.Busy;
        }
        else if (snap.PcState == PcState.Online)
        {
            visual = snap.BridgeState is BridgeState.TunnelOnly or BridgeState.Ready
                ? TrayVisualState.OnlineBridge
                : TrayVisualState.Online;
        }
        else if (snap.PcState == PcState.Offline)
        {
            visual = TrayVisualState.Offline;
        }
        else
        {
            visual = TrayVisualState.Checking;
        }

        if (_lastVisual != visual && _iconCache.TryGetValue(visual, out Icon? icon))
        {
            _notifyIcon.Icon = icon;
            _lastVisual = visual;
        }

        string bridgePart = snap.BridgeState switch
        {
            BridgeState.Ready => " · Bridge Ready",
            BridgeState.TunnelOnly => " · Bridge On",
            BridgeState.Connecting or BridgeState.Reconnecting => " · Bridge Connecting",
            _ => string.Empty
        };

        _notifyIcon.Text = SafeTooltip($"{snap.DisplayName}: {snap.PcStatusLabel}{bridgePart}\nClick to open · Right-click menu");
    }

    public void ShowHiddenHintBalloon()
    {
        if (_disposed || !_notifyIcon.Visible) return;
        try
        {
            _notifyIcon.BalloonTipTitle = "PC Control Desktop";
            _notifyIcon.BalloonTipText = "Minimized to hidden icons tray. Status monitoring & SSH tunnels stay active.";
            _notifyIcon.BalloonTipIcon = Forms.ToolTipIcon.None;
            _notifyIcon.ShowBalloonTip(2800);
        }
        catch { }
    }

    private void OnNotifyIconMouseUp(object? sender, Forms.MouseEventArgs e)
    {
        if (e.Button == Forms.MouseButtons.Left)
        {
            RestoreRequested?.Invoke();
        }
        else if (e.Button == Forms.MouseButtons.Right)
        {
            ShowContextMenu();
        }
    }

    private void ShowContextMenu()
    {
        Application.Current?.Dispatcher.Invoke(() =>
        {
            try { _activeMenu?.Close(); } catch { }

            _activeMenu = new TrayMenuWindow(
                _snapshot,
                onWake: () => WakeRequested?.Invoke(),
                onSleep: () => SleepRequested?.Invoke(),
                onShutdown: () => ShutdownRequested?.Invoke(),
                onSwitchDualBoot: targetOs => SwitchDualBootRequested?.Invoke(targetOs),
                onToggleBridge: () => ToggleBridgeRequested?.Invoke(),
                onCopyApiUrl: () => CopyApiUrlRequested?.Invoke(),
                onCopyOpenCode: () => CopyOpenCodeRequested?.Invoke(),
                onOpenApp: () => RestoreRequested?.Invoke(),
                onOpenServices: () => OpenServicesRequested?.Invoke(),
                onRemoteDesktop: () => RemoteDesktopRequested?.Invoke(),
                onQuit: () => QuitRequested?.Invoke());

            _activeMenu.Closed += (_, _) => _activeMenu = null;
            _activeMenu.ShowNearCursor();
        });
    }

    private static string SafeTooltip(string text)
        => text.Length <= 127 ? text : text[..124] + "...";

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _activeMenu?.Close(); } catch { }
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        foreach (Icon icon in _iconCache.Values) icon.Dispose();
        _iconCache.Clear();
    }
}
