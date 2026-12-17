using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace PcControlDesktop.Interop;

internal static class NativeMethods
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;

    private const int DWMWCP_ROUND = 2;
    private const int DWMSBT_NONE = 1;
    private const int DWMSBT_MAINWINDOW = 2;      // Mica
    private const int DWMSBT_TRANSIENTWINDOW = 3; // Acrylic

    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;
    private const int SM_CXFRAME = 32;
    private const int SM_CYFRAME = 33;
    private const int SM_CXPADDEDBORDER = 92;

    internal const uint SWP_NOSIZE = 0x0001;
    internal const uint SWP_NOMOVE = 0x0002;
    internal const uint SWP_NOZORDER = 0x0004;
    internal const uint SWP_NOACTIVATE = 0x0010;
    internal const uint SWP_FRAMECHANGED = 0x0020;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS pMarInset);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    internal static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll")]
    internal static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    internal static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    internal static extern int GetSystemMetricsForDpi(int nIndex, uint dpi);

    [DllImport("shcore.dll")]
    internal static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [StructLayout(LayoutKind.Sequential)]
    internal struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MARGINS
    {
        public int Left;
        public int Right;
        public int Top;
        public int Bottom;
    }

    public static bool IsSystemDarkMode()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int value)
                return value == 0;
        }
        catch
        {
            // Default to dark mode if registry cannot be queried
        }

        return true;
    }

    public static void ApplyWindows11Backdrop(Window window, bool useDarkMode, bool useAcrylic = false, bool midnightOled = false)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        _ = DwmExtendFrameIntoClientArea(hwnd, ref margins);

        int dark = useDarkMode ? 1 : 0;
        _ = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

        int corner = DWMWCP_ROUND;
        _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));

        int backdrop = midnightOled ? DWMSBT_NONE : (useAcrylic ? DWMSBT_TRANSIENTWINDOW : DWMSBT_MAINWINDOW);
        _ = DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));

        // Subtle crisp Windows 11 border tint (COLORREF is 0x00BBGGRR)
        int borderColor = midnightOled
            ? 0x002E241C
            : (useDarkMode ? 0x00403428 : 0x00DFD8D0);
        _ = DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
    }

    public static Thickness GetMaximizedFrameThickness(Window window)
    {
        if (window.WindowState != WindowState.Maximized)
            return new Thickness(0);

        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
            return new Thickness(7);

        uint dpi = GetDpiForWindow(hwnd);
        if (dpi == 0) dpi = 96;
        double scale = dpi / 96.0;

        int padded = GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpi);
        int borderX = GetSystemMetricsForDpi(SM_CXFRAME, dpi) + padded;
        int borderY = GetSystemMetricsForDpi(SM_CYFRAME, dpi) + padded;

        double dipX = Math.Max(0, borderX / scale);
        double dipY = Math.Max(0, borderY / scale);
        return new Thickness(dipX, dipY, dipX, dipY);
    }

    public static bool TryGetMonitorWorkAreaAndDpi(POINT pt, out RECT workArea, out uint dpiX, out uint dpiY)
    {
        workArea = default;
        dpiX = 96;
        dpiY = 96;

        IntPtr hmon = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
        if (hmon == IntPtr.Zero) return false;

        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfoW(hmon, ref mi)) return false;

        workArea = mi.rcWork;
        if (GetDpiForMonitor(hmon, MDT_EFFECTIVE_DPI, out uint x, out uint y) == 0 && x > 0 && y > 0)
        {
            dpiX = x;
            dpiY = y;
        }
        return true;
    }

    /// <summary>
    /// Ensures a normal (non-maximized) window remains cleanly sized and visible inside the
    /// nearest active monitor's working area after display topology or DPI changes (e.g.
    /// unplugging or switching off a 4K secondary monitor).
    /// </summary>
    public static void EnsureWindowOnScreen(Window window)
    {
        if (window.WindowState != WindowState.Normal) return;

        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        if (!GetWindowRect(hwnd, out RECT wr)) return;

        IntPtr hmon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if (hmon == IntPtr.Zero) return;

        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfoW(hmon, ref mi)) return;

        RECT work = mi.rcWork;
        if (work.Width <= 0 || work.Height <= 0) return;

        uint monDpi = 96;
        if (GetDpiForMonitor(hmon, MDT_EFFECTIVE_DPI, out uint mx, out _) == 0 && mx > 0)
            monDpi = mx;

        double scale = monDpi / 96.0;
        int minW = window.MinWidth > 0 ? (int)Math.Ceiling(window.MinWidth * scale) : 200;
        int minH = window.MinHeight > 0 ? (int)Math.Ceiling(window.MinHeight * scale) : 200;

        int curW = wr.Width;
        int curH = wr.Height;
        int newW = curW;
        int newH = curH;

        if (newW > work.Width) newW = Math.Max(Math.Min(minW, work.Width), work.Width);
        if (newH > work.Height) newH = Math.Max(Math.Min(minH, work.Height), work.Height);

        int maxLeft = Math.Max(work.Left, work.Right - newW);
        int maxTop = Math.Max(work.Top, work.Bottom - newH);

        int newLeft = wr.Left;
        int newTop = wr.Top;

        bool offScreen = wr.Right < work.Left + 48
            || wr.Left > work.Right - 48
            || wr.Bottom < work.Top + 48
            || wr.Top > work.Bottom - 48
            || wr.Top < work.Top;

        if (offScreen || newW != curW || newH != curH)
        {
            newLeft = Math.Clamp(wr.Left, work.Left, maxLeft);
            newTop = Math.Clamp(wr.Top, work.Top, maxTop);
        }

        if (newLeft != wr.Left || newTop != wr.Top || newW != curW || newH != curH)
        {
            _ = SetWindowPos(hwnd, IntPtr.Zero, newLeft, newTop, newW, newH, SWP_NOZORDER | SWP_NOACTIVATE);
        }
    }
}
