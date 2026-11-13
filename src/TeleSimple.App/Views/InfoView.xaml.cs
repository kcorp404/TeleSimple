using System.Windows.Controls;
using TeleSimple.ViewModels;

namespace TeleSimple.Views;

public partial class InfoView : UserControl
{
    public InfoView() => InitializeComponent();

    private async void Scroller_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (DataContext is InfoViewModel vm && e.VerticalOffset + e.ViewportHeight > e.ExtentHeight - 200 && e.VerticalChange > 0)
            await vm.LoadSharedAsync(reset: false);
    }
}
