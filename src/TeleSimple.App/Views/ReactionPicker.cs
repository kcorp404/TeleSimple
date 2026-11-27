using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using TeleSimple.Controls;
using TeleSimple.Core;
using TeleSimple.Core.Telegram;
using TeleSimple.Core.WhatsApp;
using TeleSimple.Services;
using TeleSimple.ViewModels;

namespace TeleSimple.Views;

/// <summary>The user's quick-reaction row, kept per network.</summary>
public static class QuickReactions
{
    public const int Max = 7;

    private static List<string> Stored(TdSession session)
    {
        var s = AppHost.Current.Settings.Current;
        return session.IsLinkedDevice ? s.QuickReactionsWhatsApp : s.QuickReactionsTelegram;
    }

    /// <summary>
    /// The row to show. <paramref name="allowed"/> is the server's list for this message (Telegram);
    /// null means any emoji may be used (WhatsApp).
    /// </summary>
    public static List<string> For(TdSession session, IReadOnlyList<string>? allowed)
    {
        var custom = Stored(session);
        if (allowed == null)
            return (custom.Count > 0 ? custom : WaSession.QuickReactions.ToList()).Take(Max).ToList();
        var byKey = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var a in allowed) byKey.TryAdd(EmojiCatalog.Normalize(a), a);
        var chosen = custom.Select(c => byKey.GetValueOrDefault(EmojiCatalog.Normalize(c))).OfType<string>().Distinct().Take(Max).ToList();
        return chosen.Count > 0 ? chosen : allowed.Take(Max).ToList();
    }

    public static void Save(TdSession session, IReadOnlyList<string> emoji)
    {
        var list = emoji.Take(Max).ToList();
        AppHost.Current.Settings.Update(s =>
        {
            if (session.IsLinkedDevice) s.QuickReactionsWhatsApp = list;
            else s.QuickReactionsTelegram = list;
        });
    }

    public static void Reset(TdSession session) => Save(session, []);
}

/// <summary>
/// Opened by the + in a message's reaction row: react with any emoji, or customize the quick row.
/// Telegram only accepts the reactions a chat allows, so there the grid is limited to those.
/// </summary>
public sealed class ReactionPicker
{
    private readonly ChatViewModel _chat;
    private readonly MessageViewModel _message;
    private readonly IReadOnlyList<string>? _allowed;
    private readonly Popup _popup;
    private readonly EmojiPicker _picker = new();
    private readonly StackPanel _slots = new() { Orientation = Orientation.Horizontal };
    private readonly StackPanel _actions = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
    private readonly TextBlock _caption = new();
    private List<string> _quick;
    private bool _editing;
    private int _selected;

    private ReactionPicker(ChatViewModel chat, MessageViewModel message, IReadOnlyList<string>? allowed)
    {
        _chat = chat;
        _message = message;
        _allowed = allowed;
        _quick = QuickReactions.For(chat.Session, allowed);

        _caption.SetResourceReference(FrameworkElement.StyleProperty, "Text.Caption");
        _caption.VerticalAlignment = VerticalAlignment.Center;
        var head = new Grid { Margin = new Thickness(14, 10, 10, 2) };
        head.Children.Add(_caption);
        head.Children.Add(_actions);

        var strip = new Border { Margin = new Thickness(8, 2, 8, 8), Padding = new Thickness(4), CornerRadius = new CornerRadius(10), Child = _slots };
        strip.SetResourceReference(Border.BackgroundProperty, "Bg.Input");
        _slots.HorizontalAlignment = HorizontalAlignment.Center;

        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(strip, 1);
        Grid.SetRow(_picker, 2);
        layout.Children.Add(head);
        layout.Children.Add(strip);
        layout.Children.Add(_picker);

        var card = new Border
        {
            Width = 372, Height = 500, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14),
            Margin = new Thickness(12), Child = layout,
            Effect = new DropShadowEffect { BlurRadius = 22, ShadowDepth = 4, Direction = 270, Opacity = 0.2 },
        };
        card.SetResourceReference(Border.BackgroundProperty, "Bg.Popup");
        card.SetResourceReference(Border.BorderBrushProperty, "Border.Subtle");

