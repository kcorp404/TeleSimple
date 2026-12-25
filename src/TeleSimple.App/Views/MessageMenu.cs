using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using TdLib;
using TeleSimple.Controls;
using TeleSimple.Core;
using TeleSimple.Core.Telegram;
using TeleSimple.Services;
using TeleSimple.ViewModels;

namespace TeleSimple.Views;

/// <summary>
/// Message context menu. Item order follows Telegram Desktop (observed in the shipped client's
/// string table): quick reactions, Reply, Edit, Copy Text, Copy Message Link, Pin, Forward,
/// Select, Translate, Save As / Show in Folder, Report, Delete — filtered by TDLib's
/// getMessageProperties so only actions the server allows are offered.
/// </summary>
public static class MessageMenu
{
    public static async Task<ContextMenu?> BuildAsync(ChatViewModel chat, MessageViewModel m, DependencyObject? source, bool fromGallery = false)
    {
        var session = chat.Session;
        var target = source is FrameworkElement element ? element.DataContext : null;
        var gallery = m.IsGallery ? m : null;
        if (gallery != null)
        {
            if (target is not MediaModel tile)
            {
                var actions = new ContextMenu();
                actions.Items.Add(ShellView.Item(gallery.GalleryTitle, Glyph.Image, () => MediaViewer.OpenGallery(chat, gallery)));
                if (gallery.CanSaveGallery)
                    actions.Items.Add(ShellView.Item("Save all images…", Glyph.Save, () => MediaViewer.OpenGallery(chat, gallery, save: true)));
                actions.Items.Add(ShellView.Item("Select gallery", Glyph.Select, () => chat.ToggleSelect(gallery)));
                return actions;
            }
            var photo = gallery.Messages.FirstOrDefault(x => x.Id == tile.MessageId);
            if (photo == null) return null;
            m = new MessageViewModel(session, chat, photo);
        }
        TdApi.MessageProperties props;
        try { props = await session.GetMessagePropertiesAsync(m.ChatId, m.Id); }
        catch (TdRequestException ex) { MainViewModel.Notify(ex.Message, true); return null; }

        var menu = new ContextMenu();
        var protectedContent = chat.IsProtected || !props.CanBeSaved;

        // Quick reactions row
        if (!m.IsScheduled)
        {
            try
            {
                var available = await session.GetAvailableReactionsAsync(m.ChatId, m.Id);
                var serverList = (available.TopReactions ?? []).Concat(available.RecentReactions ?? []).Concat(available.PopularReactions ?? [])
                    .Where(r => !r.NeedsPremium).Select(r => r.Type).OfType<TdApi.ReactionType.ReactionTypeEmoji>().Select(r => r.Emoji).Distinct().ToList();
                // WhatsApp accepts any emoji; Telegram only the ones this chat allows.
                IReadOnlyList<string>? allowed = session.IsLinkedDevice ? null : serverList;
                var emojis = session.IsLinkedDevice || serverList.Count > 0 ? QuickReactions.For(session, allowed) : [];
                if (emojis.Count > 0)
                {
                    var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(2, 0, 2, 4) };
                    foreach (var emoji in emojis)
                    {
                        var b = new Button { Width = 34, Height = 34, Padding = new Thickness(0), ToolTip = emoji };
                        System.Windows.Automation.AutomationProperties.SetName(b, "React " + emoji);
                        b.SetResourceReference(FrameworkElement.StyleProperty, "Btn.Base");
                        Ext.SetCornerRadius(b, new CornerRadius(17));
                        b.Content = new EmojiGlyph { Emoji = emoji, Size = 23, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                        var e = emoji;
                        b.Click += async (_, _) => { menu.IsOpen = false; await chat.React(m, e); };
                        row.Children.Add(b);
                    }
                    var more = new Button { Width = 34, Height = 34, Padding = new Thickness(0), Margin = new Thickness(2, 0, 0, 0), ToolTip = "More reactions (right-click to customize)" };
                    System.Windows.Automation.AutomationProperties.SetName(more, "More reactions");
                    more.SetResourceReference(FrameworkElement.StyleProperty, "Btn.Base");
                    more.SetResourceReference(Control.BackgroundProperty, "Bg.Input");
                    Ext.SetCornerRadius(more, new CornerRadius(17));
                    var plus = new TextBlock { Text = Glyph.Add, FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                    plus.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
                    plus.SetResourceReference(TextBlock.ForegroundProperty, "Text.Secondary");
                    more.Content = plus;
                    more.Click += (_, _) => { menu.IsOpen = false; ReactionPicker.Show(chat, m, allowed); };
                    more.MouseRightButtonUp += (_, ev) => { ev.Handled = true; menu.IsOpen = false; ReactionPicker.Show(chat, m, allowed, customize: true); };
                    row.Children.Add(more);
                    menu.Items.Add(new ContentControl { Content = row, Focusable = false });
                    menu.Items.Add(new Separator());
                }
            }
            catch (TdRequestException) { /* reactions unavailable in this chat */ }
        }

        var selectedId = target switch
        {
            MediaModel media => media.MessageId,
            DocumentModel document => document.File.MessageId,
            _ => m.Id
        };
        var attachment = m.Messages.FirstOrDefault(x => x.Id == selectedId) ?? m.Message;
        if (!fromGallery && PreviewItem.From(attachment) is { } preview)
            menu.Items.Add(ShellView.Item("Preview", preview.Icon, () =>
            {
                if (gallery != null) MediaViewer.OpenGallery(chat, gallery, attachment.Id);
                else MediaViewer.Open(chat, attachment);
            }));
        if (m.IsScheduled)
        {
            menu.Items.Add(ShellView.Item("Send now", Glyph.Send, () => MainViewModel.Try(() => session.SendScheduledNowAsync(m.ChatId, m.Id))));
        }
        if (props.CanBeReplied && chat.CanSend && !m.IsScheduled)
            menu.Items.Add(ShellView.Item("Reply", Glyph.Reply, () => chat.Composer.StartReply(m)));
        if (props.CanBeEdited && m.Kind is not (MessageKind.Sticker or MessageKind.Poll or MessageKind.Dice))
            menu.Items.Add(ShellView.Item("Edit", Glyph.Edit, () => chat.Composer.StartEdit(m)));
        if (!protectedContent && m.Text?.Text is { Length: > 0 })
        {
            menu.Items.Add(ShellView.Item("Copy Text", Glyph.Copy, () => { Clipboard.SetText(m.Text!.Text); MainViewModel.Notify("Text copied"); }));
            menu.Items.Add(ShellView.Item("Select Text…", Glyph.Select, () => Dialogs.SelectText(m.SenderName, m.Text!.Text)));
        }
        if (props.CanGetLink)
            menu.Items.Add(ShellView.Item("Copy Message Link", Glyph.Link, async () =>
            {
                var link = await session.GetMessageLinkAsync(m.ChatId, m.Id);
                if (link != null) { Clipboard.SetText(link); MainViewModel.Notify("Link copied"); }
            }));
        if (props.CanBePinned)
            menu.Items.Add(ShellView.Item(m.IsPinned ? "Unpin" : "Pin", m.IsPinned ? Glyph.Unpin : Glyph.Pin, () => TogglePinAsync(chat, m)));
        if (props.CanBeForwarded && !protectedContent)
            menu.Items.Add(ShellView.Item("Forward", Glyph.Forward, () => Forwarding.ForwardAsync(session, m.ChatId, m.Messages.Select(x => x.Id).ToArray())));
        if (!fromGallery)
            menu.Items.Add(ShellView.Item(gallery == null ? "Select" : "Select gallery", Glyph.Select, () => chat.ToggleSelect(gallery ?? m)));
        if (m.Text?.Text is { Length: > 0 } && !protectedContent && !session.IsLinkedDevice) // Telegram's translation service
            menu.Items.Add(ShellView.Item("Translate", Glyph.Translate, () => TranslateAsync(chat, m)));

        // File actions
        if (gallery != null && gallery.CanSaveGallery)
            menu.Items.Add(ShellView.Item("Save all images…", Glyph.Save, () => MediaViewer.OpenGallery(chat, gallery, save: true)));
        var transfer = target switch
        {
            MediaModel media => media.Main,
            DocumentModel document => document.File,
            _ => m.Document?.File ?? m.Media?.Main
        };
        if (transfer != null && !protectedContent)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(ShellView.Item("Save As…", Glyph.Save, () => transfer.SaveAs()));
            if (transfer.IsDownloaded)
            {
                menu.Items.Add(ShellView.Item("Show in Folder", Glyph.Folder, () => transfer.ShowInFolder()));
                if (attachment.Content is TdApi.MessageContent.MessagePhoto)
                    menu.Items.Add(ShellView.Item("Copy Image", Glyph.Image, () => CopyImage(transfer.LocalPath!)));
            }
            if (m.Kind == MessageKind.Animation && m.Media?.Main != null && !session.IsLinkedDevice)
                menu.Items.Add(ShellView.Item("Add to GIFs", Glyph.Gif, () => MainViewModel.Try(() => session.SaveAnimationAsync(m.Media.Main.FileId), "Saved to your GIFs")));
        }

        menu.Items.Add(new Separator());
        var chatObj = session.Cache.GetChat(m.ChatId);
        if (!m.IsOutgoing && chatObj?.CanBeReported == true)
            menu.Items.Add(ShellView.Item("Report", Glyph.Report, () => Reporting.ReportChatAsync(session, m.ChatId, m.Messages.Select(x => x.Id).ToArray())));
        if (props.CanBeDeletedOnlyForSelf || props.CanBeDeletedForAllUsers)
        {
            var del = ShellView.Item("Delete", Glyph.Delete, () => chat.DeleteMessagesAsync(m.Messages.Select(x => x.Id).ToArray()));
            del.Style = (Style)Application.Current.FindResource("MenuItem.Danger");
            menu.Items.Add(del);
        }
        // Trim a trailing separator.
        while (menu.Items.Count > 0 && menu.Items[^1] is Separator) menu.Items.RemoveAt(menu.Items.Count - 1);
        return menu;
    }

