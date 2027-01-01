using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using TeleSimple.Controls;
using TeleSimple.Core.Telegram;
using TeleSimple.Services;
using TeleSimple.ViewModels;

namespace TeleSimple.Views;

public partial class ShellView : UserControl
{
    private ShellViewModel? _vm;
    private bool _syncingSelection;
    private Point _dragStart;
    private ChatItemViewModel? _dragItem;

    public ShellView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Attach(DataContext as ShellViewModel);
        SizeChanged += (_, _) => UpdateLayoutMode();
        Loaded += (_, _) =>
        {
            ShellCommands.FocusSearch = () => { SearchBox.Focus(); SearchBox.SelectAll(); };
            ShellCommands.MoveChat = MoveChat;
            var w = AppHost.Current.Settings.Current.ChatListWidth;
            if (w is >= 260 and <= 520) ListCol.Width = new GridLength(w);
            UpdateLayoutMode();
        };
    }

    private void Attach(ShellViewModel? vm)
    {
        if (_vm != null) _vm.PropertyChanged -= OnVmChanged;
        _vm = vm;
        if (vm != null) vm.PropertyChanged += OnVmChanged;
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ShellViewModel.ActiveChat):
            case nameof(ShellViewModel.Settings):
            case nameof(ShellViewModel.Info):
                SyncSelection();
                UpdateLayoutMode();
                break;
        }
    }

    private void SyncSelection()
    {
        if (_vm == null) return;
        _syncingSelection = true;
        ChatListBox.SelectedItem = _vm.ActiveChat == null ? null : _vm.ChatList.Find(_vm.ActiveChat.ChatId);
        _syncingSelection = false;
    }

    /// <summary>Adaptive layout: three columns when wide, single column with back navigation when narrow.</summary>
    private void UpdateLayoutMode()
    {
        if (_vm == null) return;
        var width = ActualWidth;
        var narrow = width < 720;
        RailCol.Width = new GridLength(width < 520 ? 0 : 76);
        var mainVisible = _vm.HasMainContent;
        if (narrow)
        {
            ListCol.MinWidth = 0;
            ListCol.Width = mainVisible ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            MainCol.Width = mainVisible ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            SplitCol.Width = new GridLength(0);
        }
        else
        {
            ListCol.MinWidth = 260;
            if (ListCol.Width.IsStar || ListCol.Width.Value < 260)
            {
                var w = AppHost.Current.Settings.Current.ChatListWidth;
                ListCol.Width = new GridLength(w is >= 260 and <= 520 ? w : 340);
            }
            MainCol.Width = new GridLength(1, GridUnitType.Star);
            SplitCol.Width = new GridLength(1);
        }
        // Profile panel docks when there is room, otherwise floats over the chat.
        if (width < 1060)
        {
            Grid.SetColumn(InfoPane, 3);
            InfoPane.HorizontalAlignment = HorizontalAlignment.Right;
            Panel.SetZIndex(InfoPane, 10);
            InfoPane.Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 24, ShadowDepth = 0, Opacity = 0.18 };
        }
        else
        {
            Grid.SetColumn(InfoPane, 4);
            InfoPane.HorizontalAlignment = HorizontalAlignment.Stretch;
            Panel.SetZIndex(InfoPane, 0);
            InfoPane.Effect = null;
        }
    }

    private void Splitter_DragCompleted(object sender, DragCompletedEventArgs e) =>
        AppHost.Current.Settings.Update(s => s.ChatListWidth = Math.Round(ListCol.ActualWidth));

    // ---------------------------------------------------------------- chat list interaction

    private async void ChatListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSelection || _vm == null) return;
        if (ChatListBox.SelectedItem is ChatItemViewModel item && _vm.ActiveChat?.ChatId != item.ChatId)
            await _vm.OpenChatAsync(item.ChatId);
    }

    private void MoveChat(int delta)
    {
        if (_vm == null || ChatListBox.Items.Count == 0) return;
        var index = ChatListBox.SelectedIndex;
        var next = Math.Clamp(index < 0 ? 0 : index + delta, 0, ChatListBox.Items.Count - 1);
        ChatListBox.SelectedIndex = next;
        ChatListBox.ScrollIntoView(ChatListBox.SelectedItem);
    }

    private async void ChatListBox_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_vm == null || e.VerticalChange <= 0 && e.ExtentHeightChange == 0) return;
        if (e.VerticalOffset + e.ViewportHeight > e.ExtentHeight - 300) await _vm.ChatList.LoadMoreAsync();
    }

    private static T? FindAncestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d != null && d is not T) d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return d as T;
    }

    private void ChatListBox_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var container = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
        if (_vm == null || container?.DataContext is not ChatItemViewModel item)
        {
            e.Handled = true;
            return;
        }
        var session = _vm.Session;
        var chat = session.Cache.GetChat(item.ChatId);
        if (chat == null) { e.Handled = true; return; }
        var kind = ChatInfo.KindOf(chat, session.Cache);
        var menu = ChatListBox.ContextMenu!;
        menu.Items.Clear();

        menu.Items.Add(Item(item.IsPinned ? "Unpin" : "Pin", item.IsPinned ? Glyph.Unpin : Glyph.Pin, () => _vm.TogglePinAsync(item)));
        if (item.IsMuted)
            menu.Items.Add(Item("Unmute", Glyph.Volume, () => _vm.MuteAsync(item.ChatId, 0)));
        {
            var mute = new MenuItem { Header = item.IsMuted ? "Change mute duration" : "Mute notifications", Tag = Glyph.Mute };
            mute.Items.Add(Item("For 1 hour", null, () => _vm.MuteAsync(item.ChatId, 3600)));
            mute.Items.Add(Item("For 8 hours", null, () => _vm.MuteAsync(item.ChatId, 8 * 3600)));
            mute.Items.Add(Item("For 2 days", null, () => _vm.MuteAsync(item.ChatId, 2 * 86400)));
            mute.Items.Add(Item("For 1 week", null, () => _vm.MuteAsync(item.ChatId, 7 * 86400)));
            mute.Items.Add(Item("Forever", null, () => _vm.MuteAsync(item.ChatId, TdSession.MuteForever)));
            menu.Items.Add(mute);
        }
        menu.Items.Add(Item(item.ShowUnreadBadge ? "Mark as read" : "Mark as unread", Glyph.Mail, () => _vm.MarkReadAsync(item)));
        if (kind != ChatKind.SavedMessages)
        {
            var archived = ChatInfo.IsArchived(chat);
            menu.Items.Add(Item(archived ? "Unarchive" : "Archive", Glyph.Archive, () => _vm.ArchiveAsync(item.ChatId, !archived)));
        }
        if (session.Cache.Folders.Count > 0)
        {
            var folders = new MenuItem { Header = "Add to folder", Tag = Glyph.Folder };
            foreach (var f in session.Cache.Folders)
            {
                var id = f.Id;
                folders.Items.Add(Item(f.Name?.Text?.Text ?? "Folder", null, () => _vm.AddToFolderAsync(item.ChatId, id)));
            }
            menu.Items.Add(folders);
        }
        menu.Items.Add(new Separator());
        if (kind is ChatKind.Private or ChatKind.Bot)
        {
            var blocked = chat.BlockList is TdLib.TdApi.BlockList.BlockListMain;
            menu.Items.Add(Item(blocked ? "Unblock user" : "Block user", Glyph.Block, () => _vm.SetBlockedAsync(item.ChatId, !blocked)));
        }
        if (kind is not ChatKind.Channel) menu.Items.Add(Item("Clear history", Glyph.Delete, () => _vm.ClearHistoryAsync(item.ChatId)));
        var leaveText = kind switch { ChatKind.Channel => "Leave channel", ChatKind.BasicGroup or ChatKind.Supergroup => "Leave group", _ => "Delete chat" };
        var leave = Item(leaveText, Glyph.Delete, () => _vm.DeleteChatAsync(item.ChatId));
        leave.Style = (Style)FindResource("MenuItem.Danger");
        menu.Items.Add(leave);
    }

    /// <summary>Plain string unless it holds emoji, which a menu's text can't draw in colour.</summary>
    private static object MenuHeader(string header)
    {
        if (!Core.EmojiCatalog.Split(header).Any(p => p.IsEmoji)) return header;
        var text = new TextBlock();
        RichText.SetPlain(text, header);
        System.Windows.Automation.AutomationProperties.SetName(text, header);
        return text;
    }

    public static MenuItem Item(string header, string? glyph, Func<Task> action, string? gesture = null)
    {
        var mi = new MenuItem { Header = MenuHeader(header), Tag = glyph ?? "", InputGestureText = gesture ?? "" };
        mi.Click += async (_, _) => await action();
        return mi;
    }

    public static MenuItem Item(string header, string? glyph, Action action, string? gesture = null)
    {
        var mi = new MenuItem { Header = MenuHeader(header), Tag = glyph ?? "", InputGestureText = gesture ?? "" };
        mi.Click += (_, _) => action();
        return mi;
    }

    // Drag-and-drop reordering of pinned chats (Telegram allows reordering pins only).
    private void ChatListBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(ChatListBox);
        _dragItem = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext as ChatItemViewModel;
    }

    private void ChatListBox_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragItem is not { IsPinned: true } item) return;
        var delta = e.GetPosition(ChatListBox) - _dragStart;
        if (Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance * 2) return;
        _dragItem = null;
        DragDrop.DoDragDrop(ChatListBox, new DataObject("telesimple/chat", item), DragDropEffects.Move);
    }

    private async void ChatListBox_Drop(object sender, DragEventArgs e)
    {
        if (_vm == null || e.Data.GetData("telesimple/chat") is not ChatItemViewModel dragged) return;
        var target = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext as ChatItemViewModel;
        if (target == null || target == dragged || !target.IsPinned) return;
        var original = _vm.ChatList.PinnedIds().ToList();
        var movingDown = original.IndexOf(dragged.ChatId) < original.IndexOf(target.ChatId);
        var order = original.Where(id => id != dragged.ChatId).ToList();
        var at = order.IndexOf(target.ChatId);
        order.Insert(movingDown ? at + 1 : at, dragged.ChatId);
        await MainViewModel.Try(() => _vm.Session.ReorderPinnedAsync(_vm.ChatList.ListKey, order.ToArray()));
    }

    // ---------------------------------------------------------------- other lists

    private async void Contacts_Click(object sender, MouseButtonEventArgs e)
    {
        if (_vm != null && ContactsList.SelectedItem is ContactItem c) await _vm.OpenUserAsync(c.UserId);
    }

    private async void Calls_Click(object sender, MouseButtonEventArgs e)
    {
        if (_vm != null && CallsList.SelectedItem is CallItem c) await _vm.OpenChatAsync(c.ChatId);
    }

    private void SearchList_Click(object sender, MouseButtonEventArgs e)
    {
        if (_vm != null && SearchList.SelectedItem is SearchResultItem r) _vm.OpenSearchResultCommand.Execute(r);
    }

    private void SearchList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _vm != null && SearchList.SelectedItem is SearchResultItem r) { _vm.OpenSearchResultCommand.Execute(r); e.Handled = true; }
        if (e.Key == Key.Escape) { SearchBox.Focus(); e.Handled = true; }
    }

    private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_vm == null) return;
        switch (e.Key)
        {
            case Key.Escape:
                _vm.SearchQuery = "";
                e.Handled = true;
                break;
            case Key.Down when _vm.IsSearching && SearchList.Items.Count > 0:
                SearchList.SelectedIndex = 0;
                (SearchList.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem)?.Focus();
                e.Handled = true;
                break;
            case Key.Down when !_vm.IsSearching:
                MoveChat(1);
                e.Handled = true;
                break;
            case Key.Enter when _vm.IsSearching && SearchList.Items.Count > 0:
                _vm.OpenSearchResultCommand.Execute(SearchList.Items[0]);
                e.Handled = true;
                break;
        }
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        if (_vm != null) _vm.SearchQuery = "";
    }

    /// <summary>Re-clicking an already selected action item (Saved/Settings) must still act.</summary>
    private void RailItem_Click(object sender, RoutedEventArgs e)
    {
        if (_vm != null && (sender as FrameworkElement)?.DataContext is RailItem { IsAction: true } item) _ = _vm.SelectRail(item);
    }

    // ---------------------------------------------------------------- menus

    private void ComposeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        var menu = new ContextMenu { PlacementTarget = ComposeButton, Placement = PlacementMode.Bottom };
        menu.Items.Add(Item("New message", Glyph.Edit, () => _vm.NewMessageCommand.Execute(null)));
        if (_vm.IsLinkedDevice)
        {
            // WhatsApp has no channels or secret chats (every chat is end-to-end encrypted).
            menu.Items.Add(Item("Message a phone number", Glyph.Phone, () => _vm.MessageNumberCommand.Execute(null)));
            menu.Items.Add(Item("New group", Glyph.People, () => _vm.NewGroupCommand.Execute(null)));
        }
        else
        {
            menu.Items.Add(Item("New group", Glyph.People, () => _vm.NewGroupCommand.Execute(null)));
            menu.Items.Add(Item("New channel", Glyph.Megaphone, () => _vm.NewChannelCommand.Execute(null)));
            menu.Items.Add(Item("New secret chat", Glyph.Lock, () => _vm.NewSecretChatCommand.Execute(null)));
        }
        menu.IsOpen = true;
    }

    private void AccountButton_Click(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        _vm.RefreshAccounts();
        var menu = new ContextMenu { PlacementTarget = AccountButton, Placement = PlacementMode.Right };
        foreach (var a in _vm.Accounts)
        {
            // The network is shown quietly on the right, like a shortcut hint.
            var mi = Item(a.Name, Glyph.Contact, () => _vm.SwitchAccountCommand.Execute(a), a.PlatformName);
            mi.IsChecked = a.IsActive;
            menu.Items.Add(mi);
        }
        menu.Items.Add(Item("Add account", Glyph.Add, () => _vm.AddAccountCommand.Execute(null)));
        menu.Items.Add(new Separator());
        var saved = Item(_vm.SavedTitle, null, () => _vm.OpenSavedMessagesAsync(), "Ctrl+0");
        saved.Icon = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(Glyph.BookmarkPath), Stretch = Stretch.Uniform, Width = 11, Height = 13,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
        };
        ((System.Windows.Shapes.Path)saved.Icon).SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "Text.Secondary");
        ((System.Windows.Shapes.Path)saved.Icon).StrokeThickness = 1.4;
        menu.Items.Add(saved);
        menu.Items.Add(Item("Settings", Glyph.Settings, () => _vm.OpenSettings(), "Ctrl+,"));
        menu.IsOpen = true;
    }
}
