using TdLib;
using TeleSimple.Core.Diagnostics;

namespace TeleSimple.Core.Telegram;

public enum AttachmentKind { Auto, Photo, Video, Document, Audio, Animation, VoiceNote }

public sealed record OutgoingAttachment(string Path, AttachmentKind Kind = AttachmentKind.Auto, int Width = 0, int Height = 0, int DurationSeconds = 0, byte[]? Waveform = null);

public sealed record SendOptions(bool Silent = false, DateTimeOffset? ScheduleAt = null, bool WhenOnline = false)
{
    public TdApi.MessageSendOptions ToTd() => new()
    {
        DisableNotification = Silent,
        FromBackground = false,
        SchedulingState = ScheduleAt is { } at
            ? new TdApi.MessageSchedulingState.MessageSchedulingStateSendAtDate { SendDate = (int)at.ToUnixTimeSeconds() }
            : WhenOnline ? new TdApi.MessageSchedulingState.MessageSchedulingStateSendWhenOnline() : null,
    };
}

public partial class TdSession
{
    public static readonly string[] PhotoExtensions = [".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif"];
    public static readonly string[] VideoExtensions = [".mp4", ".mov", ".m4v", ".webm", ".mkv", ".avi"];
    public static readonly string[] AudioExtensions = [".mp3", ".m4a", ".flac", ".wav", ".ogg", ".opus", ".aac"];

    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, int> _openTopics = new();

    /// <summary>Selects the forum topic a chat view shows and sends into (0 = whole chat).</summary>
    public void SetOpenTopic(long chatId, int forumTopicId)
    {
        if (forumTopicId == 0) _openTopics.TryRemove(chatId, out _); else _openTopics[chatId] = forumTopicId;
    }

    public int OpenTopicOf(long chatId) => _openTopics.TryGetValue(chatId, out var t) ? t : 0;

    private TdApi.MessageTopic? TopicOf(long chatId) =>
        _openTopics.TryGetValue(chatId, out var t) ? new TdApi.MessageTopic.MessageTopicForum { ForumTopicId = t } : null;

    /// <summary>One page of history. TDLib may return fewer messages than requested; callers page until empty.</summary>
    public async Task<IReadOnlyList<TdApi.Message>> GetHistoryAsync(long chatId, long fromMessageId, int offset, int limit, bool onlyLocal = false)
    {
        if (_openTopics.TryGetValue(chatId, out var topic))
        {
            var th = await SendAsync(new TdApi.GetForumTopicHistory
            {
                ChatId = chatId, ForumTopicId = topic, FromMessageId = fromMessageId, Offset = offset, Limit = limit,
            }).ConfigureAwait(false);
            return th.Messages_ ?? [];
        }
        var result = await SendAsync(new TdApi.GetChatHistory
        {
            ChatId = chatId, FromMessageId = fromMessageId, Offset = offset, Limit = limit, OnlyLocal = onlyLocal,
        }).ConfigureAwait(false);
        return result.Messages_ ?? [];
    }

    public Task<TdApi.MessageProperties> GetMessagePropertiesAsync(long chatId, long messageId) =>
        SendAsync(new TdApi.GetMessageProperties { ChatId = chatId, MessageId = messageId });

    public async Task<TdApi.Message?> GetRepliedMessageAsync(long chatId, long messageId)
    {
        try { return await SendAsync(new TdApi.GetRepliedMessage { ChatId = chatId, MessageId = messageId }).ConfigureAwait(false); }
        catch (TdRequestException) { return null; }
    }

    public Task<TdApi.Message> GetMessageAsync(long chatId, long messageId) =>
        SendAsync(new TdApi.GetMessage { ChatId = chatId, MessageId = messageId });

    public async Task<TdApi.Message?> TryGetMessageAsync(long chatId, long messageId)
    {
        try { return await GetMessageAsync(chatId, messageId).ConfigureAwait(false); }
        catch (TdRequestException) { return null; }
    }

    /// <summary>Parses Telegram-style markdown (**bold**, __italic__, `code`, ```pre```, ~~strike~~, ||spoiler||, [text](url)).</summary>
    public TdApi.FormattedText ParseMarkdown(string text)
    {
        var plain = new TdApi.FormattedText { Text = text, Entities = [] };
        var client = _client ?? Executor;
        if (client == null) return plain;
        try
        {
            return client.Execute(new TdApi.ParseMarkdown { Text = plain }) ?? plain;
        }
        catch (TdException ex)
        {
            Log.Debug("td", $"parseMarkdown failed: {ex.Error.Message}");
            return plain;
        }
    }