    private static async Task TogglePinAsync(ChatViewModel chat, MessageViewModel m)
    {
        var session = chat.Session;
        if (m.IsPinned)
        {
            await MainViewModel.Try(() => session.UnpinMessageAsync(m.ChatId, m.Id));
            return;
        }
        string? option = chat.Kind switch
        {
            ChatKind.Private or ChatKind.Bot => $"Also pin for {chat.Title}",
            ChatKind.BasicGroup or ChatKind.Supergroup => "Notify all members",
            _ => null,
        };
        var (ok, opt) = Dialogs.ConfirmWithOption("Pin message?", "The message will appear at the top of the chat.", "Pin", option, chat.Kind is ChatKind.Private or ChatKind.Bot);
        if (!ok) return;
        var onlyForSelf = chat.Kind is ChatKind.Private or ChatKind.Bot && !opt;
        var silent = chat.Kind is ChatKind.BasicGroup or ChatKind.Supergroup ? !opt : false;
        await MainViewModel.Try(() => session.PinMessageAsync(m.ChatId, m.Id, silent, onlyForSelf));
    }

    private static async Task TranslateAsync(ChatViewModel chat, MessageViewModel m)
    {
        var lang = AppHost.Current.Settings.Current.TranslateTo;
        if (string.IsNullOrWhiteSpace(lang)) lang = "en";
        try
        {
            var result = await chat.Session.TranslateMessageAsync(m.ChatId, m.Id, lang);
            m.Translation = result.Text;
        }
        catch (TdRequestException ex)
        {
            MainViewModel.Notify("Translation isn't available: " + ex.Message, true);
        }
    }

