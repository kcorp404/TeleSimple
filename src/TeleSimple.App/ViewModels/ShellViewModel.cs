using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TdLib;
using TeleSimple.Controls;
using TeleSimple.Core;
using TeleSimple.Core.Accounts;
using TeleSimple.Core.Telegram;
using TeleSimple.Services;

namespace TeleSimple.ViewModels;

public enum ListMode { Chats, Contacts, Calls }

public sealed partial class RailItem : ObservableObject
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public required string Glyph { get; init; }
    public string ListKey { get; init; } = ChatListKey.Main;
    public ChatFilter Filter { get; init; }
    public ListMode Mode { get; init; } = ListMode.Chats;
    public bool IsAction { get; init; }
    public string? PathData { get; init; }
    public bool HasPath => PathData != null;
    [ObservableProperty] private int _unread;
    [ObservableProperty] private bool _isSelected;
    public bool HasUnread => Unread > 0;
    partial void OnUnreadChanged(int value) => OnPropertyChanged(nameof(HasUnread));
}

public sealed class SearchResultItem
{
    public required string Kind { get; init; }   // "chat" | "public" | "contact" | "message"
    public long ChatId { get; init; }
    public long UserId { get; init; }
    public long MessageId { get; init; }
    public required string Title { get; init; }
    public string? Subtitle { get; init; }
    public string? Stamp { get; init; }
    public AvatarModel? Avatar { get; init; }
}

public sealed class ContactItem
{
    public required long UserId { get; init; }
    public required string Name { get; init; }
    public required string Status { get; init; }
    public bool IsOnline { get; init; }
    public required AvatarModel Avatar { get; init; }
}

public sealed class CallItem
{
    public required long ChatId { get; init; }
    public required string Title { get; init; }
    public required string Detail { get; init; }
    public required string Stamp { get; init; }
    public bool IsMissed { get; init; }
    public bool IsOutgoing { get; init; }
    public required AvatarModel Avatar { get; init; }
}

public sealed class AccountItem
{
    public required AccountInfo Info { get; init; }
    public bool IsActive { get; init; }
    public string Name => string.IsNullOrEmpty(Info.DisplayName) ? (Info.IsAuthorized ? "Account" : "Not signed in") : Info.DisplayName;
    public string PlatformName => Info.Platform switch { Platform.WhatsApp => "WhatsApp", Platform.Signal => "Signal", _ => "Telegram" };
}

/// <summary>The signed-in workspace: navigation rail, middle list column, open chat and side panels.</summary>
public sealed partial class ShellViewModel : ObservableObject, IDisposable
{
    private readonly TdSession _session;
    private readonly FileHub _files;
    private readonly CallManager? _calls;
    private readonly DispatcherTimer _searchTimer;
    private readonly DispatcherTimer _countsTimer;
    private CancellationTokenSource? _searchCts;

    public TdSession Session => _session;
    public TypingTracker Typing { get; }
    public ChatListViewModel ChatList { get; }
    public ObservableCollection<RailItem> RailTop { get; } = [];
    public ObservableCollection<RailItem> RailFolders { get; } = [];
    public ObservableCollection<RailItem> RailBottom { get; } = [];
    public ObservableCollection<SearchResultItem> SearchResults { get; } = [];
    public ObservableCollection<ContactItem> Contacts { get; } = [];
    public ObservableCollection<CallItem> Calls { get; } = [];
    public ObservableCollection<AccountItem> Accounts { get; } = [];

    [ObservableProperty] private RailItem? _selectedRail;
    [ObservableProperty] private ListMode _mode = ListMode.Chats;
    [ObservableProperty] private string _listTitle = "Chats";
    [ObservableProperty] private string _searchQuery = "";
    [ObservableProperty] private bool _isSearching;
    [ObservableProperty] private bool _searchBusy;
    [ObservableProperty] private ChatViewModel? _activeChat;
    [ObservableProperty] private SettingsViewModel? _settings;
    [ObservableProperty] private InfoViewModel? _info;
    [ObservableProperty] private bool _isInfoOpen;
    [ObservableProperty] private AvatarModel? _myAvatar;
    [ObservableProperty] private string _myName = "";
    [ObservableProperty] private int _totalUnread;
    [ObservableProperty] private bool _contactsLoading;