    /// <summary>Converts formatted text back to the markdown the composer edits.</summary>
    public string ToMarkdown(TdApi.FormattedText text)
    {
        var client = _client ?? Executor;
        if (client == null) return text.Text ?? "";
        try
        {
            return client.Execute(new TdApi.GetMarkdownText { Text = text })?.Text ?? text.Text ?? "";
        }
        catch (TdException)
        {
            return text.Text ?? "";
        }
    }

    private static TdApi.InputMessageReplyTo? ReplyTo(long replyToMessageId) =>
        replyToMessageId == 0 ? null : new TdApi.InputMessageReplyTo.InputMessageReplyToMessage { MessageId = replyToMessageId };

    public Task<TdApi.Message> SendTextAsync(long chatId, TdApi.FormattedText text, long replyToMessageId = 0, SendOptions? options = null, bool disableLinkPreview = false) =>
        SendAsync(new TdApi.SendMessage
        {
            ChatId = chatId, TopicId = TopicOf(chatId),
            ReplyTo = ReplyTo(replyToMessageId),
            Options = (options ?? new SendOptions()).ToTd(),
            InputMessageContent = new TdApi.InputMessageContent.InputMessageText
            {
                Text = text,
                LinkPreviewOptions = disableLinkPreview ? new TdApi.LinkPreviewOptions { IsDisabled = true } : null,
                ClearDraft = true,
            },
        });

