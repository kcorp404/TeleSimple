using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TdLib;
using TeleSimple.Controls;
using TeleSimple.Core.Telegram;
using TeleSimple.Services;
using TeleSimple.ViewModels;

namespace TeleSimple.Views;

/// <summary>Combined emoji / sticker / GIF picker (Telegram Desktop combines them in one panel).</summary>
public partial class EmojiPanel : UserControl
{
    private static readonly List<string> Recent = new();
    private ChatViewModel? _chat;
    private IReadOnlyList<TdApi.StickerSetInfo>? _sets;
    private int _renderToken;

    public EmojiPanel()
    {
        InitializeComponent();
        IsVisibleChanged += (_, e) => { if (e.NewValue is true) Render(); };
    }

    public void Attach(ChatViewModel chat)
    {
        _chat = chat;
        // WhatsApp sticker packs and GIF search aren't available to linked devices.
        var tabs = chat.Session.IsWhatsApp ? Visibility.Collapsed : Visibility.Visible;
        TabStickers.Visibility = tabs;
        TabGifs.Visibility = tabs;
    }

    private void Tab_Checked(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) Render();
    }

    private void Render()
    {
        if (TabEmoji.IsChecked == true) RenderEmojiCategories();
        else if (TabStickers.IsChecked == true) _ = RenderStickersAsync();
        else _ = RenderGifsAsync();
    }

    private Button CategoryButton(string content, Action onClick, bool isEmoji = true, ImageSource? image = null)
    {
        var b = new Button { Width = 34, Height = 34, Padding = new Thickness(0), Margin = new Thickness(1, 0, 1, 0) };
        b.SetResourceReference(StyleProperty, "Btn.Base");
        if (image != null) b.Content = new Image { Source = image, Width = 24, Height = 24 };
        else
        {
            var tb = new TextBlock { FontSize = 17, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            if (isEmoji) RichText.SetPlain(tb, content); else tb.Text = content;
            b.Content = tb;
        }
        b.Click += (_, _) => onClick();
        return b;
    }

    // ---------------------------------------------------------------- emoji

    private void RenderEmojiCategories()
    {
        Categories.Children.Clear();
        Status.Visibility = Visibility.Collapsed;
        var groups = Emoji.Wpf.EmojiData.AllGroups;
        if (Recent.Count > 0) Categories.Children.Add(CategoryButton("🕘", () => ShowEmoji(Recent)));
        foreach (var g in groups)
        {
            var group = g;
            Categories.Children.Add(CategoryButton(group.Icon, () => ShowEmoji(group.EmojiList.Where(e => e.Renderable).Select(e => e.Text).ToList())));
        }
        ShowEmoji(Recent.Count > 0 ? Recent : groups.FirstOrDefault()?.EmojiList.Where(e => e.Renderable).Select(e => e.Text).ToList() ?? []);
    }

    private async void ShowEmoji(IReadOnlyList<string> emoji)
    {
        var token = ++_renderToken;
        Grid.Children.Clear();
        Scroller.ScrollToTop();
        // Build in small batches so the popup opens instantly.
        for (var i = 0; i < emoji.Count; i++)
        {
            var text = emoji[i];
            var b = new Button { Width = 40, Height = 40, Padding = new Thickness(0), ToolTip = null };
            b.SetResourceReference(StyleProperty, "Btn.Base");
            Ext.SetCornerRadius(b, new CornerRadius(8));
            var tb = new TextBlock { FontSize = 22, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            RichText.SetPlain(tb, text);
            b.Content = tb;
            b.Click += (_, _) => Pick(text);
            Grid.Children.Add(b);
            if (i % 60 == 59)
            {
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
                if (token != _renderToken) return;
            }
        }
    }

    private void Pick(string emoji)
    {
        Recent.Remove(emoji);
        Recent.Insert(0, emoji);
        if (Recent.Count > 32) Recent.RemoveAt(Recent.Count - 1);
        _chat?.Composer.InsertEmojiCommand.Execute(emoji);
    }

    // ---------------------------------------------------------------- stickers

    private async Task RenderStickersAsync()
    {
        if (_chat == null) return;
        var token = ++_renderToken;
        Categories.Children.Clear();
        Grid.Children.Clear();
        Status.Visibility = Visibility.Collapsed;
        var session = _chat.Session;
        try
        {
            _sets ??= await session.GetInstalledStickerSetsAsync();
            var recent = await session.GetRecentStickersAsync();
            if (token != _renderToken) return;
            if (recent.Count > 0) Categories.Children.Add(CategoryButton("🕘", () => ShowStickers(recent)));
            foreach (var set in _sets)
            {
                var s = set;
                var btn = CategoryButton(s.Title.Length > 0 ? s.Title[..1] : "•", async () =>
                {
                    try { var full = await session.GetStickerSetAsync(s.Id); ShowStickers(full.Stickers ?? []); }
                    catch (TdRequestException ex) { MainViewModel.Notify(ex.Message, true); }
                }, isEmoji: false);
                btn.ToolTip = s.Title;
                Categories.Children.Add(btn);
                var cover = s.Thumbnail?.File ?? s.Covers?.FirstOrDefault()?.Thumbnail?.File;
                if (cover != null) _ = LoadInto(btn, session, cover, 24);
            }
            if (recent.Count > 0) ShowStickers(recent);
            else if (_sets.Count > 0)
            {
                var first = await session.GetStickerSetAsync(_sets[0].Id);
                ShowStickers(first.Stickers ?? []);
            }
            else
            {
                Status.Text = "You haven't added any sticker sets yet. Add sets in an official Telegram app; they sync here.";
                Status.Visibility = Visibility.Visible;
            }
        }
        catch (TdRequestException ex)
        {
            Status.Text = ex.Message;
            Status.Visibility = Visibility.Visible;
        }
    }

    private void ShowStickers(IReadOnlyList<TdApi.Sticker> stickers)
    {
        if (_chat == null) return;
        Grid.Children.Clear();
        Scroller.ScrollToTop();
        var session = _chat.Session;
        foreach (var st in stickers)
        {
            var sticker = st;
            var b = new Button { Width = 82, Height = 82, Padding = new Thickness(6), ToolTip = sticker.Emoji };
            b.SetResourceReference(StyleProperty, "Btn.Base");
            var fallback = new TextBlock { FontSize = 30, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            RichText.SetPlain(fallback, sticker.Emoji ?? "");
            b.Content = fallback;
            b.Click += async (_, _) =>
            {
                ((System.Windows.Controls.Primitives.Popup)Parent).IsOpen = false;
                await _chat.Composer.SendStickerAsync(sticker);
            };
            Grid.Children.Add(b);
            var file = sticker.Format is TdApi.StickerFormat.StickerFormatWebp ? sticker.Thumbnail?.File ?? sticker.Sticker_ : sticker.Thumbnail?.File;
            if (file != null) _ = LoadInto(b, session, file, 70);
        }
    }

    private static async Task LoadInto(Button b, TdSession session, TdApi.File file, int size)
    {
        var path = await session.DownloadAsync(file, DownloadPriority.Thumbnail);
        if (path == null) return;
        var img = await ImageCache.LoadAsync(path, size * 2);
        if (img == null) return;
        b.Dispatcher.Invoke(() => b.Content = new Image { Source = img, Width = size, Height = size, Stretch = Stretch.Uniform });
    }

    // ---------------------------------------------------------------- GIFs

    private async Task RenderGifsAsync()
    {
        if (_chat == null) return;
        var token = ++_renderToken;
        Categories.Children.Clear();
        Grid.Children.Clear();
        Status.Visibility = Visibility.Collapsed;
        var session = _chat.Session;
        try
        {
            var gifs = await session.GetSavedAnimationsAsync();
            if (token != _renderToken) return;
            if (gifs.Count == 0)
            {
                Status.Text = "No saved GIFs yet. Right-click a GIF in any chat and choose “Add to GIFs”.";
                Status.Visibility = Visibility.Visible;
                return;
            }
            foreach (var g in gifs)
            {
                var gif = g;
                var b = new Button { Width = 116, Height = 88, Padding = new Thickness(2), Margin = new Thickness(1) };
                b.SetResourceReference(StyleProperty, "Btn.Base");
                b.Content = new TextBlock { Text = "GIF", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                b.Click += async (_, _) =>
                {
                    ((System.Windows.Controls.Primitives.Popup)Parent).IsOpen = false;
                    await _chat.Composer.SendGifAsync(gif);
                };
                Grid.Children.Add(b);
                if (gif.Thumbnail?.File is { } thumb && gif.Thumbnail.Format is not TdApi.ThumbnailFormat.ThumbnailFormatMpeg4)
                    _ = LoadInto(b, session, thumb, 108);
                else if (gif.Minithumbnail != null)
                    b.Content = new Image { Source = ImageCache.FromBytes(gif.Minithumbnail.Data), Stretch = Stretch.UniformToFill };
            }
        }
        catch (TdRequestException ex)
        {
            Status.Text = ex.Message;
            Status.Visibility = Visibility.Visible;
        }
    }
}
