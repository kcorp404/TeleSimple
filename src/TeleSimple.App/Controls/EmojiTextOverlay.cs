using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using TeleSimple.Core;
using TeleSimple.Services;

namespace TeleSimple.Controls;

/// <summary>
/// WPF text boxes can only draw emoji in one colour, so this adorner paints the Windows colour
/// emoji exactly over them. The text stays a normal TextBox: typing, the caret, selection,
/// undo and copy are untouched.
/// </summary>
public sealed class EmojiTextOverlay : Adorner
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(EmojiTextOverlay), new PropertyMetadata(false, OnEnabledChanged));
    public static bool GetEnabled(DependencyObject o) => (bool)o.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject o, bool v) => o.SetValue(EnabledProperty, v);

    private static readonly DependencyProperty OverlayProperty = DependencyProperty.RegisterAttached(
        "Overlay", typeof(EmojiTextOverlay), typeof(EmojiTextOverlay));

    private static void OnEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBox box) return;
        if (e.NewValue is true)
        {
            box.Loaded += Attach;
            box.Unloaded += Detach;
            if (box.IsLoaded) Attach(box, new RoutedEventArgs());
        }
        else
        {
            box.Loaded -= Attach;
            box.Unloaded -= Detach;
            Detach(box, new RoutedEventArgs());
        }
    }

    private static void Attach(object sender, RoutedEventArgs e)
    {
        var box = (TextBox)sender;
        if (box.GetValue(OverlayProperty) != null || AdornerLayer.GetAdornerLayer(box) is not { } layer) return;
        var overlay = new EmojiTextOverlay(box);
        layer.Add(overlay);
        box.SetValue(OverlayProperty, overlay);
    }

    private static void Detach(object sender, RoutedEventArgs e)
    {
        var box = (TextBox)sender;
        if (box.GetValue(OverlayProperty) is not EmojiTextOverlay overlay) return;
        overlay.Unhook();
        AdornerLayer.GetAdornerLayer(box)?.Remove(overlay);
        box.ClearValue(OverlayProperty);
    }

    private readonly record struct Item(Rect Box, string Emoji, bool Selected);

    private readonly TextBox _box;
    private readonly List<Item> _items = [];
    private bool _dirty = true;
    private bool _queued;

    private EmojiTextOverlay(TextBox box) : base(box)
    {
        _box = box;
        IsHitTestVisible = false;
        ClipToBounds = true;
        box.TextChanged += OnChanged;
        box.SelectionChanged += OnChanged;
        box.SizeChanged += OnChanged;
        box.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnChanged));
        box.LayoutUpdated += OnLayoutUpdated;
        MarkDirty();
    }

    private void Unhook()
    {
        _box.TextChanged -= OnChanged;
        _box.SelectionChanged -= OnChanged;
        _box.SizeChanged -= OnChanged;
        _box.RemoveHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnChanged));
        _box.LayoutUpdated -= OnLayoutUpdated;
    }

    private void OnChanged(object sender, RoutedEventArgs e) => MarkDirty();
    private void OnChanged(object sender, SizeChangedEventArgs e) => MarkDirty();
    private void OnChanged(object sender, ScrollChangedEventArgs e) => MarkDirty();

    /// <summary>Positions are valid after layout; LayoutUpdated gets there before the frame is shown.</summary>
    private void OnLayoutUpdated(object? sender, EventArgs e)
    {
        if (_dirty) Recalculate();
    }

    private void MarkDirty()
    {
        _dirty = true;
        if (_queued) return;
        _queued = true;
        // A selection change alone doesn't cause a layout pass.
        Dispatcher.BeginInvoke(() =>
        {
            _queued = false;
            if (_dirty) Recalculate();
        }, DispatcherPriority.Loaded);
    }

    private void Recalculate()
    {
        _dirty = false;
        var hadItems = _items.Count > 0;
        _items.Clear();
        var text = _box.Text;
        if (!string.IsNullOrEmpty(text) && _box.IsVisible && _box.IsArrangeValid)
        {
            var first = _box.GetFirstVisibleLineIndex();
            var last = _box.GetLastVisibleLineIndex();
            if (first >= 0 && last >= first)
            {
                var from = _box.GetCharacterIndexFromLineIndex(first);
                var to = Math.Min(text.Length, _box.GetCharacterIndexFromLineIndex(last) + _box.GetLineLength(last));
                if (to > from)
                {
                    var selStart = _box.SelectionStart;
                    var selEnd = selStart + _box.SelectionLength;
                    var visible = text[from..to];
                    foreach (var (start, length, isEmoji) in EmojiCatalog.Split(visible))
                    {
                        if (!isEmoji) continue;
                        var index = from + start;
                        var emoji = visible.Substring(start, length);
                        if (!EmojiRenderer.CanShow(emoji)) continue;
                        var a = _box.GetRectFromCharacterIndex(index);
                        var b = _box.GetRectFromCharacterIndex(index + length - 1, trailingEdge: true);
                        if (a.IsEmpty || b.IsEmpty) continue;
                        var width = Math.Abs(b.Top - a.Top) < 1 && b.Left > a.Left ? b.Left - a.Left : a.Height;
                        _items.Add(new Item(new Rect(a.Left, a.Top, width, a.Height), emoji, index < selEnd && index + length > selStart));
                    }
                }
            }
        }
        if (hadItems || _items.Count > 0) InvalidateVisual();
    }

    /// <summary>The solid colour behind the text box, used to cover the single-colour glyph.</summary>
    private Brush? Backdrop()
    {
        DependencyObject? d = _box;
        while (d != null)
        {
            var brush = d switch
            {
                Control c => c.Background,
                Border b => b.Background,
                Panel p => p.Background,
                _ => null,
            };
            if (brush is SolidColorBrush { Color.A: 255 }) return brush;
            d = VisualTreeHelper.GetParent(d);
        }
        return null;
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_items.Count == 0) return;
        var backdrop = Backdrop();
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var emSide = Math.Round(_box.FontSize * 1.2);
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
        foreach (var item in _items)
        {
            var box = item.Box;
            // Leave a hair at the left so the caret between two emoji stays visible.
            var cover = new Rect(box.Left + 0.75, box.Top, Math.Max(0, box.Width - 0.75), box.Height);
            if (backdrop != null) dc.DrawRectangle(backdrop, null, cover);
            if (item.Selected && _box.SelectionBrush is { } selection)
            {
                dc.PushOpacity(_box.SelectionOpacity);
                dc.DrawRectangle(selection, null, cover);
                dc.Pop();
            }
            var side = Math.Min(emSide, box.Height);
            var px = (int)Math.Ceiling(side * dpi);
            if (EmojiRenderer.Peek(item.Emoji, px) is { } bitmap)
                dc.DrawImage(bitmap, new Rect(box.Left + (box.Width - side) / 2, box.Top + (box.Height - side) / 2, side, side));
            else
                LoadThenRedraw(item.Emoji, px);
        }
    }

    private async void LoadThenRedraw(string emoji, int px)
    {
        if (await EmojiRenderer.GetAsync(emoji, px) != null) InvalidateVisual();
    }
}
