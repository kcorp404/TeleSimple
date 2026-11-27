using TdLib;

namespace TeleSimple.Core.Telegram;

public partial class TdSession
{
    /// <summary>Asks TDLib to load more chats into a list. Returns false once the list is complete.</summary>
    public async Task<bool> LoadChatsAsync(string listKey, int limit = 100)
    {
        try
        {
            await SendAsync(new TdApi.LoadChats { ChatList = ChatListKey.ToChatList(listKey), Limit = limit }).ConfigureAwait(false);
            return true;
        }
        catch (TdRequestException ex) when (ex.IsNotFound)
        {
            return false; // all chats already loaded
        }
    }

    public Task<TdApi.Chat> GetChatAsync(long chatId) => SendAsync(new TdApi.GetChat { ChatId = chatId });

    public void OpenChat(long chatId) => Post(new TdApi.OpenChat { ChatId = chatId });
    public void CloseChat(long chatId) => Post(new TdApi.CloseChat { ChatId = chatId });

    public void ViewMessages(long chatId, long[] messageIds, bool forceRead = false)
    {
        if (messageIds.Length == 0) return;
        Post(new TdApi.ViewMessages { ChatId = chatId, MessageIds = messageIds, Source = new TdApi.MessageSource.MessageSourceChatHistory(), ForceRead = forceRead });
    }

    /// <summary>Marks the whole chat as read (as Telegram Desktop's "Mark as read" does).</summary>
    public async Task MarkChatReadAsync(long chatId)
    {
        var chat = Cache.GetChat(chatId);
        if (chat == null) return;
        if (chat.IsMarkedAsUnread)
            await SendAsync(new TdApi.ToggleChatIsMarkedAsUnread { ChatId = chatId, IsMarkedAsUnread = false }).ConfigureAwait(false);
        if (chat.LastMessage != null && chat.UnreadCount > 0)
            await SendAsync(new TdApi.ViewMessages { ChatId = chatId, MessageIds = [chat.LastMessage.Id], Source = new TdApi.MessageSource.MessageSourceChatList(), ForceRead = true }).ConfigureAwait(false);
        if (chat.UnreadMentionCount > 0)
            await SendAsync(new TdApi.ReadAllChatMentions { ChatId = chatId }).ConfigureAwait(false);
        if (chat.UnreadReactionCount > 0)
            await SendAsync(new TdApi.ReadAllChatReactions { ChatId = chatId }).ConfigureAwait(false);
    }

    public Task MarkChatUnreadAsync(long chatId) =>
        SendAsync(new TdApi.ToggleChatIsMarkedAsUnread { ChatId = chatId, IsMarkedAsUnread = true });

    public Task SetPinnedAsync(string listKey, long chatId, bool pinned) =>
        SendAsync(new TdApi.ToggleChatIsPinned { ChatList = ChatListKey.ToChatList(listKey), ChatId = chatId, IsPinned = pinned });

    public Task ReorderPinnedAsync(string listKey, long[] chatIds) =>
        SendAsync(new TdApi.SetPinnedChats { ChatList = ChatListKey.ToChatList(listKey), ChatIds = chatIds });

    public Task SetArchivedAsync(long chatId, bool archived) =>
        SendAsync(new TdApi.AddChatToList
        {
            ChatId = chatId,
            ChatList = archived ? new TdApi.ChatList.ChatListArchive() : new TdApi.ChatList.ChatListMain(),
        });

    public Task AddChatToFolderAsync(long chatId, int folderId) =>
        SendAsync(new TdApi.AddChatToList { ChatId = chatId, ChatList = new TdApi.ChatList.ChatListFolder { ChatFolderId = folderId } });

    /// <summary>Mutes for the given number of seconds (int.MaxValue-ish = forever) or unmutes with 0.</summary>
    public Task SetMuteAsync(long chatId, int muteForSeconds)
    {
        var chat = Cache.GetChat(chatId) ?? throw new InvalidOperationException("Unknown chat");
        var s = chat.NotificationSettings;
        var settings = new TdApi.ChatNotificationSettings
        {
            UseDefaultMuteFor = false,
            MuteFor = muteForSeconds,
            UseDefaultSound = s?.UseDefaultSound ?? true,
            SoundId = s?.SoundId ?? 0,
            UseDefaultShowPreview = s?.UseDefaultShowPreview ?? true,
            ShowPreview = s?.ShowPreview ?? true,
            UseDefaultMuteStories = s?.UseDefaultMuteStories ?? true,
            MuteStories = s?.MuteStories ?? false,
            UseDefaultStorySound = s?.UseDefaultStorySound ?? true,
            StorySoundId = s?.StorySoundId ?? 0,
            UseDefaultShowStoryPoster = s?.UseDefaultShowStoryPoster ?? true,
            ShowStoryPoster = s?.ShowStoryPoster ?? true,
            UseDefaultDisablePinnedMessageNotifications = s?.UseDefaultDisablePinnedMessageNotifications ?? true,
            DisablePinnedMessageNotifications = s?.DisablePinnedMessageNotifications ?? false,
            UseDefaultDisableMentionNotifications = s?.UseDefaultDisableMentionNotifications ?? true,
            DisableMentionNotifications = s?.DisableMentionNotifications ?? false,
        };
        return SendAsync(new TdApi.SetChatNotificationSettings { ChatId = chatId, NotificationSettings = settings });
    }

