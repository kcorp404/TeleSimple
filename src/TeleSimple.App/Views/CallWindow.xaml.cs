using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using TeleSimple.Services;

namespace TeleSimple.Views;

public partial class CallWindow : Window
{
    public CallWindow()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.NewValue is WhatsAppCall call)
                VolumeControls.SetBinding(VisibilityProperty, new System.Windows.Data.Binding(nameof(call.Connected))
                    { Converter = new System.Windows.Controls.BooleanToVisibilityConverter() });
        };
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int dark = 1, round = 2;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));   // immersive dark frame
            DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int));  // rounded corners
        };
    }

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private void VolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (DataContext is WhatsAppCall call) call.SetVolume(e.NewValue);
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>Closing the window during a live call hangs up, as in the official apps.</summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        if (DataContext is CallViewModel { IsLive: true } vm)
        {
            if (vm.IsRinging) _ = vm.DeclineCommand.ExecuteAsync(null);
            else _ = vm.HangUpCommand.ExecuteAsync(null);
        }
        if (DataContext is WhatsAppCall { IsLive: true } wa)
        {
            if (wa.IsRinging) _ = wa.DeclineCommand.ExecuteAsync(null);
            else wa.End("Call ended");
        }
        base.OnClosing(e);
    }
}
