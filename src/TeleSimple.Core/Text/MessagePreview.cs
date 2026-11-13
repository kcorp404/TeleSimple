using TdLib;
using TeleSimple.Core.Telegram;

namespace TeleSimple.Core;

/// <summary>Produces short, human text describing message content (chat list, replies, notifications).</summary>
public static class MessagePreview
{
    public static string? Caption(TdApi.MessageContent? content) => content switch
    {
        TdApi.MessageContent.MessagePhoto p => p.Caption?.Text,
        TdApi.MessageContent.MessageVideo v => v.Caption?.Text,
        TdApi.MessageContent.MessageAnimation a => a.Caption?.Text,
        TdApi.MessageContent.MessageDocument d => d.Caption?.Text,
        TdApi.MessageContent.MessageAudio a => a.Caption?.Text,
        TdApi.MessageContent.MessageVoiceNote v => v.Caption?.Text,
        TdApi.MessageContent.MessagePaidMedia p => p.Caption?.Text,
        _ => null,
    };

    /// <summary>Plain one-line summary of a message's content.</summary>
    public static string Summary(TdApi.MessageContent? content)
    {
        var caption = Caption(content);
        string label = content switch
        {
            TdApi.MessageContent.MessageText t => t.Text?.Text ?? "",
            TdApi.MessageContent.MessagePhoto => "Photo",
            TdApi.MessageContent.MessageVideo => "Video",
            TdApi.MessageContent.MessageAnimation => "GIF",
            TdApi.MessageContent.MessageDocument d => string.IsNullOrEmpty(d.Document?.FileName) ? "File" : d.Document.FileName,
            TdApi.MessageContent.MessageAudio a => AudioTitle(a.Audio),
            TdApi.MessageContent.MessageVoiceNote v => "Voice message" + (v.VoiceNote != null ? $" ({Formatting.Duration(v.VoiceNote.Duration)})" : ""),
            TdApi.MessageContent.MessageVideoNote v => "Video message" + (v.VideoNote != null ? $" ({Formatting.Duration(v.VideoNote.Duration)})" : ""),
            TdApi.MessageContent.MessageSticker s => $"{s.Sticker?.Emoji} Sticker".Trim(),
            TdApi.MessageContent.MessageAnimatedEmoji e => e.Emoji ?? "",
            TdApi.MessageContent.MessageDice d => d.Emoji ?? "🎲",
            TdApi.MessageContent.MessageLocation => "Location",
            TdApi.MessageContent.MessageLiveLocation => "Live location",
            TdApi.MessageContent.MessageVenue v => "Venue: " + v.Venue?.Title,
            TdApi.MessageContent.MessageContact c => "Contact: " + $"{c.Contact?.FirstName} {c.Contact?.LastName}".Trim(),
            TdApi.MessageContent.MessagePoll p => "Poll: " + p.Poll?.Question?.Text,
            TdApi.MessageContent.MessageChecklist c => "Checklist: " + c.List?.Title?.Text,
            TdApi.MessageContent.MessageGame g => "Game: " + g.Game?.Title,
            TdApi.MessageContent.MessageInvoice => "Invoice",
            TdApi.MessageContent.MessageStory => "Story",
            TdApi.MessageContent.MessagePaidMedia => "Paid media",
            TdApi.MessageContent.MessageCall c => CallText(c),
            TdApi.MessageContent.MessageGroupCall => "Group call",
            TdApi.MessageContent.MessageExpiredPhoto => "Photo has expired",
            TdApi.MessageContent.MessageExpiredVideo => "Video has expired",
            TdApi.MessageContent.MessageExpiredVoiceNote => "Voice message has expired",
            TdApi.MessageContent.MessageExpiredVideoNote => "Video message has expired",
            TdApi.MessageContent.MessageRichMessage => "Rich message",
            TdApi.MessageContent.MessageUnsupported => "Unsupported message",
            null => "",
            _ => "Service message",
        };
        if (!string.IsNullOrWhiteSpace(caption)) return $"{label}, {caption}";
        return label;
    }

    public static string AudioTitle(TdApi.Audio? audio)
    {
        if (audio == null) return "Audio";
        if (!string.IsNullOrWhiteSpace(audio.Title))
            return string.IsNullOrWhiteSpace(audio.Performer) ? audio.Title : $"{audio.Performer} – {audio.Title}";
        return string.IsNullOrWhiteSpace(audio.FileName) ? "Audio" : audio.FileName;
    }

