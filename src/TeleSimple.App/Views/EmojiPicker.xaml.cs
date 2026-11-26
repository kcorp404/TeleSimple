using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using TeleSimple.Controls;
using TeleSimple.Core;
using TeleSimple.Services;

namespace TeleSimple.Views;

public sealed record EmojiHeaderRow(string Title);
public sealed record EmojiGridRow(EmojiEntry[] Cells);

/// <summary>A recycled row of emoji buttons in the picker's virtualized list.</summary>
public sealed class EmojiRowView : UniformGrid
{
    private readonly Button[] _buttons = new Button[EmojiPicker.Columns];
    private readonly EmojiGlyph[] _glyphs = new EmojiGlyph[EmojiPicker.Columns];
    private readonly Polygon[] _marks = new Polygon[EmojiPicker.Columns];

    public EmojiRowView()
    {
        Columns = EmojiPicker.Columns;
        Rows = 1;
        for (var i = 0; i < EmojiPicker.Columns; i++)
        {
            var glyph = new EmojiGlyph { Size = 27, Deferred = true, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var mark = new Polygon
            {
                Points = [new Point(5, 0), new Point(5, 5), new Point(0, 5)],
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 3, 3), IsHitTestVisible = false,
            };
            mark.SetResourceReference(Shape.FillProperty, "Text.Tertiary");
            var content = new Grid { Width = 38, Height = 38 };
            content.Children.Add(glyph);
            content.Children.Add(mark);
            var b = new Button { Width = 38, Height = 38, Padding = new Thickness(0), Content = content, Focusable = true };
            b.SetResourceReference(StyleProperty, "Btn.Base");
            Ext.SetCornerRadius(b, new CornerRadius(8));
            b.Click += (s, _) => Owner(s)?.OnCellPicked((EmojiEntry)((Button)s!).Tag);
            b.MouseEnter += (s, _) => Owner(s)?.ShowName((EmojiEntry)((Button)s!).Tag);
            b.MouseRightButtonUp += (s, e) => { e.Handled = true; Owner(s)?.ShowVariants((EmojiEntry)((Button)s!).Tag); };
            b.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Apps || (e.SystemKey == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift))
                {
                    e.Handled = true;
                    Owner(s)?.ShowVariants((EmojiEntry)((Button)s!).Tag);
                }
            };
            b.GotKeyboardFocus += (s, _) => Owner(s)?.ShowName((EmojiEntry)((Button)s!).Tag);
            _buttons[i] = b;
            _glyphs[i] = glyph;
            _marks[i] = mark;
            Children.Add(b);
        }
        DataContextChanged += (_, _) => Apply();
    }

    private static EmojiPicker? Owner(object? sender) => EmojiPicker.From(sender as DependencyObject);

    private void Apply()
    {
        if (DataContext is not EmojiGridRow row) return;
        var showMarks = EmojiPicker.From(this)?.AllowTones != false;
        for (var i = 0; i < EmojiPicker.Columns; i++)
        {
            var cell = i < row.Cells.Length ? row.Cells[i] : null;
            var b = _buttons[i];
            if (cell == null)
            {
                b.Visibility = Visibility.Hidden;
                b.Tag = null;
                _glyphs[i].Emoji = null;
                continue;
            }
            b.Visibility = Visibility.Visible;
            b.Tag = cell;
            _glyphs[i].Emoji = cell.Text;
            _marks[i].Visibility = showMarks && cell.Root.HasVariants ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetName(b, cell.Name);
        }
    }
}

/// <summary>
/// Every emoji in the Windows emoji font: categories, search, recents and skin tones. Used by the
/// composer's emoji button and by the reaction picker.
/// </summary>
public partial class EmojiPicker : UserControl
{
    public const int Columns = 8;
    private const double RowHeight = 40;
    private const int MaxRecent = 32;

