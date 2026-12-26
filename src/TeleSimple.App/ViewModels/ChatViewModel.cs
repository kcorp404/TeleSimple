using System.Collections.ObjectModel;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TdLib;
using TeleSimple.Core;
using TeleSimple.Core.Diagnostics;
using TeleSimple.Core.Telegram;
using TeleSimple.Core.WhatsApp;
using TeleSimple.Services;

namespace TeleSimple.ViewModels;

/// <summary>
/// An open conversation: header state, a paged window of history (newest at index 0 — the view
/// renders the list flipped), pinned bar, in-chat search, selection mode and the composer.
/// </summary>
public sealed partial class ChatViewModel : ObservableObject, IDisposable
{
    private const int PageSize = 50;
    private static readonly TimeSpan GroupWindow = TimeSpan.FromMinutes(5);

    private readonly TdSession _session;
    private readonly TypingTracker _typing;
    private readonly Dictionary<long, MessageViewModel> _byId = new();
    private readonly HashSet<long> _seen = new();
    private readonly DispatcherTimer _viewTimer;
    private bool _hasOlder = true;
    private bool _hasNewer;
    private bool _loadingOlder;
    private bool _loadingNewer;
    private bool _disposed;
    private List<TdApi.Message> _pinned = new();
    private int _pinnedIndex;
    private List<TdApi.Message> _searchResults = new();
    private int _searchIndex;
    private long _searchNextFrom;

