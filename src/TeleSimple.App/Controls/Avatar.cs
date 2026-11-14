using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using TeleSimple.ViewModels;

namespace TeleSimple.Controls;

/// <summary>Circular avatar: photo when available, otherwise initials on a palette colour.</summary>
public sealed class Avatar : Grid
{
    private readonly Ellipse _bg = new();
    private readonly Ellipse _photo = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock _text = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold };
    private readonly Path _icon = new() { Stretch = Stretch.Uniform, Data = Geometry.Parse(Glyph.BookmarkPath), Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private AvatarModel? _model;

    public static readonly DependencyProperty ModelProperty = DependencyProperty.Register(
        nameof(Model), typeof(AvatarModel), typeof(Avatar), new PropertyMetadata(null, (d, e) => ((Avatar)d).OnModelChanged(e.OldValue as AvatarModel, e.NewValue as AvatarModel)));

    public static readonly DependencyProperty SizeProperty = DependencyProperty.Register(
        nameof(Size), typeof(double), typeof(Avatar), new PropertyMetadata(40.0, (d, _) => ((Avatar)d).ApplySize()));

    public AvatarModel? Model { get => (AvatarModel?)GetValue(ModelProperty); set => SetValue(ModelProperty, value); }
    public double Size { get => (double)GetValue(SizeProperty); set => SetValue(SizeProperty, value); }

    public Avatar()
    {
        Children.Add(_bg);
        Children.Add(_text);
        Children.Add(_photo);
        Children.Add(_icon);
        _icon.SetResourceReference(Shape.FillProperty, "Text.OnAccent");
        _text.SetResourceReference(TextBlock.ForegroundProperty, "Avatar.Text");
        _text.SetResourceReference(TextBlock.FontFamilyProperty, "UiFont");
        SnapsToDevicePixels = true;
        ApplySize();
        Unloaded += (_, _) => { if (_model != null) _model.PropertyChanged -= OnModelPropertyChanged; };
        Loaded += (_, _) => { if (_model != null) { _model.PropertyChanged -= OnModelPropertyChanged; _model.PropertyChanged += OnModelPropertyChanged; Render(); } };
    }

    private void ApplySize()
    {
        Width = Height = Size;
        _text.FontSize = Math.Max(10, Size * 0.38);
        _icon.Width = _icon.Height = Size * 0.42;
    }

    private void OnModelChanged(AvatarModel? old, AvatarModel? model)
    {
        if (old != null) old.PropertyChanged -= OnModelPropertyChanged;
        _model = model;
        if (model != null) model.PropertyChanged += OnModelPropertyChanged;
        Render();
    }

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs e) => Render();

    private void Render()
    {
        var m = _model;
        _icon.Visibility = Visibility.Collapsed;
        if (m == null) { _photo.Visibility = Visibility.Collapsed; _text.Text = ""; return; }
        switch (m.Kind)
        {
            case AvatarKind.SavedMessages:
                _bg.SetResourceReference(Shape.FillProperty, "Accent");
                _text.Text = "";
                _photo.Visibility = Visibility.Collapsed;
                _icon.Visibility = Visibility.Visible;
                return;
            case AvatarKind.Deleted:
                _bg.SetResourceReference(Shape.FillProperty, "Badge.Muted");
                _text.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
                _text.Text = Glyph.Contact;
                _photo.Visibility = Visibility.Collapsed;
                return;
        }
        _text.SetResourceReference(TextBlock.FontFamilyProperty, "UiFont");
        _text.FontWeight = FontWeights.SemiBold;
        _bg.SetResourceReference(Shape.FillProperty, "Avatar." + Math.Clamp(m.ColorIndex, 0, 6));
        _text.Text = m.Initials;
        if (m.Image != null)
        {
            _photo.Fill = new ImageBrush(m.Image) { Stretch = Stretch.UniformToFill };
            _photo.Visibility = Visibility.Visible;
        }
        else
        {
            _photo.Visibility = Visibility.Collapsed;
        }
    }
}

/// <summary>Binds a palette slot index to a theme brush so it follows light/dark switches.</summary>
public static class Palette
{
    public static readonly DependencyProperty ForegroundIndexProperty = DependencyProperty.RegisterAttached(
        "ForegroundIndex", typeof(int), typeof(Palette), new PropertyMetadata(-1, (d, e) =>
        {
            if (d is TextBlock tb && e.NewValue is int i && i >= 0) tb.SetResourceReference(TextBlock.ForegroundProperty, "Avatar." + Math.Clamp(i, 0, 6));
        }));
    public static int GetForegroundIndex(DependencyObject o) => (int)o.GetValue(ForegroundIndexProperty);
    public static void SetForegroundIndex(DependencyObject o, int v) => o.SetValue(ForegroundIndexProperty, v);

    public static readonly DependencyProperty BackgroundIndexProperty = DependencyProperty.RegisterAttached(
        "BackgroundIndex", typeof(int), typeof(Palette), new PropertyMetadata(-1, (d, e) =>
        {
            if (d is Border b && e.NewValue is int i && i >= 0) b.SetResourceReference(Border.BackgroundProperty, "Avatar." + Math.Clamp(i, 0, 6));
        }));
    public static int GetBackgroundIndex(DependencyObject o) => (int)o.GetValue(BackgroundIndexProperty);
    public static void SetBackgroundIndex(DependencyObject o, int v) => o.SetValue(BackgroundIndexProperty, v);
}

/// <summary>Calls Realize() on bubbles as they are realized by the virtualizing panel.</summary>
public static class Realize
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(Realize), new PropertyMetadata(false, OnChanged));
    public static bool GetEnabled(DependencyObject o) => (bool)o.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject o, bool v) => o.SetValue(EnabledProperty, v);

    public static event Action<object>? Realized;

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement fe || e.NewValue is not true) return;
        fe.Loaded += (_, _) => Fire(fe.DataContext);
        fe.DataContextChanged += (_, args) => { if (fe.IsLoaded) Fire(args.NewValue); };
    }

    private static void Fire(object? ctx)
    {
        switch (ctx)
        {
            case MediaModel m: m.Realize(); break;
            case null: return;
        }
        Realized?.Invoke(ctx);
    }
}