    private static void CopyImage(string path)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(path);
            bmp.EndInit();
            Clipboard.SetImage(bmp);
            MainViewModel.Notify("Image copied");
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or System.Runtime.InteropServices.COMException)
        {
            MainViewModel.Notify("Couldn't copy the image.", true);
        }
    }
}

public static class Reporting
{
    /// <summary>Walks TDLib's server-driven report flow (choose reason → optional comment).</summary>
    public static async Task ReportChatAsync(TdSession session, long chatId, long[] messageIds)
    {
        byte[] option = [];
        var text = "";
        for (var step = 0; step < 5; step++)
        {
            TdApi.ReportChatResult result;
            try { result = await session.ReportMessagesAsync(chatId, messageIds, option, text); }
            catch (TdRequestException ex) { MainViewModel.Notify(ex.Message, true); return; }
            switch (result)
            {
                case TdApi.ReportChatResult.ReportChatResultOk:
                    MainViewModel.Notify("Thanks — your report was sent to Telegram's moderators.");
                    return;
                case TdApi.ReportChatResult.ReportChatResultOptionRequired opt:
                {
                    var d = new DialogWindow(string.IsNullOrEmpty(opt.Title) ? "Report" : opt.Title, 380);
                    TdApi.ReportOption? chosen = null;
                    foreach (var o in opt.Options ?? [])
                    {
                        var b = new Button { Content = o.Text, HorizontalContentAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 1, 0, 1) };
                        b.SetResourceReference(FrameworkElement.StyleProperty, "Btn.Ghost");
                        var captured = o;
                        b.Click += (_, _) => { chosen = captured; d.DialogResult = true; };
                        d.Body.Children.Add(b);
                    }
                    d.AddButton("Cancel", "Btn.Ghost", isCancel: true, result: false);
                    if (d.ShowDialog() != true || chosen == null) return;
                    option = chosen.Id;
                    break;
                }
                case TdApi.ReportChatResult.ReportChatResultTextRequired tr:
                {
                    var t = Dialogs.Prompt("Report", tr.IsOptional ? "Add a comment (optional)" : "Describe the problem", "");
                    if (t == null) return;
                    option = tr.OptionId;
                    text = t;
                    break;
                }
                case TdApi.ReportChatResult.ReportChatResultMessagesRequired:
                    MainViewModel.Notify("Select the messages you want to report, then choose Report from a message's menu.", true);
                    return;
            }
        }
    }
}