    public long ChatId { get; }
    public ShellViewModel Shell { get; }
    public TdSession Session => _session;
    public AvatarModel Avatar { get; }
    public ComposerViewModel Composer { get; }
    public ObservableCollection<TimelineItem> Items { get; } = [];

    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _subtitle = "";
    [ObservableProperty] private bool _subtitleIsActive;
    [ObservableProperty] private bool _isOnline;
    [ObservableProperty] private bool _isVerified;
    [ObservableProperty] private bool _isSecret;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanVideoCall))] private bool _canCall;
    public bool CanVideoCall => CanCall && !IsGroupChat;
    [ObservableProperty] private bool _isForum;
    [ObservableProperty] private string? _topicTitle;

    /// <summary>Forum supergroups: pick a topic to read and post in (Telegram's topic list).</summary>
    [RelayCommand]
    private async Task PickTopic()
    {
        IReadOnlyList<TdApi.ForumTopic> topics;
        try { topics = await _session.GetForumTopicsAsync(ChatId); }
        catch (TdRequestException ex) { MainViewModel.Notify(ex.Message, true); return; }
        var picked = Dialogs.PickTopic(topics, _session.OpenTopicOf(ChatId));
        if (picked == null) return;
        var (id, title) = picked.Value;
        _session.SetOpenTopic(ChatId, id);
        TopicTitle = id == 0 ? null : title;
        await LoadInitialAsync();
    }

    [RelayCommand]
    private async Task ClearTopic()
    {
        _session.SetOpenTopic(ChatId, 0);
        TopicTitle = null;
        await LoadInitialAsync();
    }
    [ObservableProperty] private bool _isMuted;
    [ObservableProperty] private ChatKind _kind;
    [ObservableProperty] private bool _canSend;
    [ObservableProperty] private bool _canJoin;
    [ObservableProperty] private bool _isReadOnlyChannel;
    [ObservableProperty] private string? _blockedReason;
    [ObservableProperty] private bool _isLoading = true;
    [ObservableProperty] private bool _isEmpty;
    [ObservableProperty] private bool _showScrollToBottom;
    [ObservableProperty] private int _unreadCount;
    [ObservableProperty] private int _unreadMentions;
    [ObservableProperty] private bool _selectionMode;
    [ObservableProperty] private int _selectedCount;
    [ObservableProperty] private string? _pinnedText;
    [ObservableProperty] private string? _pinnedLabel;
    [ObservableProperty] private bool _isSearchOpen;
    [ObservableProperty] private string _searchQuery = "";
    [ObservableProperty] private string _searchStatus = "";
    [ObservableProperty] private bool _hasScheduled;
    [ObservableProperty] private bool _isProtected;

    /// <summary>(item, highlight) — the view scrolls the item into view.</summary>
    public event Action<TimelineItem, bool>? ScrollToItemRequested;
    public event Action? ScrollToBottomRequested;
    public event Action? BottomInserted;

    public ChatViewModel(TdSession session, ShellViewModel shell, TypingTracker typing, long chatId)
    {
        _session = session;
        Shell = shell;
        _typing = typing;
        ChatId = chatId;
        var chat = session.Cache.GetChat(chatId) ?? throw new InvalidOperationException("Chat isn't loaded");
        Avatar = AvatarModel.ForChat(session, chat);
        Composer = new ComposerViewModel(session, this);
        if (session is WaSession account) account.CallAvailabilityChanged += OnCallAvailabilityChanged;
        RefreshHeader();

        var c = session.Cache;
        c.NewMessage += OnNewMessage;
        c.MessageSendSucceeded += OnSendSucceeded;
        c.MessageSendFailed += OnSendFailed;
        c.MessageContentChanged += OnContentChanged;
        c.MessageEdited += OnEdited;
        c.MessageInteractionChanged += OnInteraction;
        c.MessagePinnedChanged += OnPinned;
        c.MessagesDeleted += OnDeleted;
        if (session is Core.WhatsApp.WaSession wa) wa.OlderHistoryArrived += OnOlderHistoryArrived;
        c.ChatChanged += OnChatChanged;
        c.UserStatusChanged += OnUserStatus;
        c.UserChanged += OnUserStatus;
        c.SupergroupChanged += OnGroupChanged;
        c.BasicGroupChanged += OnGroupChanged;
        c.SecretChatChanged += OnSecretChanged;
        c.FullInfoChanged += OnFullInfo;
        typing.Changed += OnTyping;

        _viewTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(400) };
        _viewTimer.Tick += (_, _) => FlushViews();
        _viewTimer.Start();

        session.OpenChat(chatId);
        _ = LoadInitialAsync();
        _ = LoadPinnedAsync();
        _ = LoadFullInfoAsync();
    }

    private TdApi.Chat? Chat => _session.Cache.GetChat(ChatId);
    public bool IsGroupChat => ChatInfo.IsGroup(Kind);
    public MessageViewModel? FindLoaded(long messageId) => _byId.TryGetValue(messageId, out var vm) ? vm : null;

    // ---------------------------------------------------------------- header

    private void OnCallAvailabilityChanged() => AppHost.Current.Post(() => { if (!_disposed) RefreshHeader(); });

    private void RefreshHeader()
    {
        var chat = Chat;
        if (chat == null) return;
        var cache = _session.Cache;
        Kind = ChatInfo.KindOf(chat, cache);
        Title = ChatInfo.Title(chat, cache);
        IsVerified = ChatInfo.IsVerified(chat, cache);
        IsSecret = Kind == ChatKind.Secret;
        IsMuted = ChatInfo.IsMuted(chat, cache);
        IsProtected = chat.HasProtectedContent;
        UnreadCount = chat.UnreadCount;
        UnreadMentions = chat.UnreadMentionCount;
        HasScheduled = chat.HasScheduledMessages;
        CanSend = ChatInfo.CanSendMessages(chat, cache);
        CanJoin = ChatInfo.CanJoin(chat, cache);
        IsReadOnlyChannel = !CanSend && !CanJoin && Kind == ChatKind.Channel;
        BlockedReason = CanSend || CanJoin || IsReadOnlyChannel ? null : Kind switch
        {
            ChatKind.Secret => cache.GetSecretChat(((TdApi.ChatType.ChatTypeSecret)chat.Type).SecretChatId)?.State is TdApi.SecretChatState.SecretChatStatePending
                ? "Waiting for the other person to come online to start the secret chat…" : "This secret chat was closed.",
            _ when chat.BlockList is TdApi.BlockList.BlockListMain => "You blocked this user.",
            _ => "You can't send messages in this chat.",
        };
        var userId = ChatInfo.PrivateUserId(chat);
        IsOnline = userId != 0 && Kind != ChatKind.SavedMessages && ChatInfo.IsOnline(cache.GetUser(userId));
        IsForum = chat.Type is TdApi.ChatType.ChatTypeSupergroup sgt && cache.GetSupergroup(sgt.SupergroupId)?.IsForum == true;
        var direct = Kind == ChatKind.Private && userId != 0 && userId != cache.MyUserId;
        CanCall = _session is WaSession account
            ? account.SupportsCalls && (direct || IsGroupChat)
            : direct && CallManager.IsAvailable && cache.GetUser(userId)?.Type is TdApi.UserType.UserTypeRegular
                && cache.GetUserFullInfo(userId)?.CanBeCalled != false;
        RefreshSubtitle();
    }

    private void RefreshSubtitle()
    {
        var chat = Chat;
        if (chat == null) return;
        var typing = _typing.Describe(ChatId, IsGroupChat);
        if (typing != null)
        {
            Subtitle = typing;
            SubtitleIsActive = true;
            return;
        }
        Subtitle = ChatInfo.Subtitle(chat, _session.Cache, DateTimeOffset.Now);
        SubtitleIsActive = Subtitle == "online";
    }

    [RelayCommand]
    private Task Call() => Dial(false);

    [RelayCommand]
    private Task VideoCall() => Dial(true);

    private Task Dial(bool video)
    {
        if (!CanCall || _disposed || (video && !CanVideoCall)) return Task.CompletedTask;
        if (IsGroupChat && !Dialogs.Confirm("Start group voice call?", $"Ring members of {Title} on WhatsApp?", "Call group"))
            return Task.CompletedTask;
        if (_session.IsLinkedDevice) return Shell.WhatsAppCalls?.Dial(ChatId, video) ?? Task.CompletedTask;
        return CallManager.Current?.StartAsync(ChatInfo.PrivateUserId(Chat!), video) ?? Task.CompletedTask;
    }

    private async Task LoadFullInfoAsync()
    {
        try
        {
            switch (Chat?.Type)
            {
                case TdApi.ChatType.ChatTypeSupergroup s: await _session.GetSupergroupFullInfoAsync(s.SupergroupId); break;
                case TdApi.ChatType.ChatTypeBasicGroup b: await _session.GetBasicGroupFullInfoAsync(b.BasicGroupId); break;
                case TdApi.ChatType.ChatTypePrivate p: await _session.GetUserFullInfoAsync(p.UserId); break;
            }
            AppHost.Current.Post(RefreshSubtitle);
        }
        catch (TdRequestException ex)
        {
            Log.Debug("chat", $"full info unavailable: {ex.Code}");
        }
    }

    // ---------------------------------------------------------------- history paging

    private async Task LoadInitialAsync(long aroundMessageId = 0)
    {
        IsLoading = true;
        try
        {
            var chat = Chat;
            if (chat == null) return;
            ClearTimeline();
            long from = 0;
            var offset = 0;
            var anchorUnread = false;
            if (aroundMessageId != 0)
            {
                from = aroundMessageId;
                offset = -25;
            }
            else if (chat.UnreadCount > 0 && chat.LastReadInboxMessageId > 0 && chat.UnreadCount < 3000)
            {
                from = chat.LastReadInboxMessageId;
                offset = -Math.Min(chat.UnreadCount + 1, 40);
                anchorUnread = true;
            }

            var page = await TimelinePageAsync(from, offset);
            if (_disposed) return;
            var messages = page.ToList();
            // TDLib may answer from its local cache first with very few messages; keep paging.
            for (var i = 0; i < 4 && messages.Count < 30; i++)
            {
                var oldest = messages.Count > 0 ? messages.Min(m => m.Id) : 0;
                if (oldest == 0 && from == 0 && messages.Count > 0) break;
                var more = await TimelinePageAsync(oldest, 0);
                if (_disposed) return;
                var fresh = more.Where(m => messages.All(x => x.Id != m.Id)).ToList();
                if (fresh.Count == 0) { _hasOlder = more.Count > 0; break; }
                messages.AddRange(fresh);
            }

            InsertHistory(messages.OrderByDescending(m => m.Id).ToArray(), older: true);
            var newest = messages.Count > 0 ? messages.Max(m => m.Id) : 0;
            _hasNewer = (anchorUnread || aroundMessageId != 0) && chat.LastMessage != null && newest < chat.LastMessage.Id;

            TimelineItem? scrollTarget = null;
            if (anchorUnread)
            {
                scrollTarget = InsertUnreadSeparator(chat.LastReadInboxMessageId);
            }
            if (aroundMessageId != 0 && _byId.TryGetValue(aroundMessageId, out var target))
            {
                ScrollToItemRequested?.Invoke(target, true);
            }
            else if (scrollTarget != null)
            {
                ScrollToItemRequested?.Invoke(scrollTarget, false);
            }
            else
            {
                ScrollToBottomRequested?.Invoke();
            }
            IsEmpty = Items.Count == 0;
        }
        catch (TdRequestException ex)
        {
            MainViewModel.Notify("Couldn't load messages: " + ex.Message, isError: true);
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>WhatsApp's phone answered an older-history request: allow paging up again.</summary>
    private void OnOlderHistoryArrived(long chatId)
    {
        if (chatId != ChatId) return;
        AppHost.Current.Post(() =>
        {
            if (_disposed) return;
            _hasOlder = true;
            _ = LoadOlderAsync();
        });
    }

    private async Task<IReadOnlyList<TdApi.Message>> TimelinePageAsync(long from, int offset)
    {
        var page = await _session.GetHistoryAsync(ChatId, from, offset, PageSize);
        // An ordinary page overlaps the already loaded timeline at its anchor.
        // Only a jump into the middle of a chat needs both ends completed.
        return _session is WaSession wa ? await PhotoGallery.CompleteAsync(wa, page,
            includeNewer: offset < 0, includeOlder: offset > 1 - PageSize) : page;
    }

    public async Task LoadOlderAsync()
    {
        if (_loadingOlder || !_hasOlder || IsLoading) return;
        var oldest = OldestMessage();
        if (oldest == null) return;
        _loadingOlder = true;
        try
        {
            var page = await TimelinePageAsync(oldest.Messages.Min(m => m.Id), 0);
            if (_disposed) return;
            var fresh = page.Where(m => !_byId.ContainsKey(m.Id)).OrderByDescending(m => m.Id).ToList();
            if (fresh.Count == 0) _hasOlder = false;
            InsertHistory(fresh, older: true);
        }
        catch (TdRequestException ex)
        {
            Log.Warn("chat", "Loading older history failed", ex);
        }
        finally
        {
            _loadingOlder = false;
        }
    }

    public async Task LoadNewerAsync()
    {
        if (_loadingNewer || !_hasNewer || IsLoading) return;
        var newest = NewestMessage();
        if (newest == null) return;
        _loadingNewer = true;
        try
        {
            var newestId = newest.Messages.Max(m => m.Id);
            var page = await TimelinePageAsync(newestId, -(PageSize - 1));
            if (_disposed) return;
            var fresh = page.Where(m => m.Id > newestId && !_byId.ContainsKey(m.Id)).OrderBy(m => m.Id).ToList();
            if (fresh.Count == 0) _hasNewer = false;
            InsertHistory(fresh, older: false);
            var last = Chat?.LastMessage?.Id ?? 0;
            if (fresh.Count > 0 && fresh.Max(m => m.Id) >= last) _hasNewer = false;
        }
        catch (TdRequestException ex)
        {
            Log.Warn("chat", "Loading newer history failed", ex);
        }
        finally
        {
            _loadingNewer = false;
        }
    }

    [RelayCommand]
    public async Task ScrollToBottom()
    {
        if (_hasNewer)
        {
            await LoadInitialAsync();
            return;
        }
        ScrollToBottomRequested?.Invoke();
    }

    /// <summary>Opens the message (loading the history around it if needed) and highlights it.</summary>
    public async Task JumpToAsync(long messageId)
    {
        if (_byId.TryGetValue(messageId, out var vm))
        {
            ScrollToItemRequested?.Invoke(vm, true);
            return;
        }
        await LoadInitialAsync(messageId);
    }

    [RelayCommand]
    private async Task JumpToReply(MessageViewModel? vm)
    {
        if (vm?.ReplyToMessageId is > 0 and var id) await JumpToAsync(id);
    }

    [RelayCommand]
    private async Task JumpToUnreadMention()
    {
        try
        {
            var found = await _session.SendAsync(new TdApi.SearchChatMessages
            {
                ChatId = ChatId, Query = "", FromMessageId = 0, Offset = 0, Limit = 1,
                Filter = new TdApi.SearchMessagesFilter.SearchMessagesFilterUnreadMention(),
            });
            var target = found.Messages?.FirstOrDefault();
            if (target != null) await JumpToAsync(target.Id);
        }
        catch (TdRequestException ex)
        {
            MainViewModel.Notify(ex.Message, true);
        }
    }

    // ---------------------------------------------------------------- timeline maintenance

    private void ClearTimeline()
    {
        Items.Clear();
        _byId.Clear();
        _hasOlder = true;
        _hasNewer = false;
    }

    private MessageViewModel? NewestMessage() => Items.OfType<MessageViewModel>().FirstOrDefault();
    private MessageViewModel? OldestMessage() => Items.OfType<MessageViewModel>().LastOrDefault();

    private MessageViewModel Create(TdApi.Message m)
    {
        var vm = new MessageViewModel(_session, this, m);
        _byId[m.Id] = vm;
        return vm;
    }

    // Pages arrive in insertion order. Build the cover once for a whole run instead
    // of recreating it for every photo as we walk back through a long history.
    private void InsertHistory(IReadOnlyList<TdApi.Message> page, bool older)
    {
        for (var i = 0; i < page.Count; i++)
        {
            var first = page[i];
            if (_byId.ContainsKey(first.Id)) continue;
            if (older) AppendOlder(first);
            else InsertNewest(first, fromHistory: true);
            if (_session.Platform != Core.Accounts.Platform.WhatsApp) continue;

            var bubble = _byId[first.Id];
            List<TdApi.Message>? rest = null;
            while (i + 1 < page.Count && !_byId.ContainsKey(page[i + 1].Id) && PhotoGallery.CanJoin(page[i], page[i + 1]))
            {
                var next = page[++i];
                (rest ??= []).Add(next);
                _byId[next.Id] = bubble;
            }
            if (rest != null) bubble.AddGalleryPhotos(rest);
        }
    }

    /// <summary>Appends an older message at the end (top of the visual list), keeping date separators correct.</summary>
    private void AppendOlder(TdApi.Message m)
    {
        if (_byId.ContainsKey(m.Id)) return;
        var day = DateTimeOffset.FromUnixTimeSeconds(m.Date).LocalDateTime.Date;
        DateSeparatorItem? trailingSep = Items.Count > 0 ? Items[^1] as DateSeparatorItem : null;
        var lastMsg = OldestMessage();

        // Same album as the current oldest bubble → merge.
        if (lastMsg != null && CanMerge(lastMsg, m, older: true))
        {
            lastMsg.AddToAlbum(m);
            _byId[m.Id] = lastMsg;
            return;
        }

        if (trailingSep != null && trailingSep.Date == day) Items.RemoveAt(Items.Count - 1);
        var vm = Create(m);
        Items.Add(vm);
        Items.Add(trailingSep != null && trailingSep.Date == day ? trailingSep : new DateSeparatorItem(day));
        UpdateGroupingAround(Items.Count - 2);
    }

    private bool CanMerge(MessageViewModel bubble, TdApi.Message message, bool older) =>
        message.MediaAlbumId != 0 ? bubble.AlbumId == message.MediaAlbumId :
        _session.Platform == Core.Accounts.Platform.WhatsApp &&
        PhotoGallery.CanJoin(older ? bubble.Messages[0] : bubble.Messages[^1], message);

    /// <summary>Inserts a newer message at index 0 (bottom of the visual list).</summary>
    private void InsertNewest(TdApi.Message m, bool fromHistory = false)
    {
        if (_byId.ContainsKey(m.Id)) return;
        var day = DateTimeOffset.FromUnixTimeSeconds(m.Date).LocalDateTime.Date;
        var newest = NewestMessage();
        if (newest != null && CanMerge(newest, m, older: false))
        {
            newest.AddToAlbum(m);
            _byId[m.Id] = newest;
            if (!fromHistory && newest.IsGallery) GalleryExtended?.Invoke(newest, m.Id);
            return;
        }
        var insertAt = 0;
        if (newest == null || newest.LocalDate.Date != day)
        {
            Items.Insert(0, new DateSeparatorItem(day));
        }
        var vm = Create(m);
        Items.Insert(insertAt, vm);
        UpdateGroupingAround(0);
        IsEmpty = false;
        if (!fromHistory) BottomInserted?.Invoke();
    }

    private TimelineItem? InsertUnreadSeparator(long lastReadId)
    {
        // The separator sits just above (older side of) the first unread incoming message.
        var firstUnreadIndex = -1;
        for (var i = Items.Count - 1; i >= 0; i--)
            if (Items[i] is MessageViewModel vm && vm.Messages.Max(x => x.Id) > lastReadId && !vm.IsOutgoing) { firstUnreadIndex = i; break; }
        if (firstUnreadIndex < 0) return null;
        var sep = new UnreadSeparatorItem();
        Items.Insert(firstUnreadIndex + 1, sep);
        UpdateGroupingAround(firstUnreadIndex);
        return sep;
    }

    public void RemoveUnreadSeparator()
    {
        var sep = Items.OfType<UnreadSeparatorItem>().FirstOrDefault();
        if (sep == null) return;
        var i = Items.IndexOf(sep);
        Items.RemoveAt(i);
        UpdateGroupingAround(Math.Max(0, i - 1));
    }

    private void RemoveMessage(long id)
    {
        if (!_byId.TryGetValue(id, out var vm)) return;
        _byId.Remove(id);
        if (!vm.Remove(id)) return;
        var index = Items.IndexOf(vm);
        if (index < 0) return;
        Items.RemoveAt(index);
        // Drop a date separator that no longer has messages of its day below it.
        if (index < Items.Count && Items[index] is DateSeparatorItem sep)
        {
            var newerSameDay = index > 0 && Items[index - 1] is MessageViewModel n && n.LocalDate.Date == sep.Date;
            if (!newerSameDay) Items.RemoveAt(index);
        }
        UpdateGroupingAround(Math.Min(index, Items.Count - 1));
        IsEmpty = Items.Count == 0;
    }

    private void UpdateGroupingAround(int index)
    {
        for (var i = Math.Max(0, index - 1); i <= Math.Min(Items.Count - 1, index + 1); i++)
            if (Items[i] is MessageViewModel vm) UpdateGrouping(i, vm);
    }

    private void UpdateGrouping(int i, MessageViewModel vm)
    {
        var newer = i > 0 ? Items[i - 1] as MessageViewModel : null;
        var older = i + 1 < Items.Count ? Items[i + 1] as MessageViewModel : null;
        var groupEnd = newer == null || !SameGroup(vm, newer);
        var groupStart = older == null || !SameGroup(older, vm);
        vm.SetGrouping(groupStart, groupEnd, IsGroupChat);
    }

    private static bool SameGroup(MessageViewModel older, MessageViewModel newer) =>
        !older.IsService && !newer.IsService &&
        older.SenderKey == newer.SenderKey && older.IsOutgoing == newer.IsOutgoing &&
        newer.Message.Date - older.Message.Date < GroupWindow.TotalSeconds &&
        older.LocalDate.Date == newer.LocalDate.Date &&
        newer.Message.ForwardInfo == null == (older.Message.ForwardInfo == null);

    // ---------------------------------------------------------------- read tracking

    /// <summary>Called by the view when a bubble is realized on screen.</summary>
    public void MarkSeen(MessageViewModel vm)
    {
        vm.Realize();
        foreach (var m in vm.Messages) _seen.Add(m.Id);
    }

    public event Action<MessageViewModel, long>? GalleryExtended;
    public void MarkSeen(long messageId) => _seen.Add(messageId);

    private void FlushViews()
    {
        if (_seen.Count == 0 || !App.IsWindowActive) return;
        var ids = _seen.ToArray();
        _seen.Clear();
        _session.ViewMessages(ChatId, ids);
    }

    // ---------------------------------------------------------------- update handlers (TDLib thread → UI)

    private void OnNewMessage(TdApi.Message m)
    {
        if (m.ChatId != ChatId || m.SchedulingState != null) return;
        if (_session.OpenTopicOf(ChatId) is var topic and not 0 && (m.TopicId as TdApi.MessageTopic.MessageTopicForum)?.ForumTopicId != topic) return;
        AppHost.Current.Post(() =>
        {
            if (_disposed) return;
            _typing.OnMessageFrom(ChatId, m.SenderId);
            if (_hasNewer) return; // the user is browsing older history; "scroll to bottom" reloads
            if (m.IsOutgoing) RemoveUnreadSeparator();
            InsertNewest(m);
        });
    }

    private void OnSendSucceeded(TdApi.Message m, long oldId)
    {
        if (m.ChatId != ChatId) return;
        AppHost.Current.Post(() =>
        {
            if (!_byId.TryGetValue(oldId, out var vm)) return;
            _byId.Remove(oldId);
            vm.Replace(oldId, m);
            _byId[m.Id] = vm;
        });
    }

    private void OnSendFailed(TdApi.Message m, long oldId, TdApi.Error error)
    {
        if (m.ChatId != ChatId) return;
        AppHost.Current.Post(() =>
        {
            if (_byId.TryGetValue(oldId, out var vm))
            {
                _byId.Remove(oldId);
                vm.Replace(oldId, m);
                _byId[m.Id] = vm;
            }
            var text = TdErrors.Describe(error);
            if (!string.IsNullOrEmpty(text)) MainViewModel.Notify("Message not sent: " + text, isError: true);
        });
    }

    private void OnContentChanged(long chatId, long id, TdApi.MessageContent content)
    {
        if (chatId != ChatId) return;
        AppHost.Current.Post(() =>
        {
            var vm = FindLoaded(id);
            if (vm?.IsGallery == true && content is not TdApi.MessageContent.MessagePhoto)
                RemoveMessage(id);
            else vm?.UpdateContent(id, content);
        });
    }

    private void OnEdited(long chatId, long id, int editDate)
    {
        if (chatId != ChatId) return;
        AppHost.Current.Post(() => FindLoaded(id)?.UpdateEdited(id, editDate));
    }

    private void OnInteraction(long chatId, long id, TdApi.MessageInteractionInfo? info)
    {
        if (chatId != ChatId) return;
        AppHost.Current.Post(() => FindLoaded(id)?.UpdateInteraction(id, info));
    }

    private void OnPinned(long chatId, long id, bool pinned)
    {
        if (chatId != ChatId) return;
        AppHost.Current.Post(() =>
        {
            FindLoaded(id)?.SetPinned(id, pinned);
            _ = LoadPinnedAsync();
        });
    }

    private void OnDeleted(long chatId, long[] ids, bool permanent)
    {
        if (chatId != ChatId || !permanent) return;
        AppHost.Current.Post(() =>
        {
            foreach (var id in ids) RemoveMessage(id);
            if (_pinned.Any(p => ids.Contains(p.Id))) _ = LoadPinnedAsync();
        });
    }

    private void OnChatChanged(long chatId, ChatChange change)
    {
        if (chatId != ChatId) return;
        AppHost.Current.Post(() =>
        {
            if (_disposed) return;
            RefreshHeader();
            if (change.HasFlag(ChatChange.Photo) || change.HasFlag(ChatChange.Title)) { var c = Chat; if (c != null) Avatar.UpdateFromChat(_session, c); }
            if (change.HasFlag(ChatChange.Unread))
                foreach (var vm in Items.OfType<MessageViewModel>().Take(80)) vm.RefreshDelivery();
        });
    }

    private void OnUserStatus(long userId)
    {
        if (Chat is { } chat && ChatInfo.PrivateUserId(chat) == userId) AppHost.Current.Post(RefreshHeader);
    }

    private void OnGroupChanged(long id) => AppHost.Current.Post(() => { if (!_disposed) RefreshHeader(); });
    private void OnSecretChanged(int id) => AppHost.Current.Post(() => { if (!_disposed) RefreshHeader(); });
    private void OnFullInfo(string kind, long id) => AppHost.Current.Post(() => { if (!_disposed) RefreshSubtitle(); });

    private void OnTyping(long chatId)
    {
        if (chatId == ChatId) RefreshSubtitle();
    }

    // ---------------------------------------------------------------- pinned messages

    private async Task LoadPinnedAsync()
    {
        try
        {
            var pinned = await _session.GetPinnedMessagesAsync(ChatId);
            AppHost.Current.Post(() =>
            {
                _pinned = pinned.OrderByDescending(p => p.Id).ToList();
                _pinnedIndex = 0;
                UpdatePinnedBar();
            });
        }
        catch (TdRequestException)
        {
            AppHost.Current.Post(() => { _pinned.Clear(); UpdatePinnedBar(); });
        }
    }

    private void UpdatePinnedBar()
    {
        if (_pinned.Count == 0) { PinnedText = null; PinnedLabel = null; return; }
        _pinnedIndex = Math.Clamp(_pinnedIndex, 0, _pinned.Count - 1);
        var p = _pinned[_pinnedIndex];
        PinnedText = MessagePreview.OneLine(MessagePreview.Summary(p.Content));
        PinnedLabel = _pinned.Count > 1 ? $"Pinned message #{_pinned.Count - _pinnedIndex}" : "Pinned message";
    }

    [RelayCommand]
    private async Task OpenPinned()
    {
        if (_pinned.Count == 0) return;
        var target = _pinned[_pinnedIndex];
        // Telegram cycles to the previous pinned message on each click.
        _pinnedIndex = (_pinnedIndex + 1) % _pinned.Count;
        UpdatePinnedBar();
        await JumpToAsync(target.Id);
    }

    [RelayCommand]
    private async Task UnpinCurrent()
    {
        if (_pinned.Count == 0) return;
        var current = _pinned[Math.Clamp(_pinnedIndex == 0 ? 0 : _pinnedIndex - 1, 0, _pinned.Count - 1)];
        var chat = Chat;
        var canPin = chat != null && (Kind is ChatKind.Private or ChatKind.SavedMessages or ChatKind.Bot || ChatInfo.IsAdmin(chat, _session.Cache) || chat.Permissions?.CanPinMessages == true);
        if (!canPin)
        {
            PinnedText = null; // hide locally (as Telegram does for members who can't unpin)
            return;
        }
        if (!Dialogs.Confirm("Unpin message?", "Do you want to unpin this message?", "Unpin")) return;
        await MainViewModel.Try(() => _session.UnpinMessageAsync(ChatId, current.Id));
    }

    // ---------------------------------------------------------------- in-chat search

    [RelayCommand]
    private void ToggleSearch() => IsSearchOpen = !IsSearchOpen;

    partial void OnIsSearchOpenChanged(bool value)
    {
        if (!value) { SearchQuery = ""; SearchStatus = ""; _searchResults.Clear(); }
    }

    [RelayCommand]
    private async Task RunSearch()
    {
        var q = SearchQuery.Trim();
        if (q.Length == 0) { SearchStatus = ""; return; }
        try
        {
            var (msgs, next, total) = await _session.SearchChatAsync(ChatId, q, MediaFilter.All);
            _searchResults = msgs.ToList();
            _searchNextFrom = next;
            _searchIndex = 0;
            SearchStatus = total == 0 ? "No results" : $"1 of {total}";
            if (_searchResults.Count > 0) await JumpToAsync(_searchResults[0].Id);
        }
        catch (TdRequestException ex)
        {
            SearchStatus = ex.Message;
        }
    }

    [RelayCommand]
    private async Task SearchOlder()
    {
        if (_searchResults.Count == 0) return;
        if (_searchIndex + 1 >= _searchResults.Count && _searchNextFrom != 0)
        {
            var (msgs, next, _) = await _session.SearchChatAsync(ChatId, SearchQuery.Trim(), MediaFilter.All, _searchNextFrom);
            _searchResults.AddRange(msgs);
            _searchNextFrom = next;
        }
        if (_searchIndex + 1 >= _searchResults.Count) return;
        _searchIndex++;
        SearchStatus = $"{_searchIndex + 1} of {Math.Max(_searchResults.Count, _searchIndex + 1)}{(_searchNextFrom != 0 ? "+" : "")}";
        await JumpToAsync(_searchResults[_searchIndex].Id);
    }

    [RelayCommand]
    private async Task SearchNewer()
    {
        if (_searchIndex == 0 || _searchResults.Count == 0) return;
        _searchIndex--;
        SearchStatus = $"{_searchIndex + 1} of {_searchResults.Count}{(_searchNextFrom != 0 ? "+" : "")}";
        await JumpToAsync(_searchResults[_searchIndex].Id);
    }

    // ---------------------------------------------------------------- message actions

    public IEnumerable<MessageViewModel> Selected => Items.OfType<MessageViewModel>().Where(m => m.IsSelected);

    public void ToggleSelect(MessageViewModel vm)
    {
        if (vm.IsService) return;
        vm.IsSelected = !vm.IsSelected;
        SelectedCount = Selected.Count();
        SelectionMode = SelectedCount > 0;
    }

    [RelayCommand]
    public void ClearSelection()
    {
        foreach (var vm in Selected.ToList()) vm.IsSelected = false;
        SelectedCount = 0;
        SelectionMode = false;
    }

    [RelayCommand]
    private void CopySelected()
    {
        var sb = new StringBuilder();
        foreach (var vm in Selected.OrderBy(v => v.Id))
        {
            var who = vm.IsOutgoing ? "You" : vm.SenderName;
            sb.Append('[').Append(vm.LocalDate.ToString("g", System.Globalization.CultureInfo.CurrentCulture)).Append("] ")
              .Append(who).Append(": ").AppendLine(vm.PlainText());
        }
        Clipboard.SetText(sb.ToString().TrimEnd());
        ClearSelection();
        MainViewModel.Notify("Messages copied");
    }

    [RelayCommand]
    private async Task ForwardSelected()
    {
        var ids = Selected.SelectMany(v => v.Messages.Select(m => m.Id)).OrderBy(i => i).ToArray();
        if (ids.Length == 0) return;
        if (await Forwarding.ForwardAsync(_session, ChatId, ids)) ClearSelection();
    }

    [RelayCommand]
    private async Task DeleteSelected()
    {
        var ids = Selected.SelectMany(v => v.Messages.Select(m => m.Id)).ToArray();
        if (ids.Length == 0) return;
        if (await DeleteMessagesAsync(ids)) ClearSelection();
    }

    public async Task<bool> DeleteMessagesAsync(long[] ids)
    {
        var canRevoke = true;
        foreach (var id in ids.Take(100))
        {
            try
            {
                var p = await _session.GetMessagePropertiesAsync(ChatId, id);
                canRevoke &= p.CanBeDeletedForAllUsers;
            }
            catch (TdRequestException) { canRevoke = false; }
        }
        var other = Kind is ChatKind.Private or ChatKind.Secret ? Title : null;
        var title = ids.Length == 1 ? "Delete message?" : $"Delete {ids.Length} messages?";
        var revokeText = canRevoke && Kind != ChatKind.SavedMessages ? (other != null ? $"Also delete for {other}" : "Delete for everyone") : null;
        var body = _session.IsLinkedDevice
            ? (revokeText != null ? "Without “Delete for everyone” it's deleted only for you (on your phone too)." : "It's deleted for you, on your phone too.")
            : "This can't be undone.";
        var (ok, revoke) = Dialogs.ConfirmWithOption(title, body, "Delete", revokeText, defaultOption: true);
        if (!ok) return false;
        return await MainViewModel.Try(() => _session.DeleteMessagesAsync(ChatId, ids, revoke && canRevoke));
    }

    [RelayCommand]
    private async Task ToggleReaction(object? parameter)
    {
        if (parameter is not object[] { Length: 2 } args || args[0] is not MessageViewModel vm || args[1] is not ReactionItem r) return;
        if (r.IsChosen) await MainViewModel.Try(() => _session.RemoveReactionAsync(ChatId, vm.Id, r.Type));
        else if (r.Type is TdApi.ReactionType.ReactionTypeEmoji e) await MainViewModel.Try(() => _session.AddReactionAsync(ChatId, vm.Id, e.Emoji));
    }

    public Task React(MessageViewModel vm, string emoji)
    {
        var key = EmojiCatalog.Normalize(emoji);
        var chosen = vm.Reactions.FirstOrDefault(r => r.IsChosen && EmojiCatalog.Normalize(r.Emoji) == key);
        return chosen != null
            ? MainViewModel.Try(() => _session.RemoveReactionAsync(ChatId, vm.Id, chosen.Type))
            : MainViewModel.Try(() => _session.AddReactionAsync(ChatId, vm.Id, emoji));
    }

    [RelayCommand]
    private async Task Vote(object? parameter)
    {
        if (parameter is not object[] { Length: 2 } args || args[0] is not MessageViewModel vm || args[1] is not PollOptionModel o) return;
        await MainViewModel.Try(() => _session.VotePollAsync(ChatId, vm.Id, [o.Index]));
    }

    [RelayCommand]
    private async Task RetractVote(MessageViewModel? vm)
    {
        if (vm != null) await MainViewModel.Try(() => _session.VotePollAsync(ChatId, vm.Id, []));
    }

    [RelayCommand]
    private async Task Retry(MessageViewModel? vm)
    {
        if (vm == null) return;
        await MainViewModel.Try(() => _session.ResendMessagesAsync(ChatId, vm.Messages.Select(m => m.Id).ToArray()));
    }

    [RelayCommand]
    private async Task Join()
    {
        await MainViewModel.Try(async () =>
        {
            var result = await _session.JoinChatAsync(ChatId);
            if (result is TdApi.ChatJoinResult.ChatJoinResultRequestSent) MainViewModel.Notify("Join request sent. An admin needs to approve it.");
        });
    }

    [RelayCommand]
    private async Task ToggleMute() =>
        await MainViewModel.Try(() => _session.SetMuteAsync(ChatId, IsMuted ? 0 : TdSession.MuteForever));

    [RelayCommand] private void ToggleInfo() => Shell.IsInfoOpen = !Shell.IsInfoOpen;

    // ---------------------------------------------------------------- lifecycle

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _viewTimer.Stop();
        FlushViews();
        Composer.Dispose();
        var c = _session.Cache;
        c.NewMessage -= OnNewMessage;
        c.MessageSendSucceeded -= OnSendSucceeded;
        c.MessageSendFailed -= OnSendFailed;
        c.MessageContentChanged -= OnContentChanged;
        c.MessageEdited -= OnEdited;
        c.MessageInteractionChanged -= OnInteraction;
        c.MessagePinnedChanged -= OnPinned;
        c.MessagesDeleted -= OnDeleted;
        if (_session is WaSession account) account.CallAvailabilityChanged -= OnCallAvailabilityChanged;
        if (_session is Core.WhatsApp.WaSession wa) wa.OlderHistoryArrived -= OnOlderHistoryArrived;
        c.ChatChanged -= OnChatChanged;
        c.UserStatusChanged -= OnUserStatus;
        c.UserChanged -= OnUserStatus;
        c.SupergroupChanged -= OnGroupChanged;
        c.BasicGroupChanged -= OnGroupChanged;
        c.SecretChatChanged -= OnSecretChanged;
        c.FullInfoChanged -= OnFullInfo;
        _typing.Changed -= OnTyping;
        _session.CloseChat(ChatId);
        _session.SetOpenTopic(ChatId, 0);
    }
}
