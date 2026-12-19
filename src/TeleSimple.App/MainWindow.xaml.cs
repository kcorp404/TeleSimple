using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TeleSimple.Core.Storage;
using TeleSimple.Services;
using TeleSimple.ViewModels;

namespace TeleSimple;

public partial class MainWindow : Window
{
    private readonly WindowChromeHelper _chrome;
    private ShellViewModel? _shell;

    public MainWindow()
    {
        InitializeComponent();
        if (CloudCompanion.Available) ProductLabel.Text = "TeleSimple · Companion preview";
        _chrome = new WindowChromeHelper(this, MaxButton);
        RestorePlacement();
        AppHost.Current.Theme.ThemeChanged += () => _chrome.ApplyFrame();
        StateChanged += (_, _) =>
        {
            MaxButton.Content = WindowState == WindowState.Maximized ? "" : "";
            MaxButton.ToolTip = WindowState == WindowState.Maximized ? "Restore" : "Maximise";
            // Compensate for the frame that Windows hangs off-screen when maximised.
            RootGrid.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
        };
        Activated += (_, _) => AppHost.Current.Session?.SetOnline(true);
        Deactivated += (_, _) => AppHost.Current.Session?.SetOnline(false);
        PreviewKeyDown += OnPreviewKeyDown;
        DataContextChanged += (_, _) =>
        {
            if (DataContext is MainViewModel vm) vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.Content)) HookShell(vm.Content as ShellViewModel); };
        };
    }

    private void HookShell(ShellViewModel? shell)
    {
        if (_shell == shell) return;
        if (_shell != null) _shell.PropertyChanged -= OnShellChanged;
        _shell = shell;
        if (_shell != null) _shell.PropertyChanged += OnShellChanged;
        UpdateBadge();
    }

    private void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.TotalUnread)) UpdateBadge();
    }

    /// <summary>Taskbar overlay badge with the unread chat count.</summary>
    private void UpdateBadge()
    {
        var count = _shell?.TotalUnread ?? 0;
        Title = count > 0 ? $"TeleSimple ({count})" : "TeleSimple";
        if (!AppHost.Current.Settings.Current.TaskbarBadge || count == 0)
        {
            Taskbar.Overlay = null;
            return;
        }
        var text = count > 99 ? "99+" : count.ToString(CultureInfo.CurrentCulture);
        var accent = (Brush)FindResource("Accent");
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawEllipse(accent, null, new Point(16, 16), 16, 16);
            var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI Semibold"),
                text.Length > 2 ? 13 : 18, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.DrawText(ft, new Point(16 - ft.Width / 2, 16 - ft.Height / 2));
        }
        var bmp = new RenderTargetBitmap(32, 32, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(dv);
        bmp.Freeze();
        Taskbar.Overlay = bmp;
    }

    private void UnlockBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is ViewModels.MainViewModel vm) { vm.UnlockCommand.Execute(null); e.Handled = true; }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (AppLock.IsLocked) return; // only the lock screen takes input
        var shell = _shell;
        var action = Shortcuts.Match(e);
        if (action == null)
        {
            // Ctrl+1..9 → rail entries (Telegram uses the same keys for folders).
            if (shell != null && Keyboard.Modifiers == ModifierKeys.Control && e.Key is >= Key.D1 and <= Key.D9)
            {
                shell.SelectRailByIndex(e.Key - Key.D1);
                e.Handled = true;
            }
            return;
        }
        switch (action)
        {
            case "quit": ((App)Application.Current).Quit(); break;
            case "lock":
                if (AppLock.IsEnabled) AppLock.Lock();
                else ViewModels.MainViewModel.Notify("Set a local passcode in Settings → Advanced first.");
                break;
            case "minimize": WindowState = WindowState.Minimized; break;
            case "search_global": ShellCommands.FocusSearch?.Invoke(); break;
            case "search_chat": if (shell?.ActiveChat is { } c) { if (!c.IsSearchOpen) c.ToggleSearchCommand.Execute(null); ShellCommands.FocusChatSearch?.Invoke(); } break;
            case "next_chat": case "next_chat_alt": ShellCommands.MoveChat?.Invoke(1); break;
            case "prev_chat": case "prev_chat_alt": ShellCommands.MoveChat?.Invoke(-1); break;
            case "saved": if (shell != null) _ = shell.OpenSavedMessagesAsync(); break;
            case "settings": shell?.OpenSettings(); break;
            case "close_chat": shell?.CloseChat(); break;
            case "info": if (shell != null) shell.IsInfoOpen = !shell.IsInfoOpen; break;
            case "archive": if (shell != null) _ = shell.SelectRail(shell.RailBottom.First(r => r.Key == "archive")); break;
            case "contacts": if (shell != null) _ = shell.SelectRail(shell.RailBottom.First(r => r.Key == "contacts")); break;
            default: return;
        }
        e.Handled = true;
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        SavePlacement();
        if (!App.IsQuitting && AppHost.Current.Settings.Current.CloseToTray && AppHost.Current.Session?.IsReady == true)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        if (!App.IsQuitting)
        {
            e.Cancel = true;
            ((App)Application.Current).Quit();
        }
        base.OnClosing(e);
    }

    private void RestorePlacement()
    {
        var p = AppHost.Current.Settings.Current.Window;
        if (p == null || p.Width < 400 || p.Height < 400) return;
        var area = SystemParameters.VirtualScreenWidth;
        if (p.Left < SystemParameters.VirtualScreenLeft - 50 || p.Left > SystemParameters.VirtualScreenLeft + area - 100) return;
        Left = p.Left; Top = p.Top; Width = p.Width; Height = p.Height;
        WindowStartupLocation = WindowStartupLocation.Manual;
        if (p.Maximized) WindowState = WindowState.Maximized;
    }

    private void SavePlacement()
    {
        var b = RestoreBounds;
        if (b.IsEmpty) return;
        AppHost.Current.Settings.Current.Window = new WindowPlacement
        {
            Left = b.Left, Top = b.Top, Width = b.Width, Height = b.Height, Maximized = WindowState == WindowState.Maximized,
        };
        try { AppHost.Current.Settings.Save("window"); } catch (System.IO.IOException) { /* logged by store */ }
    }
}

/// <summary>Hooks the shell view registers so window-level shortcuts can reach it.</summary>
public static class ShellCommands
{
    public static Action? FocusSearch { get; set; }
    public static Action? FocusChatSearch { get; set; }
    public static Action<int>? MoveChat { get; set; }
}
