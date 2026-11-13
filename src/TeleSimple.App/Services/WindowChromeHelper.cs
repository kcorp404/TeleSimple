using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace TeleSimple.Services;

/// <summary>
/// Native window integration for the custom title bar: DWM dark frame/border colour, rounded
/// corners, and Windows 11 Snap Layouts on the maximise button (by reporting HTMAXBUTTON).
/// </summary>
public sealed class WindowChromeHelper
{
    private const int WM_NCHITTEST = 0x0084, WM_NCLBUTTONDOWN = 0x00A1, WM_NCLBUTTONUP = 0x00A2, WM_NCMOUSEMOVE = 0x00A0, WM_NCMOUSELEAVE = 0x02A2;
    private const int HTMAXBUTTON = 9;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20, DWMWA_WINDOW_CORNER_PREFERENCE = 33, DWMWA_BORDER_COLOR = 34;

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private readonly Window _window;
    private readonly Button _maximize;
    private IntPtr _hwnd;
    private bool _pressed;

    public WindowChromeHelper(Window window, Button maximizeButton)
    {
        _window = window;
        _maximize = maximizeButton;
        window.SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(window).Handle;
            HwndSource.FromHwnd(_hwnd)?.AddHook(Hook);
            ApplyFrame();
        };
    }

    public void ApplyFrame()
    {
        if (_hwnd == IntPtr.Zero) return;
        var dark = AppHost.Current.Theme.IsDark ? 1 : 0;
        DwmSetWindowAttribute(_hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        var round = 2;
        DwmSetWindowAttribute(_hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
        if (Application.Current.Resources["Border.Subtle.Color"] is Color c)
        {
            var colorref = c.R | (c.G << 8) | (c.B << 16);
            DwmSetWindowAttribute(_hwnd, DWMWA_BORDER_COLOR, ref colorref, sizeof(int));
        }
    }

    private bool OverMaximize(IntPtr lParam)
    {
        if (!_maximize.IsVisible) return false;
        var x = (short)(lParam.ToInt64() & 0xFFFF);
        var y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
        try
        {
            var p = _maximize.PointFromScreen(new Point(x, y));
            return p.X >= 0 && p.Y >= 0 && p.X < _maximize.ActualWidth && p.Y < _maximize.ActualHeight;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WM_NCHITTEST when OverMaximize(lParam):
                SetHover(true);
                handled = true;
                return HTMAXBUTTON;
            case WM_NCLBUTTONDOWN when wParam.ToInt32() == HTMAXBUTTON:
                _pressed = true;
                handled = true;
                return IntPtr.Zero;
            case WM_NCLBUTTONUP when wParam.ToInt32() == HTMAXBUTTON:
                if (_pressed) _window.WindowState = _window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                _pressed = false;
                handled = true;
                return IntPtr.Zero;
            case WM_NCMOUSEMOVE when wParam.ToInt32() != HTMAXBUTTON:
            case WM_NCMOUSELEAVE:
                SetHover(false);
                break;
        }
        return IntPtr.Zero;
    }

    private void SetHover(bool hover)
    {
        if (hover) _maximize.SetResourceReference(Control.BackgroundProperty, "Bg.Hover");
        else _maximize.Background = Brushes.Transparent;
    }
}
