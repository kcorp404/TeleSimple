using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using TdLib;
using TeleSimple.Core;
using TeleSimple.Core.Storage;
using TeleSimple.Core.Telegram;
using TeleSimple.Services;

namespace TeleSimple.ViewModels;

public abstract class TimelineItem : ObservableObject;

public sealed class DateSeparatorItem(DateTime date) : TimelineItem
{
    public DateTime Date { get; } = date;
    public string Text => Formatting.DayHeader(Date, DateTimeOffset.Now);
    public override string ToString() => Text;
}

public sealed class UnreadSeparatorItem : TimelineItem
{
    public string Text => "Unread messages";
    public override string ToString() => Text;
}

public enum MessageKind { Text, Photo, Video, Animation, Sticker, VideoNote, Document, Audio, Voice, Album, Gallery, Location, Contact, Poll, Call, Service, Dice, Unsupported }

/// <summary>
/// One bubble in the timeline. Albums (several TDLib messages sharing media_album_id) are a single
/// view-model holding all their messages so they render as one grid.
/// </summary>
public sealed partial class MessageViewModel : TimelineItem
{
    private readonly TdSession _session;
    private readonly ChatViewModel _chat;
    private readonly List<TdApi.Message> _messages = new();
    private bool _replyLoaded;

    public TdApi.Message Message { get; private set; }
    public IReadOnlyList<TdApi.Message> Messages => _messages;
    public long Id => Message.Id;
    public long ChatId => Message.ChatId;
    public long AlbumId => Message.MediaAlbumId;
    public bool IsGallery => _messages.Count > 1 && AlbumId == 0;
    public string GalleryTitle => $"View all {_messages.Count} photos";
    public string? GalleryOverflow => _messages.Count > 4 ? $"+{_messages.Count - 4}" : null;
    public bool CanSaveGallery => !_chat.IsProtected;
    public bool AutoLoadPhotos => AutoDownloadAllowed(Message.Content);
    public event Action? GalleryChanged;
    public DateTime LocalDate => DateTimeOffset.FromUnixTimeSeconds(Message.Date).LocalDateTime;
    public bool IsOutgoing => Message.IsOutgoing && !Message.IsChannelPost;
    public bool IsChannelPost => Message.IsChannelPost;
    public bool IsService => Kind == MessageKind.Service;
    public bool IsScheduled => Message.SchedulingState != null;
    public long SenderKey => ChatInfo.SenderKey(Message.SenderId);

    [ObservableProperty] private MessageKind _kind;
    [ObservableProperty] private TdApi.FormattedText? _text;
    [ObservableProperty] private string _serviceText = "";
    [ObservableProperty] private string _senderName = "";
    [ObservableProperty] private int _senderColor;
    [ObservableProperty] private AvatarModel? _senderAvatar;
    [ObservableProperty] private bool _showSender;
    [ObservableProperty] private bool _showAvatar;
    [ObservableProperty] private bool _reserveAvatarSpace;
    [ObservableProperty] private bool _isGroupStart = true;
    [ObservableProperty] private bool _isGroupEnd = true;
    [ObservableProperty] private string _time = "";
    [ObservableProperty] private bool _isEdited;
    [ObservableProperty] private string? _viewsText;
    [ObservableProperty] private DeliveryState _delivery;
    [ObservableProperty] private string? _sendError;
    [ObservableProperty] private string? _forwardedFrom;
    [ObservableProperty] private string? _replySender;
    [ObservableProperty] private string? _replyText;
    [ObservableProperty] private int _replySenderColor;
    [ObservableProperty] private long _replyToMessageId;
    [ObservableProperty] private string? _viaBot;
    [ObservableProperty] private string? _authorSignature;
    [ObservableProperty] private MediaModel? _media;
    [ObservableProperty] private DocumentModel? _document;
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isHighlighted;
    [ObservableProperty] private bool _isPinned;
    [ObservableProperty] private bool _isJumbo;
    [ObservableProperty] private string? _jumboText;
    [ObservableProperty] private string? _linkSite;
    [ObservableProperty] private string? _linkTitle;
    [ObservableProperty] private string? _linkDescription;
    [ObservableProperty] private string? _linkUrl;
    [ObservableProperty] private string? _locationText;
    [ObservableProperty] private string? _contactName;
    [ObservableProperty] private string? _contactPhone;
    [ObservableProperty] private long _contactUserId;
    [ObservableProperty] private string? _pollQuestion;
    [ObservableProperty] private string? _pollMeta;
    [ObservableProperty] private IReadOnlyList<PollOptionModel>? _pollOptions;
    [ObservableProperty] private bool _pollCanVote;
    [ObservableProperty] private string? _callText;
    [ObservableProperty] private bool _callMissed;
    [ObservableProperty] private string? _unsupportedText;
    [ObservableProperty] private string? _translation;
    public ObservableCollection<MediaModel> AlbumItems { get; } = [];
    public ObservableCollection<DocumentModel> AlbumDocuments { get; } = [];
    public ObservableCollection<ReactionItem> Reactions { get; } = [];
    public bool HasReactions => Reactions.Count > 0;