    public bool HasMainContent => ActiveChat != null || Settings != null;
    public bool IsLinkedDevice => _session.IsLinkedDevice;
    public string SavedTitle => _session.IsLinkedDevice ? "Message yourself" : "Saved Messages";
    public string EmptyHint => $"Ctrl+K to search · Ctrl+0 for {SavedTitle}";

    private RailItem? Rail(string key) => RailTop.Concat(RailBottom).FirstOrDefault(r => r.Key == key);

    public ShellViewModel(TdSession session)
    {
        _session = session;
        _files = new FileHub(session);
        FileHub.Current = _files;
        Typing = new TypingTracker(session);
        ChatList = new ChatListViewModel(session, Typing);
        ChatList.CountsChanged += ScheduleCounts;
        IsInfoOpen = AppHost.Current.Settings.Current.InfoPanelOpen;

        // WhatsApp has no channels in the chat list (newsletters live in Updates).
        var wa = session.IsLinkedDevice;
        RailTop.Add(new RailItem { Key = "all", Label = "All chats", Glyph = Glyph.Chat, Filter = ChatFilter.All });
        RailTop.Add(new RailItem { Key = "personal", Label = "Personal", Glyph = Glyph.Contact, Filter = ChatFilter.Personal });
        RailTop.Add(new RailItem { Key = "groups", Label = "Groups", Glyph = Glyph.People, Filter = ChatFilter.Groups });
        if (!wa) RailTop.Add(new RailItem { Key = "channels", Label = "Channels", Glyph = Glyph.Megaphone, Filter = ChatFilter.Channels });
        RailTop.Add(new RailItem { Key = "unread", Label = "Unread", Glyph = Glyph.Mail, Filter = ChatFilter.Unread });
        RailBottom.Add(new RailItem { Key = "saved", Label = wa ? "Message yourself" : "Saved", Glyph = "", PathData = Glyph.BookmarkPath, IsAction = true });
        RailBottom.Add(new RailItem { Key = "archive", Label = "Archive", Glyph = Glyph.Archive, ListKey = ChatListKey.Archive });
        RailBottom.Add(new RailItem { Key = "contacts", Label = "Contacts", Glyph = Glyph.Contact, Mode = ListMode.Contacts });
        RailBottom.Add(new RailItem { Key = "calls", Label = "Calls", Glyph = Glyph.Phone, Mode = ListMode.Calls });
        RailBottom.Add(new RailItem { Key = "settings", Label = "Settings", Glyph = Glyph.Settings, IsAction = true });

        session.Cache.FoldersChanged += () => AppHost.Current.Post(BuildFolders);
        session.Cache.UnreadCountsChanged += _ => ScheduleCounts();
        session.Cache.UserChanged += id => { if (id == session.Cache.MyUserId) AppHost.Current.Post(RefreshMe); };
        foreach (var r in RailTop.Concat(RailBottom)) HookRail(r);
        BuildFolders();
        RefreshMe();
        RefreshAccounts();

        _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _searchTimer.Tick += async (_, _) => { _searchTimer.Stop(); await RunSearchAsync(); };
        _countsTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(500) };
        _countsTimer.Tick += (_, _) => { _countsTimer.Stop(); RecomputeCounts(); };

