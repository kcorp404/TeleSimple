using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TeleSimple.ViewModels;

namespace TeleSimple.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && DataContext is SettingsViewModel vm) { vm.CloseCommand.Execute(null); e.Handled = true; }
        };
    }

    private SettingsViewModel? Vm => DataContext as SettingsViewModel;

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (Vm != null && sender is FrameworkElement { Tag: string section } && Vm.Section != section) Vm.Section = section;
    }

    private void Theme_Click(object sender, RoutedEventArgs e)
    {
        if (Vm != null && sender is FrameworkElement { Tag: string t } && int.TryParse(t, out var i)) Vm.ThemeIndex = i;
    }

    private void Accent_Click(object sender, RoutedEventArgs e)
    {
        if (Vm != null && sender is FrameworkElement { Tag: string key }) Vm.Accent = key;
    }

    private void ProxyType_Click(object sender, RoutedEventArgs e)
    {
        if (Vm != null && sender is FrameworkElement { Tag: string t } && int.TryParse(t, out var i)) Vm.ProxyType = i;
    }

    private void Shortcut_LostFocus(object sender, RoutedEventArgs e)
    {
        if (Vm != null && (sender as FrameworkElement)?.DataContext is ShortcutRow row) Vm.SaveShortcutCommand.Execute(row);
    }
}
