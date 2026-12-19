using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TdLib;
using TeleSimple.Controls;
using TeleSimple.Core.Telegram;
using TeleSimple.Services;
using TeleSimple.ViewModels;

namespace TeleSimple.Views;

public sealed class TimelineTemplateSelector : DataTemplateSelector
{
    public DataTemplate? Message { get; set; }
    public DataTemplate? Service { get; set; }

    public override DataTemplate? SelectTemplate(object item, DependencyObject container) => item switch
    {
        MessageViewModel { IsService: true } => Service,
        MessageViewModel => Message,
        _ => null, // separators use their implicit DataType templates
    };
}

public partial class ChatView : UserControl
{
    private ChatViewModel? _vm;
    private ScrollViewer? _scroller;
    private double _targetOffset = -1;
    private bool _anchorPending;
    private bool _animating;

    public ChatView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) => Attach(e.NewValue as ChatViewModel);
        Loaded += (_, _) =>
        {
            Messages.ApplyTemplate();
            _scroller = Messages.Template.FindName("Scroller", Messages) as ScrollViewer;
            ShellCommands.FocusChatSearch = () => Dispatcher.BeginInvoke(() => { ChatSearchBox.Focus(); ChatSearchBox.SelectAll(); }, DispatcherPriority.Input);
            UpdateBackButton();
            FocusComposer();
        };
        Unloaded += (_, _) => Attach(null);
        if (Application.Current.MainWindow != null) Application.Current.MainWindow.SizeChanged += (_, _) => UpdateBackButton();
    }

    private void UpdateBackButton() =>
        BackButton.Visibility = (Application.Current.MainWindow?.ActualWidth ?? 1000) < 740 ? Visibility.Visible : Visibility.Collapsed;

    private void Attach(ChatViewModel? vm)
    {
        if (_vm != null)
        {
            _vm.ScrollToItemRequested -= OnScrollToItem;
            _vm.ScrollToBottomRequested -= OnScrollToBottom;
            _vm.BottomInserted -= OnBottomInserted;
            _vm.Composer.FocusRequested -= FocusComposer;
            _vm.Composer.EmojiInserted -= InsertText;
            _vm.Composer.ReplyTargetChanged -= OnReplyTarget;
        }
        _vm = vm;
        if (vm == null) return;
        vm.ScrollToItemRequested += OnScrollToItem;
        vm.ScrollToBottomRequested += OnScrollToBottom;
        vm.BottomInserted += OnBottomInserted;
        vm.Composer.FocusRequested += FocusComposer;
        vm.Composer.EmojiInserted += InsertText;
        vm.Composer.ReplyTargetChanged += OnReplyTarget;
        EmojiPanel.Attach(vm);
    }

    private void OnReplyTarget(MessageViewModel m) => OnScrollToItem(m, true);

    private void FocusComposer() => Dispatcher.BeginInvoke(() =>
    {
        if (Composer.IsVisible) { Composer.Focus(); Composer.CaretIndex = Composer.Text.Length; }
    }, DispatcherPriority.Input);

    private void InsertText(string text)
    {
        var caret = Composer.CaretIndex;
        Composer.SelectedText = text;
        Composer.CaretIndex = caret + text.Length;
        // Keep the picker's search box focused while it's open, so several emoji can be added.
        if (!EmojiPopup.IsOpen) Composer.Focus();
    }

    // ---------------------------------------------------------------- scrolling (list is flipped: offset 0 = newest)

    private void OnScrollToBottom() => Dispatcher.BeginInvoke(() =>
    {
        _targetOffset = -1;
        _scroller?.ScrollToVerticalOffset(0);
    }, DispatcherPriority.Background);

    private void OnScrollToItem(TimelineItem item, bool highlight) => Dispatcher.BeginInvoke(() =>
    {
        _targetOffset = -1;
        Messages.ScrollIntoView(item);
        Messages.UpdateLayout();
        // Centre the item vertically when possible.
        if (Messages.ItemContainerGenerator.ContainerFromItem(item) is FrameworkElement fe && _scroller != null)
        {
            var pos = fe.TransformToAncestor(_scroller).Transform(new Point(0, 0));
            var delta = pos.Y - (_scroller.ViewportHeight - fe.ActualHeight) / 2;
            _scroller.ScrollToVerticalOffset(Math.Max(0, _scroller.VerticalOffset + delta));
        }
        if (highlight && item is MessageViewModel m)
        {
            m.IsHighlighted = false;
            m.IsHighlighted = true;
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            t.Tick += (_, _) => { t.Stop(); m.IsHighlighted = false; };
            t.Start();
        }
    }, DispatcherPriority.Background);

    private void OnBottomInserted()
    {
        // Keep the reader's position when they are scrolled up and a new message arrives.
        if (_scroller != null && _scroller.VerticalOffset > 4) _anchorPending = true;
    }

    private void Messages_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_vm == null || _scroller == null) return;
        if (_anchorPending && e.ExtentHeightChange > 0)
        {
            _anchorPending = false;
            _scroller.ScrollToVerticalOffset(_scroller.VerticalOffset + e.ExtentHeightChange);
            return;
        }
        _vm.ShowScrollToBottom = e.VerticalOffset > 400;
        if (e.VerticalOffset + e.ViewportHeight > e.ExtentHeight - 900) _ = _vm.LoadOlderAsync();
        if (e.VerticalOffset < 300) _ = _vm.LoadNewerAsync();
    }

    private void Messages_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_scroller == null) return;
        e.Handled = true;
        // Flipped list: wheel up moves towards older messages (larger offset).
        var start = _targetOffset >= 0 ? _targetOffset : _scroller.VerticalOffset;
        _targetOffset = Math.Clamp(start + e.Delta * 0.9, 0, _scroller.ScrollableHeight);
        if (!AppHost.Current.Settings.Current.AnimationsEnabled)
        {
            _scroller.ScrollToVerticalOffset(_targetOffset);
            _targetOffset = -1;
            return;
        }
        if (_animating) return;
        _animating = true;
        CompositionTarget.Rendering += SmoothStep;
    }

    private void SmoothStep(object? sender, EventArgs e)
    {
        if (_scroller == null || _targetOffset < 0)
        {
            CompositionTarget.Rendering -= SmoothStep;
            _animating = false;
            return;
        }
        var current = _scroller.VerticalOffset;
        var diff = _targetOffset - current;
        if (Math.Abs(diff) < 0.8)
        {
            _scroller.ScrollToVerticalOffset(_targetOffset);
            _targetOffset = -1;
            CompositionTarget.Rendering -= SmoothStep;
            _animating = false;
            return;
        }
        _scroller.ScrollToVerticalOffset(current + diff * 0.28);
    }

    private async void Messages_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var shiftF10 = (e.Key == Key.System && e.SystemKey == Key.F10) || (e.Key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift);
        if (_vm != null && (e.Key == Key.Apps || shiftF10)
            && Keyboard.FocusedElement is ListBoxItem { DataContext: MessageViewModel { IsService: false } m } item)
        {
            // Keyboard / screen-reader access to the message menu.
            e.Handled = true;
            var menu = await MessageMenu.BuildAsync(_vm, m, item);
            if (menu == null) return;
            menu.PlacementTarget = item;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
            return;
        }
        if (_scroller == null) return;
        var page = _scroller.ViewportHeight * 0.85;
        switch (e.Key)
        {
            case Key.PageUp: _scroller.ScrollToVerticalOffset(_scroller.VerticalOffset + page); e.Handled = true; break;
            case Key.PageDown: _scroller.ScrollToVerticalOffset(_scroller.VerticalOffset - page); e.Handled = true; break;
            case Key.End: _scroller.ScrollToVerticalOffset(0); e.Handled = true; break;
        }
    }

    // ---------------------------------------------------------------- bubbles

    private void Bubble_Loaded(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is MessageViewModel m) _vm?.MarkSeen(m);
    }

    private void Bubble_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is MessageViewModel m && (sender as FrameworkElement)?.IsLoaded == true) _vm?.MarkSeen(m);
    }

    private static FrameworkElement? TaggedAncestor(DependencyObject? d, params string[] tags)
    {
        while (d != null)
        {
            if (d is FrameworkElement fe && fe.Tag is string t && tags.Contains(t)) return fe;
            if (d is ListBoxItem) return null;
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }

    private void Bubble_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && _vm is { SelectionMode: false, CanSend: true } && (sender as FrameworkElement)?.DataContext is MessageViewModel m
            && TaggedAncestor(e.OriginalSource as DependencyObject, "media", "document", "voice-play", "link-preview") == null && e.OriginalSource is not System.Windows.Documents.Run)
        {
            // Telegram Desktop: double-click a message to reply.
            _vm.Composer.StartReply(m);
            e.Handled = true;
        }
    }

    private async void Bubble_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_vm == null || (sender as FrameworkElement)?.DataContext is not MessageViewModel m) return;
        if (_vm.SelectionMode)
        {
            _vm.ToggleSelect(m);
            e.Handled = true;
            return;
        }
        var hit = TaggedAncestor(e.OriginalSource as DependencyObject, "media", "document", "voice-play", "link-preview");
        if (hit == null) return;
        e.Handled = true;
        switch (hit.Tag)
        {
            case "media" when hit.DataContext is MediaModel media:
                await OnMediaClick(m, media, hit);
                break;
            case "document" when hit.DataContext is DocumentModel doc:
                OpenDocument(doc);
                break;
            case "voice-play" when hit.DataContext is DocumentModel voice:
                VoicePlayer.Toggle(voice);
                break;
            case "link-preview" when m.LinkUrl != null:
                await LinkRouter.OpenAsync(m.LinkUrl, false);
                break;
        }
    }

    /// <summary>PDFs open in TeleSimple's viewer, audio plays inline, everything else opens with Windows.</summary>
    private static void OpenDocument(DocumentModel doc)
    {
        if (doc.File.IsBusy) { doc.File.Cancel(); return; }
        if (doc.IsAudio && VoicePlayer.CanPlay(doc.File.LocalPath)) { VoicePlayer.Toggle(doc); return; }
        if (doc.IsPdf && PdfPreview.IsAvailable)
        {
            if (doc.File.IsDownloaded && doc.File.LocalPath != null) { PdfViewer.Open(doc.File.LocalPath, doc.Name, doc.File); return; }
            void Ready(FileTransfer t)
            {
                t.Completed -= Ready;
                AppHost.Current.Post(() => { if (t.LocalPath != null) PdfViewer.Open(t.LocalPath, doc.Name, t); });
            }
            doc.File.Completed += Ready;
            doc.File.Download();
            return;
        }
        doc.File.OpenOrDownload();
    }

    private async Task OnMediaClick(MessageViewModel m, MediaModel media, FrameworkElement tile)
    {
        if (media.NeedsSpoilerCover) { media.SpoilerRevealed = true; return; }
        if (media.ImageFailed || (media.Image == null && media.Kind == MediaKind.Photo)) { await media.LoadNow(); return; }
        switch (media.Kind)
        {
            case MediaKind.Animation:
            case MediaKind.VideoNote:
                ToggleInline(media, tile);
                break;
            case MediaKind.Sticker:
                break;
            default:
                if (_vm != null) MediaViewer.Open(_vm, m, media);
                break;
        }
    }

    /// <summary>GIFs and round videos play inline, looping (muted for GIFs).</summary>
    private static void ToggleInline(MediaModel media, FrameworkElement tile)
    {
        var player = FindChild<MediaElement>(tile);
        if (player == null || media.Main == null) return;
        if (media.IsPlaying)
        {
            player.Stop();
            media.IsPlaying = false;
            return;
        }
        void Play()
        {
            if (media.Main.LocalPath == null) return;
            player.IsMuted = media.Kind == MediaKind.Animation;
            player.Source = new Uri(media.Main.LocalPath);
            player.MediaEnded -= Loop;
            player.MediaEnded += Loop;
            player.MediaFailed += (_, _) => { media.IsPlaying = false; MainViewModel.Notify("This video format can't be played here. Use Open to view it in another app.", true); };
            player.Play();
            media.IsPlaying = true;
        }
        void Loop(object? s, RoutedEventArgs e) { player.Position = TimeSpan.Zero; player.Play(); }
        if (media.Main.IsDownloaded) Play();
        else
        {
            void Done(FileTransfer f) { f.Completed -= Done; tile.Dispatcher.BeginInvoke(Play); }
            media.Main.Completed += Done;
            media.Main.Download();
        }
    }

    private static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var c = VisualTreeHelper.GetChild(parent, i);
            if (c is T t) return t;
            var r = FindChild<T>(c);
            if (r != null) return r;
        }
        return null;
    }

    private async void Bubble_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_vm == null || (sender as FrameworkElement)?.DataContext is not MessageViewModel m || m.IsService) return;
        e.Handled = true;
        var menu = await MessageMenu.BuildAsync(_vm, m, e.OriginalSource as DependencyObject);
        if (menu == null) return;
        menu.PlacementTarget = sender as UIElement;
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    private async void Avatar_Click(object sender, MouseButtonEventArgs e)
    {
        if (_vm == null || (sender as FrameworkElement)?.DataContext is not MessageViewModel m) return;
        e.Handled = true;
        switch (m.Message.SenderId)
        {
            case TdApi.MessageSender.MessageSenderUser u: await _vm.Shell.OpenUserAsync(u.UserId); break;
            case TdApi.MessageSender.MessageSenderChat c when c.ChatId != _vm.ChatId: await _vm.Shell.OpenChatAsync(c.ChatId); break;
        }
    }

    private void Reply_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is MessageViewModel m && _vm != null)
        {
            e.Handled = true;
            _vm.JumpToReplyCommand.Execute(m);
        }
    }

    private void Reaction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ReactionItem r } fe || _vm == null) return;
        var bubble = FindAncestorData<MessageViewModel>(fe);
        if (bubble != null) _vm.ToggleReactionCommand.Execute(new object[] { bubble, r });
    }

    private void PollOption_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: PollOptionModel o } fe || _vm == null) return;
        var bubble = FindAncestorData<MessageViewModel>(fe);
        if (bubble != null) _vm.VoteCommand.Execute(new object[] { bubble, o });
    }

    private void Retry_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is MessageViewModel m) _vm?.RetryCommand.Execute(m);
    }

    private async void OpenMap_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is MessageViewModel { MapUrl: { } url }) await LinkRouter.OpenAsync(url, false);
    }

    private async void OpenContact_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is MessageViewModel { ContactUserId: > 0 } m && _vm != null) await _vm.Shell.OpenUserAsync(m.ContactUserId);
    }

    private static T? FindAncestorData<T>(DependencyObject d) where T : class
    {
        DependencyObject? cur = d;
        while (cur != null)
        {
            if (cur is FrameworkElement { DataContext: T t }) return t;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return null;
    }

    // ---------------------------------------------------------------- header & bars

    private void Header_Click(object sender, MouseButtonEventArgs e) => _vm?.ToggleInfoCommand.Execute(null);

    private async void Pinned_Click(object sender, MouseButtonEventArgs e)
    {
        if (_vm != null) await _vm.OpenPinnedCommand.ExecuteAsync(null);
    }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        var shell = _vm.Shell;
        var session = _vm.Session;
        var chat = session.Cache.GetChat(_vm.ChatId);
        if (chat == null) return;
        var kind = _vm.Kind;
        var menu = new ContextMenu { PlacementTarget = MoreButton, Placement = PlacementMode.Bottom };
        menu.Items.Add(ShellView.Item(_vm.IsMuted ? "Unmute" : "Mute notifications", _vm.IsMuted ? Glyph.Volume : Glyph.Mute, () => _vm.ToggleMuteCommand.ExecuteAsync(null)));
        menu.Items.Add(ShellView.Item("Search", Glyph.Search, () => _vm.ToggleSearchCommand.Execute(null), "Ctrl+F"));
        menu.Items.Add(ShellView.Item("Select messages", Glyph.Select, () => { _vm.SelectionMode = true; }));
        if (CloudCompanion.Available && session.Platform == Core.Accounts.Platform.WhatsApp)
        {
            var current = _vm;
            menu.Items.Add(ShellView.Item("Scheduled messages & companion", Glyph.Clock, () => CompanionDialog.Show(current, false)));
        }
        if (_vm.HasScheduled) menu.Items.Add(ShellView.Item("Scheduled messages", Glyph.Clock, () => ScheduledWindow.Show(_vm)));
        menu.Items.Add(ShellView.Item("Export chat as text", Glyph.Save, () => ChatExport.ExportAsync(_vm)));
        menu.Items.Add(new Separator());
        if (kind is ChatKind.Private or ChatKind.Bot)
        {
            var blocked = chat.BlockList is TdApi.BlockList.BlockListMain;
            menu.Items.Add(ShellView.Item(blocked ? "Unblock user" : "Block user", Glyph.Block, () => shell.SetBlockedAsync(_vm.ChatId, !blocked)));
        }
        if (chat.CanBeReported) menu.Items.Add(ShellView.Item("Report", Glyph.Report, () => Reporting.ReportChatAsync(session, _vm.ChatId, [])));
        if (kind != ChatKind.Channel) menu.Items.Add(ShellView.Item("Clear history", Glyph.Delete, () => shell.ClearHistoryAsync(_vm.ChatId)));
        var leave = ShellView.Item(kind switch { ChatKind.Channel => "Leave channel", ChatKind.BasicGroup or ChatKind.Supergroup => "Leave group", _ => "Delete chat" },
            Glyph.Delete, () => shell.DeleteChatAsync(_vm.ChatId));
        leave.Style = (Style)FindResource("MenuItem.Danger");
        menu.Items.Add(leave);
        menu.IsOpen = true;
    }

    private void ChatSearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_vm == null) return;
        if (e.Key == Key.Enter)
        {
            if (Keyboard.Modifiers == ModifierKeys.Shift) _vm.SearchNewerCommand.Execute(null);
            else if (_vm.SearchStatus.Length > 0 && !_vm.SearchStatus.StartsWith("No", StringComparison.Ordinal)) _vm.SearchOlderCommand.Execute(null);
            else _vm.RunSearchCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _vm.ToggleSearchCommand.Execute(null);
            FocusComposer();
            e.Handled = true;
        }
    }

    // ---------------------------------------------------------------- composer

    private void Composer_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_vm == null) return;
        var composer = _vm.Composer;
        var mods = Keyboard.Modifiers;
        switch (e.Key)
        {
            case Key.Enter:
            {
                var send = composer.SendWithEnter ? mods == ModifierKeys.None : mods == ModifierKeys.Control;
                if (send)
                {
                    composer.SendCommand.Execute(null);
                    e.Handled = true;
                }
                else if (!composer.SendWithEnter && mods == ModifierKeys.None)
                {
                    // Enter inserts a newline when Ctrl+Enter sends.
                }
                else if (mods == ModifierKeys.Control && composer.SendWithEnter)
                {
                    InsertText(Environment.NewLine);
                    e.Handled = true;
                }
                break;
            }
            case Key.Escape:
                if (composer.HasContext) { composer.CancelContextCommand.Execute(null); e.Handled = true; }
                else if (_vm.SelectionMode) { _vm.ClearSelection(); e.Handled = true; }
                break;
            case Key.Up when mods == ModifierKeys.Control:
                composer.MoveReplyTarget(+1);
                e.Handled = true;
                break;
            case Key.Down when mods == ModifierKeys.Control:
                composer.MoveReplyTarget(-1);
                e.Handled = true;
                break;
            case Key.Up when mods == ModifierKeys.None && Composer.Text.Length == 0:
                _ = composer.EditLastAsync();
                e.Handled = true;
                break;
            case Key.V when mods == ModifierKeys.Control && (Clipboard.ContainsImage() || Clipboard.ContainsFileDropList()):
                _ = composer.TryPasteImageAsync();
                e.Handled = true;
                break;
            case Key.B when mods == ModifierKeys.Control: Wrap("**"); e.Handled = true; break;
            case Key.I when mods == ModifierKeys.Control: Wrap("__"); e.Handled = true; break;
            case Key.X when mods == (ModifierKeys.Control | ModifierKeys.Shift): Wrap("~~"); e.Handled = true; break;
            case Key.M when mods == (ModifierKeys.Control | ModifierKeys.Shift): Wrap("`"); e.Handled = true; break;
            case Key.P when mods == (ModifierKeys.Control | ModifierKeys.Shift): Wrap("||"); e.Handled = true; break;
            case Key.K when mods == ModifierKeys.Control && Composer.SelectionLength > 0:
            {
                var url = Dialogs.Prompt("Add link", "URL", "https://");
                if (!string.IsNullOrWhiteSpace(url)) Composer.SelectedText = $"[{Composer.SelectedText}]({url.Trim()})";
                e.Handled = true;
                break;
            }
        }
    }

    /// <summary>Wraps the selection with Telegram markdown markers (same shortcuts as Telegram Desktop).</summary>
    private void Wrap(string marker)
    {
        var start = Composer.SelectionStart;
        var sel = Composer.SelectedText;
        Composer.SelectedText = marker + sel + marker;
        Composer.SelectionStart = start + marker.Length;
        Composer.SelectionLength = sel.Length;
    }

    private void Attach_Click(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        var menu = new ContextMenu { PlacementTarget = AttachButton, Placement = PlacementMode.Top };
        menu.Items.Add(ShellView.Item("Photo or video", Glyph.Image, () => _vm.Composer.AttachMediaCommand.ExecuteAsync(null)));
        menu.Items.Add(ShellView.Item("File", Glyph.Document, () => _vm.Composer.AttachFileCommand.ExecuteAsync(null)));
        menu.IsOpen = true;
    }

    private void Emoji_Click(object sender, RoutedEventArgs e)
    {
        EmojiPopup.IsOpen = !EmojiPopup.IsOpen;
        if (!EmojiPopup.IsOpen) Composer.Focus();
    }

    private void Send_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (_vm == null || !_vm.Composer.HasText) return;
        e.Handled = true;
        if (_vm.Session.IsLinkedDevice)
        {
            if (!CloudCompanion.Available || _vm.Session.Platform != Core.Accounts.Platform.WhatsApp) return;
            var current = _vm;
            var cloud = new ContextMenu { PlacementTarget = SendButton, Placement = PlacementMode.Top };
            cloud.Items.Add(ShellView.Item("Schedule via companion", Glyph.Calendar, () => CompanionDialog.Show(current, true)));
            cloud.Items.Add(ShellView.Item("Scheduled messages", Glyph.Clock, () => CompanionDialog.Show(current, false)));
            cloud.IsOpen = true;
            return;
        }
        var c = _vm.Composer;
        var menu = new ContextMenu { PlacementTarget = SendButton, Placement = PlacementMode.Top };
        menu.Items.Add(ShellView.Item("Send without sound", Glyph.Mute, () => c.SendSilentCommand.ExecuteAsync(null)));
        menu.Items.Add(ShellView.Item("Schedule message", Glyph.Calendar, () => c.ScheduleCommand.ExecuteAsync(null)));
        if (_vm.Kind == ChatKind.Private) menu.Items.Add(ShellView.Item("Send when online", Glyph.Clock, () => c.SendWhenOnlineCommand.ExecuteAsync(null)));
        menu.IsOpen = true;
    }

    // ---------------------------------------------------------------- drag & drop

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) && _vm?.CanSend == true ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (_vm?.CanSend != true || e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        await _vm.Composer.SendFilesWithPreviewAsync(files, asFiles: false);
    }
}