    public static string CallText(TdApi.MessageContent.MessageCall c)
    {
        var kind = c.IsVideo ? "Video call" : "Call";
        return c.DiscardReason switch
        {
            TdApi.CallDiscardReason.CallDiscardReasonMissed => $"Missed {kind.ToLowerInvariant()}",
            TdApi.CallDiscardReason.CallDiscardReasonDeclined => $"Declined {kind.ToLowerInvariant()}",
            _ when c.Duration > 0 => $"{kind} ({Formatting.Duration(c.Duration)})",
            _ => kind,
        };
    }

    public static bool IsService(TdApi.MessageContent? content) => content is
        TdApi.MessageContent.MessageChatAddMembers or TdApi.MessageContent.MessageChatJoinByLink or
        TdApi.MessageContent.MessageChatJoinByRequest or TdApi.MessageContent.MessageChatDeleteMember or
        TdApi.MessageContent.MessageChatChangeTitle or TdApi.MessageContent.MessageChatChangePhoto or
        TdApi.MessageContent.MessageChatDeletePhoto or TdApi.MessageContent.MessagePinMessage or
        TdApi.MessageContent.MessageBasicGroupChatCreate or TdApi.MessageContent.MessageSupergroupChatCreate or
        TdApi.MessageContent.MessageChatUpgradeFrom or TdApi.MessageContent.MessageChatUpgradeTo or
        TdApi.MessageContent.MessageChatSetMessageAutoDeleteTime or TdApi.MessageContent.MessageScreenshotTaken or
        TdApi.MessageContent.MessageContactRegistered or TdApi.MessageContent.MessageCustomServiceAction or
        TdApi.MessageContent.MessageForumTopicCreated or TdApi.MessageContent.MessageForumTopicEdited or
        TdApi.MessageContent.MessageVideoChatStarted or TdApi.MessageContent.MessageVideoChatEnded or
        TdApi.MessageContent.MessageVideoChatScheduled or TdApi.MessageContent.MessageGameScore or
        TdApi.MessageContent.MessageChatSetTheme or TdApi.MessageContent.MessageChatSetBackground or
        TdApi.MessageContent.MessageChatBoost or TdApi.MessageContent.MessageGiftedPremium or
        TdApi.MessageContent.MessageGift or TdApi.MessageContent.MessageUpgradedGift or
        TdApi.MessageContent.MessageChatHasProtectedContentToggled or TdApi.MessageContent.MessageBotWriteAccessAllowed or
        TdApi.MessageContent.MessageChatOwnerChanged or TdApi.MessageContent.MessageChatOwnerLeft or
        TdApi.MessageContent.MessageInviteVideoChatParticipants or TdApi.MessageContent.MessageProximityAlertTriggered;