    public const int MuteForever = 366 * 24 * 3600 * 10; // TDLib treats > 1 year as "forever"

    public Task ClearHistoryAsync(long chatId, bool forEveryone) =>
        SendAsync(new TdApi.DeleteChatHistory { ChatId = chatId, RemoveFromChatList = false, Revoke = forEveryone });

    /// <summary>Deletes a private chat / leaves a group or channel, mirroring Telegram's "Delete chat".</summary>
    public async Task DeleteOrLeaveChatAsync(long chatId, bool forEveryone)
    {
        var chat = Cache.GetChat(chatId) ?? throw new InvalidOperationException("Unknown chat");
        if (IsLinkedDevice)
        {
            // WhatsApp: leave the group first (as the phone does), then delete the chat everywhere.
            if (chat.Type is TdApi.ChatType.ChatTypeBasicGroup && Cache.GetBasicGroup(((TdApi.ChatType.ChatTypeBasicGroup)chat.Type).BasicGroupId)?.Status is not TdApi.ChatMemberStatus.ChatMemberStatusLeft)
                await SendAsync(new TdApi.LeaveChat { ChatId = chatId }).ConfigureAwait(false);
            await SendAsync(new TdApi.DeleteChatHistory { ChatId = chatId, RemoveFromChatList = true, Revoke = false }).ConfigureAwait(false);
            return;
        }
        switch (chat.Type)
        {
            case TdApi.ChatType.ChatTypePrivate:
            case TdApi.ChatType.ChatTypeSecret:
                if (chat.Type is TdApi.ChatType.ChatTypeSecret sc)
                    await SendAsync(new TdApi.CloseSecretChat { SecretChatId = sc.SecretChatId }).ConfigureAwait(false);
                await SendAsync(new TdApi.DeleteChatHistory { ChatId = chatId, RemoveFromChatList = true, Revoke = forEveryone }).ConfigureAwait(false);
                break;
            default:
                await SendAsync(new TdApi.LeaveChat { ChatId = chatId }).ConfigureAwait(false);
                break;
        }
    }

    public Task<TdApi.ChatJoinResult> JoinChatAsync(long chatId) => SendAsync(new TdApi.JoinChat { ChatId = chatId });
    public Task LeaveChatAsync(long chatId) => SendAsync(new TdApi.LeaveChat { ChatId = chatId });

    public Task<TdApi.Chat> CreatePrivateChatAsync(long userId) => SendAsync(new TdApi.CreatePrivateChat { UserId = userId, Force = false });
    public Task<TdApi.Chat> CreateSecretChatAsync(long userId) => SendAsync(new TdApi.CreateNewSecretChat { UserId = userId });

    public Task SetDraftAsync(long chatId, TdApi.FormattedText? text, long replyToMessageId)
    {
        TdApi.DraftMessage? draft = null;
        if (text != null && (text.Text?.Length > 0 || replyToMessageId != 0))
        {
            draft = new TdApi.DraftMessage
            {
                ReplyTo = replyToMessageId != 0 ? new TdApi.InputMessageReplyTo.InputMessageReplyToMessage { MessageId = replyToMessageId } : null,
                Date = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                Content = new TdApi.DraftMessageContent.DraftMessageContentText
                {
                    Text = text,
                    LinkPreviewOptions = null,
                },
            };
        }
        return SendAsync(new TdApi.SetChatDraftMessage { ChatId = chatId, DraftMessage = draft });
    }

    public Task<TdApi.UserFullInfo> GetUserFullInfoAsync(long userId) => SendAsync(new TdApi.GetUserFullInfo { UserId = userId });
    public Task<TdApi.SupergroupFullInfo> GetSupergroupFullInfoAsync(long id) => SendAsync(new TdApi.GetSupergroupFullInfo { SupergroupId = id });
    public Task<TdApi.BasicGroupFullInfo> GetBasicGroupFullInfoAsync(long id) => SendAsync(new TdApi.GetBasicGroupFullInfo { BasicGroupId = id });

