using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using TeleSimple.Controls;
using TeleSimple.Core;
using TeleSimple.Core.Telegram;
using TeleSimple.ViewModels;

namespace TeleSimple.Services;

public sealed record AttachmentResult(string Caption, bool Group, bool AsFiles, bool UsedComposerText);

/// <summary>Small modal dialog with TeleSimple styling, built in code to keep dialogs consistent.</summary>
public sealed class DialogWindow : Window
{
    public StackPanel Body { get; } = new();
    public StackPanel Buttons { get; } = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 22, 0, 0) };

    public DialogWindow(string title, double width = 400)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Height;
        Width = width + 40;
        ShowInTaskbar = false;
        Title = title;
        var owner = Application.Current.MainWindow;
        if (owner is { IsVisible: true } && owner != this) { Owner = owner; WindowStartupLocation = WindowStartupLocation.CenterOwner; }
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SetResourceReference(TextElement.FontFamilyProperty, "UiFont");
        UseLayoutRounding = true;

        var card = new Border { CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1), Padding = new Thickness(24, 22, 24, 20), Margin = new Thickness(20) };
        card.SetResourceReference(Border.BackgroundProperty, "Bg.Popup");
        card.SetResourceReference(Border.BorderBrushProperty, "Border.Subtle");
        card.Effect = new DropShadowEffect { BlurRadius = 28, ShadowDepth = 6, Direction = 270, Opacity = 0.25 };
        var stack = new StackPanel();
        var heading = new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
        heading.SetResourceReference(StyleProperty, "Text.Heading");
        heading.FontSize = 18;
        stack.Children.Add(heading);
        stack.Children.Add(Body);
        stack.Children.Add(Buttons);
        card.Child = stack;
        Content = card;
        card.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is Border) DragMove(); };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { DialogResult = false; e.Handled = true; } };
    }

    public TextBlock AddText(string text, bool secondary = true)
    {
        var tb = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8), LineHeight = 20 };
        tb.SetResourceReference(StyleProperty, secondary ? "Text.Muted" : "Text.Base");
        tb.TextTrimming = TextTrimming.None;
        Body.Children.Add(tb);
        return tb;
    }

    public Button AddButton(string text, string style, bool isDefault = false, bool isCancel = false, bool? result = null, Action? onClick = null)
    {
        var b = new Button { Content = text, IsDefault = isDefault, IsCancel = isCancel, Margin = new Thickness(8, 0, 0, 0), MinWidth = 88 };
        b.SetResourceReference(StyleProperty, style);
        b.Click += (_, _) =>
        {
            onClick?.Invoke();
            if (result.HasValue) DialogResult = result;
        };
        Buttons.Children.Add(b);
        return b;
    }

    public CheckBox AddCheck(string text, bool isChecked)
    {
        var cb = new CheckBox { Content = text, IsChecked = isChecked, Margin = new Thickness(0, 8, 0, 0) };
        cb.SetResourceReference(StyleProperty, "Check");
        Body.Children.Add(cb);
        return cb;
    }

    public TextBox AddInput(string placeholder, string text = "", bool multiline = false)
    {
        var tb = new TextBox { Text = text, Margin = new Thickness(0, 4, 0, 4), AcceptsReturn = multiline, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap, MaxHeight = 160 };
        tb.SetResourceReference(StyleProperty, "Input");
        Ext.SetPlaceholder(tb, placeholder);
        Body.Children.Add(tb);
        return tb;
    }
}

public static class Dialogs
{
    public static bool Confirm(string title, string message, string okText, bool danger = false)
    {
        var d = new DialogWindow(title);
        d.AddText(message);
        d.AddButton("Cancel", "Btn.Ghost", isCancel: true, result: false);
        d.AddButton(okText, danger ? "Btn.Danger" : "Btn.Primary", isDefault: true, result: true);
        return d.ShowDialog() == true;
    }

    public static (bool Ok, bool Option) ConfirmWithOption(string title, string message, string okText, string? optionText, bool defaultOption)
    {
        var d = new DialogWindow(title);
        d.AddText(message);
        CheckBox? cb = optionText != null ? d.AddCheck(optionText, defaultOption) : null;
        d.AddButton("Cancel", "Btn.Ghost", isCancel: true, result: false);
        d.AddButton(okText, "Btn.Danger", isDefault: true, result: true);
        var ok = d.ShowDialog() == true;
        return (ok, cb?.IsChecked == true);
    }