    /// <summary>En-spaces reserved after the text so the time/status overlay never covers it.</summary>
    public int MetaReserve =>
        Time.Length + 2
        + (IsEdited ? 7 : 0)
        + (ViewsText != null ? ViewsText.Length + 3 : 0)
        + (AuthorSignature != null ? AuthorSignature.Length + 1 : 0)
        + (IsPinned ? 2 : 0)
        + (IsOutgoing ? 3 : 0);

    /// <summary>Photo/video/GIF/album without caption, reply or forward header: rendered without a bubble frame.</summary>
    public bool IsMediaOnly => Kind is MessageKind.Photo or MessageKind.Video or MessageKind.Animation or MessageKind.Album
        && Text == null && ReplySender == null && ForwardedFrom == null && !ShowSender && AlbumDocuments.Count == 0;

    public MessageViewModel(TdSession session, ChatViewModel chat, TdApi.Message message)
    {
        _session = session;
        _chat = chat;
        Message = message;
        _messages.Add(message);
        Reactions.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasReactions));
        Build();
    }

    public bool Contains(long messageId) => _messages.Any(m => m.Id == messageId);

    /// <summary>Adds another message of the same album and rebuilds the grid.</summary>
    public void AddToAlbum(TdApi.Message m)
    {
        if (Contains(m.Id)) return;
        _messages.Add(m);
        if (m.Id < _messages[^2].Id) _messages.Sort((a, b) => a.Id.CompareTo(b.Id));
        RebuildAlbum();
    }

    internal void AddGalleryPhotos(List<TdApi.Message> photos)
    {
        _messages.AddRange(photos);
        _messages.Sort((a, b) => a.Id.CompareTo(b.Id));
        RebuildAlbum();
    }

    public void Replace(long oldId, TdApi.Message m)
    {
        var i = _messages.FindIndex(x => x.Id == oldId);
        if (i < 0) return;
        _messages[i] = m;
        _messages.Sort((a, b) => a.Id.CompareTo(b.Id));
        RebuildAlbum();
    }

    /// <summary>Removes one message; returns true when the bubble is now empty.</summary>
    public bool Remove(long id)
    {
        _messages.RemoveAll(m => m.Id == id);
        if (_messages.Count == 0) { GalleryChanged?.Invoke(); return true; }
        RebuildAlbum();
        return false;
    }

    private void RebuildAlbum()
    {
        Message = IsGallery ? _messages[^1] :
            _messages.FirstOrDefault(x => MessagePreview.Caption(x.Content) is { Length: > 0 }) ?? _messages[^1];
        Build();
        GalleryChanged?.Invoke();
    }

    public void UpdateContent(long id, TdApi.MessageContent content)
    {
        var m = _messages.FirstOrDefault(x => x.Id == id);
        if (m == null) return;
        m.Content = content;
        Build();
        GalleryChanged?.Invoke();
    }

    public void UpdateEdited(long id, int editDate)
    {
        var m = _messages.FirstOrDefault(x => x.Id == id);
        if (m == null) return;
        m.EditDate = editDate;
        IsEdited = Message.EditDate > 0;
    }

    public void UpdateInteraction(long id, TdApi.MessageInteractionInfo? info)
    {
        var m = _messages.FirstOrDefault(x => x.Id == id);
        if (m == null) return;
        m.InteractionInfo = info;
        BuildInteraction();
        if (IsGallery) GalleryChanged?.Invoke();
    }

    public void SetPinned(long id, bool pinned)
    {
        var m = _messages.FirstOrDefault(x => x.Id == id);
        if (m != null) m.IsPinned = pinned;
        IsPinned = _messages.Any(x => x.IsPinned);
    }

    public void RefreshDelivery()
    {
        var chat = _session.Cache.GetChat(ChatId);
        if (!IsOutgoing || chat == null) { Delivery = DeliveryState.None; return; }
        if (ChatInfo.KindOf(chat, _session.Cache) == ChatKind.SavedMessages) { Delivery = DeliveryState.Sent; return; }
        var states = _messages.Select(m => m.SendingState).ToList();
        if (states.Any(s => s is TdApi.MessageSendingState.MessageSendingStateFailed))
        {
            Delivery = DeliveryState.Failed;
            var f = states.OfType<TdApi.MessageSendingState.MessageSendingStateFailed>().First();
            SendError = string.IsNullOrEmpty(f.Error?.Message) ? "Not sent" : TdErrors.Describe(f.Error);
        }
        else if (states.Any(s => s is TdApi.MessageSendingState.MessageSendingStatePending)) Delivery = DeliveryState.Pending;
        else Delivery = Message.Id <= chat.LastReadOutboxMessageId ? DeliveryState.Read
            : _session is Core.WhatsApp.WaSession wa && Message.Id <= wa.LastDeliveredOf(chat.Id) ? DeliveryState.Delivered
            : DeliveryState.Sent;
    }

    private void Build()
    {
        var m = Message;
        var cache = _session.Cache;
        Time = Formatting.Time(DateTimeOffset.FromUnixTimeSeconds(m.Date).ToLocalTime());
        IsEdited = m.EditDate > 0 && m.ViaBotUserId == 0;
        IsPinned = _messages.Any(x => x.IsPinned);
        AuthorSignature = string.IsNullOrEmpty(m.AuthorSignature) ? null : m.AuthorSignature;
        ViaBot = m.ViaBotUserId != 0 && cache.GetUser(m.ViaBotUserId) is { } bot ? "via @" + ChatInfo.PrimaryUsername(bot.Usernames) : null;

        // Sender (shown in groups for incoming messages)
        SenderName = ChatInfo.SenderName(m.SenderId, cache);
        SenderColor = m.SenderId switch
        {
            TdApi.MessageSender.MessageSenderUser u when cache.GetUser(u.UserId) is { } user => PaletteIndex(user.AccentColorId, user.Id),
            TdApi.MessageSender.MessageSenderChat c when cache.GetChat(c.ChatId) is { } ch => PaletteIndex(ch.AccentColorId, ch.Id),
            _ => 0,
        };

        ForwardedFrom = m.ForwardInfo?.Origin switch
        {
            TdApi.MessageOrigin.MessageOriginUser u => ChatInfo.UserName(cache.GetUser(u.SenderUserId)),
            TdApi.MessageOrigin.MessageOriginHiddenUser h => h.SenderName,
            TdApi.MessageOrigin.MessageOriginChat c => cache.GetChat(c.SenderChatId)?.Title ?? "a chat",
            TdApi.MessageOrigin.MessageOriginChannel ch => cache.GetChat(ch.ChatId)?.Title ?? "a channel",
            _ => null,
        };

        if (m.ReplyTo is TdApi.MessageReplyTo.MessageReplyToMessage r)
        {
            ReplyToMessageId = r.ChatId == 0 || r.ChatId == m.ChatId ? r.MessageId : 0;
            if (r.Quote?.Text?.Text is { Length: > 0 } q) ReplyText = MessagePreview.OneLine(q);
            if (r.Origin != null)
            {
                ReplySender = r.Origin switch
                {
                    TdApi.MessageOrigin.MessageOriginUser u => ChatInfo.UserName(cache.GetUser(u.SenderUserId)),
                    TdApi.MessageOrigin.MessageOriginHiddenUser h => h.SenderName,
                    TdApi.MessageOrigin.MessageOriginChannel c => cache.GetChat(c.ChatId)?.Title,
                    TdApi.MessageOrigin.MessageOriginChat c => cache.GetChat(c.SenderChatId)?.Title,
                    _ => null,
                };
                if (r.Content != null) ReplyText ??= MessagePreview.OneLine(MessagePreview.Summary(r.Content));
            }
            ReplySender ??= "Reply";
            ReplyText ??= "Loading…";
        }
        else if (m.ReplyTo is TdApi.MessageReplyTo.MessageReplyToStory)
        {
            ReplySender = "Story";
            ReplyText = "Reply to a story";
            _replyLoaded = true;
        }

        BuildContent();
        BuildInteraction();
        RefreshDelivery();
    }

    partial void OnTimeChanged(string value) => OnPropertyChanged(nameof(MetaReserve));
    partial void OnIsEditedChanged(bool value) => OnPropertyChanged(nameof(MetaReserve));
    partial void OnViewsTextChanged(string? value) => OnPropertyChanged(nameof(MetaReserve));
    partial void OnAuthorSignatureChanged(string? value) => OnPropertyChanged(nameof(MetaReserve));
    partial void OnIsPinnedChanged(bool value) => OnPropertyChanged(nameof(MetaReserve));

    partial void OnKindChanged(MessageKind value) => OnPropertyChanged(nameof(IsMediaOnly));
    partial void OnTextChanged(TdApi.FormattedText? value) => OnPropertyChanged(nameof(IsMediaOnly));
    partial void OnShowSenderChanged(bool value) => OnPropertyChanged(nameof(IsMediaOnly));
    partial void OnReplySenderChanged(string? value) => OnPropertyChanged(nameof(IsMediaOnly));
    partial void OnForwardedFromChanged(string? value) => OnPropertyChanged(nameof(IsMediaOnly));

    private static int PaletteIndex(int accent, long id) => accent is >= 0 and < 7 ? accent : (int)(Math.Abs(id) % 7);

    private bool AutoDownloadAllowed(TdApi.MessageContent content)
    {
        var rules = AppHost.Current.Settings.Current.AutoDownload;
        var chat = _session.Cache.GetChat(ChatId);
        var kind = chat == null ? ChatKind.Private : ChatInfo.KindOf(chat, _session.Cache);
        var personal = ChatInfo.IsPersonal(kind);
        var group = ChatInfo.IsGroup(kind);
        bool Pick(bool p, bool g, bool c) => personal ? p : group ? g : c;
        return content switch
        {
            TdApi.MessageContent.MessagePhoto => Pick(rules.PhotosPrivate, rules.PhotosGroups, rules.PhotosChannels),
            TdApi.MessageContent.MessageVideo v => Pick(rules.VideosPrivate, rules.VideosGroups, rules.VideosChannels) && (v.Video?.Video_?.Size ?? 0) <= rules.MaxVideoSizeMb * 1024 * 1024,
            TdApi.MessageContent.MessageAnimation or TdApi.MessageContent.MessageSticker => rules.StickersAndGifs,
            TdApi.MessageContent.MessageDocument => Pick(rules.FilesPrivate, rules.FilesGroups, rules.FilesChannels),
            TdApi.MessageContent.MessageAudio => Pick(rules.FilesPrivate, rules.FilesGroups, rules.FilesChannels),
            TdApi.MessageContent.MessageVideoNote => rules.VoiceNotes,
            _ => true,
        };
    }

    private void BuildContent()
    {
        var m = Message;
        Text = null;
        Media = null;
        Document = null;
        IsJumbo = false;
        if (IsGallery)
        {
            Kind = MessageKind.Gallery;
            // Only the cover participates in chat layout and automatic downloads.
            var cover = _messages.Take(4).ToArray();
            if (!AlbumItems.Select(x => x.MessageId).SequenceEqual(cover.Select(x => x.Id)))
            {
                var previous = AlbumItems.ToDictionary(x => x.MessageId);
                AlbumItems.Clear();
                foreach (var x in cover)
                    AlbumItems.Add(previous.GetValueOrDefault(x.Id) ??
                        new MediaModel(_session, x.ChatId, x.Id, MediaKind.Photo, x.Content, AutoLoadPhotos));
                LayoutAlbum();
            }
            Text = _messages.Select(x => CaptionOf(x.Content)).FirstOrDefault(c => c?.Text?.Length > 0);
            OnPropertyChanged(nameof(GalleryTitle));
            OnPropertyChanged(nameof(GalleryOverflow));
            return;
        }
        AlbumItems.Clear();
        AlbumDocuments.Clear();
        LinkSite = LinkTitle = LinkDescription = LinkUrl = null;

        if (MessagePreview.IsService(m.Content))
        {
            Kind = MessageKind.Service;
            ServiceText = MessagePreview.ServiceText(m, _session.Cache);
            return;
        }

        if (_messages.Count > 1)
        {
            Kind = MessageKind.Album;
            foreach (var x in _messages)
            {
                switch (x.Content)
                {
                    case TdApi.MessageContent.MessagePhoto:
                        AlbumItems.Add(new MediaModel(_session, x.ChatId, x.Id, MediaKind.Photo, x.Content, AutoDownloadAllowed(x.Content)));
                        break;
                    case TdApi.MessageContent.MessageVideo:
                        AlbumItems.Add(new MediaModel(_session, x.ChatId, x.Id, MediaKind.Video, x.Content, AutoDownloadAllowed(x.Content)));
                        break;
                    case TdApi.MessageContent.MessageDocument or TdApi.MessageContent.MessageAudio:
                        AlbumDocuments.Add(new DocumentModel(_session, x.ChatId, x.Id, x.Content, AutoDownloadAllowed(x.Content)));
                        break;
                }
            }
            LayoutAlbum();
            var cap = _messages.Select(x => CaptionOf(x.Content)).FirstOrDefault(c => c?.Text?.Length > 0);
            Text = cap;
            return;
        }

        switch (m.Content)
        {
            case TdApi.MessageContent.MessageText t:
                Kind = MessageKind.Text;
                Text = t.Text;
                var plain = t.Text?.Text ?? "";
                if (EmojiOnly(plain) is { } count && count <= 3 && (t.Text?.Entities?.Length ?? 0) == 0)
                {
                    IsJumbo = true;
                    JumboText = plain.Trim();
                }
                if (t.LinkPreview is { } lp)
                {
                    LinkSite = string.IsNullOrEmpty(lp.SiteName) ? lp.DisplayUrl : lp.SiteName;
                    LinkTitle = string.IsNullOrEmpty(lp.Title) ? null : lp.Title;
                    LinkDescription = string.IsNullOrEmpty(lp.Description?.Text) ? null : Truncate(lp.Description.Text, 300);
                    LinkUrl = lp.Url;
                }
                break;
            case TdApi.MessageContent.MessagePhoto p:
                Kind = MessageKind.Photo;
                Media = new MediaModel(_session, m.ChatId, m.Id, MediaKind.Photo, p, AutoDownloadAllowed(p));
                Text = NonEmpty(p.Caption);
                break;
            case TdApi.MessageContent.MessageVideo v:
                Kind = MessageKind.Video;
                Media = new MediaModel(_session, m.ChatId, m.Id, MediaKind.Video, v, AutoDownloadAllowed(v));
                Text = NonEmpty(v.Caption);
                break;
            case TdApi.MessageContent.MessageAnimation a:
                Kind = MessageKind.Animation;
                Media = new MediaModel(_session, m.ChatId, m.Id, MediaKind.Animation, a, AutoDownloadAllowed(a));
                Text = NonEmpty(a.Caption);
                break;
            case TdApi.MessageContent.MessageSticker s:
                Kind = MessageKind.Sticker;
                Media = new MediaModel(_session, m.ChatId, m.Id, MediaKind.Sticker, s, AutoDownloadAllowed(s));
                break;
            case TdApi.MessageContent.MessageVideoNote vn:
                Kind = MessageKind.VideoNote;
                Media = new MediaModel(_session, m.ChatId, m.Id, MediaKind.VideoNote, vn, AutoDownloadAllowed(vn));
                break;
            case TdApi.MessageContent.MessageDocument d:
                Kind = MessageKind.Document;
                Document = new DocumentModel(_session, m.ChatId, m.Id, d, AutoDownloadAllowed(d));
                Text = NonEmpty(d.Caption);
                break;
            case TdApi.MessageContent.MessageAudio au:
                Kind = MessageKind.Audio;
                Document = new DocumentModel(_session, m.ChatId, m.Id, au, AutoDownloadAllowed(au));
                Text = NonEmpty(au.Caption);
                break;
            case TdApi.MessageContent.MessageVoiceNote vo:
                Kind = MessageKind.Voice;
                Document = new DocumentModel(_session, m.ChatId, m.Id, vo, true);
                Text = NonEmpty(vo.Caption);
                break;
            case TdApi.MessageContent.MessageAnimatedEmoji ae:
                Kind = MessageKind.Text;
                IsJumbo = true;
                JumboText = ae.Emoji;
                Text = new TdApi.FormattedText { Text = ae.Emoji, Entities = [] };
                break;
            case TdApi.MessageContent.MessageDice dice:
                Kind = MessageKind.Dice;
                IsJumbo = true;
                JumboText = dice.Emoji;
                Text = new TdApi.FormattedText { Text = $"{dice.Emoji}  {dice.Value}", Entities = [] };
                break;
            case TdApi.MessageContent.MessageLocation loc:
                Kind = MessageKind.Location;
                LocationText = FormatLocation(loc.Location);
                break;
            case TdApi.MessageContent.MessageLiveLocation live:
                Kind = MessageKind.Location;
                LocationText = "Live location · " + FormatLocation(live.Location?.Location);
                break;
            case TdApi.MessageContent.MessageVenue venue:
                Kind = MessageKind.Location;
                LocationText = $"{venue.Venue?.Title}\n{venue.Venue?.Address}";
                break;
            case TdApi.MessageContent.MessageContact c:
                Kind = MessageKind.Contact;
                ContactName = $"{c.Contact?.FirstName} {c.Contact?.LastName}".Trim();
                ContactPhone = c.Contact?.PhoneNumber is { Length: > 0 } ph ? "+" + ph.TrimStart('+') : null;
                ContactUserId = c.Contact?.UserId ?? 0;
                break;
            case TdApi.MessageContent.MessagePoll poll:
                Kind = MessageKind.Poll;
                BuildPoll(poll.Poll);
                break;
            case TdApi.MessageContent.MessageCall call:
                Kind = MessageKind.Call;
                CallText = MessagePreview.CallText(call);
                CallMissed = call.DiscardReason is TdApi.CallDiscardReason.CallDiscardReasonMissed or TdApi.CallDiscardReason.CallDiscardReasonDeclined;
                break;
            default:
                Kind = MessageKind.Unsupported;
                UnsupportedText = $"{MessagePreview.Summary(m.Content)} — this message type isn't supported in TeleSimple yet. Open it in the official {_session.PlatformName} app to view it.";
                break;
        }
    }

    private void LayoutAlbum()
    {
        // Simple balanced grid: one row up to 2 items, then rows of 2-3.
        var n = AlbumItems.Count;
        const double total = 400;
        if (n == 0) return;
        var perRow = n <= 2 ? n : n == 4 ? 2 : 3;
        foreach (var item in AlbumItems)
        {
            var w = (total - (perRow - 1) * 2) / perRow;
            item.DisplayWidth = Math.Floor(w);
            item.DisplayHeight = Math.Floor(n == 1 ? w * item.AspectHeight / item.AspectWidth : perRow == 2 ? w * 0.85 : w);
        }
    }

    private static TdApi.FormattedText? CaptionOf(TdApi.MessageContent c) => c switch
    {
        TdApi.MessageContent.MessagePhoto p => p.Caption,
        TdApi.MessageContent.MessageVideo v => v.Caption,
        TdApi.MessageContent.MessageDocument d => d.Caption,
        TdApi.MessageContent.MessageAudio a => a.Caption,
        _ => null,
    };

    private void BuildPoll(TdApi.Poll poll)
    {
        PollQuestion = poll.Question?.Text;
        var voted = poll.Options?.Any(o => o.IsChosen) == true;
        var showResults = voted || poll.IsClosed || poll.CanSeeResults;
        var correct = poll.Type is TdApi.PollType.PollTypeQuiz q ? q.CorrectOptionIds ?? [] : [];
        PollOptions = (poll.Options ?? []).Select((o, i) => new PollOptionModel
        {
            Index = i, Text = o.Text?.Text ?? "", Percent = o.VotePercentage, Voters = o.VoterCount,
            IsChosen = o.IsChosen, IsCorrect = correct.Contains(i), ShowResults = showResults,
        }).ToList();
        PollCanVote = !voted && !poll.IsClosed;
        var kind = poll.Type is TdApi.PollType.PollTypeQuiz ? "Quiz" : poll.IsAnonymous ? "Anonymous poll" : "Public poll";
        PollMeta = $"{kind} · {poll.TotalVoterCount} {(poll.TotalVoterCount == 1 ? "vote" : "votes")}{(poll.IsClosed ? " · Final results" : "")}";
    }

    private void BuildInteraction()
    {
        // Each gallery photo has its own reactions, shown on its tile in the grid.
        var info = IsGallery ? null : Message.InteractionInfo;
        ViewsText = IsChannelPost && info?.ViewCount > 0 ? Formatting.Count(info.ViewCount) : null;
        var reactions = info?.Reactions?.Reactions ?? [];
        // Update in place to avoid flicker.
        var keep = new List<ReactionItem>();
        foreach (var r in reactions)
        {
            var key = ReactionKey(r.Type);
            var existing = Reactions.FirstOrDefault(x => ReactionKey(x.Type) == key);
            if (existing == null) { existing = new ReactionItem { Type = r.Type }; Reactions.Add(existing); }
            existing.Count = r.TotalCount;
            existing.IsChosen = r.IsChosen;
            keep.Add(existing);
        }
        foreach (var gone in Reactions.Except(keep).ToList()) Reactions.Remove(gone);
    }

    public static string ReactionKey(TdApi.ReactionType t) => t switch
    {
        TdApi.ReactionType.ReactionTypeEmoji e => "e:" + e.Emoji,
        TdApi.ReactionType.ReactionTypeCustomEmoji c => "c:" + c.CustomEmojiId,
        _ => "paid",
    };

    /// <summary>Loads the replied-to message preview the first time the bubble is shown.</summary>
    public async void Realize()
    {
        Media?.Realize();
        foreach (var a in AlbumItems) a.Realize();
        if (ShowAvatar && SenderAvatar == null) SenderAvatar = AvatarModel.ForSender(_session, Message.SenderId);
        if (_replyLoaded || Message.ReplyTo is not TdApi.MessageReplyTo.MessageReplyToMessage r) return;
        _replyLoaded = true;
        var local = ReplyToMessageId != 0 ? _chat.FindLoaded(ReplyToMessageId)?.Messages.FirstOrDefault(x => x.Id == ReplyToMessageId) : null;
        var replied = local ?? await _session.GetRepliedMessageAsync(ChatId, Message.Id);
        if (replied == null)
        {
            if (ReplyText == "Loading…") ReplyText = "Deleted message";
            return;
        }
        ReplySender = replied.IsOutgoing && !replied.IsChannelPost ? "You" : ChatInfo.SenderName(replied.SenderId, _session.Cache);
        ReplySenderColor = replied.SenderId is TdApi.MessageSender.MessageSenderUser u && _session.Cache.GetUser(u.UserId) is { } user ? PaletteIndex(user.AccentColorId, user.Id) : 0;
        if (r.Quote?.Text?.Text is not { Length: > 0 })
            ReplyText = MessagePreview.OneLine(MessagePreview.IsService(replied.Content) ? MessagePreview.ServiceText(replied, _session.Cache) : MessagePreview.Summary(replied.Content));
    }

    public void SetGrouping(bool groupStart, bool groupEnd, bool isGroupChat)
    {
        IsGroupStart = groupStart;
        IsGroupEnd = groupEnd;
        var showAvatars = isGroupChat && !IsOutgoing && !IsChannelPost && AppHost.Current.Settings.Current.ShowAvatarsInGroups;
        ShowSender = isGroupChat && !IsOutgoing && groupStart && Kind != MessageKind.Sticker && !IsChannelPost;
        ShowAvatar = showAvatars && groupEnd;
        ReserveAvatarSpace = showAvatars;
        if (ShowAvatar && SenderAvatar == null) SenderAvatar = AvatarModel.ForSender(_session, Message.SenderId);
    }

    public override string ToString() => $"{(IsOutgoing ? "You" : SenderName)}, {Time}: {PlainText()}";

    public string PlainText()
    {
        if (Kind == MessageKind.Service) return ServiceText;
        var t = Text?.Text;
        return string.IsNullOrEmpty(t) ? MessagePreview.Summary(Message.Content) : t;
    }

    private static string FormatLocation(TdApi.Location? l) =>
        l?.Latitude is { } lat && l.Longitude is { } lon
            ? $"{lat.ToString("0.00000", System.Globalization.CultureInfo.InvariantCulture)}, {lon.ToString("0.00000", System.Globalization.CultureInfo.InvariantCulture)}"
            : "Unknown location";

    public string? MapUrl => Message.Content switch
    {
        TdApi.MessageContent.MessageLocation { Location: { Latitude: { } lat, Longitude: { } lon } } =>
            $"https://www.openstreetmap.org/?mlat={lat.ToString(System.Globalization.CultureInfo.InvariantCulture)}&mlon={lon.ToString(System.Globalization.CultureInfo.InvariantCulture)}#map=15/{lat.ToString(System.Globalization.CultureInfo.InvariantCulture)}/{lon.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
        TdApi.MessageContent.MessageVenue { Venue.Location: { Latitude: { } lat, Longitude: { } lon } } =>
            $"https://www.openstreetmap.org/?mlat={lat.ToString(System.Globalization.CultureInfo.InvariantCulture)}&mlon={lon.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
        _ => null,
    };

    private static TdApi.FormattedText? NonEmpty(TdApi.FormattedText? t) => string.IsNullOrEmpty(t?.Text) ? null : t;

    private static string Truncate(string s, int n) => s.Length <= n ? s : TextTools.TruncateSafe(s, n) + "…";

    /// <summary>Counts emoji when the text consists only of emoji (for large "jumbo" rendering).</summary>
    private static int? EmojiOnly(string text)
    {
        text = text.Trim();
        return text.Length is 0 or > 64 ? null : EmojiCatalog.CountIfOnlyEmoji(text);
    }
}