    public async Task<IReadOnlyList<TdApi.ChatMember>> GetMembersAsync(long chatId, string query = "", int limit = 200)
    {
        var chat = Cache.GetChat(chatId) ?? throw new InvalidOperationException("Unknown chat");
        switch (chat.Type)
        {
            case TdApi.ChatType.ChatTypeBasicGroup b:
            {
                var full = await GetBasicGroupFullInfoAsync(b.BasicGroupId).ConfigureAwait(false);
                IEnumerable<TdApi.ChatMember> members = full.Members ?? [];
                if (!string.IsNullOrWhiteSpace(query))
                    members = members.Where(m => ChatInfo.SenderName(m.MemberId, Cache).Contains(query, StringComparison.CurrentCultureIgnoreCase));
                return members.ToList();
            }
            case TdApi.ChatType.ChatTypeSupergroup s:
            {
                TdApi.SupergroupMembersFilter filter = string.IsNullOrWhiteSpace(query)
                    ? new TdApi.SupergroupMembersFilter.SupergroupMembersFilterRecent()
                    : new TdApi.SupergroupMembersFilter.SupergroupMembersFilterSearch { Query = query };
                var result = await SendAsync(new TdApi.GetSupergroupMembers { SupergroupId = s.SupergroupId, Filter = filter, Offset = 0, Limit = limit }).ConfigureAwait(false);
                return result.Members ?? [];
            }
            default:
                return [];
        }
    }

    public async Task<IReadOnlyList<TdApi.ChatMember>> GetAdministratorsAsync(long chatId)
    {
        var chat = Cache.GetChat(chatId);
        if (chat?.Type is TdApi.ChatType.ChatTypeSupergroup s)
        {
            var result = await SendAsync(new TdApi.GetSupergroupMembers
            {
                SupergroupId = s.SupergroupId,
                Filter = new TdApi.SupergroupMembersFilter.SupergroupMembersFilterAdministrators(),
                Limit = 200,
            }).ConfigureAwait(false);
            return result.Members ?? [];
        }
        var all = await GetMembersAsync(chatId).ConfigureAwait(false);
        return all.Where(m => m.Status is TdApi.ChatMemberStatus.ChatMemberStatusCreator or TdApi.ChatMemberStatus.ChatMemberStatusAdministrator).ToList();
    }

    public Task<TdApi.ChatInviteLink> GetPrimaryInviteLinkAsync(long chatId) =>
        SendAsync(new TdApi.ReplacePrimaryChatInviteLink { ChatId = chatId });

    public Task SetBlockedAsync(TdApi.MessageSender sender, bool blocked) =>
        SendAsync(new TdApi.SetMessageSenderBlockList { SenderId = sender, BlockList = blocked ? new TdApi.BlockList.BlockListMain() : null });

    public Task BanMemberAsync(long chatId, TdApi.MessageSender member) =>
        SendAsync(new TdApi.BanChatMember { ChatId = chatId, MemberId = member, BannedUntilDate = 0, RevokeMessages = false });

    public Task SetChatTitleAsync(long chatId, string title) => SendAsync(new TdApi.SetChatTitle { ChatId = chatId, Title = title });
    public Task SetChatDescriptionAsync(long chatId, string description) => SendAsync(new TdApi.SetChatDescription { ChatId = chatId, Description = description });

    public async Task<IReadOnlyList<long>> GetContactsAsync()
    {
        var users = await SendAsync(new TdApi.GetContacts()).ConfigureAwait(false);
        return users.UserIds ?? [];
    }

    public Task RemoveContactAsync(long userId) => SendAsync(new TdApi.RemoveContacts { UserIds = [userId] });

    public async Task<TdApi.Chat> CreateGroupAsync(string title, long[] userIds)
    {
        var created = await SendAsync(new TdApi.CreateNewBasicGroupChat { Title = title, UserIds = userIds, MessageAutoDeleteTime = 0 }).ConfigureAwait(false);
        return await GetChatAsync(created.ChatId).ConfigureAwait(false);
    }

    public Task<TdApi.Chat> CreateChannelAsync(string title, string description) =>
        SendAsync(new TdApi.CreateNewSupergroupChat { Title = title, IsChannel = true, Description = description, IsForum = false, ForImport = false, MessageAutoDeleteTime = 0 });

    public async Task<IReadOnlyList<TdApi.ForumTopic>> GetForumTopicsAsync(long chatId, int limit = 100)
    {
        var topics = await SendAsync(new TdApi.GetForumTopics { ChatId = chatId, Query = "", Limit = limit }).ConfigureAwait(false);
        return topics.Topics ?? [];
    }

    public Task<TdApi.ChatFolder> GetChatFolderAsync(int id) => SendAsync(new TdApi.GetChatFolder { ChatFolderId = id });

    /// <summary>Resolves t.me links / @usernames to an internal action.</summary>
    public Task<TdApi.InternalLinkType> ResolveLinkAsync(string link) => SendAsync(new TdApi.GetInternalLinkType { Link = link });
    public Task<TdApi.Chat> SearchPublicChatAsync(string username) => SendAsync(new TdApi.SearchPublicChat { Username = username.TrimStart('@') });
    public Task<TdApi.MessageLinkInfo> GetMessageLinkInfoAsync(string url) => SendAsync(new TdApi.GetMessageLinkInfo { Url = url });
    public Task<TdApi.ChatInviteLinkInfo> CheckInviteLinkAsync(string link) => SendAsync(new TdApi.CheckChatInviteLink { InviteLink = link });
    public Task<TdApi.ChatJoinResult> JoinByInviteLinkAsync(string link) => SendAsync(new TdApi.JoinChatByInviteLink { InviteLink = link });
}
