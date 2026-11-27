using System.Collections.Concurrent;
using TdLib;
using TeleSimple.Core.Diagnostics;

namespace TeleSimple.Core.Telegram;

[Flags]
public enum ChatChange
{
    None = 0,
    Title = 1,
    Photo = 2,
    LastMessage = 4,
    Unread = 8,
    Notifications = 16,
    Draft = 32,
    Positions = 64,
    Permissions = 128,
    Action = 256,
    Other = 512,
    All = ~0,
}

public sealed record ChatActionEvent(long ChatId, TdApi.MessageSender Sender, TdApi.ChatAction Action);
public sealed record UnreadCounts(int UnreadChats, int UnreadUnmutedChats, int UnreadMessages, int UnreadUnmutedMessages);

/// <summary>
/// In-memory mirror of the TDLib objects the UI needs, maintained purely from updates
/// (TDLib guarantees an object's update arrives before any reference to it).
/// All handlers run on the TDLib receive thread and must stay short.
/// </summary>
public sealed class TdCache
{
    private readonly ConcurrentDictionary<long, TdApi.Chat> _chats = new();
    private readonly ConcurrentDictionary<long, TdApi.User> _users = new();
    private readonly ConcurrentDictionary<long, TdApi.BasicGroup> _basicGroups = new();
    private readonly ConcurrentDictionary<long, TdApi.Supergroup> _supergroups = new();
    private readonly ConcurrentDictionary<int, TdApi.SecretChat> _secretChats = new();
    private readonly ConcurrentDictionary<long, TdApi.UserFullInfo> _userFull = new();
    private readonly ConcurrentDictionary<long, TdApi.SupergroupFullInfo> _supergroupFull = new();
    private readonly ConcurrentDictionary<long, TdApi.BasicGroupFullInfo> _basicGroupFull = new();
    private readonly ConcurrentDictionary<int, TdApi.File> _files = new();
    private readonly ConcurrentDictionary<string, ChatOrderIndex> _lists = new();
    private readonly ConcurrentDictionary<string, UnreadCounts> _unread = new();
    private readonly ConcurrentDictionary<string, TdApi.OptionValue> _options = new();
    private readonly ConcurrentDictionary<long, int> _onlineMemberCounts = new();
    private readonly ConcurrentDictionary<string, TdApi.ScopeNotificationSettings> _scopeSettings = new();
    private volatile TdApi.ChatFolderInfo[] _folders = [];

    public TdApi.ConnectionState ConnectionState { get; private set; } = new TdApi.ConnectionState.ConnectionStateConnecting();
    /// <summary>Set by WhatsApp sessions so display helpers can use WhatsApp's wording.</summary>
    public bool IsLinkedDevice { get; set; }
    public long MyUserId => GetOptionInteger("my_id");
    public int MainListFolderPosition { get; private set; }

    // ---- events (raised on the TDLib thread) ----
    public event Action<long, ChatChange>? ChatChanged;
    public event Action<string, long>? ChatOrderChanged;
    public event Action<long>? UserChanged;
    public event Action<long>? UserStatusChanged;
    public event Action<long>? BasicGroupChanged;
    public event Action<long>? SupergroupChanged;
    public event Action<int>? SecretChatChanged;
    public event Action<string, long>? FullInfoChanged; // ("user"|"supergroup"|"basicgroup", id)
    public event Action<TdApi.Message>? NewMessage;
    public event Action<TdApi.Message, long>? MessageSendSucceeded;
    public event Action<TdApi.Message, long, TdApi.Error>? MessageSendFailed;
    public event Action<long, long, TdApi.MessageContent>? MessageContentChanged;
    public event Action<long, long, int>? MessageEdited;
    public event Action<long, long, TdApi.MessageInteractionInfo?>? MessageInteractionChanged;
    public event Action<long, long, bool>? MessagePinnedChanged;
    public event Action<long, long[], bool>? MessagesDeleted;
    public event Action<ChatActionEvent>? ChatActionReceived;
    public event Action<TdApi.File>? FileChanged;
    public event Action<TdApi.ConnectionState>? ConnectionStateChanged;
    public event Action? FoldersChanged;
    public event Action<string>? UnreadCountsChanged;
    public event Action<TdApi.Update.UpdateNotificationGroup>? NotificationGroupUpdated;
    public event Action<TdApi.Update.UpdateActiveNotifications>? ActiveNotificationsReceived;
    public event Action<string>? OptionChanged;
    public event Action<TdApi.Update.UpdateServiceNotification>? ServiceNotification;
    public event Action<TdApi.Update.UpdateTermsOfService>? TermsOfServiceUpdated;
    public event Action<TdApi.Call>? CallUpdated;
    public event Action<int, byte[]>? CallSignalingReceived;

