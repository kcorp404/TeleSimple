using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using TeleSimple.Services;

namespace TeleSimple.Views;

/// <summary>One page in the PDF viewer.</summary>
public sealed partial class PdfPageModel : ObservableObject
{
    public required int Index { get; init; }
    public required double Aspect { get; init; } // height / width
    [ObservableProperty] private double _displayWidth;
    [ObservableProperty] private double _displayHeight;
    [ObservableProperty] private ImageSource? _image;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string? _error;
    public int RenderedWidth { get; set; }
    public bool IsRealized { get; set; }
}

/// <summary>
/// TeleSimple's PDF viewer. Pages are drawn by Carmine's renderer (telesimple-pdf.exe) at the
/// width they're shown, as they scroll into view, and drawn again sharper after zooming.
/// </summary>
public partial class PdfViewer : System.Windows.Controls.UserControl
{
    private readonly string _path;
    private readonly List<PdfPageModel> _pages = [];
    private readonly DispatcherTimer _rerender = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private bool _fitWidth;
    private bool _closed;
    private int _current;
    public double Zoom { get; private set; } = 1;

    public PdfViewer(string path)
    {
        InitializeComponent();
        _path = path;
        _rerender.Tick += (_, _) => { _rerender.Stop(); RenderVisible(); };
        SizeChanged += (_, _) => Relayout();
        Unloaded += (_, _) => { _closed = true; _rerender.Stop(); };
        Loaded += async (_, _) => await LoadAsync();
    }

    private async Task LoadAsync()
    {
        PageText.Text = "Opening…";
        var info = await PdfPreview.OpenAsync(_path);
        if (_closed) return;
        if (info == null || info.Pages.Count == 0)
        {
            ErrorText.Text = "This PDF may be protected or damaged. Use More → Open in default app.";
            ErrorText.Visibility = Visibility.Visible;
            PageText.Text = "";
            Previous.IsEnabled = Next.IsEnabled = Fit.IsEnabled = false;
            return;
        }
        foreach (var (pw, ph) in info.Pages)
            _pages.Add(new PdfPageModel { Index = _pages.Count, Aspect = ph / Math.Max(1, pw) });
        Relayout();
        PageList.ItemsSource = _pages;
        UpdatePageText();
    }

    private void Relayout()
    {
        if (_pages.Count == 0 || PageList.ActualHeight <= 0) return;
        var width = Math.Max(100, PageList.ActualWidth - 40);
        var height = Math.Max(100, PageList.ActualHeight - 30);
        var page = _current;
        foreach (var p in _pages)
        {
            var fit = _fitWidth ? width : Math.Min(width, height / p.Aspect);
            p.DisplayWidth = Math.Round(fit * Zoom);
            p.DisplayHeight = Math.Round(p.DisplayWidth * p.Aspect);
        }
        GoTo(page);
        _rerender.Stop();
        _rerender.Start();
    }

    private int PixelWidthFor(PdfPageModel p)
    {
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        // Round up to 64 px steps so small resizes reuse cached renders.
        return (int)Math.Min(4096, Math.Ceiling(p.DisplayWidth * dpi * 1.5 / 64.0) * 64);
    }

    private void RenderVisible()
    {
        foreach (var p in _pages.Where(p => p.IsRealized)) _ = RenderAsync(p);
    }

    private async Task RenderAsync(PdfPageModel p)
    {
        var px = PixelWidthFor(p);
        if (p.RenderedWidth == px || p.IsLoading) return;
        p.IsLoading = true;
        var png = await PdfPreview.RenderAsync(_path, p.Index, px);
        if (_closed) return;
        p.IsLoading = false;
        if (png == null) { p.Error ??= "This page couldn't be drawn."; return; }
        var image = await ImageCache.LoadAsync(png, px);
        if (_closed || !p.IsRealized) return;
        if (image == null) { p.Error = "Page unavailable"; return; }
        p.Error = null;
        p.Image = image;
        p.RenderedWidth = px;
        // Zoomed again while this page was drawing: draw it once more at the new size.
        if (p.IsRealized && PixelWidthFor(p) != px) _ = RenderAsync(p);
    }

    private void PageChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is PdfPageModel old) Release(old);
        if (sender is FrameworkElement { IsLoaded: true }) Page_Loaded(sender, new RoutedEventArgs());
    }

    private static void Release(PdfPageModel page)
    {
        page.IsRealized = false;
        page.Image = null;
        page.RenderedWidth = 0;
    }

    private void Page_Loaded(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not PdfPageModel p) return;
        p.IsRealized = true;
        _ = RenderAsync(p);
    }

    private void Page_Unloaded(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is PdfPageModel p) Release(p);
    }

    private void PageList_ScrollChanged(object sender, ScrollChangedEventArgs e) => UpdatePageText();

    private void UpdatePageText()
    {
        if (_pages.Count == 0) return;
        var sv = FindScrollViewer(PageList);
        var offset = (sv?.VerticalOffset ?? 0) + (sv?.ViewportHeight ?? 0) / 3;
        double y = 12;
        var current = 1;
        foreach (var p in _pages)
        {
            y += p.DisplayHeight + 14;
            if (y > offset) { current = p.Index + 1; break; }
        }
        _current = current - 1;
        Previous.IsEnabled = current > 1;
        Next.IsEnabled = current < _pages.Count;
        PageText.Text = $"Page {current} of {_pages.Count}";
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer sv) return sv;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindScrollViewer(VisualTreeHelper.GetChild(root, i)) is { } found) return found;
        return null;
    }

    public void GoTo(int index)
    {
        if (_pages.Count == 0) return;
        _current = Math.Clamp(index, 0, _pages.Count - 1);
        var scroll = FindScrollViewer(PageList);
        scroll?.ScrollToVerticalOffset(_pages.Take(_current).Sum(p => p.DisplayHeight + 14));
        scroll?.ScrollToHorizontalOffset(Math.Max(0, (_pages[_current].DisplayWidth - PageList.ActualWidth) / 2));
    }

    public void Step(int delta) => GoTo(_current + delta);
    private void Previous_Click(object sender, RoutedEventArgs e) => Step(-1);
    private void Next_Click(object sender, RoutedEventArgs e) => Step(1);
    public event Action? ZoomChanged;

    public void SetZoom(double value)
    {
        Zoom = Math.Clamp(value, 0.5, 5);
        Relayout();
        ZoomChanged?.Invoke();
    }

    private void Fit_Click(object sender, RoutedEventArgs e)
    {
        _fitWidth = !_fitWidth;
        Fit.Content = _fitWidth ? "Fit page" : "Fit width";
        SetZoom(1);
    }

    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return;
        e.Handled = true;
        SetZoom(Zoom * (e.Delta > 0 ? 1.25 : 0.8));
    }
}