    public static void Info(string title, string message)
    {
        var d = new DialogWindow(title);
        d.AddText(message);
        d.AddButton("OK", "Btn.Primary", isDefault: true, isCancel: true, result: true);
        d.ShowDialog();
    }

    /// <summary>Forum topic picker; returns (0, "") for "All topics".</summary>
    public static (int Id, string Title)? PickTopic(IReadOnlyList<TdLib.TdApi.ForumTopic> topics, int current)
    {
        var d = new DialogWindow("Topics", 420);
        var list = new ListBox { MaxHeight = 420, BorderThickness = new Thickness(0), Background = Brushes.Transparent };
        list.Items.Add(new ListBoxItem { Content = "All topics", Tag = (0, ""), Padding = new Thickness(10, 8, 10, 8), IsSelected = current == 0 });
        foreach (var t in topics.Where(t => t.Info is { IsHidden: false }))
        {
            var name = t.Info.Name ?? "Topic";
            var label = t.UnreadCount > 0 ? $"{name}  ·  {t.UnreadCount}" : name;
            list.Items.Add(new ListBoxItem { Content = (t.Info.IsClosed ? "🔒 " : "") + label, Tag = (t.Info.ForumTopicId, name), Padding = new Thickness(10, 8, 10, 8), IsSelected = t.Info.ForumTopicId == current });
        }
        d.Body.Children.Add(list);
        (int, string)? result = null;
        list.MouseDoubleClick += (_, _) => { if (list.SelectedItem is ListBoxItem { Tag: (int id, string title) }) { result = (id, title); d.DialogResult = true; } };
        d.AddButton("Cancel", "Btn.Ghost", isCancel: true, result: false);
        var open = d.AddButton("Open", "Btn.Primary", isDefault: true);
        open.Click += (_, _) => { if (list.SelectedItem is ListBoxItem { Tag: (int id, string title) }) { result = (id, title); d.DialogResult = true; } };
        return d.ShowDialog() == true ? result : null;
    }

    /// <summary>Shows a message's text in a read-only, selectable box (select part of it, Ctrl+C).</summary>
    public static void SelectText(string sender, string text)
    {
        var d = new DialogWindow(string.IsNullOrWhiteSpace(sender) ? "Select text" : sender, 520);
        var box = new TextBox
        {
            Text = text, IsReadOnly = true, IsReadOnlyCaretVisible = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 420, MinHeight = 80, Margin = new Thickness(0, 4, 0, 0),
        };
        box.SetResourceReference(FrameworkElement.StyleProperty, "Input");
        box.SetResourceReference(Control.FontSizeProperty, "Font.Message");
        Ext.SetAutoFocus(box, true);
        box.Loaded += (_, _) => box.SelectAll();
        d.Body.Children.Add(box);
        d.AddButton("Copy selection", "Btn.Secondary", onClick: () =>
        {
            Clipboard.SetText(box.SelectionLength > 0 ? box.SelectedText : text);
            MainViewModel.Notify("Text copied");
        });
        d.AddButton("Close", "Btn.Primary", isDefault: true, isCancel: true, result: true);
        d.ShowDialog();
    }

    /// <summary>Asks for a passcode (masked).</summary>
    public static string? Passcode(string title, string label)
    {
        var d = new DialogWindow(title);
        d.AddText(label, secondary: true);
        var box = new PasswordBox { Margin = new Thickness(0, 8, 0, 4) };
        box.SetResourceReference(FrameworkElement.StyleProperty, "Input.Password");
        Ext.SetAutoFocus(box, true);
        d.Body.Children.Add(box);
        d.AddButton("Cancel", "Btn.Ghost", isCancel: true, result: false);
        d.AddButton("OK", "Btn.Primary", isDefault: true, result: true);
        return d.ShowDialog() == true ? box.Password : null;
    }