    // ---- accessors ----
    public TdApi.Chat? GetChat(long id) => _chats.TryGetValue(id, out var c) ? c : null;
    public TdApi.User? GetUser(long id) => _users.TryGetValue(id, out var u) ? u : null;
    public TdApi.BasicGroup? GetBasicGroup(long id) => _basicGroups.TryGetValue(id, out var g) ? g : null;
    public TdApi.Supergroup? GetSupergroup(long id) => _supergroups.TryGetValue(id, out var g) ? g : null;
    public TdApi.SecretChat? GetSecretChat(int id) => _secretChats.TryGetValue(id, out var s) ? s : null;
    public TdApi.UserFullInfo? GetUserFullInfo(long id) => _userFull.TryGetValue(id, out var f) ? f : null;
    public TdApi.SupergroupFullInfo? GetSupergroupFullInfo(long id) => _supergroupFull.TryGetValue(id, out var f) ? f : null;
    public TdApi.BasicGroupFullInfo? GetBasicGroupFullInfo(long id) => _basicGroupFull.TryGetValue(id, out var f) ? f : null;
    public TdApi.File? GetFile(int id) => _files.TryGetValue(id, out var f) ? f : null;
    public int GetOnlineMemberCount(long chatId) => _onlineMemberCounts.TryGetValue(chatId, out var c) ? c : 0;
    public IReadOnlyList<TdApi.ChatFolderInfo> Folders => _folders;
    public ChatOrderIndex GetList(string key) => _lists.GetOrAdd(key, _ => new ChatOrderIndex());
    public UnreadCounts GetUnread(string key) => _unread.TryGetValue(key, out var u) ? u : new UnreadCounts(0, 0, 0, 0);
    public IEnumerable<TdApi.Chat> AllChats => _chats.Values;
    public IEnumerable<TdApi.User> AllUsers => _users.Values;
    public TdApi.ScopeNotificationSettings? GetScopeSettings(string scope) => _scopeSettings.TryGetValue(scope, out var s) ? s : null;

    public long GetOptionInteger(string name) =>
        _options.TryGetValue(name, out var v) && v is TdApi.OptionValue.OptionValueInteger i ? i.Value : 0;
    public string? GetOptionString(string name) =>
        _options.TryGetValue(name, out var v) && v is TdApi.OptionValue.OptionValueString s ? s.Value : null;
    public bool GetOptionBool(string name) =>
        _options.TryGetValue(name, out var v) && v is TdApi.OptionValue.OptionValueBoolean b && b.Value;

    /// <summary>Registers objects returned directly from requests (e.g. searchPublicChat).</summary>
    public void Remember(TdApi.File? file)
    {
        if (file != null) _files[file.Id] = file;
    }

    public void Handle(TdApi.Update update)
    {
        try
        {
            Dispatch(update);
        }
        catch (Exception ex)
        {
            Log.Error("cache", $"Failed to apply {update.GetType().Name}", ex);
        }
    }