        SelectRail(RailTop[0]);
        Notifications.Attach(this);
        if (!session.IsLinkedDevice) _calls = new CallManager(session);
    }

    private void RefreshMe()
    {
        var me = _session.Cache.GetUser(_session.Cache.MyUserId);
        if (me == null) return;
        MyName = ChatInfo.UserName(me);
        if (MyAvatar == null) MyAvatar = AvatarModel.ForUser(_session, me);
        else MyAvatar.UpdateFromUser(_session, me);
    }

    public void RefreshAccounts()
    {
        Accounts.Clear();
        foreach (var a in AppHost.Current.Accounts.Accounts)
            Accounts.Add(new AccountItem { Info = a, IsActive = a.Slot == _session.Slot });
    }

    private bool _selectingRail;

    private void HookRail(RailItem item) => item.PropertyChanged += (_, e) =>
    {
        if (e.PropertyName == nameof(RailItem.IsSelected) && item.IsSelected && !_selectingRail && item != SelectedRail)
            _ = SelectRail(item);
    };

    private void BuildFolders()
    {
        var selectedKey = SelectedRail?.Key;
        RailFolders.Clear();
        foreach (var f in _session.Cache.Folders)
        {
            var folderItem = new RailItem
            {
                Key = "folder:" + f.Id,
                Label = f.Name?.Text?.Text ?? "Folder",
                Glyph = Glyph.Folder,
                ListKey = ChatListKey.Folder(f.Id),
            };
            HookRail(folderItem);
            RailFolders.Add(folderItem);
        }
        if (selectedKey?.StartsWith("folder:", StringComparison.Ordinal) == true)
        {
            var again = RailFolders.FirstOrDefault(r => r.Key == selectedKey);
            if (again != null) { again.IsSelected = true; SelectedRail = again; }
            else SelectRail(RailTop[0]);
        }
        ScheduleCounts();
    }

    private void ScheduleCounts()
    {
        AppHost.Current.Post(() => { if (!_countsTimer.IsEnabled) _countsTimer.Start(); });
    }

    private void RecomputeCounts()
    {
        var cache = _session.Cache;
        var countMuted = AppHost.Current.Settings.Current.BadgeCountMutedChats;
        int personal = 0, groups = 0, channels = 0, unreadChats = 0;
        foreach (var id in cache.GetList(ChatListKey.Main).Snapshot())
        {
            var chat = cache.GetChat(id);
            if (chat == null) continue;
            var unread = chat.UnreadCount > 0 || chat.IsMarkedAsUnread;
            if (!unread || (!countMuted && ChatInfo.IsMuted(chat, cache))) continue;
            unreadChats++;
            var kind = ChatInfo.KindOf(chat, cache);
            if (ChatInfo.IsPersonal(kind)) personal++;
            else if (ChatInfo.IsGroup(kind)) groups++;
            else if (kind == ChatKind.Channel) channels++;
        }
        RailTop[0].Unread = unreadChats;
        RailTop[1].Unread = personal;
        RailTop[2].Unread = groups;
        if (Rail("channels") is { } ch) ch.Unread = channels;
        foreach (var f in RailFolders)
        {
            var u = cache.GetUnread(f.ListKey);
            f.Unread = countMuted ? u.UnreadChats : u.UnreadUnmutedChats;
        }
        var arch = cache.GetUnread(ChatListKey.Archive);
        if (Rail("archive") is { } ar) ar.Unread = arch.UnreadUnmutedChats;
        var main = cache.GetUnread(ChatListKey.Main);
        TotalUnread = countMuted ? main.UnreadChats : main.UnreadUnmutedChats;
        if (TotalUnread == 0 && unreadChats > 0) TotalUnread = unreadChats;
    }

    [RelayCommand]
    public async Task SelectRail(RailItem? item)
    {
        if (item == null) return;
        if (item.IsAction)
        {
            // Saved/Settings are actions, not list modes: keep the current list highlighted.
            _selectingRail = true;
            item.IsSelected = false;
            if (SelectedRail != null) { SelectedRail.IsSelected = false; SelectedRail.IsSelected = true; }
            _selectingRail = false;
            if (item.Key == "saved") await OpenSavedMessagesAsync();
            else OpenSettings();
            return;
        }
        _selectingRail = true;
        foreach (var r in RailTop.Concat(RailFolders).Concat(RailBottom)) r.IsSelected = r == item;
        _selectingRail = false;
        SelectedRail = item;
        Mode = item.Mode;
        SearchQuery = "";
        ListTitle = item.Key switch { "all" => "Chats", "archive" => "Archived chats", _ => item.Label };
        switch (item.Mode)
        {
            case ListMode.Chats:
                ChatList.SetSource(item.ListKey, item.Filter);
                break;
            case ListMode.Contacts:
                await LoadContactsAsync();
                break;
            case ListMode.Calls:
                await LoadCallsAsync();
                break;
        }
    }

    /// <summary>Ctrl+1..9 switches between the first rail entries (Telegram uses the same keys for folders).</summary>
    public void SelectRailByIndex(int index)
    {
        var all = RailTop.Concat(RailFolders).ToList();
        if (index >= 0 && index < all.Count) _ = SelectRail(all[index]);
    }

    // ---------------------------------------------------------------- opening chats

    [RelayCommand]
    public async Task OpenChat(long chatId) => await OpenChatAsync(chatId);

    public async Task OpenChatAsync(long chatId, long messageId = 0)
    {
        if (_session.Cache.GetChat(chatId) == null)
        {
            try { await _session.GetChatAsync(chatId); }
            catch (TdRequestException ex) { MainViewModel.Notify(ex.Message, true); return; }
        }
        Settings = null;
        if (ActiveChat?.ChatId == chatId)
        {
            if (messageId != 0) await ActiveChat.JumpToAsync(messageId);
            return;
        }
        ActiveChat?.Dispose();
        ActiveChat = new ChatViewModel(_session, this, Typing, chatId);
        ChatList.SelectedChatId = chatId;
        OnPropertyChanged(nameof(HasMainContent));
        Info?.Dispose();
        Info = IsInfoOpen ? new InfoViewModel(_session, this, chatId) : null;
        if (messageId != 0) await ActiveChat.JumpToAsync(messageId);
        Notifications.ClearForChat(chatId);
    }

    [RelayCommand]
    public void CloseChat()
    {
        ActiveChat?.Dispose();
        ActiveChat = null;
        ChatList.SelectedChatId = 0;
        Info?.Dispose();
        Info = null;
        OnPropertyChanged(nameof(HasMainContent));
    }

    partial void OnIsInfoOpenChanged(bool value)
    {
        AppHost.Current.Settings.Update(s => s.InfoPanelOpen = value);
        Info?.Dispose();
        Info = value && ActiveChat != null ? new InfoViewModel(_session, this, ActiveChat.ChatId) : null;
    }

    public async Task OpenSavedMessagesAsync()
    {
        try
        {
            var chat = await _session.CreatePrivateChatAsync(_session.Cache.MyUserId);
            await OpenChatAsync(chat.Id);
        }
        catch (TdRequestException ex)
        {
            MainViewModel.Notify(ex.Message, true);
        }
    }

    public async Task OpenUserAsync(long userId)
    {
        try
        {
            var chat = await _session.CreatePrivateChatAsync(userId);
            await OpenChatAsync(chat.Id);
        }
        catch (TdRequestException ex)
        {
            MainViewModel.Notify(ex.Message, true);
        }
    }

    [RelayCommand]
    public void OpenSettings()
    {
        Settings ??= new SettingsViewModel(_session, this);
        OnPropertyChanged(nameof(HasMainContent));
    }

    [RelayCommand]
    public void CloseSettings()
    {
        Settings?.Dispose();
        Settings = null;
        OnPropertyChanged(nameof(HasMainContent));
    }

    /// <summary>Handles t.me links, @mentions and tg:// links internally; returns false for ordinary URLs.</summary>
    public async Task<bool> TryOpenInternalLinkAsync(string url)
    {
        if (url.StartsWith('@'))
        {
            try { var chat = await _session.SearchPublicChatAsync(url); await OpenChatAsync(chat.Id); }
            catch (TdRequestException ex) { MainViewModel.Notify(ex.Message, true); }
            return true;
        }
        var lower = url.ToLowerInvariant();
        if (!(lower.StartsWith("tg:") || lower.Contains("t.me/") || lower.Contains("telegram.me/") || lower.Contains("telegram.dog/"))) return false;
        try
        {
            var type = await _session.ResolveLinkAsync(url);
            switch (type)
            {
                case TdApi.InternalLinkType.InternalLinkTypePublicChat p:
                {
                    var chat = await _session.SearchPublicChatAsync(p.ChatUsername);
                    await OpenChatAsync(chat.Id);
                    return true;
                }
                case TdApi.InternalLinkType.InternalLinkTypeMessage:
                {
                    var info = await _session.GetMessageLinkInfoAsync(url);
                    if (info.ChatId != 0) await OpenChatAsync(info.ChatId, info.Message?.Id ?? 0);
                    return true;
                }
                case TdApi.InternalLinkType.InternalLinkTypeChatInvite inv:
                {
                    var info = await _session.CheckInviteLinkAsync(inv.InviteLink);
                    if (info.ChatId != 0) { await OpenChatAsync(info.ChatId); return true; }
                    var kind = info.Type is TdApi.InviteLinkChatType.InviteLinkChatTypeChannel ? "channel" : "group";
                    if (Dialogs.Confirm($"Join {kind}?", $"{info.Title}\n{info.MemberCount} members", "Join"))
                    {
                        var res = await _session.JoinByInviteLinkAsync(inv.InviteLink);
                        if (res is TdApi.ChatJoinResult.ChatJoinResultSuccess ok) await OpenChatAsync(ok.ChatId);
                        else if (res is TdApi.ChatJoinResult.ChatJoinResultRequestSent) MainViewModel.Notify("Join request sent.");
                    }
                    return true;
                }
                case TdApi.InternalLinkType.InternalLinkTypeUserPhoneNumber ph:
                {
                    var user = await _session.SendAsync(new TdApi.SearchUserByPhoneNumber { PhoneNumber = ph.PhoneNumber, OnlyLocal = false });
                    await OpenUserAsync(user.Id);
                    return true;
                }
                default:
                    MainViewModel.Notify("This kind of Telegram link isn't supported in TeleSimple yet.", true);
                    return true;
            }
        }
        catch (TdRequestException ex)
        {
            MainViewModel.Notify(ex.Message, true);
            return true;
        }
    }

    // ---------------------------------------------------------------- search

    partial void OnSearchQueryChanged(string value)
    {
        IsSearching = value.Trim().Length > 0;
        _searchTimer.Stop();
        if (IsSearching) _searchTimer.Start();
        else { _searchCts?.Cancel(); SearchResults.Clear(); }
    }

    private async Task RunSearchAsync()
    {
        _searchCts?.Cancel();
        var cts = _searchCts = new CancellationTokenSource();
        var q = SearchQuery.Trim();
        if (q.Length == 0) return;
        SearchBusy = true;
        try
        {
            var r = await _session.SearchGlobalAsync(q, cts.Token);
            if (cts.IsCancellationRequested) return;
            var cache = _session.Cache;
            var items = new List<SearchResultItem>();
            var seenChats = new HashSet<long>();
            foreach (var id in r.Chats.Take(20))
            {
                var chat = cache.GetChat(id);
                if (chat == null || !seenChats.Add(id)) continue;
                items.Add(new SearchResultItem { Kind = "chat", ChatId = id, Title = ChatInfo.Title(chat, cache), Subtitle = ChatInfo.Subtitle(chat, cache, DateTimeOffset.Now), Avatar = AvatarModel.ForChat(_session, chat) });
            }
            foreach (var uid in r.Contacts.Take(10))
            {
                if (seenChats.Contains(uid)) continue;
                var u = cache.GetUser(uid);
                if (u == null) continue;
                items.Add(new SearchResultItem { Kind = "contact", UserId = uid, Title = ChatInfo.UserName(u), Subtitle = ChatInfo.PrimaryUsername(u.Usernames) is { } un ? "@" + un : ChatInfo.UserStatusText(u, DateTimeOffset.Now), Avatar = AvatarModel.ForUser(_session, u) });
            }
            foreach (var id in r.PublicChats.Take(10))
            {
                var chat = cache.GetChat(id);
                if (chat == null || !seenChats.Add(id)) continue;
                var username = chat.Type switch
                {
                    TdApi.ChatType.ChatTypeSupergroup s => ChatInfo.PrimaryUsername(cache.GetSupergroup(s.SupergroupId)?.Usernames),
                    TdApi.ChatType.ChatTypePrivate p => ChatInfo.PrimaryUsername(cache.GetUser(p.UserId)?.Usernames),
                    _ => null,
                };
                items.Add(new SearchResultItem { Kind = "public", ChatId = id, Title = ChatInfo.Title(chat, cache), Subtitle = username != null ? "@" + username : ChatInfo.Subtitle(chat, cache, DateTimeOffset.Now), Avatar = AvatarModel.ForChat(_session, chat) });
            }
            foreach (var m in r.Messages)
            {
                var chat = cache.GetChat(m.ChatId);
                if (chat == null) continue;
                items.Add(new SearchResultItem
                {
                    Kind = "message", ChatId = m.ChatId, MessageId = m.Id, Title = ChatInfo.Title(chat, cache),
                    Subtitle = MessagePreview.OneLine(MessagePreview.Summary(m.Content)),
                    Stamp = Formatting.ChatListStamp(DateTimeOffset.FromUnixTimeSeconds(m.Date), DateTimeOffset.Now),
                    Avatar = AvatarModel.ForChat(_session, chat),
                });
            }
            SearchResults.Clear();
            foreach (var i in items) SearchResults.Add(i);
        }
        catch (OperationCanceledException) { }
        catch (TdRequestException ex) { MainViewModel.Notify(ex.Message, true); }
        finally
        {
            if (cts == _searchCts) SearchBusy = false;
        }
    }

    [RelayCommand]
    private async Task OpenSearchResult(SearchResultItem? item)
    {
        if (item == null) return;
        if (item.Kind == "contact") await OpenUserAsync(item.UserId);
        else await OpenChatAsync(item.ChatId, item.MessageId);
        if (item.Kind != "message") SearchQuery = "";
    }

    // ---------------------------------------------------------------- contacts & calls

    private async Task LoadContactsAsync()
    {
        ContactsLoading = true;
        try
        {
            var ids = await _session.GetContactsAsync();
            var cache = _session.Cache;
            var now = DateTimeOffset.Now;
            var list = ids.Select(cache.GetUser).Where(u => u != null).Select(u => u!)
                .OrderByDescending(u => u.Status is TdApi.UserStatus.UserStatusOnline)
                .ThenByDescending(u => u.Status is TdApi.UserStatus.UserStatusOffline o ? o.WasOnline : 0)
                .ThenBy(ChatInfo.UserName)
                .Select(u => new ContactItem { UserId = u.Id, Name = ChatInfo.UserName(u), Status = ChatInfo.UserStatusText(u, now), IsOnline = ChatInfo.IsOnline(u), Avatar = AvatarModel.ForUser(_session, u) })
                .ToList();
            Contacts.Clear();
            foreach (var c in list) Contacts.Add(c);
        }
        catch (TdRequestException ex) { MainViewModel.Notify(ex.Message, true); }
        finally { ContactsLoading = false; }
    }

    private async Task LoadCallsAsync()
    {
        try
        {
            var calls = await _session.GetCallLogAsync();
            var cache = _session.Cache;
            Calls.Clear();
            foreach (var m in calls)
            {
                if (m.Content is not TdApi.MessageContent.MessageCall c) continue;
                var chat = cache.GetChat(m.ChatId);
                if (chat == null) continue;
                Calls.Add(new CallItem
                {
                    ChatId = m.ChatId, Title = ChatInfo.Title(chat, cache),
                    Detail = (m.IsOutgoing ? "Outgoing" : "Incoming") + " · " + MessagePreview.CallText(c),
                    Stamp = Formatting.ChatListStamp(DateTimeOffset.FromUnixTimeSeconds(m.Date), DateTimeOffset.Now),
                    IsMissed = c.DiscardReason is TdApi.CallDiscardReason.CallDiscardReasonMissed, IsOutgoing = m.IsOutgoing,
                    Avatar = AvatarModel.ForChat(_session, chat),
                });
            }
        }
        catch (TdRequestException ex) { MainViewModel.Notify(ex.Message, true); }
    }

    [RelayCommand] private async Task OpenContact(ContactItem? c) { if (c != null) await OpenUserAsync(c.UserId); }
    [RelayCommand] private async Task OpenCall(CallItem? c) { if (c != null) await OpenChatAsync(c.ChatId); }

    // ---------------------------------------------------------------- chat-level actions (context menu)

    public Task TogglePinAsync(ChatItemViewModel item) =>
        MainViewModel.Try(() => _session.SetPinnedAsync(ChatList.ListKey, item.ChatId, !item.IsPinned));

    public Task MuteAsync(long chatId, int seconds) => MainViewModel.Try(() => _session.SetMuteAsync(chatId, seconds));

    public Task MarkReadAsync(ChatItemViewModel item) =>
        item.ShowUnreadBadge ? MainViewModel.Try(() => _session.MarkChatReadAsync(item.ChatId)) : MainViewModel.Try(() => _session.MarkChatUnreadAsync(item.ChatId));

    public Task ArchiveAsync(long chatId, bool archive) =>
        MainViewModel.Try(() => _session.SetArchivedAsync(chatId, archive), archive ? "Chat archived" : "Chat moved to the main list");

    public async Task ClearHistoryAsync(long chatId)
    {
        var chat = _session.Cache.GetChat(chatId);
        if (chat == null) return;
        var kind = ChatInfo.KindOf(chat, _session.Cache);
        var option = chat.CanBeDeletedForAllUsers && kind is ChatKind.Private or ChatKind.Bot ? $"Also clear for {chat.Title}" : null;
        var body = _session.IsLinkedDevice
            ? $"Delete all messages in “{ChatInfo.Title(chat, _session.Cache)}”? This also clears the chat on your phone."
            : $"Delete all messages in “{ChatInfo.Title(chat, _session.Cache)}”? This can't be undone.";
        var (ok, revoke) = Dialogs.ConfirmWithOption("Clear history?", body, "Clear", option, false);
        if (ok) await MainViewModel.Try(() => _session.ClearHistoryAsync(chatId, revoke));
    }

    public async Task DeleteChatAsync(long chatId)
    {
        var chat = _session.Cache.GetChat(chatId);
        if (chat == null) return;
        var kind = ChatInfo.KindOf(chat, _session.Cache);
        var title = ChatInfo.Title(chat, _session.Cache);
        var (verb, body) = kind switch
        {
            _ when _session.IsLinkedDevice && ChatInfo.IsGroup(kind) => ("Leave group", $"Leave “{title}” and delete the chat? This also removes it from your phone."),
            _ when _session.IsLinkedDevice => ("Delete chat", $"Delete the chat with {title}? This also deletes it on your phone."),
            ChatKind.Channel => ("Leave channel", $"Leave “{title}”?"),
            ChatKind.BasicGroup or ChatKind.Supergroup => ("Leave group", $"Leave “{title}” and delete it from your chat list?"),
            _ => ("Delete chat", $"Delete the chat with {title}? This can't be undone."),
        };
        var option = chat.CanBeDeletedForAllUsers && kind is ChatKind.Private or ChatKind.Secret or ChatKind.Bot ? $"Also delete for {title}" : null;
        var (ok, revoke) = Dialogs.ConfirmWithOption(verb + "?", body, verb, option, false);
        if (!ok) return;
        if (ActiveChat?.ChatId == chatId) CloseChat();
        await MainViewModel.Try(() => _session.DeleteOrLeaveChatAsync(chatId, revoke));
    }

    public async Task SetBlockedAsync(long chatId, bool blocked)
    {
        var chat = _session.Cache.GetChat(chatId);
        if (chat == null) return;
        var userId = ChatInfo.PrivateUserId(chat);
        TdApi.MessageSender sender = userId != 0 ? new TdApi.MessageSender.MessageSenderUser { UserId = userId } : new TdApi.MessageSender.MessageSenderChat { ChatId = chatId };
        if (blocked && !Dialogs.Confirm("Block user?", $"Block {ChatInfo.Title(chat, _session.Cache)}? They won't be able to message you or call you.", "Block", danger: true)) return;
        await MainViewModel.Try(() => _session.SetBlockedAsync(sender, blocked), blocked ? "User blocked" : "User unblocked");
    }

    public Task AddToFolderAsync(long chatId, int folderId) =>
        MainViewModel.Try(() => _session.AddChatToFolderAsync(chatId, folderId), "Added to folder");

    // ---------------------------------------------------------------- new chats & accounts

    [RelayCommand]
    private async Task NewGroup()
    {
        var result = Dialogs.NewGroup(_session);
        if (result == null) return;
        await MainViewModel.Try(async () =>
        {
            var chat = await _session.CreateGroupAsync(result.Value.Title, result.Value.Members);
            await OpenChatAsync(chat.Id);
        });
    }

    [RelayCommand]
    private async Task NewChannel()
    {
        var title = Dialogs.Prompt("New channel", "Channel name", "");
        if (string.IsNullOrWhiteSpace(title)) return;
        var description = Dialogs.Prompt("New channel", "Description (optional)", "") ?? "";
        await MainViewModel.Try(async () =>
        {
            var chat = await _session.CreateChannelAsync(title.Trim(), description.Trim());
            await OpenChatAsync(chat.Id);
        });
    }

    [RelayCommand]
    private async Task NewSecretChat()
    {
        var userId = Dialogs.PickContact(_session, "New secret chat");
        if (userId == null) return;
        await MainViewModel.Try(async () =>
        {
            var chat = await _session.CreateSecretChatAsync(userId.Value);
            await OpenChatAsync(chat.Id);
        });
    }

    [RelayCommand]
    private async Task NewMessage()
    {
        var userId = Dialogs.PickContact(_session, "New message");
        if (userId != null) await OpenUserAsync(userId.Value);
    }

    /// <summary>WhatsApp: start a chat with any number, as "Message a number" does on the phone.</summary>
    [RelayCommand]
    private async Task MessageNumber()
    {
        var number = Dialogs.Prompt("Message a phone number", "Phone number with country code", "+");
        if (string.IsNullOrWhiteSpace(number)) return;
        await MainViewModel.Try(async () =>
        {
            var user = await _session.SendAsync(new TdApi.SearchUserByPhoneNumber { PhoneNumber = number, OnlyLocal = false });
            await OpenUserAsync(user.Id);
        });
    }

    [RelayCommand]
    private async Task SwitchAccount(AccountItem? a)
    {
        if (a == null || a.IsActive) return;
        await AppHost.Current.SwitchAccountAsync(a.Info.Slot);
    }

    [RelayCommand]
    private async Task AddAccount()
    {
        if (AppHost.Current.Accounts.Accounts.Count >= AccountRegistry.MaxAccounts)
        {
            MainViewModel.Notify($"TeleSimple supports up to {AccountRegistry.MaxAccounts} accounts.", true);
            return;
        }
        MainViewModel.Instance.ShowAddAccount();
        await Task.CompletedTask;
    }

    public void Dispose()
    {
        _searchCts?.Cancel();
        _searchTimer.Stop();
        _countsTimer.Stop();
        ActiveChat?.Dispose();
        Info?.Dispose();
        Settings?.Dispose();
        ChatList.Dispose();
        Typing.Dispose();
        Notifications.Detach();
        _calls?.Dispose();
        _files.Dispose();
        if (FileHub.Current == _files) FileHub.Current = null;
    }
}
