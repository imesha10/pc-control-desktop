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
    string BridgeHeadline,
    string BridgeSubtitle,
    bool BridgeAnyRunning,
    string OsTransportBadge = "LAN · SSH",
    bool UsingAgent = false,
    bool CanSwitchDualBoot = false,
    string DualBootSwitchLabel = "",
    RemoteOsKind DualBootTargetOs = RemoteOsKind.Auto,
    bool QuickLaunchIsSshTerminal = false);

public partial class TrayMenuWindow : Window
{
    private readonly Action _onWake;
    private readonly Action _onSleep;
    private readonly Action _onShutdown;
    private readonly Action<RemoteOsKind> _onSwitchDualBoot;
    private readonly Action _onToggleBridge;
    private readonly Action _onCopyApiUrl;
    private readonly Action _onCopyOpenCode;
    private readonly Action _onOpenApp;
    private readonly Action _onOpenServices;
    private readonly Action _onRemoteDesktop;
    private readonly Action _onQuit;
    private readonly RemoteOsKind _dualBootTargetOs;
    private bool _closing;

    public TrayMenuWindow(
        TraySnapshot snap,
        Action onWake,
        Action onSleep,
        Action onShutdown,
        Action<RemoteOsKind> onSwitchDualBoot,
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
        _onSwitchDualBoot = onSwitchDualBoot;
        _onToggleBridge = onToggleBridge;
        _onCopyApiUrl = onCopyApiUrl;
        _onCopyOpenCode = onCopyOpenCode;
        _onOpenApp = onOpenApp;
        _onOpenServices = onOpenServices;
        _onRemoteDesktop = onRemoteDesktop;
        _onQuit = onQuit;
        _dualBootTargetOs = snap.DualBootTargetOs;

        ApplySnapshot(snap);
    }

    private void ApplySnapshot(TraySnapshot snap)
    {
        PcTitleText.Text = $"{snap.DisplayName} · {snap.PcStatusLabel}";
        PcMetaText.Text = string.IsNullOrWhiteSpace(snap.HostIp) ? "Not configured" : snap.HostIp;
        PcTransportBadgeText.Text = string.IsNullOrWhiteSpace(snap.OsTransportBadge) ? "LAN · SSH" : snap.OsTransportBadge;
        PcTransportBadge.Background = (Brush)Application.Current.Resources[snap.UsingAgent ? "OnlineBgBrush" : "ChipFillBrush"];
        PcTransportBadgeText.Foreground = (Brush)Application.Current.Resources[snap.UsingAgent ? "OnlineAccentBrush" : "ChipTextBrush"];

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

        if (snap.CanSwitchDualBoot && snap.DualBootTargetOs != RemoteOsKind.Auto && !string.IsNullOrWhiteSpace(snap.DualBootSwitchLabel))
        {
            DualBootSwitchBtn.Visibility = Visibility.Visible;
            DualBootSwitchBtn.IsEnabled = remoteOnline;
            DualBootSwitchLabel.Text = snap.DualBootSwitchLabel;
            DualBootSwitchIcon.Text = snap.DualBootTargetOs == RemoteOsKind.Linux ? "\uE756" : "\uE7F4";
        }
        else
        {
            DualBootSwitchBtn.Visibility = Visibility.Collapsed;
        }

        RemoteDesktopMenuIcon.Text = snap.QuickLaunchIsSshTerminal ? "\uE756" : "\uE8AF";
        RemoteDesktopMenuLabel.Text = snap.QuickLaunchIsSshTerminal ? "Open SSH Terminal" : "Launch Remote Desktop";

        BridgeRouteText.Text = snap.BridgeSubtitle;
        bool bridgeActive = snap.BridgeState is BridgeState.TunnelOnly or BridgeState.Ready;
        bool bridgeBusy = snap.BridgeState is BridgeState.Connecting or BridgeState.Reconnecting;

        string bridgeHex = snap.BridgeState switch
        {
            BridgeState.Ready => "#34D399",
            BridgeState.TunnelOnly => "#38BDF8",
            BridgeState.Connecting or BridgeState.Reconnecting => "#FBBF24",
            BridgeState.Error => "#FB7185",
            _ => "#64748B"
        };

        BridgeStatusText.Text = snap.BridgeHeadline;
        BridgeDot.Fill = BrushFromHex(bridgeHex);

        if (snap.BridgeAnyRunning)
        {
            BridgeToggleLabel.Text = bridgeBusy && !bridgeActive ? "Cancel All Tunnels" : "Turn All Tunnels Off";
            BridgeToggleIcon.Text = "\uE71A";
            BridgeToggleIcon.Foreground = BrushFromHex("#FB7185");
        }
        else
        {
            BridgeToggleLabel.Text = "Connect All Enabled Tunnels";
            BridgeToggleIcon.Text = "\uE768";
            BridgeToggleIcon.Foreground = BrushFromHex("#34D399");
        }
    }

