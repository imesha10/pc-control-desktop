using System.Windows;
using Microsoft.Win32;
using PcControlDesktop.Models;

namespace PcControlDesktop;

public partial class App : Application
{
    private const string MutexName = "Local\\PcControlDesktop_SingleInstance_v1";
    private const string ShowEventName = "Local\\PcControlDesktop_ShowWindow_v1";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _showEvent;
    private CancellationTokenSource? _signalCts;
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        bool demoMode = e.Args.Any(a => a.Equals("--demo", StringComparison.OrdinalIgnoreCase));

        if (!demoMode)
        {
            _instanceMutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
            if (!createdNew)
            {
                try
                {
                    using var existingEvent = EventWaitHandle.OpenExisting(ShowEventName);
                    existingEvent.Set();
                }
                catch { }

                Shutdown(0);
                return;
            }
        }

        bool startMinimized = e.Args.Any(a =>
            a.Equals("--minimized", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("-m", StringComparison.OrdinalIgnoreCase));

        bool autoConnectFlag = e.Args.Any(a =>
            a.Equals("--connect", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("-c", StringComparison.OrdinalIgnoreCase));

        string? demoCaptureDir = e.Args
            .FirstOrDefault(a => a.StartsWith("--capture-docs=", StringComparison.OrdinalIgnoreCase))
            ?.Split('=', 2)[1];

        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

        _mainWindow = new MainWindow(startMinimized, autoConnectFlag, demoMode, demoCaptureDir);
        MainWindow = _mainWindow;

        if (!startMinimized)
        {
            _mainWindow.Show();
        }

        if (!demoMode)
        {
            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            _signalCts = new CancellationTokenSource();
            CancellationToken ct = _signalCts.Token;
            _ = Task.Run(() =>
            {
                WaitHandle[] handles = [_showEvent, ct.WaitHandle];
                while (!ct.IsCancellationRequested)
                {
                    int signaled = WaitHandle.WaitAny(handles);
                    if (signaled == 0)
                        Dispatcher.Invoke(() => _mainWindow?.RestoreFromTray());
                    else
                        break;
                }
            }, ct);
        }
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color)
        {
            Dispatcher.Invoke(() =>
            {
                if (ThemeManager.ActiveMode == AppThemeMode.Auto)
                {
                    ThemeManager.ApplyTheme(Resources, AppThemeMode.Auto);
                    _mainWindow?.RefreshWindowTheme();
                }
            });
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        try { _signalCts?.Cancel(); } catch { }
        _signalCts?.Dispose();
        _showEvent?.Dispose();
        try { _instanceMutex?.ReleaseMutex(); } catch { }
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}
