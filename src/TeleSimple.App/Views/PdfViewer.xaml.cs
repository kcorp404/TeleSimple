using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using TeleSimple.Services;
using TeleSimple.ViewModels;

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
public partial class PdfViewer : Window
{
    private static readonly double[] ZoomSteps = [0.5, 0.67, 0.8, 1.0, 1.25, 1.5, 2.0, 3.0];
    private readonly string _path;
    private readonly FileTransfer? _transfer;
    private readonly ObservableCollection<PdfPageModel> _pages = [];
    private readonly DispatcherTimer _rerender = new() { Interval = TimeSpan.FromMilliseconds(220) };
    private double _zoom = 1.0; // 1 = fit width
    private bool _closed;

    private PdfViewer(string path, string name, FileTransfer? transfer)
    {
        InitializeComponent();
        _path = path;
        _transfer = transfer;
        Title = name;
        TitleText.Text = name;
        Owner = Application.Current.MainWindow;
        PageList.ItemsSource = _pages;
        _rerender.Tick += (_, _) => { _rerender.Stop(); RenderVisible(); };
        SizeChanged += (_, _) => Relayout();
        PreviewKeyDown += OnKey;
        PreviewMouseWheel += OnWheel;
        Closed += (_, _) => _closed = true;
        Loaded += async (_, _) => await LoadAsync();
    }

    public static void Open(string path, string name, FileTransfer? transfer = null)
    {
        if (!File.Exists(path)) { MainViewModel.Notify("The PDF isn't on this PC anymore.", isError: true); return; }
        var w = new PdfViewer(path, name, transfer);
        w.Show();
        w.Activate();
    }

    private async Task LoadAsync()
    {
        PageText.Text = "Opening…";
        var info = await PdfPreview.OpenAsync(_path);
        if (_closed) return;
        if (info == null)
        {
            ErrorText.Text = "This PDF can't be shown here (it may be protected or damaged). Use “Open in your PDF app”.";
            ErrorText.Visibility = Visibility.Visible;
            PageText.Text = "";
            return;
        }
        foreach (var (pw, ph, i) in info.Pages.Select((p, i) => (p.Width, p.Height, i)))
            _pages.Add(new PdfPageModel { Index = i, Aspect = ph / Math.Max(1, pw) });
        Relayout();
        UpdatePageText();
        PageList.Focus();
    }

    private double FitWidth => Math.Max(200, PageList.ActualWidth - 56);

    private void Relayout()
    {
        var width = Math.Round(FitWidth * _zoom);
        foreach (var p in _pages)
        {
            p.DisplayWidth = width;
            p.DisplayHeight = Math.Round(width * p.Aspect);
        }
        ZoomText.Text = $"{Math.Round(_zoom * 100)}%";
        _rerender.Stop();
        _rerender.Start();
    }

    private int PixelWidthFor(PdfPageModel p)
    {
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        // Round up to 64 px steps so small resizes reuse cached renders.
        return (int)Math.Min(4096, Math.Ceiling(p.DisplayWidth * dpi / 64.0) * 64);
    }

    private void RenderVisible()
    {
        foreach (var p in _pages.Where(p => p.IsRealized)) _ = RenderAsync(p);
    }

    private async Task RenderAsync(PdfPageModel p)
    {
        var px = PixelWidthFor(p);
        if (p.RenderedWidth == px || p.IsLoading) return;
        p.IsLoading = p.Image == null;
        var png = await PdfPreview.RenderAsync(_path, p.Index, px);
        if (_closed) return;
        p.IsLoading = false;
        if (png == null) { p.Error ??= "This page couldn't be drawn."; return; }
        var image = await ImageCache.LoadAsync(png, px);
        if (image == null || _closed) return;
        p.Image = image;
        p.RenderedWidth = px;
        // Zoomed again while this page was drawing: draw it once more at the new size.
        if (p.IsRealized && PixelWidthFor(p) != px) _ = RenderAsync(p);
    }

    private void Page_Loaded(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not PdfPageModel p) return;
        p.IsRealized = true;
        _ = RenderAsync(p);
    }

    private void Page_Unloaded(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is PdfPageModel p) p.IsRealized = false;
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
        PageText.Text = $"Page {current} of {_pages.Count}";
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer sv) return sv;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindScrollViewer(VisualTreeHelper.GetChild(root, i)) is { } found) return found;
        return null;
    }

    private void SetZoom(double zoom)
    {
        _zoom = Math.Clamp(zoom, ZoomSteps[0], ZoomSteps[^1]);
        Relayout();
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => SetZoom(ZoomSteps.FirstOrDefault(z => z > _zoom + 0.01, ZoomSteps[^1]));
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => SetZoom(ZoomSteps.LastOrDefault(z => z < _zoom - 0.01, ZoomSteps[0]));
    private void Fit_Click(object sender, RoutedEventArgs e) => SetZoom(1.0);

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_transfer != null) { await _transfer.SaveAs(); return; }
        try
        {
            var saved = SafeFiles.SaveCopy(_path, Path.GetFileName(_path), ask: true);
            if (saved != null) MainViewModel.Notify($"Saved to {Path.GetFileName(saved)}");
        }
        catch (IOException ex)
        {
            MainViewModel.Notify("Couldn't save the file: " + ex.Message, isError: true);
        }
    }

    private void External_Click(object sender, RoutedEventArgs e) => SafeFiles.Open(_path);

    private void OnKey(object sender, KeyEventArgs e)
    {
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        switch (e.Key)
        {
            case Key.Escape: Close(); e.Handled = true; break;
            case Key.OemPlus or Key.Add when ctrl: ZoomIn_Click(this, e); e.Handled = true; break;
            case Key.OemMinus or Key.Subtract when ctrl: ZoomOut_Click(this, e); e.Handled = true; break;
            case Key.D0 or Key.NumPad0 when ctrl: Fit_Click(this, e); e.Handled = true; break;
        }
    }

    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return;
        e.Handled = true;
        if (e.Delta > 0) ZoomIn_Click(this, e); else ZoomOut_Click(this, e);
    }
}