    public static AttachmentKind Classify(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".gif") return AttachmentKind.Animation;
        if (PhotoExtensions.Contains(ext)) return AttachmentKind.Photo;
        if (VideoExtensions.Contains(ext)) return AttachmentKind.Video;
        if (AudioExtensions.Contains(ext)) return AttachmentKind.Audio;
        return AttachmentKind.Document;
    }

    public static TdApi.InputMessageContent BuildContent(OutgoingAttachment a, TdApi.FormattedText? caption)
    {
        var file = new TdApi.InputFile.InputFileLocal { Path = a.Path };
        var kind = a.Kind == AttachmentKind.Auto ? Classify(a.Path) : a.Kind;
        return kind switch
        {
            AttachmentKind.Photo => new TdApi.InputMessageContent.InputMessagePhoto
            {
                Photo = new TdApi.InputPhoto { Photo = file, Width = a.Width, Height = a.Height, AddedStickerFileIds = [] },
                Caption = caption,
            },
            AttachmentKind.Video => new TdApi.InputMessageContent.InputMessageVideo
            {
                Video = new TdApi.InputVideo { Video = file, Width = a.Width, Height = a.Height, Duration = a.DurationSeconds, SupportsStreaming = true, AddedStickerFileIds = [] },
                Caption = caption,
            },
            AttachmentKind.Animation => new TdApi.InputMessageContent.InputMessageAnimation
            {
                Animation = new TdApi.InputAnimation { Animation = file, Width = a.Width, Height = a.Height, Duration = a.DurationSeconds, AddedStickerFileIds = [] },
                Caption = caption,
            },
            AttachmentKind.Audio => new TdApi.InputMessageContent.InputMessageAudio
            {
                Audio = new TdApi.InputAudio { Audio = file, Duration = a.DurationSeconds, Title = "", Performer = "" },
                Caption = caption,
            },
            AttachmentKind.VoiceNote => new TdApi.InputMessageContent.InputMessageVoiceNote
            {
                VoiceNote = new TdApi.InputVoiceNote { VoiceNote = file, Duration = a.DurationSeconds, Waveform = a.Waveform ?? [] },
                Caption = caption,
            },
            _ => new TdApi.InputMessageContent.InputMessageDocument
            {
                Document = new TdApi.InputDocument { Document = file, DisableContentTypeDetection = false },
                Caption = caption,
            },
        };
    }

    /// <summary>
    /// Sends files. Photos/videos are grouped into albums of up to 10 when <paramref name="group"/>
    /// is set (Telegram's own limit); the caption goes on the first item.
    /// </summary>
    public async Task SendFilesAsync(long chatId, IReadOnlyList<OutgoingAttachment> files, TdApi.FormattedText? caption, bool group, long replyToMessageId = 0, SendOptions? options = null)
    {
        if (files.Count == 0) return;
        var opts = (options ?? new SendOptions()).ToTd();
        if (files.Count == 1 || !group)
        {
            for (var i = 0; i < files.Count; i++)
            {
                await SendAsync(new TdApi.SendMessage
                {
                    ChatId = chatId, TopicId = TopicOf(chatId),
                    ReplyTo = i == 0 ? ReplyTo(replyToMessageId) : null,
                    Options = opts,
                    InputMessageContent = BuildContent(files[i], i == 0 ? caption : null),
                }).ConfigureAwait(false);
            }
            return;
        }

        // Telegram albums can't mix media and documents; keep consecutive compatible runs together.
        var batches = new List<List<OutgoingAttachment>>();
        foreach (var f in files)
        {
            var kind = f.Kind == AttachmentKind.Auto ? Classify(f.Path) : f.Kind;
            var isMedia = kind is AttachmentKind.Photo or AttachmentKind.Video;
            var last = batches.LastOrDefault();
            var lastIsMedia = last != null && Classify(last[0].Path) is AttachmentKind.Photo or AttachmentKind.Video;
            if (last == null || last.Count == 10 || lastIsMedia != isMedia || kind == AttachmentKind.Animation)
                batches.Add([f]);
            else
                last.Add(f);
        }
        var first = true;
        foreach (var batch in batches)
        {
            if (batch.Count == 1)
            {
                await SendAsync(new TdApi.SendMessage
                {
                    ChatId = chatId, TopicId = TopicOf(chatId), ReplyTo = first ? ReplyTo(replyToMessageId) : null, Options = opts,
                    InputMessageContent = BuildContent(batch[0], first ? caption : null),
                }).ConfigureAwait(false);
            }
            else
            {
                await SendAsync(new TdApi.SendMessageAlbum
                {
                    ChatId = chatId, TopicId = TopicOf(chatId),
                    ReplyTo = first ? ReplyTo(replyToMessageId) : null,
                    Options = opts,
                    InputMessageContents = batch.Select((f, i) => BuildContent(f, first && i == 0 ? caption : null)).ToArray(),
                }).ConfigureAwait(false);
            }
            first = false;
        }
    }

    public Task<TdApi.Message> SendStickerAsync(long chatId, TdApi.Sticker sticker, long replyToMessageId = 0) =>
        SendAsync(new TdApi.SendMessage
        {
            ChatId = chatId, TopicId = TopicOf(chatId), ReplyTo = ReplyTo(replyToMessageId), Options = new TdApi.MessageSendOptions(),
            InputMessageContent = new TdApi.InputMessageContent.InputMessageSticker
            {
                Sticker = new TdApi.InputSticker { Sticker = new TdApi.InputFile.InputFileId { Id = sticker.Sticker_.Id }, Width = sticker.Width, Height = sticker.Height },
                Emoji = sticker.Emoji,
            },
        });

    public Task<TdApi.Message> SendAnimationAsync(long chatId, TdApi.Animation animation, long replyToMessageId = 0) =>
        SendAsync(new TdApi.SendMessage
        {
            ChatId = chatId, TopicId = TopicOf(chatId), ReplyTo = ReplyTo(replyToMessageId), Options = new TdApi.MessageSendOptions(),
            InputMessageContent = new TdApi.InputMessageContent.InputMessageAnimation
            {
                Animation = new TdApi.InputAnimation
                {
                    Animation = new TdApi.InputFile.InputFileId { Id = animation.Animation_.Id },
                    Width = animation.Width, Height = animation.Height, Duration = animation.Duration, AddedStickerFileIds = [],
                },
            },
        });

    public Task<TdApi.Message> EditTextAsync(long chatId, long messageId, TdApi.FormattedText text) =>
        SendAsync(new TdApi.EditMessageText
        {
            ChatId = chatId, MessageId = messageId,
            InputMessageContent = new TdApi.InputMessageContent.InputMessageText { Text = text },
        });

    public Task<TdApi.Message> EditCaptionAsync(long chatId, long messageId, TdApi.FormattedText caption) =>
        SendAsync(new TdApi.EditMessageCaption { ChatId = chatId, MessageId = messageId, Caption = caption });

    public Task DeleteMessagesAsync(long chatId, long[] ids, bool forEveryone) =>
        SendAsync(new TdApi.DeleteMessages { ChatId = chatId, MessageIds = ids, Revoke = forEveryone });

    public Task<TdApi.Messages> ForwardMessagesAsync(long toChatId, long fromChatId, long[] ids, bool hideSender = false, bool silent = false) =>
        SendAsync(new TdApi.ForwardMessages
        {
            ChatId = toChatId, FromChatId = fromChatId, MessageIds = ids,
            Options = new TdApi.MessageSendOptions { DisableNotification = silent },
            SendCopy = hideSender, RemoveCaption = false,
        });

    public Task ResendMessagesAsync(long chatId, long[] ids) =>
        SendAsync(new TdApi.ResendMessages { ChatId = chatId, MessageIds = ids });

    public Task AddReactionAsync(long chatId, long messageId, string emoji) =>
        SendAsync(new TdApi.AddMessageReaction
        {
            ChatId = chatId, MessageId = messageId,
            ReactionType = new TdApi.ReactionType.ReactionTypeEmoji { Emoji = emoji },
            IsBig = false, UpdateRecentReactions = true,
        });

    public Task RemoveReactionAsync(long chatId, long messageId, TdApi.ReactionType type) =>
        SendAsync(new TdApi.RemoveMessageReaction { ChatId = chatId, MessageId = messageId, ReactionType = type });

    public Task<TdApi.AvailableReactions> GetAvailableReactionsAsync(long chatId, long messageId) =>
        SendAsync(new TdApi.GetMessageAvailableReactions { ChatId = chatId, MessageId = messageId, RowSize = 8 });

    public Task PinMessageAsync(long chatId, long messageId, bool silent, bool onlyForSelf) =>
        SendAsync(new TdApi.PinChatMessage { ChatId = chatId, MessageId = messageId, DisableNotification = silent, OnlyForSelf = onlyForSelf });

    public Task UnpinMessageAsync(long chatId, long messageId) =>
        SendAsync(new TdApi.UnpinChatMessage { ChatId = chatId, MessageId = messageId });

    public async Task<TdApi.Message?> GetPinnedMessageAsync(long chatId)
    {
        try { return await SendAsync(new TdApi.GetChatPinnedMessage { ChatId = chatId }).ConfigureAwait(false); }
        catch (TdRequestException ex) when (ex.IsNotFound) { return null; }
    }

    public async Task<IReadOnlyList<TdApi.Message>> GetPinnedMessagesAsync(long chatId, int limit = 50)
    {
        var found = await SendAsync(new TdApi.SearchChatMessages
        {
            ChatId = chatId, Query = "", FromMessageId = 0, Offset = 0, Limit = limit,
            Filter = new TdApi.SearchMessagesFilter.SearchMessagesFilterPinned(),
        }).ConfigureAwait(false);
        return found.Messages ?? [];
    }

    public async Task<string?> GetMessageLinkAsync(long chatId, long messageId)
    {
        try
        {
            var link = await SendAsync(new TdApi.GetMessageLink { ChatId = chatId, MessageId = messageId }).ConfigureAwait(false);
            return link.Link;
        }
        catch (TdRequestException)
        {
            return null; // private chats have no links
        }
    }

    public Task<TdApi.FormattedText> TranslateMessageAsync(long chatId, long messageId, string toLanguage) =>
        SendAsync(new TdApi.TranslateMessageText { ChatId = chatId, MessageId = messageId, ToLanguageCode = toLanguage, Tone = "" });

    public Task<TdApi.ReportChatResult> ReportMessagesAsync(long chatId, long[] messageIds, byte[]? optionId = null, string text = "") =>
        SendAsync(new TdApi.ReportChat { ChatId = chatId, MessageIds = messageIds, OptionId = optionId ?? [], Text = text });

    public void SendChatAction(long chatId, TdApi.ChatAction action) =>
        Post(new TdApi.SendChatAction { ChatId = chatId, Action = action });

    public async Task<IReadOnlyList<TdApi.Message>> GetScheduledMessagesAsync(long chatId)
    {
        var result = await SendAsync(new TdApi.GetChatScheduledMessages { ChatId = chatId }).ConfigureAwait(false);
        return result.Messages_ ?? [];
    }

    /// <summary>Sends a scheduled message immediately (scheduling state null = send now).</summary>
    public Task SendScheduledNowAsync(long chatId, long messageId) =>
        SendAsync(new TdApi.EditMessageSchedulingState { ChatId = chatId, MessageId = messageId, SchedulingState = null });

    public Task<TdApi.Message> GetMessageByDateAsync(long chatId, DateTimeOffset date) =>
        SendAsync(new TdApi.GetChatMessageByDate { ChatId = chatId, Date = (int)date.ToUnixTimeSeconds() });

    /// <summary>Votes using zero-based option indexes (empty array retracts the vote).</summary>
    public async Task VotePollAsync(long chatId, long messageId, int[] optionIds) =>
        await SendAsync(new TdApi.SetPollAnswer { ChatId = chatId, MessageId = messageId, OptionIds = optionIds }).ConfigureAwait(false);
}