public static class ChatExport
{
    /// <summary>Exports the chat's text history (paged from TDLib) to a UTF-8 text file the user chooses.</summary>
    public static async Task ExportAsync(ChatViewModel chat)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog { FileName = SafeFiles.SanitizeName(chat.Title) + ".txt", Filter = "Text file|*.txt" };
        if (dlg.ShowDialog() != true) return;
        var session = chat.Session;
        var lines = new List<string>();
        long from = 0;
        try
        {
            for (var page = 0; page < 200; page++)
            {
                var msgs = await session.GetHistoryAsync(chat.ChatId, from, 0, 100);
                if (msgs.Count == 0) break;
                foreach (var m in msgs)
                {
                    var who = m.IsOutgoing ? "You" : ChatInfo.SenderName(m.SenderId, session.Cache);
                    var body = MessagePreview.IsService(m.Content) ? MessagePreview.ServiceText(m, session.Cache) : MessagePreview.Summary(m.Content);
                    lines.Add($"[{DateTimeOffset.FromUnixTimeSeconds(m.Date).LocalDateTime:yyyy-MM-dd HH:mm}] {who}: {body}");
                }
                from = msgs[^1].Id;
            }
            lines.Reverse();
            await File.WriteAllLinesAsync(dlg.FileName, lines, Encoding.UTF8);
            MainViewModel.Notify($"Exported {lines.Count:N0} messages", actionLabel: "Show", action: () => SafeFiles.ShowInFolder(dlg.FileName));
        }
        catch (Exception ex) when (ex is TdRequestException or IOException or UnauthorizedAccessException)
        {
            MainViewModel.Notify("Export failed: " + ex.Message, true);
        }
    }
}

public static class ScheduledWindow
{
    public static void Show(ChatViewModel chat) => _ = ShowAsync(chat);

    private static async Task ShowAsync(ChatViewModel chat)
    {
        IReadOnlyList<TdApi.Message> msgs;
        try { msgs = await chat.Session.GetScheduledMessagesAsync(chat.ChatId); }
        catch (TdRequestException ex) { MainViewModel.Notify(ex.Message, true); return; }
        var d = new DialogWindow("Scheduled messages", 440);
        if (msgs.Count == 0) d.AddText("No scheduled messages.");
        var list = new StackPanel();
        foreach (var m in msgs.OrderBy(x => x.SchedulingState is TdApi.MessageSchedulingState.MessageSchedulingStateSendAtDate s ? s.SendDate : 0))
        {
            var when = m.SchedulingState switch
            {
                TdApi.MessageSchedulingState.MessageSchedulingStateSendAtDate s => DateTimeOffset.FromUnixTimeSeconds(s.SendDate).LocalDateTime.ToString("g"),
                TdApi.MessageSchedulingState.MessageSchedulingStateSendWhenOnline => "When online",
                _ => "",
            };
            var row = new Grid { Margin = new Thickness(0, 6, 0, 6) };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var info = new StackPanel();
            var t1 = new TextBlock { Text = MessagePreview.OneLine(MessagePreview.Summary(m.Content)), TextTrimming = TextTrimming.CharacterEllipsis };
            t1.SetResourceReference(FrameworkElement.StyleProperty, "Text.Base");
            var t2 = new TextBlock { Text = when };
            t2.SetResourceReference(FrameworkElement.StyleProperty, "Text.Caption");
            info.Children.Add(t1);
            info.Children.Add(t2);
            row.Children.Add(info);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            var send = new Button { Content = "Send now", Margin = new Thickness(6, 0, 0, 0) };
            send.SetResourceReference(FrameworkElement.StyleProperty, "Btn.Secondary");
            var id = m.Id;
            send.Click += async (_, _) => { if (await MainViewModel.Try(() => chat.Session.SendScheduledNowAsync(chat.ChatId, id))) row.Visibility = Visibility.Collapsed; };
            var del = new Button { Content = "Delete", Margin = new Thickness(6, 0, 0, 0) };
            del.SetResourceReference(FrameworkElement.StyleProperty, "Btn.Ghost");
            del.Click += async (_, _) => { if (await MainViewModel.Try(() => chat.Session.DeleteMessagesAsync(chat.ChatId, [id], true))) row.Visibility = Visibility.Collapsed; };
            buttons.Children.Add(send);
            buttons.Children.Add(del);
            Grid.SetColumn(buttons, 1);
            row.Children.Add(buttons);
            list.Children.Add(row);
        }
        d.Body.Children.Add(new ScrollViewer { Content = list, MaxHeight = 400, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        d.AddButton("Close", "Btn.Primary", isDefault: true, isCancel: true, result: true);
        d.ShowDialog();
    }
}