    private static readonly (string Icon, string Label)[] GroupIcons =
    [
        ("😀", "Smileys & emotion"), ("👋", "People & body"), ("🐻", "Animals & nature"), ("🍔", "Food & drink"),
        ("✈️", "Travel & places"), ("⚽", "Activities"), ("💡", "Objects"), ("🔣", "Symbols"), ("🏁", "Flags"),
    ];
    private static readonly (Color Color, string Name)[] ToneSwatches =
    [
        (Color.FromRgb(0xFF, 0xC8, 0x3D), "Default skin tone"), (Color.FromRgb(0xF7, 0xDE, 0xCE), "Light skin tone"),
        (Color.FromRgb(0xF3, 0xD2, 0xA2), "Medium-light skin tone"), (Color.FromRgb(0xD5, 0xAB, 0x88), "Medium skin tone"),
        (Color.FromRgb(0xAF, 0x7E, 0x57), "Medium-dark skin tone"), (Color.FromRgb(0x7C, 0x53, 0x3E), "Dark skin tone"),
    ];

    private static Task<List<(int Group, List<EmojiEntry> Entries)>>? _available;

    private readonly DispatcherTimer _searchTimer;
    private readonly List<(Button Button, int RowIndex)> _sections = [];
    private readonly List<object> _rows = [];
    private ScrollViewer? _scroller;
    private HashSet<string>? _allowed;
    private bool _built;
    private int _buildToken;

    /// <summary>Raised with the exact emoji text when one is chosen.</summary>
    public event Action<string>? Picked;

    /// <summary>Skin tones are offered (Telegram reactions are a fixed set without them).</summary>
    public bool AllowTones { get; private set; } = true;