    public void ShowNearCursor()
    {
        NativeMethods.GetCursorPos(out NativeMethods.POINT pt);

        // Show invisibly first so the HWND exists, then move onto the cursor's monitor
        // so PerMonitorV2 settles on the target monitor's exact DPI before final placement.
        Opacity = 0;
        Left = -32000;
        Top = -32000;
        Show();
        UpdateLayout();

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero &&
            NativeMethods.TryGetMonitorWorkAreaAndDpi(pt, out NativeMethods.RECT work, out uint dpiX, out uint dpiY))
        {
            // Move into target monitor's coordinates first so WPF updates to that monitor's DPI
            _ = NativeMethods.SetWindowPos(
                hwnd, IntPtr.Zero, work.Left, work.Top, 0, 0,
                NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
            UpdateLayout();

            double scaleX = dpiX / 96.0;
            double scaleY = dpiY / 96.0;
            int widthPx = (int)Math.Ceiling(ActualWidth * scaleX);
            int heightPx = (int)Math.Ceiling(ActualHeight * scaleY);
            int padX = (int)Math.Round(4 * scaleX);
            int padY = (int)Math.Round(4 * scaleY);
            int offsetX = (int)Math.Round(24 * scaleX);
            int offsetY = (int)Math.Round(8 * scaleY);

            int x = pt.X - widthPx + offsetX;
            int y = pt.Y - heightPx + padY;

            if (x < work.Left + padX) x = work.Left + padX;
            if (x + widthPx > work.Right - padX) x = work.Right - widthPx - padX;
            if (y < work.Top + padY) y = pt.Y + offsetY;
            if (y + heightPx > work.Bottom - padY) y = work.Bottom - heightPx - padY;

            _ = NativeMethods.SetWindowPos(
                hwnd, IntPtr.Zero, x, y, 0, 0,
                NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
        }
        else
        {
            PresentationSource? source = PresentationSource.FromVisual(this);
            double dpiScaleX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
            double dpiScaleY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
            double cursorX = pt.X / dpiScaleX;
            double cursorY = pt.Y / dpiScaleY;
            Screen screen = Screen.FromPoint(new System.Drawing.Point(pt.X, pt.Y));
            Rect workArea = new(
                screen.WorkingArea.Left / dpiScaleX,
                screen.WorkingArea.Top / dpiScaleY,
                screen.WorkingArea.Width / dpiScaleX,
                screen.WorkingArea.Height / dpiScaleY);
            double x = Math.Clamp(cursorX - ActualWidth + 24, workArea.Left + 4, Math.Max(workArea.Left + 4, workArea.Right - ActualWidth - 4));
            double y = cursorY - ActualHeight + 4;
            if (y < workArea.Top + 4) y = cursorY + 8;
            if (y + ActualHeight > workArea.Bottom - 4) y = workArea.Bottom - ActualHeight - 4;
            Left = x;
            Top = y;
        }

        Opacity = 1;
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
    private void OnSwitchDualBootClick(object sender, RoutedEventArgs e) { CloseSafely(); _onSwitchDualBoot(_dualBootTargetOs); }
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
