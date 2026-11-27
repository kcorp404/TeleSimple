using TdLib;

namespace TeleSimple.Core.Telegram;

public enum ChatKind { Private, Bot, SavedMessages, Secret, BasicGroup, Supergroup, Channel, Unknown }

/// <summary>Pure helpers deriving display facts about chats/users from cached TDLib objects.</summary>
public static class ChatInfo
{
    public static ChatKind KindOf(TdApi.Chat chat, TdCache cache) => chat.Type switch
    {
        TdApi.ChatType.ChatTypePrivate p when p.UserId == cache.MyUserId => ChatKind.SavedMessages,
        TdApi.ChatType.ChatTypePrivate p when cache.GetUser(p.UserId)?.Type is TdApi.UserType.UserTypeBot => ChatKind.Bot,
        TdApi.ChatType.ChatTypePrivate => ChatKind.Private,
        TdApi.ChatType.ChatTypeSecret => ChatKind.Secret,
        TdApi.ChatType.ChatTypeBasicGroup => ChatKind.BasicGroup,
        TdApi.ChatType.ChatTypeSupergroup s => s.IsChannel ? ChatKind.Channel : ChatKind.Supergroup,
        _ => ChatKind.Unknown,
    };

    public static bool IsGroup(ChatKind k) => k is ChatKind.BasicGroup or ChatKind.Supergroup;
    public static bool IsPersonal(ChatKind k) => k is ChatKind.Private or ChatKind.Secret or ChatKind.SavedMessages or ChatKind.Bot;

    public static long PrivateUserId(TdApi.Chat chat) => chat.Type switch
    {
        TdApi.ChatType.ChatTypePrivate p => p.UserId,
        TdApi.ChatType.ChatTypeSecret s => s.UserId,
        _ => 0,
    };

    public static string Title(TdApi.Chat chat, TdCache cache) =>
        KindOf(chat, cache) == ChatKind.SavedMessages ? (cache.IsLinkedDevice ? "Message yourself" : "Saved Messages")
        : string.IsNullOrWhiteSpace(chat.Title) ? "Deleted Account" : chat.Title;

    public static string UserName(TdApi.User? user)
    {
        if (user == null) return "Unknown";
        if (user.Type is TdApi.UserType.UserTypeDeleted) return "Deleted Account";
        var name = $"{user.FirstName} {user.LastName}".Trim();
        return name.Length > 0 ? name : "Unknown";
    }

    public static string? PrimaryUsername(TdApi.Usernames? names) =>
        names?.ActiveUsernames is { Length: > 0 } a ? a[0] : null;

    public static string SenderName(TdApi.MessageSender? sender, TdCache cache) => sender switch
    {
        TdApi.MessageSender.MessageSenderUser u => UserName(cache.GetUser(u.UserId)),
        TdApi.MessageSender.MessageSenderChat c => cache.GetChat(c.ChatId) is { } ch ? Title(ch, cache) : "Unknown chat",
        _ => "Unknown",
    };

    public static long SenderKey(TdApi.MessageSender? sender) => sender switch
    {
        TdApi.MessageSender.MessageSenderUser u => u.UserId,
        TdApi.MessageSender.MessageSenderChat c => c.ChatId,
        _ => 0,
    };

    /// <summary>Effective mute state, resolving "use default" against the scope settings.</summary>
    public static bool IsMuted(TdApi.Chat chat, TdCache cache)
    {
        var s = chat.NotificationSettings;
        if (s == null) return false;
        if (!s.UseDefaultMuteFor) return s.MuteFor > 0;
        var scope = KindOf(chat, cache) switch
        {
            ChatKind.Channel => "channel",
            ChatKind.BasicGroup or ChatKind.Supergroup => "group",
            _ => "private",
        };
        return (cache.GetScopeSettings(scope)?.MuteFor ?? 0) > 0;
    }

    public static TdApi.ChatPosition? PositionIn(TdApi.Chat chat, string listKey) =>
        chat.Positions?.FirstOrDefault(p => ChatListKey.Of(p.List) == listKey);

    public static bool IsArchived(TdApi.Chat chat) =>
        chat.Positions?.Any(p => p.List is TdApi.ChatList.ChatListArchive && p.Order != 0) == true;

    public static bool CanSendMessages(TdApi.Chat chat, TdCache cache)
    {
        switch (chat.Type)
        {
            case TdApi.ChatType.ChatTypeSupergroup s:
            {
                var sg = cache.GetSupergroup(s.SupergroupId);
                if (sg == null) return false;
                return sg.Status switch
                {
                    TdApi.ChatMemberStatus.ChatMemberStatusCreator => true,
                    TdApi.ChatMemberStatus.ChatMemberStatusAdministrator a => !s.IsChannel || a.Rights?.CanPostMessages == true,
                    TdApi.ChatMemberStatus.ChatMemberStatusMember => !s.IsChannel && chat.Permissions?.CanSendBasicMessages != false,
                    TdApi.ChatMemberStatus.ChatMemberStatusRestricted r => r.IsMember && r.Permissions?.CanSendBasicMessages == true,
                    TdApi.ChatMemberStatus.ChatMemberStatusLeft => !s.IsChannel && !sg.JoinToSendMessages && chat.Permissions?.CanSendBasicMessages != false,
                    _ => false,
                };
            }
            case TdApi.ChatType.ChatTypeBasicGroup b:
            {
                var g = cache.GetBasicGroup(b.BasicGroupId);
                if (g == null || !g.IsActive) return false;
                return g.Status switch
                {
                    TdApi.ChatMemberStatus.ChatMemberStatusCreator or TdApi.ChatMemberStatus.ChatMemberStatusAdministrator => true,
                    TdApi.ChatMemberStatus.ChatMemberStatusMember => chat.Permissions?.CanSendBasicMessages != false,
                    TdApi.ChatMemberStatus.ChatMemberStatusRestricted r => r.Permissions?.CanSendBasicMessages == true,
                    _ => false,
                };
            }
            case TdApi.ChatType.ChatTypeSecret sc:
                return cache.GetSecretChat(sc.SecretChatId)?.State is TdApi.SecretChatState.SecretChatStateReady;
            case TdApi.ChatType.ChatTypePrivate p:
                return cache.GetUser(p.UserId)?.Type is not TdApi.UserType.UserTypeDeleted;
            default:
                return false;
        }
    }

