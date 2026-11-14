using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace TeleSimple.Controls;

/// <summary>Attached properties used by the control templates in Themes/Styles.xaml.</summary>
public static class Ext
{
    public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.RegisterAttached(
        "CornerRadius", typeof(CornerRadius), typeof(Ext), new FrameworkPropertyMetadata(new CornerRadius(0)));
    public static CornerRadius GetCornerRadius(DependencyObject o) => (CornerRadius)o.GetValue(CornerRadiusProperty);
    public static void SetCornerRadius(DependencyObject o, CornerRadius v) => o.SetValue(CornerRadiusProperty, v);

    public static readonly DependencyProperty HoverBackgroundProperty = DependencyProperty.RegisterAttached(
        "HoverBackground", typeof(Brush), typeof(Ext), new FrameworkPropertyMetadata(Brushes.Transparent));
    public static Brush GetHoverBackground(DependencyObject o) => (Brush)o.GetValue(HoverBackgroundProperty);
    public static void SetHoverBackground(DependencyObject o, Brush v) => o.SetValue(HoverBackgroundProperty, v);

    public static readonly DependencyProperty PressedBackgroundProperty = DependencyProperty.RegisterAttached(
        "PressedBackground", typeof(Brush), typeof(Ext), new FrameworkPropertyMetadata(Brushes.Transparent));
    public static Brush GetPressedBackground(DependencyObject o) => (Brush)o.GetValue(PressedBackgroundProperty);
    public static void SetPressedBackground(DependencyObject o, Brush v) => o.SetValue(PressedBackgroundProperty, v);

    public static readonly DependencyProperty FocusBorderBrushProperty = DependencyProperty.RegisterAttached(
        "FocusBorderBrush", typeof(Brush), typeof(Ext), new FrameworkPropertyMetadata(null));
    public static Brush? GetFocusBorderBrush(DependencyObject o) => (Brush?)o.GetValue(FocusBorderBrushProperty);
    public static void SetFocusBorderBrush(DependencyObject o, Brush? v) => o.SetValue(FocusBorderBrushProperty, v);

    public static readonly DependencyProperty PlaceholderProperty = DependencyProperty.RegisterAttached(
        "Placeholder", typeof(string), typeof(Ext), new FrameworkPropertyMetadata(""));
    public static string GetPlaceholder(DependencyObject o) => (string)o.GetValue(PlaceholderProperty);
    public static void SetPlaceholder(DependencyObject o, string v) => o.SetValue(PlaceholderProperty, v);

    /// <summary>Focuses the element as soon as it becomes visible (dialogs, auth steps).</summary>
    public static readonly DependencyProperty AutoFocusProperty = DependencyProperty.RegisterAttached(
        "AutoFocus", typeof(bool), typeof(Ext), new PropertyMetadata(false, OnAutoFocusChanged));
    public static bool GetAutoFocus(DependencyObject o) => (bool)o.GetValue(AutoFocusProperty);
    public static void SetAutoFocus(DependencyObject o, bool v) => o.SetValue(AutoFocusProperty, v);

    private static void OnAutoFocusChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement fe || e.NewValue is not true) return;
        void Focus()
        {
            fe.Dispatcher.BeginInvoke(() =>
            {
                fe.Focus();
                Keyboard.Focus(fe);
                if (fe is TextBox tb) tb.CaretIndex = tb.Text.Length;
            }, System.Windows.Threading.DispatcherPriority.Input);
        }
        fe.Loaded += (_, _) => Focus();
        fe.IsVisibleChanged += (_, ev) => { if (ev.NewValue is true) Focus(); };
    }

    /// <summary>Binds a PasswordBox's content to a string property (only used for auth input).</summary>
    public static readonly DependencyProperty BoundPasswordProperty = DependencyProperty.RegisterAttached(
        "BoundPassword", typeof(string), typeof(Ext), new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnBoundPasswordChanged));
    public static string GetBoundPassword(DependencyObject o) => (string)o.GetValue(BoundPasswordProperty);
    public static void SetBoundPassword(DependencyObject o, string v) => o.SetValue(BoundPasswordProperty, v);

    private static readonly DependencyProperty IsUpdatingProperty = DependencyProperty.RegisterAttached("IsUpdating", typeof(bool), typeof(Ext));

    private static void OnBoundPasswordChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not PasswordBox pb) return;
        pb.PasswordChanged -= OnPasswordChanged;
        if (!(bool)pb.GetValue(IsUpdatingProperty)) pb.Password = e.NewValue as string ?? "";
        pb.PasswordChanged += OnPasswordChanged;
    }

    private static void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        var pb = (PasswordBox)sender;
        pb.SetValue(IsUpdatingProperty, true);
        SetBoundPassword(pb, pb.Password);
        pb.SetValue(IsUpdatingProperty, false);
    }
}

public static class Glyph
{
    /// <summary>Ribbon bookmark (Saved Messages); the icon font has no outline bookmark.</summary>
    public const string BookmarkPath = "M3,1 H13 A1.5,1.5 0 0 1 14.5,2.5 V16.5 L8,12.4 L1.5,16.5 V2.5 A1.5,1.5 0 0 1 3,1 Z";

    public const string Search = "";
    public const string Settings = "";
    public const string People = "";
    public const string Contact = "";
    public const string Chat = "";
    public const string Phone = "";
    public const string Archive = "";
    public const string Pin = "";
    public const string Unpin = "";
    public const string Mute = "";
    public const string Volume = "";
    public const string Attach = "";
    public const string Emoji = "";
    public const string Send = "";
    public const string Mic = "";
    public const string More = "";
    public const string Info = "";
    public const string Back = "";
    public const string Reply = "";
    public const string Forward = "";
    public const string Delete = "";
    public const string Edit = "";
    public const string Copy = "";
    public const string Link = "";
    public const string Save = "";
    public const string Download = "";
    public const string Folder = "";
    public const string Document = "";
    public const string Play = "";
    public const string Pause = "";
    public const string Close = "";
    public const string Check = "";
    public const string Lock = "";
    public const string Bookmark = "";
    public const string Mail = "";
    public const string Megaphone = "";
    public const string Clock = "";
    public const string Error = "";
    public const string Select = "";
    public const string Report = "";
    public const string Translate = "";
    public const string Calendar = "";
    public const string Add = "";
    public const string Block = "";
    public const string Image = "";
    public const string Video = "";
    public const string Music = "";
    public const string Location = "";
    public const string Bot = "";
    public const string ChevronDown = "";
    public const string ChevronUp = "";
    public const string ArrowDown = "";
    public const string FullScreen = "";
    public const string ZoomIn = "";
    public const string ZoomOut = "";
    public const string OpenWith = "";
    public const string Shield = "";
    public const string Keyboard = "";
    public const string Globe = "";
    public const string Storage = "";
    public const string Network = "";
    public const string Bell = "";
    public const string Brush = "";
    public const string Account = "";
    public const string SignOut = "";
    public const string Sticker = "";
    public const string Gif = "";
    public const string Poll = "";
}
