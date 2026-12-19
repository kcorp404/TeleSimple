using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using TeleSimple.Core.Diagnostics;
using TeleSimple.Core.Storage;
using TeleSimple.Services;
using TeleSimple.ViewModels;

namespace TeleSimple;

public partial class App : Application
{
    private static Mutex? _instanceMutex;
    private static EventWaitHandle? _activateSignal;
    private TrayIcon? _tray;
    private bool _quitting;

    public static bool IsWindowActive => Current?.MainWindow is { IsActive: true, WindowState: not WindowState.Minimized };

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Single instance per user: a second launch just brings the existing window forward.
        var user = Environment.UserName;
        _instanceMutex = new Mutex(true, $"TeleSimple.SingleInstance.{user}", out var first);
        _activateSignal = new EventWaitHandle(false, EventResetMode.AutoReset, $"TeleSimple.Activate.{user}");
        if (!first && Environment.GetEnvironmentVariable("TELESIMPLE_HOME") == null)
        {
            if (CloudCompanion.Available)
                MessageBox.Show("TeleSimple is already running. Quit it from the system tray before starting the companion preview. Both versions use the same local accounts.", "TeleSimple · Companion preview");
            _activateSignal.Set();
            Shutdown();
            return;
        }
        var listener = new Thread(() =>
        {
            while (_activateSignal.WaitOne())
                Dispatcher.BeginInvoke(ShowMainWindow);
        }) { IsBackground = true, Name = "TeleSimple activation listener" };
        listener.Start();

        var paths = new AppPaths();
        Log.Initialize(paths.LogsDirectory);
        Log.Info("app", $"TeleSimple starting (pid {Environment.ProcessId}, {Environment.OSVersion.VersionString})");
        DispatcherUnhandledException += OnUnhandled;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Log.Error("app", "Unhandled exception", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) => { Log.Warn("app", "Unobserved task exception", args.Exception); args.SetObserved(); };

        var settings = new SettingsStore(paths);
        var host = new AppHost(paths, settings, Dispatcher);
        host.Theme.Apply();

        if (e.Args.Contains("--selftest-views"))
        {
            Shutdown(ViewSelfTest.Run());
            return;
        }

        AppLock.Initialize();
        var vm = new MainViewModel();
        var window = new MainWindow { DataContext = vm };
        MainWindow = window;
        _tray = new TrayIcon(ShowMainWindow, Quit);
        var startHidden = e.Args.Contains("--autostart") && settings.Current.StartMinimized;
        if (!startHidden) window.Show();
        _ = host.StartAsync();
        // The emoji table and renderer load in the background rather than on first chat render.
        Dispatcher.BeginInvoke(Controls.RichText.Warm, DispatcherPriority.ApplicationIdle);
        _ = EmojiFontService.EnsureAsync();
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("app", "Unhandled UI exception", e.Exception);
        MainViewModel.Notify("Something went wrong: " + e.Exception.Message, isError: true);
        e.Handled = true; // keep the client alive; the error is logged and surfaced
    }

    public static void ShowMainWindow()
    {
        var w = Current.MainWindow;
        if (w == null) return;
        if (!w.IsVisible) w.Show();
        if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
        w.Activate();
        w.Topmost = true;
        w.Topmost = false;
        w.Focus();
    }

    public void Quit()
    {
        if (_quitting) return;
        _quitting = true;
        _ = QuitAsync();
    }

    public static bool IsQuitting => ((App)Current)._quitting;

    private async Task QuitAsync()
    {
        Log.Info("app", "Shutting down");
        try
        {
            MainViewModel.Instance.Shell?.Dispose();
            await AppHost.Current.StopSessionAsync();
        }
        catch (Exception ex)
        {
            Log.Warn("app", "Error during shutdown", ex);
        }
        _tray?.Dispose();
        try { Microsoft.Toolkit.Uwp.Notifications.ToastNotificationManagerCompat.History.Clear(); } catch { /* not registered */ }
        Log.Flush();
        if (Core.Calls.CallEngine.MediaWasUsed)
        {
            // NTgCalls' WebRTC threads deadlock in DLL unload (ExitProcess) once media has run.
            // Everything is saved and closed by now, so terminate without running DLL detach.
            _tray = null;
            System.Diagnostics.Process.GetCurrentProcess().Kill();
        }
        Shutdown();
    }
}