    /// <summary>New passcode with confirmation (and the current one when changing).</summary>
    public static string? NewPasscode(bool changing)
    {
        var d = new DialogWindow(changing ? "Change passcode" : "Set a local passcode");
        d.AddText("The passcode locks TeleSimple on this PC. It isn't sent anywhere and can't be recovered; if you forget it, reinstalling resets the app (your accounts stay on your phone/cloud).", secondary: true);
        PasswordBox Box(string placeholder)
        {
            var b = new PasswordBox { Margin = new Thickness(0, 8, 0, 0) };
            b.SetResourceReference(FrameworkElement.StyleProperty, "Input.Password");
            System.Windows.Automation.AutomationProperties.SetName(b, placeholder);
            d.Body.Children.Add(b);
            return b;
        }
        var current = changing ? Box("Current passcode") : null;
        var first = Box("New passcode");
        var second = Box("Repeat new passcode");
        Ext.SetAutoFocus(current ?? first, true);
        var error = d.AddText("", secondary: true);
        error.Visibility = Visibility.Collapsed;
        string? result = null;
        d.AddButton("Cancel", "Btn.Ghost", isCancel: true, result: false);
        var ok = d.AddButton("Save", "Btn.Primary", isDefault: true);
        ok.Click += (_, _) =>
        {
            string? problem = null;
            if (current != null && !Services.AppLock.Verify(current.Password)) problem = "The current passcode is wrong.";
            else if (first.Password.Length < 4) problem = "Use at least 4 characters.";
            else if (first.Password != second.Password) problem = "The passcodes don't match.";
            if (problem != null) { error.Text = problem; error.Visibility = Visibility.Visible; return; }
            result = first.Password;
            d.DialogResult = true;
        };
        return d.ShowDialog() == true ? result : null;
    }

    public static string? Prompt(string title, string label, string initial)
    {
        var d = new DialogWindow(title);
        d.AddText(label);
        var input = d.AddInput(label, initial);
        Ext.SetAutoFocus(input, true);
        d.AddButton("Cancel", "Btn.Ghost", isCancel: true, result: false);
        d.AddButton("OK", "Btn.Primary", isDefault: true, result: true);
        return d.ShowDialog() == true ? input.Text : null;
    }

    /// <summary>Day + time picker (Telegram's schedule dialog offers the same two choices).</summary>
    public static DateTime? PickDateTime(string title, DateTime initial, Window? parent = null)
    {
        var d = new DialogWindow(title, 360);
        if (parent != null) d.Owner = parent;
        d.AddText(parent == null ? "The message will be sent automatically at the chosen time."
            : $"Local time ({TimeZoneInfo.Local.DisplayName}). The companion can send up to 15 minutes late if it reconnects.");
        var row = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
        var days = new ComboBox();
        var today = DateTime.Today;
        for (var i = 0; i < 366; i++)
        {
            var day = today.AddDays(i);
            days.Items.Add(new ComboBoxItem { Content = i == 0 ? "Today" : i == 1 ? "Tomorrow" : day.ToString(i < 7 ? "dddd" : "ddd, d MMM yyyy"), Tag = day });
        }
        days.SelectedIndex = Math.Clamp((initial.Date - today).Days, 0, 365);
        var times = new ComboBox();
        var step = parent == null ? 15 : 1;
        for (var m = 0; m < 24 * 60; m += step)
        {
            var t = today.AddMinutes(m);
            times.Items.Add(new ComboBoxItem { Content = Formatting.Time(t), Tag = m });
        }
        var rounded = (initial.Hour * 60 + initial.Minute + step - 1) / step;
        times.SelectedIndex = Math.Clamp(rounded, 0, times.Items.Count - 1);
        Grid.SetColumn(times, 2);
        row.Children.Add(days);
        row.Children.Add(times);
        d.Body.Children.Add(row);
        d.AddButton("Cancel", "Btn.Ghost", isCancel: true, result: false);
        d.AddButton("Schedule", "Btn.Primary", isDefault: true, result: true);
        if (d.ShowDialog() != true) return null;
        var date = (DateTime)((ComboBoxItem)days.SelectedItem).Tag;
        var minutes = (int)((ComboBoxItem)times.SelectedItem).Tag;
        return date.AddMinutes(minutes);
    }