    /// <summary>True when the user isn't a member of a public supergroup/channel and can join.</summary>
    public static bool CanJoin(TdApi.Chat chat, TdCache cache) =>
        chat.Type is TdApi.ChatType.ChatTypeSupergroup s &&
        cache.GetSupergroup(s.SupergroupId)?.Status is TdApi.ChatMemberStatus.ChatMemberStatusLeft;

    public static bool IsAdmin(TdApi.Chat chat, TdCache cache)
    {
        var status = chat.Type switch
        {
            TdApi.ChatType.ChatTypeSupergroup s => cache.GetSupergroup(s.SupergroupId)?.Status,
            TdApi.ChatType.ChatTypeBasicGroup b => cache.GetBasicGroup(b.BasicGroupId)?.Status,
            _ => null,
        };
        return status is TdApi.ChatMemberStatus.ChatMemberStatusCreator or TdApi.ChatMemberStatus.ChatMemberStatusAdministrator;
    }

    public static bool IsVerified(TdApi.Chat chat, TdCache cache) => chat.Type switch
    {
        TdApi.ChatType.ChatTypePrivate p => cache.GetUser(p.UserId)?.VerificationStatus?.IsVerified == true,
        TdApi.ChatType.ChatTypeSupergroup s => cache.GetSupergroup(s.SupergroupId)?.VerificationStatus?.IsVerified == true,
        _ => false,
    };

    public static bool IsOnline(TdApi.User? user) => user?.Status is TdApi.UserStatus.UserStatusOnline && user.Type is not TdApi.UserType.UserTypeBot;

    /// <summary>"online", "last seen 5 minutes ago", "12 members, 3 online"...</summary>
    public static string Subtitle(TdApi.Chat chat, TdCache cache, DateTimeOffset now)
    {
        switch (KindOf(chat, cache))
        {
            case ChatKind.SavedMessages: return cache.IsLinkedDevice ? "Notes to yourself" : "Your cloud storage";
            case ChatKind.Bot: return "bot";
            case ChatKind.Private:
            case ChatKind.Secret:
            {
                var user = cache.GetUser(PrivateUserId(chat));
                // WhatsApp only reveals presence after subscribing, and many people hide it: show the number instead.
                if (cache.IsLinkedDevice && user?.Status is null or TdApi.UserStatus.UserStatusEmpty)
                    return user?.PhoneNumber is { Length: > 0 } ph && !chat.Title.Contains(ph, StringComparison.Ordinal) ? "+" + ph : "";
                return UserStatusText(user, now);
            }
            case ChatKind.BasicGroup:
            {
                var g = chat.Type is TdApi.ChatType.ChatTypeBasicGroup b ? cache.GetBasicGroup(b.BasicGroupId) : null;
                return MembersText(g?.MemberCount ?? 0, cache.GetOnlineMemberCount(chat.Id), "member");
            }
            case ChatKind.Supergroup:
            case ChatKind.Channel:
            {
                var s = (TdApi.ChatType.ChatTypeSupergroup)chat.Type;
                var sg = cache.GetSupergroup(s.SupergroupId);
                var count = sg?.MemberCount ?? 0;
                if (count == 0) count = cache.GetSupergroupFullInfo(s.SupergroupId)?.MemberCount ?? 0;
                return s.IsChannel
                    ? (count > 0 ? $"{Formatting.Count(count)} {(count == 1 ? "subscriber" : "subscribers")}" : "channel")
                    : MembersText(count, cache.GetOnlineMemberCount(chat.Id), "member");
            }
            default: return "";
        }
    }

    private static string MembersText(int members, int online, string noun)
    {
        if (members <= 0) return "group";
        var text = $"{Formatting.Count(members)} {noun}{(members == 1 ? "" : "s")}";
        return online > 1 ? $"{text}, {Formatting.Count(online)} online" : text;
    }

    public static string UserStatusText(TdApi.User? user, DateTimeOffset now)
    {
        if (user == null) return "";
        if (user.Type is TdApi.UserType.UserTypeBot) return "bot";
        if (user.Type is TdApi.UserType.UserTypeDeleted) return "";
        if (user.IsSupport) return "service notifications";
        return user.Status switch
        {
            TdApi.UserStatus.UserStatusOnline => "online",
            TdApi.UserStatus.UserStatusOffline o => "last seen " + Formatting.LastSeen(DateTimeOffset.FromUnixTimeSeconds(o.WasOnline), now),
            TdApi.UserStatus.UserStatusRecently => "last seen recently",
            TdApi.UserStatus.UserStatusLastWeek => "last seen within a week",
            TdApi.UserStatus.UserStatusLastMonth => "last seen within a month",
            _ => "last seen a long time ago",
        };
    }
}
