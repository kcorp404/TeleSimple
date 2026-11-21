using CommunityToolkit.Mvvm.ComponentModel;
using TdLib;
using TeleSimple.Core;
using TeleSimple.Core.Telegram;

namespace TeleSimple.ViewModels;

public enum DeliveryState { None, Pending, Sent, Delivered, Read, Failed }

/// <summary>One row of the chat list. Refreshed from the cached TDLib chat on every relevant update.</summary>
public sealed partial class ChatItemViewModel : ObservableObject
{
    private readonly TdSession _session;
    public long ChatId { get; }
    public AvatarModel Avatar { get; }

    [ObservableProperty] private string _title = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(PrefixText))] private string? _previewPrefix;
    [ObservableProperty] private string _preview = "";
    [ObservableProperty] private bool _isDraft;
    [ObservableProperty] private string? _typingText;
    [ObservableProperty] private string _timestamp = "";
    [ObservableProperty] private int _unreadCount;
    [ObservableProperty] private bool _hasMention;
    [ObservableProperty] private bool _hasUnreadReactions;
    [ObservableProperty] private bool _isMarkedUnread;
    [ObservableProperty] private bool _isMuted;
    [ObservableProperty] private bool _isPinned;
    [ObservableProperty] private bool _isOnline;
    [ObservableProperty] private bool _isSecret;
    [ObservableProperty] private bool _isVerified;
    [ObservableProperty] private bool _isBot;
    [ObservableProperty] private bool _isChannel;
    [ObservableProperty] private bool _isGroup;
    [ObservableProperty] private DeliveryState _delivery;
    [ObservableProperty] private bool _isSelected;
    public ChatKind Kind { get; private set; }

    /// <summary>"You: " / "Alice: " / "Draft: " — built here because XAML StringFormat trims trailing spaces.</summary>
    public string PrefixText => string.IsNullOrEmpty(PreviewPrefix) ? "" : PreviewPrefix + ": ";
    public bool ShowUnreadBadge => UnreadCount > 0 || (IsMarkedUnread && UnreadCount == 0);
    public string UnreadText => UnreadCount > 0 ? Formatting.UnreadBadge(UnreadCount) : "";

    public ChatItemViewModel(TdSession session, TdApi.Chat chat)
    {
        _session = session;
        ChatId = chat.Id;
        Avatar = AvatarModel.ForChat(session, chat);
    }

    partial void OnUnreadCountChanged(int value) { OnPropertyChanged(nameof(ShowUnreadBadge)); OnPropertyChanged(nameof(UnreadText)); }
    partial void OnIsMarkedUnreadChanged(bool value) => OnPropertyChanged(nameof(ShowUnreadBadge));

    /// <summary>Re-reads the chat from the cache. Must run on the UI thread.</summary>
    public void Refresh(string listKey, ChatChange change = ChatChange.All)
    {
        var cache = _session.Cache;
        var chat = cache.GetChat(ChatId);
        if (chat == null) return;
        lock (chat)
        {
            Kind = ChatInfo.KindOf(chat, cache);
            Title = ChatInfo.Title(chat, cache);
            if (change.HasFlag(ChatChange.Photo) || change.HasFlag(ChatChange.Title)) Avatar.UpdateFromChat(_session, chat);

            UnreadCount = chat.UnreadCount;
            HasMention = chat.UnreadMentionCount > 0;
            HasUnreadReactions = chat.UnreadReactionCount > 0;
            IsMarkedUnread = chat.IsMarkedAsUnread;
            IsMuted = ChatInfo.IsMuted(chat, cache);
            IsPinned = ChatInfo.PositionIn(chat, listKey)?.IsPinned == true;
            IsSecret = Kind == ChatKind.Secret;
            IsBot = Kind == ChatKind.Bot;
            IsChannel = Kind == ChatKind.Channel;
            IsGroup = ChatInfo.IsGroup(Kind);
            IsVerified = ChatInfo.IsVerified(chat, cache);
            var userId = ChatInfo.PrivateUserId(chat);
            IsOnline = userId != 0 && Kind != ChatKind.SavedMessages && ChatInfo.IsOnline(cache.GetUser(userId));

            var draft = chat.DraftMessage?.Content as TdApi.DraftMessageContent.DraftMessageContentText;
            var last = chat.LastMessage;
            if (draft?.Text?.Text is { Length: > 0 } draftText && UnreadCount == 0)
            {
                IsDraft = true;
                PreviewPrefix = "Draft";
                Preview = MessagePreview.OneLine(draftText);
                Timestamp = Formatting.ChatListStamp(DateTimeOffset.FromUnixTimeSeconds(chat.DraftMessage!.Date), DateTimeOffset.Now);
            }
            else
            {
                IsDraft = false;
                var (prefix, text) = MessagePreview.ForChatList(chat, cache);
                PreviewPrefix = prefix;
                Preview = text;
                Timestamp = last != null ? Formatting.ChatListStamp(DateTimeOffset.FromUnixTimeSeconds(last.Date), DateTimeOffset.Now) : "";
            }

            Delivery = last is { IsOutgoing: true } && Kind != ChatKind.SavedMessages
                ? last.SendingState switch
                {
                    TdApi.MessageSendingState.MessageSendingStatePending => DeliveryState.Pending,
                    TdApi.MessageSendingState.MessageSendingStateFailed => DeliveryState.Failed,
                    _ => last.Id <= chat.LastReadOutboxMessageId ? DeliveryState.Read
                        : _session is Core.WhatsApp.WaSession wa && last.Id <= wa.LastDeliveredOf(chat.Id) ? DeliveryState.Delivered
                        : DeliveryState.Sent,
                }
                : DeliveryState.None;
        }
    }

    public void RefreshOnline()
    {
        var chat = _session.Cache.GetChat(ChatId);
        if (chat == null) return;
        var userId = ChatInfo.PrivateUserId(chat);
        IsOnline = userId != 0 && Kind != ChatKind.SavedMessages && ChatInfo.IsOnline(_session.Cache.GetUser(userId));
    }
}