    /// <summary>Text for centered service messages ("Alice added Bob").</summary>
    public static string ServiceText(TdApi.Message message, TdCache cache)
    {
        var actor = message.IsOutgoing ? "You" : ChatInfo.SenderName(message.SenderId, cache);
        string Users(long[]? ids) => ids == null ? "" : string.Join(", ", ids.Select(id => ChatInfo.UserName(cache.GetUser(id))));
        var isChannel = message.IsChannelPost;
        return message.Content switch
        {
            TdApi.MessageContent.MessageChatAddMembers a =>
                a.MemberUserIds?.Length == 1 && ChatInfo.SenderKey(message.SenderId) == a.MemberUserIds[0]
                    ? $"{actor} joined the group" : $"{actor} added {Users(a.MemberUserIds)}",
            TdApi.MessageContent.MessageChatJoinByLink => $"{actor} joined the group via invite link",
            TdApi.MessageContent.MessageChatJoinByRequest => $"{actor} was accepted into the group",
            TdApi.MessageContent.MessageChatDeleteMember d =>
                ChatInfo.SenderKey(message.SenderId) == d.UserId ? $"{actor} left the group" : $"{actor} removed {ChatInfo.UserName(cache.GetUser(d.UserId))}",
            TdApi.MessageContent.MessageChatChangeTitle t => isChannel ? $"Channel renamed to “{t.Title}”" : $"{actor} changed the group name to “{t.Title}”",
            TdApi.MessageContent.MessageChatChangePhoto => isChannel ? "Channel photo updated" : $"{actor} updated the group photo",
            TdApi.MessageContent.MessageChatDeletePhoto => isChannel ? "Channel photo removed" : $"{actor} removed the group photo",
            TdApi.MessageContent.MessagePinMessage => $"{actor} pinned a message",
            TdApi.MessageContent.MessageBasicGroupChatCreate c => $"{actor} created the group “{c.Title}”",
            TdApi.MessageContent.MessageSupergroupChatCreate c => isChannel ? $"Channel “{c.Title}” created" : $"{actor} created the group “{c.Title}”",
            TdApi.MessageContent.MessageChatUpgradeFrom => "The group was upgraded to a supergroup",
            TdApi.MessageContent.MessageChatUpgradeTo => "The group was upgraded to a supergroup",
            TdApi.MessageContent.MessageChatSetMessageAutoDeleteTime t => t.MessageAutoDeleteTime == 0
                ? $"{actor} disabled the auto-delete timer"
                : $"{actor} set messages to auto-delete in {AutoDelete(t.MessageAutoDeleteTime)}",
            TdApi.MessageContent.MessageScreenshotTaken => $"{actor} took a screenshot",
            TdApi.MessageContent.MessageContactRegistered => $"{actor} joined Telegram",
            TdApi.MessageContent.MessageCustomServiceAction c => c.Text ?? "",
            TdApi.MessageContent.MessageForumTopicCreated t => $"Topic “{t.Name}” created",
            TdApi.MessageContent.MessageForumTopicEdited => $"{actor} edited the topic",
            TdApi.MessageContent.MessageVideoChatStarted => isChannel ? "Live stream started" : $"{actor} started a video chat",
            TdApi.MessageContent.MessageVideoChatEnded e => $"Video chat ended ({Formatting.Duration(e.Duration)})",
            TdApi.MessageContent.MessageVideoChatScheduled => "Video chat scheduled",
            TdApi.MessageContent.MessageGameScore g => $"{actor} scored {g.Score}",
            TdApi.MessageContent.MessageChatSetTheme => $"{actor} changed the chat theme",
            TdApi.MessageContent.MessageChatSetBackground => $"{actor} changed the chat wallpaper",
            TdApi.MessageContent.MessageChatBoost => $"{actor} boosted the chat",
            TdApi.MessageContent.MessageGiftedPremium => $"{actor} sent a Telegram Premium gift",
            TdApi.MessageContent.MessageGift or TdApi.MessageContent.MessageUpgradedGift => $"{actor} sent a gift",
            TdApi.MessageContent.MessageChatHasProtectedContentToggled => "Content protection settings changed",
            TdApi.MessageContent.MessageBotWriteAccessAllowed => "You allowed this bot to message you",
            TdApi.MessageContent.MessageChatOwnerChanged => "Group ownership changed",
            TdApi.MessageContent.MessageChatOwnerLeft => "The group owner left",
            TdApi.MessageContent.MessageInviteVideoChatParticipants => $"{actor} invited members to the video chat",
            TdApi.MessageContent.MessageProximityAlertTriggered => "Proximity alert triggered",
            _ => Summary(message.Content),
        };
    }

    private static string AutoDelete(int seconds) => seconds switch
    {
        < 3600 => $"{seconds / 60} minutes",
        < 86400 => $"{seconds / 3600} hours",
        < 7 * 86400 => $"{seconds / 86400} days",
        < 30 * 86400 => $"{seconds / (7 * 86400)} weeks",
        _ => $"{seconds / (30 * 86400)} months",
    };

    /// <summary>Chat-list preview: (prefix like "You:" / "Alice:", text).</summary>
    public static (string? Prefix, string Text) ForChatList(TdApi.Chat chat, TdCache cache)
    {
        var m = chat.LastMessage;
        if (m == null) return (null, "");
        if (IsService(m.Content)) return (null, ServiceText(m, cache));
        var kind = ChatInfo.KindOf(chat, cache);
        string? prefix = null;
        if (m.IsOutgoing && kind != ChatKind.SavedMessages && kind != ChatKind.Channel) prefix = "You";
        else if (ChatInfo.IsGroup(kind) && !m.IsOutgoing)
        {
            var name = ChatInfo.SenderName(m.SenderId, cache);
            prefix = m.SenderId is TdApi.MessageSender.MessageSenderUser u
                ? (cache.GetUser(u.UserId)?.FirstName is { Length: > 0 } fn ? fn : name)
                : name;
        }
        return (prefix, OneLine(Summary(m.Content)));
    }

    public static string OneLine(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        var flat = s.Replace("\r", " ").Replace('\n', ' ');
        return flat.Length > 160 ? flat[..160] : flat;
    }
}
