using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;
using TeleSimple.ViewModels;

namespace TeleSimple.Controls;

public sealed class BoolToVisibility : IValueConverter
{
    public bool Invert { get; set; }
    public bool Hidden { get; set; }
    public object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var b = value switch
        {
            bool x => x,
            int i => i != 0,
            long l => l != 0,
            double d => d != 0,
            string s => !string.IsNullOrEmpty(s),
            System.Collections.ICollection col => col.Count > 0,
            null => false,
            _ => true,
        };
        if (Invert) b = !b;
        return b ? Visibility.Visible : Hidden ? Visibility.Hidden : Visibility.Collapsed;
    }
    public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => value is Visibility.Visible;
}

public sealed class EqualsConverter : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c) => Equals(value?.ToString(), p?.ToString());
    public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => value is true ? Enum.TryParse(t, p?.ToString(), out var r) ? r! : p! : Binding.DoNothing;
}

public sealed class EqualsToVisibility : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c) =>
        (p?.ToString() ?? "").Split('|').Contains(value?.ToString()) ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => Binding.DoNothing;
}

public sealed class DeliveryGlyph : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c) => value switch
    {
        DeliveryState.Pending => Glyph.Clock,
        DeliveryState.Sent => Glyph.Check,
        DeliveryState.Delivered => "\uE73E\uE73E", // same double tick as Read, shown grey
        DeliveryState.Read => "",
        DeliveryState.Failed => Glyph.Error,
        _ => "",
    };
    public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => Binding.DoNothing;
}

/// <summary>Bubble corner radii: tighter corners where consecutive bubbles of a group meet.</summary>
public sealed class BubbleCorners : IMultiValueConverter
{
    public object Convert(object[] values, Type t, object? p, CultureInfo c)
    {
        var outgoing = values.Length > 0 && values[0] is true;
        var start = values.Length > 1 && values[1] is true;
        var end = values.Length > 2 && values[2] is true;
        const double big = 14, small = 5;
        return outgoing
            ? new CornerRadius(big, start ? big : small, end ? big : small, big)
            : new CornerRadius(start ? big : small, big, big, end ? big : small);
    }
    public object[] ConvertBack(object value, Type[] t, object? p, CultureInfo c) => throw new NotSupportedException();
}

public sealed class MultiArgs : IMultiValueConverter
{
    public object Convert(object[] values, Type t, object? p, CultureInfo c) => values.ToArray();
    public object[] ConvertBack(object value, Type[] t, object? p, CultureInfo c) => throw new NotSupportedException();
}

public sealed class FractionToWidth : IMultiValueConverter
{
    public object Convert(object[] values, Type t, object? p, CultureInfo c) =>
        values.Length == 2 && values[0] is double f && values[1] is double w ? Math.Max(0, f * w) : 0.0;
    public object[] ConvertBack(object value, Type[] t, object? p, CultureInfo c) => throw new NotSupportedException();
}

/// <summary>Draws voice-message waveform bars.</summary>
public sealed class Waveform : FrameworkElement
{
    public static readonly DependencyProperty BarsProperty = DependencyProperty.Register(nameof(Bars), typeof(IReadOnlyList<double>), typeof(Waveform),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(nameof(Progress), typeof(double), typeof(Waveform),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ForegroundProperty = DependencyProperty.Register(nameof(Foreground), typeof(Brush), typeof(Waveform),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty PlayedProperty = DependencyProperty.Register(nameof(Played), typeof(Brush), typeof(Waveform),
        new FrameworkPropertyMetadata(Brushes.Green, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<double>? Bars { get => (IReadOnlyList<double>?)GetValue(BarsProperty); set => SetValue(BarsProperty, value); }
    public double Progress { get => (double)GetValue(ProgressProperty); set => SetValue(ProgressProperty, value); }
    public Brush Foreground { get => (Brush)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    public Brush Played { get => (Brush)GetValue(PlayedProperty); set => SetValue(PlayedProperty, value); }

    protected override Size MeasureOverride(Size availableSize) => new(Math.Min(availableSize.Width, 200), 26);

    protected override void OnRender(DrawingContext dc)
    {
        var bars = Bars;
        if (bars == null || bars.Count == 0) return;
        var w = ActualWidth;
        var h = ActualHeight;
        var step = w / bars.Count;
        var barW = Math.Max(2, step * 0.55);
        for (var i = 0; i < bars.Count; i++)
        {
            var bh = Math.Max(3, bars[i] * h);
            var x = i * step;
            var brush = (i + 0.5) / bars.Count <= Progress ? Played : Foreground;
            dc.DrawRoundedRectangle(brush, null, new Rect(x, (h - bh) / 2, barW, bh), barW / 2, barW / 2);
        }
    }
}

/// <summary>Circular download/upload progress indicator.</summary>
public sealed class ProgressRing : Shape
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value), typeof(double), typeof(ProgressRing),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }

    protected override Geometry DefiningGeometry
    {
        get
        {
            var size = Math.Min(ActualWidth, ActualHeight);
            if (size <= 0) return Geometry.Empty;
            var r = (size - StrokeThickness) / 2;
            var center = new Point(size / 2, size / 2);
            var v = Math.Clamp(Value, 0.02, 0.999);
            var angle = v * 2 * Math.PI;
            var start = new Point(center.X, center.Y - r);
            var end = new Point(center.X + r * Math.Sin(angle), center.Y - r * Math.Cos(angle));
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                ctx.BeginFigure(start, false, false);
                ctx.ArcTo(end, new Size(r, r), 0, angle > Math.PI, SweepDirection.Clockwise, true, false);
            }
            g.Freeze();
            return g;
        }
    }
}