    public EmojiPicker()
    {
        InitializeComponent();
        _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); _ = RebuildAsync(); };
        Loaded += (_, _) =>
        {
            if (_scroller == null)
            {
                List.ApplyTemplate();
                _scroller = List.Template.FindName("Scroller", List) as ScrollViewer;
                if (_scroller != null) _scroller.ScrollChanged += (_, _) => HighlightSection();
            }
            BuildTones();
            if (!_built) _ = RebuildAsync();
        };
    }

    public static EmojiPicker? From(DependencyObject? d)
    {
        while (d != null)
        {
            if (d is EmojiPicker p) return p;
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }

    /// <summary>Limits the picker to these emoji (null = everything).</summary>
    public void Restrict(IEnumerable<string>? allowed)
    {
        _allowed = allowed?.Select(EmojiCatalog.Normalize).ToHashSet(StringComparer.Ordinal);
        AllowTones = _allowed == null;
        Tones.Visibility = AllowTones ? Visibility.Visible : Visibility.Collapsed;
        if (IsLoaded) _ = RebuildAsync();
    }

    /// <summary>Refreshes recents when the picker is shown again and clears any old search.</summary>
    public void Reopen()
    {
        VariantLayer.Visibility = Visibility.Collapsed;
        if (SearchBox.Text.Length > 0) SearchBox.Text = "";
        if (IsLoaded) _ = RebuildAsync();
    }

    public void FocusSearch() => Dispatcher.BeginInvoke(() => SearchBox.Focus(), DispatcherPriority.Input);

    // ---------------------------------------------------------------- data

    /// <summary>What the installed Windows font can show, worked out once off the UI thread.</summary>
    private static Task<List<(int Group, List<EmojiEntry> Entries)>> Available() => _available ??= Task.Run(() =>
    {
        var result = new List<(int, List<EmojiEntry>)>();
        var groups = EmojiCatalog.Groups;
        for (var g = 0; g < groups.Count; g++)
        {
            var shown = groups[g].Entries.Where(e => EmojiRenderer.CanShow(e.Text) || e.Variants.Any(v => EmojiRenderer.CanShow(v.Text))).ToList();
            if (shown.Count > 0) result.Add((g, shown));
        }
        return result;
    });

    private static List<string> RecentList => AppHost.Current.Settings.Current.RecentEmoji;

    public static void RememberRecent(string emoji)
    {
        var settings = AppHost.Current.Settings;
        var key = EmojiCatalog.Normalize(emoji);
        settings.Update(s =>
        {
            s.RecentEmoji.RemoveAll(x => EmojiCatalog.Normalize(x) == key);
            s.RecentEmoji.Insert(0, emoji);
            if (s.RecentEmoji.Count > MaxRecent) s.RecentEmoji.RemoveRange(MaxRecent, s.RecentEmoji.Count - MaxRecent);
        });
    }

    private bool IsAllowed(EmojiEntry e) => _allowed == null || _allowed.Contains(EmojiCatalog.Normalize(e.Text));

    private EmojiEntry Display(EmojiEntry e)
    {
        var tone = AllowTones ? AppHost.Current.Settings.Current.EmojiSkinTone : 0;
        if (tone == 0) return e;
        var toned = EmojiCatalog.WithTone(e, tone);
        return EmojiRenderer.CanShow(toned.Text) ? toned : e;
    }

    private static void AddRows(List<object> rows, IEnumerable<EmojiEntry> cells)
    {
        foreach (var chunk in cells.Chunk(Columns)) rows.Add(new EmojiGridRow(chunk));
    }

    private async Task RebuildAsync()
    {
        var token = ++_buildToken;
        _built = true;
        if (_rows.Count == 0)
        {
            Status.Text = "Loading emoji…";
            Status.Visibility = Visibility.Visible;
        }
        List<(int Group, List<EmojiEntry> Entries)> available;
        try { available = await Available(); }
        catch (Exception ex) when (ex is InvalidOperationException or System.IO.IOException)
        {
            Status.Text = "The emoji list couldn't be loaded.";
            Status.Visibility = Visibility.Visible;
            return;
        }
        if (token != _buildToken) return;

        var rows = new List<object>();
        var sections = new List<(string Icon, string Label, int RowIndex)>();
        var query = SearchBox.Text.Trim();
        if (query.Length > 0)
        {
            var hits = EmojiCatalog.Search(query).Where(e => IsAllowed(e) && EmojiRenderer.CanShow(e.Text)).Select(Display).ToList();
            AddRows(rows, hits);
        }
        else
        {
            var recent = RecentList.Select(EmojiCatalog.Find).Where(e => e != null && IsAllowedAny(e)).Select(e => e!).ToList();
            if (recent.Count > 0)
            {
                sections.Add(("🕘", "Recently used", rows.Count));
                rows.Add(new EmojiHeaderRow("RECENTLY USED"));
                AddRows(rows, recent);
            }
            foreach (var (group, entries) in available)
            {
                var cells = entries.Where(IsAllowed).Select(Display).ToList();
                if (cells.Count == 0) continue;
                var (icon, label) = group < GroupIcons.Length ? GroupIcons[group] : ("🔣", EmojiCatalog.Groups[group].Name);
                sections.Add((icon, label, rows.Count));
                rows.Add(new EmojiHeaderRow(label.ToUpperInvariant()));
                AddRows(rows, cells);
            }
        }

        var offset = _scroller?.VerticalOffset ?? 0;
        _rows.Clear();
        _rows.AddRange(rows);
        List.ItemsSource = null;
        List.ItemsSource = rows;
        BuildBar(sections);
        Status.Text = query.Length > 0 ? "No emoji found" : "No emoji available";
        Status.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (query.Length > 0) _scroller?.ScrollToTop();
        else _scroller?.ScrollToVerticalOffset(offset);
        Footer.Text = "";
    }

    private bool IsAllowedAny(EmojiEntry e) => _allowed == null || IsAllowed(e) || IsAllowed(e.Root);

    // ---------------------------------------------------------------- header controls

    private void BuildBar(List<(string Icon, string Label, int RowIndex)> sections)
    {
        Bar.Children.Clear();
        _sections.Clear();
        Bar.Visibility = sections.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var (icon, label, rowIndex) in sections)
        {
            var b = new Button { Width = 33, Height = 32, Padding = new Thickness(0), ToolTip = label, Content = new EmojiGlyph { Emoji = icon, Size = 19, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
            b.SetResourceReference(StyleProperty, "Btn.Base");
            AutomationProperties.SetName(b, label);
            var target = rowIndex;
            b.Click += (_, _) => _scroller?.ScrollToVerticalOffset(target * RowHeight);
            Bar.Children.Add(b);
            _sections.Add((b, rowIndex));
        }
        HighlightSection();
    }

    private void HighlightSection()
    {
        if (_scroller == null || _sections.Count == 0) return;
        var row = (int)((_scroller.VerticalOffset + 2) / RowHeight);
        var current = _sections.FindLastIndex(s => s.RowIndex <= row);
        for (var i = 0; i < _sections.Count; i++)
        {
            if (i == Math.Max(current, 0)) _sections[i].Button.SetResourceReference(BackgroundProperty, "Bg.Selected");
            else _sections[i].Button.ClearValue(BackgroundProperty);
        }
    }

    private void BuildTones()
    {
        if (Tones.Children.Count > 0) return;
        for (var i = 0; i < ToneSwatches.Length; i++)
        {
            var tone = i;
            var dot = new Ellipse { Width = 14, Height = 14, Fill = new SolidColorBrush(ToneSwatches[i].Color), StrokeThickness = 2 };
            var b = new Button { Width = 21, Height = 24, Padding = new Thickness(0), Content = dot, ToolTip = ToneSwatches[i].Name };
            b.SetResourceReference(StyleProperty, "Btn.Base");
            Ext.SetCornerRadius(b, new CornerRadius(6));
            AutomationProperties.SetName(b, ToneSwatches[i].Name);
            b.Click += (_, _) =>
            {
                AppHost.Current.Settings.Update(s => s.EmojiSkinTone = tone);
                UpdateToneRing();
                _ = RebuildAsync();
            };
            Tones.Children.Add(b);
        }
        UpdateToneRing();
    }

    private void UpdateToneRing()
    {
        var tone = AppHost.Current.Settings.Current.EmojiSkinTone;
        for (var i = 0; i < Tones.Children.Count; i++)
        {
            if (((Button)Tones.Children[i]).Content is not Ellipse dot) continue;
            if (i == tone) dot.SetResourceReference(Shape.StrokeProperty, "Accent");
            else dot.Stroke = Brushes.Transparent;
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        // Enter picks the first result.
        if (_rows.OfType<EmojiGridRow>().FirstOrDefault()?.Cells.FirstOrDefault() is { } first) OnCellPicked(first);
    }

    // ---------------------------------------------------------------- picking

    internal void ShowName(EmojiEntry? e)
    {
        if (e == null) return;
        var hint = AllowTones && e.Root.HasVariants ? "  ·  right-click for skin tones" : "";
        Footer.Text = e.Name + hint;
    }

    internal void OnCellPicked(EmojiEntry? e)
    {
        if (e == null) return;
        VariantLayer.Visibility = Visibility.Collapsed;
        RememberRecent(e.Text);
        Picked?.Invoke(e.Text);
    }

    internal void ShowVariants(EmojiEntry? e)
    {
        if (e == null || !AllowTones || !e.Root.HasVariants) return;
        var root = e.Root;
        VariantPanel.Children.Clear();
        foreach (var option in new[] { root }.Concat(root.Variants).Where(x => EmojiRenderer.CanShow(x.Text)))
        {
            var entry = option;
            var b = new Button
            {
                Width = 38, Height = 38, Padding = new Thickness(0), ToolTip = entry.Name,
                Content = new EmojiGlyph { Emoji = entry.Text, Size = 27, Deferred = true, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            };
            b.SetResourceReference(StyleProperty, "Btn.Base");
            Ext.SetCornerRadius(b, new CornerRadius(8));
            AutomationProperties.SetName(b, entry.Name);
            b.Click += (_, _) => OnCellPicked(entry);
            b.MouseEnter += (_, _) => Footer.Text = entry.Name;
            VariantPanel.Children.Add(b);
        }
        VariantLayer.Visibility = Visibility.Visible;
    }

    private void VariantLayer_MouseDown(object sender, MouseButtonEventArgs e)
    {
        VariantLayer.Visibility = Visibility.Collapsed;
        e.Handled = true;
    }

    private void VariantCard_MouseDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && VariantLayer.Visibility == Visibility.Visible)
        {
            VariantLayer.Visibility = Visibility.Collapsed;
            e.Handled = true;
            return;
        }
        base.OnPreviewKeyDown(e);
    }
}