    private void Dispatch(TdApi.Update update)
    {
        switch (update)
        {
            case TdApi.Update.UpdateNewChat u:
            {
                var chat = u.Chat;
                lock (chat)
                {
                    _chats[chat.Id] = chat;
                    var positions = chat.Positions ?? [];
                    chat.Positions = [];
                    SetPositions(chat, positions);
                }
                ChatChanged?.Invoke(chat.Id, ChatChange.All);
                break;
            }
            case TdApi.Update.UpdateChatTitle u: MutateChat(u.ChatId, c => c.Title = u.Title, ChatChange.Title); break;
            case TdApi.Update.UpdateChatPhoto u: MutateChat(u.ChatId, c => c.Photo = u.Photo, ChatChange.Photo); break;
            case TdApi.Update.UpdateChatPermissions u: MutateChat(u.ChatId, c => c.Permissions = u.Permissions, ChatChange.Permissions); break;
            case TdApi.Update.UpdateChatLastMessage u:
                MutateChat(u.ChatId, c => { c.LastMessage = u.LastMessage; SetPositions(c, u.Positions ?? []); }, ChatChange.LastMessage | ChatChange.Positions);
                break;
            case TdApi.Update.UpdateChatPosition u:
                MutateChat(u.ChatId, c =>
                {
                    var list = c.Positions?.ToList() ?? [];
                    var key = ChatListKey.Of(u.Position.List);
                    list.RemoveAll(p => ChatListKey.Of(p.List) == key);
                    if (u.Position.Order != 0) list.Add(u.Position);
                    ApplyOrder(c.Id, key, u.Position.Order);
                    c.Positions = list.ToArray();
                }, ChatChange.Positions);
                break;
            case TdApi.Update.UpdateChatAddedToList u:
                MutateChat(u.ChatId, c => c.ChatLists = (c.ChatLists ?? []).Append(u.ChatList).ToArray(), ChatChange.Other);
                break;
            case TdApi.Update.UpdateChatRemovedFromList u:
                MutateChat(u.ChatId, c => c.ChatLists = (c.ChatLists ?? []).Where(l => ChatListKey.Of(l) != ChatListKey.Of(u.ChatList)).ToArray(), ChatChange.Other);
                break;
            case TdApi.Update.UpdateChatReadInbox u:
                MutateChat(u.ChatId, c => { c.LastReadInboxMessageId = u.LastReadInboxMessageId; c.UnreadCount = u.UnreadCount; }, ChatChange.Unread);
                break;
            case TdApi.Update.UpdateChatReadOutbox u:
                MutateChat(u.ChatId, c => c.LastReadOutboxMessageId = u.LastReadOutboxMessageId, ChatChange.Unread);
                break;
            case TdApi.Update.UpdateChatUnreadMentionCount u:
                MutateChat(u.ChatId, c => c.UnreadMentionCount = u.UnreadMentionCount, ChatChange.Unread);
                break;
            case TdApi.Update.UpdateMessageMentionRead u:
                MutateChat(u.ChatId, c => c.UnreadMentionCount = u.UnreadMentionCount, ChatChange.Unread);
                break;
            case TdApi.Update.UpdateChatUnreadReactionCount u:
                MutateChat(u.ChatId, c => c.UnreadReactionCount = u.UnreadReactionCount, ChatChange.Unread);
                break;
            case TdApi.Update.UpdateChatIsMarkedAsUnread u:
                MutateChat(u.ChatId, c => c.IsMarkedAsUnread = u.IsMarkedAsUnread, ChatChange.Unread);
                break;
            case TdApi.Update.UpdateChatNotificationSettings u:
                MutateChat(u.ChatId, c => c.NotificationSettings = u.NotificationSettings, ChatChange.Notifications);
                break;
            case TdApi.Update.UpdateChatDefaultDisableNotification u:
                MutateChat(u.ChatId, c => c.DefaultDisableNotification = u.DefaultDisableNotification, ChatChange.Notifications);
                break;
            case TdApi.Update.UpdateChatDraftMessage u:
                MutateChat(u.ChatId, c => { c.DraftMessage = u.DraftMessage; SetPositions(c, u.Positions ?? []); }, ChatChange.Draft | ChatChange.Positions);
                break;
            case TdApi.Update.UpdateChatHasProtectedContent u:
                MutateChat(u.ChatId, c => c.HasProtectedContent = u.HasProtectedContent, ChatChange.Other);
                break;
            case TdApi.Update.UpdateChatBlockList u:
                MutateChat(u.ChatId, c => c.BlockList = u.BlockList, ChatChange.Other);
                break;
            case TdApi.Update.UpdateChatAvailableReactions u:
                MutateChat(u.ChatId, c => c.AvailableReactions = u.AvailableReactions, ChatChange.Other);
                break;
            case TdApi.Update.UpdateChatViewAsTopics u:
                MutateChat(u.ChatId, c => c.ViewAsTopics = u.ViewAsTopics, ChatChange.Other);
                break;
            case TdApi.Update.UpdateChatOnlineMemberCount u:
                _onlineMemberCounts[u.ChatId] = u.OnlineMemberCount;
                ChatChanged?.Invoke(u.ChatId, ChatChange.Other);
                break;
            case TdApi.Update.UpdateChatAction u:
                ChatActionReceived?.Invoke(new ChatActionEvent(u.ChatId, u.SenderId, u.Action));
                break;

            case TdApi.Update.UpdateUser u:
                _users[u.User.Id] = u.User;
                UserChanged?.Invoke(u.User.Id);
                break;
            case TdApi.Update.UpdateUserStatus u:
                if (_users.TryGetValue(u.UserId, out var user)) { lock (user) user.Status = u.Status; }
                UserStatusChanged?.Invoke(u.UserId);
                break;
            case TdApi.Update.UpdateBasicGroup u:
                _basicGroups[u.BasicGroup.Id] = u.BasicGroup;
                BasicGroupChanged?.Invoke(u.BasicGroup.Id);
                break;
            case TdApi.Update.UpdateSupergroup u:
                _supergroups[u.Supergroup.Id] = u.Supergroup;
                SupergroupChanged?.Invoke(u.Supergroup.Id);
                break;
            case TdApi.Update.UpdateSecretChat u:
                _secretChats[u.SecretChat.Id] = u.SecretChat;
                SecretChatChanged?.Invoke(u.SecretChat.Id);
                break;
            case TdApi.Update.UpdateUserFullInfo u:
                _userFull[u.UserId] = u.UserFullInfo;
                FullInfoChanged?.Invoke("user", u.UserId);
                break;
            case TdApi.Update.UpdateSupergroupFullInfo u:
                _supergroupFull[u.SupergroupId] = u.SupergroupFullInfo;
                FullInfoChanged?.Invoke("supergroup", u.SupergroupId);
                break;
            case TdApi.Update.UpdateBasicGroupFullInfo u:
                _basicGroupFull[u.BasicGroupId] = u.BasicGroupFullInfo;
                FullInfoChanged?.Invoke("basicgroup", u.BasicGroupId);
                break;

            case TdApi.Update.UpdateNewMessage u: NewMessage?.Invoke(u.Message); break;
            case TdApi.Update.UpdateMessageSendSucceeded u: MessageSendSucceeded?.Invoke(u.Message, u.OldMessageId); break;
            case TdApi.Update.UpdateMessageSendFailed u: MessageSendFailed?.Invoke(u.Message, u.OldMessageId, u.Error); break;
            case TdApi.Update.UpdateMessageContent u: MessageContentChanged?.Invoke(u.ChatId, u.MessageId, u.NewContent); break;
            case TdApi.Update.UpdateMessageEdited u: MessageEdited?.Invoke(u.ChatId, u.MessageId, u.EditDate); break;
            case TdApi.Update.UpdateMessageInteractionInfo u: MessageInteractionChanged?.Invoke(u.ChatId, u.MessageId, u.InteractionInfo); break;
            case TdApi.Update.UpdateMessageIsPinned u: MessagePinnedChanged?.Invoke(u.ChatId, u.MessageId, u.IsPinned); break;
            case TdApi.Update.UpdateDeleteMessages u:
                if (!u.FromCache) MessagesDeleted?.Invoke(u.ChatId, u.MessageIds, u.IsPermanent);
                break;

            case TdApi.Update.UpdateFile u:
                _files[u.File.Id] = u.File;
                FileChanged?.Invoke(u.File);
                break;
            case TdApi.Update.UpdateConnectionState u:
                ConnectionState = u.State;
                ConnectionStateChanged?.Invoke(u.State);
                break;
            case TdApi.Update.UpdateChatFolders u:
                _folders = u.ChatFolders ?? [];
                MainListFolderPosition = u.MainChatListPosition;
                FoldersChanged?.Invoke();
                break;
            case TdApi.Update.UpdateUnreadChatCount u:
            {
                var key = ChatListKey.Of(u.ChatList);
                var old = GetUnread(key);
                _unread[key] = old with { UnreadChats = u.UnreadCount, UnreadUnmutedChats = u.UnreadUnmutedCount };
                UnreadCountsChanged?.Invoke(key);
                break;
            }
            case TdApi.Update.UpdateUnreadMessageCount u:
            {
                var key = ChatListKey.Of(u.ChatList);
                var old = GetUnread(key);
                _unread[key] = old with { UnreadMessages = u.UnreadCount, UnreadUnmutedMessages = u.UnreadUnmutedCount };
                UnreadCountsChanged?.Invoke(key);
                break;
            }
            case TdApi.Update.UpdateOption u:
                _options[u.Name] = u.Value;
                OptionChanged?.Invoke(u.Name);
                break;
            case TdApi.Update.UpdateScopeNotificationSettings u:
                _scopeSettings[ScopeKey(u.Scope)] = u.NotificationSettings;
                foreach (var c in _chats.Values) ChatChanged?.Invoke(c.Id, ChatChange.Notifications);
                break;
            case TdApi.Update.UpdateNotificationGroup u: NotificationGroupUpdated?.Invoke(u); break;
            case TdApi.Update.UpdateActiveNotifications u: ActiveNotificationsReceived?.Invoke(u); break;
            case TdApi.Update.UpdateServiceNotification u: ServiceNotification?.Invoke(u); break;
            case TdApi.Update.UpdateTermsOfService u: TermsOfServiceUpdated?.Invoke(u); break;
            case TdApi.Update.UpdateCall u: CallUpdated?.Invoke(u.Call); break;
            case TdApi.Update.UpdateNewCallSignalingData u: CallSignalingReceived?.Invoke(u.CallId, u.Data ?? []); break;
        }
    }

