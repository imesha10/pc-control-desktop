using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using PcControlDesktop.Interop;
using PcControlDesktop.Models;
using Screen = System.Windows.Forms.Screen;

namespace PcControlDesktop;

public sealed record TraySnapshot(
    string DisplayName,
    string HostIp,
    PcState PcState,
    string PcStatusLabel,
    bool IsPowerBusy,
    BridgeState BridgeState,
    string BridgeRoute,
    string? BridgeServiceLabel);

public partial class TrayMenuWindow : Window
{
    private readonly Action _onWake;
    private readonly Action _onSleep;
    private readonly Action _onShutdown;
    private readonly Action _onToggleBridge;
    private readonly Action _onCopyApiUrl;
    private readonly Action _onCopyOpenCode;
    private readonly Action _onOpenApp;
    private readonly Action _onOpenServices;
    private readonly Action _onRemoteDesktop;
    private readonly Action _onQuit;
    private bool _closing;

    public TrayMenuWindow(
        TraySnapshot snap,
        Action onWake,
        Action onSleep,
        Action onShutdown,
        Action onToggleBridge,
        Action onCopyApiUrl,
        Action onCopyOpenCode,
        Action onOpenApp,
        Action onOpenServices,
        Action onRemoteDesktop,
        Action onQuit)
    {
        InitializeComponent();

        _onWake = onWake;
        _onSleep = onSleep;
        _onShutdown = onShutdown;
        _onToggleBridge = onToggleBridge;
        _onCopyApiUrl = onCopyApiUrl;
        _onCopyOpenCode = onCopyOpenCode;
        _onOpenApp = onOpenApp;
        _onOpenServices = onOpenServices;
        _onRemoteDesktop = onRemoteDesktop;
        _onQuit = onQuit;

        ApplySnapshot(snap);
    }

    private void ApplySnapshot(TraySnapshot snap)
    {
        PcTitleText.Text = $"{snap.DisplayName} · {snap.PcStatusLabel}";
        PcMetaText.Text = string.IsNullOrWhiteSpace(snap.HostIp) ? "Not configured" : snap.HostIp;

        string pcDotHex = snap.PcState switch
        {
            PcState.Online => "#34D399",
            PcState.Booting or PcState.Checking => "#FBBF24",
            PcState.Offline => "#FB7185",
            _ => "#94A3B8"
        };
        PcStatusDot.Fill = BrushFromHex(pcDotHex);

        bool remoteOnline = !snap.IsPowerBusy && snap.PcState != PcState.Offline && snap.PcState != PcState.NotConfigured;
        WakeBtn.IsEnabled = !snap.IsPowerBusy;
        SleepBtn.IsEnabled = remoteOnline;
        ShutdownBtn.IsEnabled = remoteOnline;

        BridgeRouteText.Text = snap.BridgeRoute;
        bool bridgeActive = snap.BridgeState is BridgeState.TunnelOnly or BridgeState.Ready;
        bool bridgeBusy = snap.BridgeState is BridgeState.Connecting or BridgeState.Reconnecting;

        (string bridgeLabel, string bridgeHex) = snap.BridgeState switch
        {
            BridgeState.Ready => (string.IsNullOrWhiteSpace(snap.BridgeServiceLabel)
                ? "SSH Bridge · Service Ready"
                : $"SSH Bridge · {snap.BridgeServiceLabel}", "#34D399"),
            BridgeState.TunnelOnly => ("SSH Bridge · Tunnel Active", "#38BDF8"),
            BridgeState.Connecting => ("SSH Bridge · Connecting…", "#FBBF24"),
            BridgeState.Reconnecting => ("SSH Bridge · Reconnecting…", "#FBBF24"),
            BridgeState.Error => ("SSH Bridge · Error", "#FB7185"),
            _ => ("SSH Bridge · Disconnected", "#64748B")
        };

        BridgeStatusText.Text = bridgeLabel;
        BridgeDot.Fill = BrushFromHex(bridgeHex);

        if (bridgeActive)
        {
            BridgeToggleLabel.Text = "Disconnect SSH Bridge";
            BridgeToggleIcon.Text = "\uE71A";
            BridgeToggleIcon.Foreground = BrushFromHex("#FB7185");
        }
        else if (bridgeBusy)
        {
            BridgeToggleLabel.Text = "Cancel SSH Connection";
            BridgeToggleIcon.Text = "\uE711";
            BridgeToggleIcon.Foreground = BrushFromHex("#FBBF24");
        }
        else
        {
            BridgeToggleLabel.Text = "Connect SSH Bridge";
            BridgeToggleIcon.Text = "\uE768";
            BridgeToggleIcon.Foreground = BrushFromHex("#34D399");
        }
    }

    public void ShowNearCursor()
    {
        NativeMethods.GetCursorPos(out NativeMethods.POINT pt);

        Left = -10000;
        Top = -10000;
        Show();
        UpdateLayout();

        PresentationSource? source = PresentationSource.FromVisual(this);
        double dpiX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        double dpiY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;

        double cursorX = pt.X / dpiX;
        double cursorY = pt.Y / dpiY;

        Screen screen = Screen.FromPoint(new System.Drawing.Point(pt.X, pt.Y));
        Rect workArea = new(
            screen.WorkingArea.Left / dpiX,
            screen.WorkingArea.Top / dpiY,
            screen.WorkingArea.Width / dpiX,
            screen.WorkingArea.Height / dpiY);

        double x = cursorX - ActualWidth + 24;
        double y = cursorY - ActualHeight + 4;

        if (x < workArea.Left + 4) x = workArea.Left + 4;
        if (x + ActualWidth > workArea.Right - 4) x = workArea.Right - ActualWidth - 4;
        if (y < workArea.Top + 4) y = cursorY + 8;
        if (y + ActualHeight > workArea.Bottom - 4) y = workArea.Bottom - ActualHeight - 4;

        Left = x;
        Top = y;

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            NativeMethods.SetForegroundWindow(hwnd);
        Activate();
    }

    private void CloseSafely()
    {
        if (_closing) return;
        _closing = true;
        Close();
    }

    private void OnWindowDeactivated(object? sender, EventArgs e) => CloseSafely();
    private void OnWindowKeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Escape) CloseSafely(); }

    private void OnWakeClick(object sender, RoutedEventArgs e) { CloseSafely(); _onWake(); }
    private void OnSleepClick(object sender, RoutedEventArgs e) { CloseSafely(); _onSleep(); }
    private void OnShutdownClick(object sender, RoutedEventArgs e) { CloseSafely(); _onShutdown(); }
    private void OnToggleBridgeClick(object sender, RoutedEventArgs e) { CloseSafely(); _onToggleBridge(); }
    private void OnCopyApiUrlClick(object sender, RoutedEventArgs e) { CloseSafely(); _onCopyApiUrl(); }
    private void OnCopyOpenCodeClick(object sender, RoutedEventArgs e) { CloseSafely(); _onCopyOpenCode(); }
    private void OnOpenAppClick(object sender, RoutedEventArgs e) { CloseSafely(); _onOpenApp(); }
    private void OnOpenServicesClick(object sender, RoutedEventArgs e) { CloseSafely(); _onOpenServices(); }
    private void OnRemoteDesktopClick(object sender, RoutedEventArgs e) { CloseSafely(); _onRemoteDesktop(); }
    private void OnQuitClick(object sender, RoutedEventArgs e) { CloseSafely(); _onQuit(); }

    private static SolidColorBrush BrushFromHex(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }
}