        _picker.Restrict(allowed);
        _picker.Picked += OnPicked;
        _popup = new Popup
        {
            Child = card, AllowsTransparency = true, StaysOpen = false, Placement = PlacementMode.MousePoint,
            PlacementTarget = Application.Current.MainWindow, PopupAnimation = PopupAnimation.Fade,
        };
        card.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || e.Handled) return;
            e.Handled = true;
            if (_editing) SetEditing(false);
            else _popup.IsOpen = false;
        };
        BuildStrip();
    }

    /// <summary>For the developer self-test: the picker without opening a popup on the desktop.</summary>
    internal static (ReactionPicker Picker, UIElement Card) CreateDetached(ChatViewModel chat, MessageViewModel message, IReadOnlyList<string>? allowed)
    {
        var p = new ReactionPicker(chat, message, allowed);
        var card = p._popup.Child;
        p._popup.Child = null;
        return (p, card);
    }

    public static void Show(ChatViewModel chat, MessageViewModel message, IReadOnlyList<string>? allowed, bool customize = false)
    {
        var p = new ReactionPicker(chat, message, allowed);
        // After the context menu has closed, or its mouse capture would dismiss this popup at once.
        Application.Current.Dispatcher.BeginInvoke(() =>
        {
            p._popup.IsOpen = true;
            if (customize) p.SetEditing(true);
            p._picker.FocusSearch();
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    /// <summary>The form the server wants (Telegram's "❤" has no variation selector).</summary>
    private string ServerForm(string emoji)
    {
        if (_allowed == null) return emoji;
        var key = EmojiCatalog.Normalize(emoji);
        return _allowed.FirstOrDefault(a => EmojiCatalog.Normalize(a) == key) ?? emoji;
    }

    internal async void OnPicked(string emoji)
    {
        var form = ServerForm(emoji);
        if (_editing)
        {
            var key = EmojiCatalog.Normalize(form);
            var existing = _quick.FindIndex(q => EmojiCatalog.Normalize(q) == key);
            if (existing >= 0 && existing != _selected)
            {
                // Already in the row: swap instead of duplicating it.
                if (_selected < _quick.Count) (_quick[existing], _quick[_selected]) = (_quick[_selected], _quick[existing]);
                else _quick.RemoveAt(existing);
            }
            else if (existing < 0)
            {
                if (_selected < _quick.Count) _quick[_selected] = form;
                else if (_quick.Count < QuickReactions.Max) _quick.Add(form);
            }
            _selected = Math.Min(_selected + 1, Math.Min(_quick.Count, QuickReactions.Max - 1));
            QuickReactions.Save(_chat.Session, _quick);
            BuildStrip();
            return;
        }
        _popup.IsOpen = false;
        await _chat.React(_message, form);
    }

    internal void SetEditing(bool editing)
    {
        _editing = editing;
        _selected = editing ? Math.Min(_quick.Count, QuickReactions.Max - 1) : 0;
        BuildStrip();
    }

    private void BuildStrip()
    {
        _caption.Text = _editing ? "Pick a slot, then choose an emoji" : _allowed == null ? "Quick reactions" : "Reactions this chat allows";
        _slots.Children.Clear();
        for (var i = 0; i < _quick.Count; i++)
        {
            var index = i;
            var emoji = _quick[i];
            var b = SlotButton(new EmojiGlyph { Emoji = emoji, Size = 25, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }, i);
            AutomationProperties.SetName(b, (_editing ? "Slot " + (i + 1) + ": " : "React ") + (EmojiCatalog.Find(emoji)?.Name ?? emoji));
            b.Click += async (_, _) =>
            {
                if (_editing)
                {
                    _selected = index;
                    BuildStrip();
                    return;
                }
                _popup.IsOpen = false;
                await _chat.React(_message, emoji);
            };
            _slots.Children.Add(b);
        }
        if (_editing && _quick.Count < QuickReactions.Max)
        {
            var icon = new TextBlock { Text = Glyph.Add, FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            icon.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
            icon.SetResourceReference(TextBlock.ForegroundProperty, "Text.Tertiary");
            var add = SlotButton(icon, _quick.Count);
            AutomationProperties.SetName(add, "Empty slot");
            add.Click += (_, _) => { _selected = _quick.Count; BuildStrip(); };
            _slots.Children.Add(add);
        }

        _actions.Children.Clear();
        if (_editing)
        {
            var remove = ActionButton("Remove", () =>
            {
                if (_selected >= _quick.Count || _quick.Count <= 1) return;
                _quick.RemoveAt(_selected);
                _selected = Math.Min(_selected, _quick.Count - 1);
                QuickReactions.Save(_chat.Session, _quick);
                BuildStrip();
            });
            remove.IsEnabled = _selected < _quick.Count && _quick.Count > 1;
            _actions.Children.Add(remove);
            _actions.Children.Add(ActionButton("Reset", () =>
            {
                QuickReactions.Reset(_chat.Session);
                _quick = QuickReactions.For(_chat.Session, _allowed);
                _selected = Math.Min(_quick.Count, QuickReactions.Max - 1);
                BuildStrip();
            }));
            _actions.Children.Add(ActionButton("Done", () => SetEditing(false), primary: true));
        }
        else
        {
            _actions.Children.Add(ActionButton("Customize", () => SetEditing(true)));
        }
    }

    private Button SlotButton(UIElement content, int index)
    {
        var b = new Button { Width = 42, Height = 38, Padding = new Thickness(0), Margin = new Thickness(1, 0, 1, 0), Content = content };
        b.SetResourceReference(FrameworkElement.StyleProperty, "Btn.Base");
        Ext.SetCornerRadius(b, new CornerRadius(8));
        if (_editing && index == _selected)
        {
            b.BorderThickness = new Thickness(2);
            b.SetResourceReference(Control.BorderBrushProperty, "Accent");
            b.SetResourceReference(Control.BackgroundProperty, "Bg.Selected");
        }
        return b;
    }

    private static Button ActionButton(string text, Action action, bool primary = false)
    {
        var b = new Button { Content = text, Padding = new Thickness(9, 3, 9, 3), Margin = new Thickness(3, 0, 0, 0), FontSize = 12 };
        b.SetResourceReference(FrameworkElement.StyleProperty, primary ? "Btn.Primary" : "Btn.Ghost");
        b.Click += (_, _) => action();
        return b;
    }
}
