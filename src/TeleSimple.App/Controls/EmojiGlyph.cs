using System.Windows;
using System.Windows.Automation;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TeleSimple.Services;

namespace TeleSimple.Controls;

/// <summary>One colour emoji, drawn crisply at the screen's DPI. Sized from the surrounding font.</summary>
public sealed class EmojiGlyph : FrameworkElement
{
    /// <summary>Emoji are a little larger than the text around them, as in most messengers.</summary>
    private const double Scale = 1.2;

    public static readonly DependencyProperty EmojiProperty = DependencyProperty.Register(
        nameof(Emoji), typeof(string), typeof(EmojiGlyph),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, (d, e) => ((EmojiGlyph)d).OnEmojiChanged(e.NewValue as string)));

    /// <summary>Explicit size in DIPs; 0 follows the inherited font size.</summary>
    public static readonly DependencyProperty SizeProperty = DependencyProperty.Register(
        nameof(Size), typeof(double), typeof(EmojiGlyph),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FontSizeProperty = TextElement.FontSizeProperty.AddOwner(typeof(EmojiGlyph),
        new FrameworkPropertyMetadata(SystemFonts.MessageFontSize, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    private BitmapSource? _bitmap;
    private int _bitmapPx;
    private int _request;

    public string? Emoji { get => (string?)GetValue(EmojiProperty); set => SetValue(EmojiProperty, value); }
    public double Size { get => (double)GetValue(SizeProperty); set => SetValue(SizeProperty, value); }

    /// <summary>Draw off the UI thread the first time; the space is reserved, so nothing shifts.</summary>
    public bool Deferred { get; init; }

    private double Side => Size > 0 ? Size : Math.Round((double)GetValue(FontSizeProperty) * Scale);

    private void OnEmojiChanged(string? emoji)
    {
        _bitmap = null;
        _bitmapPx = 0;
        _request++;
        AutomationProperties.SetName(this, emoji ?? "");
    }

    protected override Size MeasureOverride(Size availableSize) => new(Side, Side);

    protected override void OnRender(DrawingContext dc)
    {
        var emoji = Emoji;
        if (string.IsNullOrEmpty(emoji)) return;
        var side = Side;
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var px = (int)Math.Ceiling(side * dpi);
        if (_bitmap == null || _bitmapPx != px)
        {
            _bitmap = EmojiRenderer.Peek(emoji, px);
            _bitmapPx = _bitmap != null ? px : 0;
            if (_bitmap == null)
            {
                if (Deferred) { LoadAsync(emoji, px); return; }
                _bitmap = EmojiRenderer.Get(emoji, px);
                _bitmapPx = px;
            }
        }
        if (_bitmap == null) return;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
        dc.DrawImage(_bitmap, new Rect((ActualWidth - side) / 2, (ActualHeight - side) / 2, side, side));
    }

    private async void LoadAsync(string emoji, int px)
    {
        var request = ++_request;
        var bitmap = await EmojiRenderer.GetAsync(emoji, px);
        if (request != _request || bitmap == null) return;
        _bitmap = bitmap;
        _bitmapPx = px;
        InvalidateVisual();
    }
}