    public static string ScopeKey(TdApi.NotificationSettingsScope scope) => scope switch
    {
        TdApi.NotificationSettingsScope.NotificationSettingsScopePrivateChats => "private",
        TdApi.NotificationSettingsScope.NotificationSettingsScopeGroupChats => "group",
        _ => "channel",
    };

    private void MutateChat(long chatId, Action<TdApi.Chat> mutate, ChatChange change)
    {
        if (!_chats.TryGetValue(chatId, out var chat))
        {
            Log.Warn("cache", $"Update for unknown chat {chatId}");
            return;
        }
        lock (chat) mutate(chat);
        ChatChanged?.Invoke(chatId, change);
    }

    /// <summary>Replaces all positions of a chat (TDLib semantics for lastMessage/draft updates).</summary>
    private void SetPositions(TdApi.Chat chat, TdApi.ChatPosition[] positions)
    {
        var next = positions.ToDictionary(p => ChatListKey.Of(p.List), p => p.Order);
        foreach (var old in chat.Positions ?? [])
        {
            var key = ChatListKey.Of(old.List);
            if (!next.ContainsKey(key)) ApplyOrder(chat.Id, key, 0);
        }
        foreach (var (key, order) in next)
            ApplyOrder(chat.Id, key, order);
        chat.Positions = positions;
    }

    private void ApplyOrder(long chatId, string key, long order)
    {
        if (GetList(key).Set(chatId, order))
            ChatOrderChanged?.Invoke(key, chatId);
    }
}