    public static AttachmentResult? AttachmentPreview(IReadOnlyList<string> files, bool asFiles, string composerText)
    {
        var count = files.Count;
        var media = files.All(f => TdSession.Classify(f) is AttachmentKind.Photo or AttachmentKind.Video);
        var d = new DialogWindow(count == 1 ? (media && !asFiles ? "Send media" : "Send file") : $"Send {count} {(media && !asFiles ? "items" : "files")}", 440);

        var list = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        var scroller = new ScrollViewer { Content = list, MaxHeight = 300, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        foreach (var f in files.Take(50))
        {
            var row = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            var thumb = new Border { Width = 48, Height = 48, CornerRadius = new CornerRadius(8), ClipToBounds = true };
            thumb.SetResourceReference(Border.BackgroundProperty, "Bg.Input");
            if (TdSession.Classify(f) is AttachmentKind.Photo or AttachmentKind.Animation)
            {
                var img = new Image { Stretch = Stretch.UniformToFill };
                _ = LoadThumb(img, f);
                thumb.Child = new Border { CornerRadius = new CornerRadius(8), Child = img, ClipToBounds = true };
            }
            else
            {
                var ext = new TextBlock { Text = Path.GetExtension(f).TrimStart('.').ToUpperInvariant(), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold };
                ext.SetResourceReference(TextBlock.ForegroundProperty, "Text.Secondary");
                ext.FontSize = 11;
                thumb.Child = ext;
            }
            row.Children.Add(thumb);
            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var name = new TextBlock { Text = Path.GetFileName(f), TextTrimming = TextTrimming.CharacterEllipsis };
            name.SetResourceReference(FrameworkElement.StyleProperty, "Text.Base");
            var size = new TextBlock { Text = Formatting.FileSize(new FileInfo(f).Length) };
            size.SetResourceReference(FrameworkElement.StyleProperty, "Text.Caption");
            info.Children.Add(name);
            info.Children.Add(size);
            Grid.SetColumn(info, 1);
            row.Children.Add(info);
            list.Children.Add(row);
        }
        d.Body.Children.Add(scroller);

        var caption = d.AddInput("Add a caption…", composerText, multiline: true);
        Ext.SetAutoFocus(caption, true);
        var group = count > 1 ? d.AddCheck("Group items into an album", true) : null;
        var compress = media ? d.AddCheck("Compress images and videos", !asFiles) : null;
        d.AddButton("Cancel", "Btn.Ghost", isCancel: true, result: false);
        d.AddButton("Send", "Btn.Primary", isDefault: false, result: true);
        caption.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None) { d.DialogResult = true; e.Handled = true; }
        };
        if (d.ShowDialog() != true) return null;
        return new AttachmentResult(caption.Text, group?.IsChecked == true, compress == null || compress.IsChecked != true, composerText.Length > 0 && caption.Text == composerText);
    }

    private static async Task LoadThumb(Image img, string path)
    {
        var src = await ImageCache.LoadAsync(path, 96);
        img.Dispatcher.Invoke(() => img.Source = src);
    }

    /// <summary>Chat picker used for forwarding. Returns selected chat ids and the "hide sender" choice.</summary>
    public static (long[] ChatIds, bool HideSender, bool Silent)? PickChats(TdSession session, string title)
    {
        var d = new DialogWindow(title, 420);
        var search = d.AddInput("Search");
        Ext.SetAutoFocus(search, true);
        var list = new ListBox { Height = 340, SelectionMode = SelectionMode.Multiple, Margin = new Thickness(-6, 6, -6, 0) };
        list.SetResourceReference(FrameworkElement.StyleProperty, "List.Plain");
        list.SetResourceReference(ItemsControl.ItemContainerStyleProperty, "ListItem.Row");
        var cache = session.Cache;
        var all = cache.GetList(ChatListKey.Main).Snapshot().Select(cache.GetChat).Where(c => c != null && ChatInfo.CanSendMessages(c!, cache))
            .Select(c => new PickItem(c!.Id, ChatInfo.Title(c, cache), ChatInfo.Subtitle(c, cache, DateTimeOffset.Now), AvatarModel.ForChat(session, c))).ToList();
        list.ItemTemplate = (DataTemplate)Application.Current.FindResource("PickItemTemplate");
        list.ItemsSource = all;
        search.TextChanged += (_, _) =>
        {
            var q = search.Text.Trim();
            list.ItemsSource = q.Length == 0 ? all : all.Where(i => i.Title.Contains(q, StringComparison.CurrentCultureIgnoreCase)).ToList();
        };
        d.Body.Children.Add(list);
        var hide = d.AddCheck("Hide sender name", false);
        var silent = d.AddCheck("Send without sound", false);
        d.AddButton("Cancel", "Btn.Ghost", isCancel: true, result: false);
        var send = d.AddButton("Forward", "Btn.Primary", isDefault: true, result: true);
        send.IsEnabled = false;
        list.SelectionChanged += (_, _) => send.IsEnabled = list.SelectedItems.Count > 0;
        if (d.ShowDialog() != true) return null;
        return (list.SelectedItems.Cast<PickItem>().Select(i => i.Id).ToArray(), hide.IsChecked == true, silent.IsChecked == true);
    }

    public static long? PickContact(TdSession session, string title)
    {
        var d = new DialogWindow(title, 400);
        var search = d.AddInput("Search contacts");
        Ext.SetAutoFocus(search, true);
        var list = new ListBox { Height = 360, Margin = new Thickness(-6, 6, -6, 0) };
        list.SetResourceReference(FrameworkElement.StyleProperty, "List.Plain");
        list.SetResourceReference(ItemsControl.ItemContainerStyleProperty, "ListItem.Row");
        list.ItemTemplate = (DataTemplate)Application.Current.FindResource("PickItemTemplate");
        var items = new List<PickItem>();
        _ = Load();
        async Task Load()
        {
            try
            {
                var ids = await session.GetContactsAsync();
                items = ids.Select(session.Cache.GetUser).Where(u => u != null)
                    .Select(u => new PickItem(u!.Id, ChatInfo.UserName(u), ChatInfo.UserStatusText(u, DateTimeOffset.Now), AvatarModel.ForUser(session, u)))
                    .OrderBy(i => i.Title).ToList();
                list.ItemsSource = items;
            }
            catch (TdRequestException ex) { MainViewModel.Notify(ex.Message, true); }
        }
        search.TextChanged += (_, _) =>
        {
            var q = search.Text.Trim();
            list.ItemsSource = q.Length == 0 ? items : items.Where(i => i.Title.Contains(q, StringComparison.CurrentCultureIgnoreCase)).ToList();
        };
        list.MouseDoubleClick += (_, _) => { if (list.SelectedItem != null) d.DialogResult = true; };
        d.Body.Children.Add(list);
        d.AddButton("Cancel", "Btn.Ghost", isCancel: true, result: false);
        d.AddButton("Open", "Btn.Primary", isDefault: true, result: true);
        if (d.ShowDialog() != true) return null;
        return (list.SelectedItem as PickItem)?.Id;
    }

    public static (string Title, long[] Members)? NewGroup(TdSession session)
    {
        var d = new DialogWindow("New group", 420);
        var name = d.AddInput("Group name");
        Ext.SetAutoFocus(name, true);
        d.AddText("Add members");
        var list = new ListBox { Height = 300, SelectionMode = SelectionMode.Multiple, Margin = new Thickness(-6, 0, -6, 0) };
        list.SetResourceReference(FrameworkElement.StyleProperty, "List.Plain");
        list.SetResourceReference(ItemsControl.ItemContainerStyleProperty, "ListItem.Row");
        list.ItemTemplate = (DataTemplate)Application.Current.FindResource("PickItemTemplate");
        _ = Load();
        async Task Load()
        {
            try
            {
                var ids = await session.GetContactsAsync();
                list.ItemsSource = ids.Select(session.Cache.GetUser).Where(u => u != null)
                    .Select(u => new PickItem(u!.Id, ChatInfo.UserName(u), ChatInfo.UserStatusText(u, DateTimeOffset.Now), AvatarModel.ForUser(session, u)))
                    .OrderBy(i => i.Title).ToList();
            }
            catch (TdRequestException ex) { MainViewModel.Notify(ex.Message, true); }
        }
        d.Body.Children.Add(list);
        d.AddButton("Cancel", "Btn.Ghost", isCancel: true, result: false);
        d.AddButton("Create", "Btn.Primary", isDefault: true, result: true);
        if (d.ShowDialog() != true || string.IsNullOrWhiteSpace(name.Text)) return null;
        return (name.Text.Trim(), list.SelectedItems.Cast<PickItem>().Select(i => i.Id).ToArray());
    }
}

public sealed record PickItem(long Id, string Title, string Subtitle, AvatarModel Avatar);

public static class Forwarding
{
    public static async Task<bool> ForwardAsync(TdSession session, long fromChatId, long[] messageIds)
    {
        var pick = Dialogs.PickChats(session, messageIds.Length == 1 ? "Forward message" : $"Forward {messageIds.Length} messages");
        if (pick == null) return false;
        var ok = true;
        foreach (var target in pick.Value.ChatIds)
            ok &= await MainViewModel.Try(() => session.ForwardMessagesAsync(target, fromChatId, messageIds, pick.Value.HideSender, pick.Value.Silent));
        if (ok) MainViewModel.Notify(pick.Value.ChatIds.Length == 1 ? "Message forwarded" : $"Forwarded to {pick.Value.ChatIds.Length} chats");
        return ok;
    }
}
