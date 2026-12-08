using System.Collections.Concurrent;
using System.Text.Json;
using TdLib;
using TeleSimple.Core.Diagnostics;
using TeleSimple.Core.Telegram;

namespace TeleSimple.Core.WhatsApp;

/// <summary>Conversion of stored WhatsApp chats/messages into TDLib objects, and incoming traffic.</summary>
public sealed partial class WaSession
{
    public static readonly string[] QuickReactions = ["👍", "❤️", "😂", "😮", "😢", "🙏"];

    private sealed record FileRef(string Jid, long MessageId);
    private readonly ConcurrentDictionary<string, int> _fileIds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, FileRef> _fileRefs = new();
    private readonly ConcurrentDictionary<int, Task<string?>> _downloads = new();
    private int _nextFileId = 1;

    // ---------------------------------------------------------------- chats

    private string TitleOf(string jid)
    {
        if (jid == _myJid) return "Message yourself";
        var c = _store.GetChat(jid);
        if (IsGroupJid(jid)) return c is { Name.Length: > 0 } ? c.Name : "WhatsApp group";
        return DisplayNameOf(jid);
    }

    private static TdApi.ChatList ListOf(WaChat c) => c.Archived ? new TdApi.ChatList.ChatListArchive() : new TdApi.ChatList.ChatListMain();

    private static long OrderOf(WaChat c)
    {
        var ts = Math.Max(1, c.Last?.Ts ?? c.LastTs);
        if (c.Draft.Length > 0) ts = Math.Max(ts, c.LastTs);
        return c.PinnedTs > 0 ? (1L << 40) + c.PinnedTs : ts;
    }

    private static TdApi.ChatPosition[] PositionsOf(WaChat c) =>
    [
        new TdApi.ChatPosition { List = ListOf(c), Order = OrderOf(c), IsPinned = c.PinnedTs > 0 },
    ];

    private int MuteForSeconds(WaChat c)
    {
        if (c.MuteEnd == 0) return 0;
        if (c.MuteEnd < 0) return MuteForever;
        var left = (c.MuteEnd - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) / 1000;
        return left <= 0 ? 0 : (int)Math.Min(left, MuteForever);
    }

    private TdApi.ChatNotificationSettings NotificationSettingsOf(WaChat c) => new()
    {
        UseDefaultMuteFor = false,
        MuteFor = MuteForSeconds(c),
        UseDefaultSound = true,
        UseDefaultShowPreview = true,
        ShowPreview = true,
        UseDefaultMuteStories = true,
        UseDefaultStorySound = true,
        UseDefaultShowStoryPoster = true,
        UseDefaultDisablePinnedMessageNotifications = true,
        UseDefaultDisableMentionNotifications = true,
    };

    private static TdApi.ChatPermissions PermissionsOf(bool canSend) => new()
    {
        CanSendBasicMessages = canSend,
        CanSendAudios = canSend,
        CanSendDocuments = canSend,
        CanSendPhotos = canSend,
        CanSendVideos = canSend,
        CanSendVideoNotes = false,
        CanSendVoiceNotes = canSend,
        CanSendPolls = false,
        CanSendOtherMessages = false,
        CanAddLinkPreviews = canSend,
        CanChangeInfo = false,
        CanInviteUsers = false,
        CanPinMessages = false,
        CanCreateTopics = false,
    };

    private TdApi.DraftMessage? DraftOf(WaChat c) => c.Draft.Length == 0 ? null : new TdApi.DraftMessage
    {
        Date = (int)Math.Max(1, c.LastTs),
        Content = new TdApi.DraftMessageContent.DraftMessageContentText
        {
            Text = new TdApi.FormattedText { Text = c.Draft, Entities = [] },
        },
    };

    private TdApi.Chat BuildChat(WaChat c)
    {
        var jid = c.Jid;
        var id = ChatIdFor(jid);
        TdApi.ChatType type;
        if (c.IsGroup) type = new TdApi.ChatType.ChatTypeBasicGroup { BasicGroupId = IdOf(jid) };
        else type = new TdApi.ChatType.ChatTypePrivate { UserId = EnsureUser(jid) };
        return new TdApi.Chat
        {
            Id = id,
            Type = type,
            Title = TitleOf(jid),
            AccentColorId = (int)(Math.Abs(id) % 7),
            Permissions = PermissionsOf(!c.ReadOnly),
            LastMessage = c.Last != null ? ToMessage(jid, c.Last) : null,
            Positions = PositionsOf(c),
            ChatLists = [ListOf(c)],
            IsMarkedAsUnread = c.MarkedUnread,
            CanBeDeletedOnlyForSelf = true,
            CanBeDeletedForAllUsers = false,
            UnreadCount = c.Unread,
            LastReadInboxMessageId = c.LastReadInbox,
            LastReadOutboxMessageId = c.LastReadOutbox,
            NotificationSettings = NotificationSettingsOf(c),
            AvailableReactions = new TdApi.ChatAvailableReactions.ChatAvailableReactionsSome
            {
                Reactions = QuickReactions.Select(r => (TdApi.ReactionType)new TdApi.ReactionType.ReactionTypeEmoji { Emoji = r }).ToArray(),
                MaxReactionCount = 1,
            },
            DraftMessage = DraftOf(c),
            ClientData = "",
            Photo = jid == _myJid ? null : ChatPhotoOf(jid),
            BlockList = _blocked.ContainsKey(jid) ? new TdApi.BlockList.BlockListMain() : null,
        };
    }

    private void PublishChat(WaChat c)
    {
        if (c.IsGroup) PublishBasicGroup(c.Jid, c);
        Publish(new TdApi.Update.UpdateNewChat { Chat = BuildChat(c) });
    }

    private void PublishAllChats()
    {
        foreach (var c in _store.Chats) PublishChat(c);
        PublishUnreadCounts();
    }

    private void PublishLastMessage(WaChat c)
    {
        var id = ChatIdFor(c.Jid);
        Publish(new TdApi.Update.UpdateChatLastMessage { ChatId = id, LastMessage = c.Last != null ? ToMessage(c.Jid, c.Last) : null, Positions = PositionsOf(c) });
    }

    private void PublishPositions(WaChat c)
    {
        var id = ChatIdFor(c.Jid);
        var order = OrderOf(c);
        Publish(new TdApi.Update.UpdateChatPosition { ChatId = id, Position = new TdApi.ChatPosition { List = new TdApi.ChatList.ChatListMain(), Order = c.Archived ? 0 : order, IsPinned = c.PinnedTs > 0 } });
        Publish(new TdApi.Update.UpdateChatPosition { ChatId = id, Position = new TdApi.ChatPosition { List = new TdApi.ChatList.ChatListArchive(), Order = c.Archived ? order : 0, IsPinned = c.PinnedTs > 0 } });
    }

    private void PublishReadInbox(WaChat c) =>
        Publish(new TdApi.Update.UpdateChatReadInbox { ChatId = ChatIdFor(c.Jid), LastReadInboxMessageId = c.LastReadInbox, UnreadCount = c.Unread });

    private void PublishUnreadCounts() => PublishUnreadCountsSoon();

    private void PublishUnreadCountsNow()
    {
        foreach (var archived in new[] { false, true })
        {
            int chats = 0, unmutedChats = 0, msgs = 0, unmutedMsgs = 0, marked = 0, markedUnmuted = 0, total = 0;
            foreach (var c in _store.Chats)
            {
                if (c.Archived != archived) continue;
                total++;
                var muted = MuteForSeconds(c) > 0;
                if (c.Unread > 0 || c.MarkedUnread)
                {
                    chats++;
                    if (!muted) unmutedChats++;
                    if (c.MarkedUnread && c.Unread == 0) { marked++; if (!muted) markedUnmuted++; }
                }
                msgs += c.Unread;
                if (!muted) unmutedMsgs += c.Unread;
            }
            TdApi.ChatList list = archived ? new TdApi.ChatList.ChatListArchive() : new TdApi.ChatList.ChatListMain();
            Publish(new TdApi.Update.UpdateUnreadChatCount
            {
                ChatList = list, TotalCount = total, UnreadCount = chats, UnreadUnmutedCount = unmutedChats,
                MarkedAsUnreadCount = marked, MarkedAsUnreadUnmutedCount = markedUnmuted,
            });
            Publish(new TdApi.Update.UpdateUnreadMessageCount { ChatList = list, UnreadCount = msgs, UnreadUnmutedCount = unmutedMsgs });
        }
    }

    /// <summary>Applies a change to a chat and publishes what it affects.</summary>
    private void MutateChat(string jid, Action<WaChat> change, bool positions = false, bool notifications = false, bool unread = false)
    {
        jid = J(jid);
        if (jid.Length == 0) return;
        var c = _store.GetOrAddChat(jid, out var created);
        lock (_store.Gate) change(c);
        _store.MarkChatsDirty();
        if (created) { PublishChat(c); PublishUnreadCounts(); return; }
        var id = ChatIdFor(jid);
        if (positions) PublishPositions(c);
        if (notifications) Publish(new TdApi.Update.UpdateChatNotificationSettings { ChatId = id, NotificationSettings = NotificationSettingsOf(c) });
        if (unread)
        {
            Publish(new TdApi.Update.UpdateChatIsMarkedAsUnread { ChatId = id, IsMarkedAsUnread = c.MarkedUnread });
            PublishReadInbox(c);
        }
        if (notifications || unread || positions) PublishUnreadCounts();
    }

    private void RecomputeUnread(WaChat c)
    {
        var all = _store.All(c.Jid);
        var count = all.Count(m => !m.FromMe && m.Id > c.LastReadInbox && !m.Revoked);
        c.Unread = count;
    }

    private void MarkReadLocally(string jid)
    {
        var c = _store.GetChat(jid);
        if (c == null) return;
        lock (_store.Gate)
        {
            c.MarkedUnread = false;
            c.LastReadInbox = Math.Max(c.LastReadInbox, _store.Newest(jid)?.Id ?? 0);
            c.Unread = 0;
        }
        _store.MarkChatsDirty();
        Publish(new TdApi.Update.UpdateChatIsMarkedAsUnread { ChatId = ChatIdFor(jid), IsMarkedAsUnread = false });
        PublishReadInbox(c);
        PublishUnreadCounts();
        RemoveNotifications(c);
    }

    private void RemoveChatLocally(string jid)
    {
        var c = _store.GetChat(jid);
        if (c == null) return;
        var id = ChatIdFor(jid);
        _store.RemoveChat(jid);
        Publish(new TdApi.Update.UpdateChatPosition { ChatId = id, Position = new TdApi.ChatPosition { List = ListOf(c), Order = 0 } });
        PublishUnreadCounts();
    }

    private void ClearChatLocally(string jid)
    {
        var c = _store.GetChat(jid);
        if (c == null) return;
        var ids = _store.All(jid).Select(m => m.Id).ToArray();
        _store.Clear(jid);
        lock (_store.Gate) { c.Last = null; c.Unread = 0; }
        _store.MarkChatsDirty();
        if (ids.Length > 0) Publish(new TdApi.Update.UpdateDeleteMessages { ChatId = ChatIdFor(jid), MessageIds = ids, IsPermanent = true, FromCache = false });
        PublishLastMessage(c);
        PublishReadInbox(c);
        PublishUnreadCounts();
    }

    // ---------------------------------------------------------------- messages → TDLib

    private string SenderJidOf(string chatJid, WaMessage m)
    {
        if (m.FromMe) return _myJid;
        var s = J(m.Sender);
        return s.Length > 0 ? s : chatJid;
    }

    private TdApi.MessageSender SenderOf(string chatJid, WaMessage m) =>
        new TdApi.MessageSender.MessageSenderUser { UserId = m.FromMe ? MyUserId : EnsureUser(SenderJidOf(chatJid, m)) };

    internal TdApi.Message ToMessage(string jid, WaMessage m)
    {
        var chatId = ChatIdFor(jid);
        var msg = new TdApi.Message
        {
            Id = m.Id,
            ChatId = chatId,
            SenderId = SenderOf(jid, m),
            IsOutgoing = m.FromMe,
            Date = (int)m.Ts,
            EditDate = (int)m.EditTs,
            Content = ContentOf(jid, m),
            InteractionInfo = InteractionOf(m),
            AuthorSignature = "",
            SendingState = m.Status switch
            {
                WaSendStatus.Pending => new TdApi.MessageSendingState.MessageSendingStatePending { SendingId = 0 },
                WaSendStatus.Failed => new TdApi.MessageSendingState.MessageSendingStateFailed
                {
                    Error = new TdApi.Error { Code = TdErrors.ExternalCode, Message = m.Error ?? "Not sent" },
                    CanRetry = true,
                },
                _ => null,
            },
        };
        if (m.Forwarded)
            msg.ForwardInfo = new TdApi.MessageForwardInfo
            {
                Origin = new TdApi.MessageOrigin.MessageOriginHiddenUser { SenderName = "someone" },
                Date = (int)m.Ts,
            };
        if (!string.IsNullOrEmpty(m.ReplyTo))
        {
            var target = _store.GetByWaId(jid, m.ReplyTo);
            var reply = new TdApi.MessageReplyTo.MessageReplyToMessage { ChatId = chatId, MessageId = target?.Id ?? 0 };
            if (target == null)
            {
                var rs = J(m.ReplySender);
                reply.Origin = new TdApi.MessageOrigin.MessageOriginUser { SenderUserId = rs.Length == 0 || rs == _myJid ? MyUserId : EnsureUser(rs) };
                reply.OriginSendDate = (int)m.Ts;
                if (!string.IsNullOrEmpty(m.ReplyText))
                    reply.Content = new TdApi.MessageContent.MessageText { Text = WaFormatting.FromWhatsApp(m.ReplyText) };
            }
            msg.ReplyTo = reply;
        }
        return msg;
    }

    private TdApi.MessageInteractionInfo? InteractionOf(WaMessage m)
    {
        if (m.Reactions is not { Count: > 0 } r) return null;
        var canonical = r.Keys.Concat(m.ReactionTimestamps?.Keys ?? Enumerable.Empty<string>()).Distinct()
            .Select(who => new { Sender = CanonicalReactionSender(who), Emoji = r.GetValueOrDefault(who, ""), Timestamp = m.ReactionTimestamps?.GetValueOrDefault(who) ?? 0 })
            .GroupBy(x => x.Sender).Select(g => g.OrderByDescending(x => x.Timestamp).First()).Where(x => x.Emoji.Length > 0).ToList();
        if (canonical.Count == 0) return null;
        var groups = canonical.GroupBy(x => x.Emoji).OrderByDescending(g => g.Count());
        return new TdApi.MessageInteractionInfo
        {
            Reactions = new TdApi.MessageReactions
            {
                Reactions = groups.Select(g => new TdApi.MessageReaction
                {
                    Type = new TdApi.ReactionType.ReactionTypeEmoji { Emoji = g.Key },
                    TotalCount = g.Count(),
                    IsChosen = g.Any(x => x.Sender == "me"),
                    RecentSenderIds = [],
                }).ToArray(),
                PaidReactors = [],
            },
        };
    }

    private static TdApi.FormattedText Plain(string text) => new() { Text = text, Entities = [] };

    private static TdApi.Minithumbnail? Mini(WaMessage m)
    {
        if (string.IsNullOrEmpty(m.Thumb)) return null;
        try
        {
            var bytes = Convert.FromBase64String(m.Thumb);
            var w = m.Width > 0 ? m.Width : 40;
            var h = m.Height > 0 ? m.Height : 40;
            var scale = 40.0 / Math.Max(w, h);
            return new TdApi.Minithumbnail { Width = Math.Max(1, (int)(w * scale)), Height = Math.Max(1, (int)(h * scale)), Data = bytes };
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>WhatsApp waveforms are 64 samples of 0–100; TDLib's are 5-bit packed.</summary>
    public static byte[] PackWaveform(string? base64)
    {
        if (string.IsNullOrEmpty(base64)) return [];
        byte[] samples;
        try { samples = Convert.FromBase64String(base64); } catch (FormatException) { return []; }
        var bits = new byte[(samples.Length * 5 + 7) / 8];
        for (var i = 0; i < samples.Length; i++)
        {
            var v = Math.Clamp(samples[i] * 31 / 100, 0, 31);
            var bit = i * 5;
            for (var b = 0; b < 5; b++)
                if ((v & (1 << b)) != 0) bits[(bit + b) / 8] |= (byte)(1 << ((bit + b) % 8));
        }
        return bits;
    }

    private static string ExtensionOf(WaMessage m)
    {
        if (!string.IsNullOrEmpty(m.FileName) && Path.GetExtension(m.FileName) is { Length: > 1 and <= 8 } fe) return fe.ToLowerInvariant();
        var mime = (m.Mime ?? "").Split(';')[0].Trim().ToLowerInvariant();
        return mime switch
        {
            "image/jpeg" => ".jpg",
            "image/png" => ".png",
            "image/webp" => ".webp",
            "image/gif" => ".gif",
            "video/mp4" => ".mp4",
            "video/3gpp" => ".3gp",
            "video/quicktime" => ".mov",
            "audio/ogg" => ".ogg",
            "audio/mpeg" => ".mp3",
            "audio/mp4" or "audio/aac" => ".m4a",
            "audio/amr" => ".amr",
            "application/pdf" => ".pdf",
            _ => m.Kind switch { "image" => ".jpg", "video" or "gif" => ".mp4", "voice" => ".ogg", "audio" => ".m4a", "sticker" => ".webp", _ => ".bin" },
        };
    }

    private string DefaultPathOf(string jid, WaMessage m) =>
        Path.Combine(_store.FilesDirectory, $"{IdOf(jid):x}_{m.Id}{ExtensionOf(m)}");

    private string? ExistingPathOf(string jid, WaMessage m)
    {
        if (m.LocalPath != null && File.Exists(m.LocalPath)) return m.LocalPath;
        var p = DefaultPathOf(jid, m);
        return File.Exists(p) ? p : null;
    }

    private int FileIdOf(string jid, WaMessage m)
    {
        var key = jid + "/" + m.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return _fileIds.GetOrAdd(key, _ =>
        {
            var id = Interlocked.Increment(ref _nextFileId);
            _fileRefs[id] = new FileRef(jid, m.Id);
            return id;
        });
    }

    private TdApi.File FileOf(string jid, WaMessage m)
    {
        var id = FileIdOf(jid, m);
        var path = ExistingPathOf(jid, m);
        var size = path != null ? new FileInfo(path).Length : m.Size;
        var downloading = _downloads.ContainsKey(id);
        var uploading = m.FromMe && m.Status == WaSendStatus.Pending;
        return new TdApi.File
        {
            Id = id,
            Size = size,
            ExpectedSize = size,
            Local = new TdApi.LocalFile
            {
                Path = path ?? "",
                CanBeDownloaded = path == null && !string.IsNullOrEmpty(m.Blob),
                CanBeDeleted = path != null,
                IsDownloadingActive = downloading,
                IsDownloadingCompleted = path != null,
                DownloadedSize = path != null ? size : 0,
                DownloadedPrefixSize = path != null ? size : 0,
            },
            Remote = new TdApi.RemoteFile
            {
                Id = "",
                UniqueId = m.WaId,
                IsUploadingActive = uploading,
                IsUploadingCompleted = !uploading,
                UploadedSize = uploading ? 0 : size,
            },
        };
    }

    private TdApi.MessageContent ContentOf(string jid, WaMessage m)
    {
        if (m.Revoked)
        {
            var note = m.FromMe ? "You deleted this message" : "This message was deleted";
            return new TdApi.MessageContent.MessageText
            {
                Text = new TdApi.FormattedText
                {
                    Text = note,
                    Entities = [new TdApi.TextEntity { Offset = 0, Length = note.Length, Type = new TdApi.TextEntityType.TextEntityTypeItalic() }],
                },
            };
        }
        var caption = WithMentions(m.Caption ?? "", m.Mentions);
        var w = m.Width > 0 ? m.Width : 0;
        var h = m.Height > 0 ? m.Height : 0;
        switch (m.Kind)
        {
            case "text":
            {
                var t = new TdApi.MessageContent.MessageText { Text = WithMentions(m.Text, m.Mentions) };
                if (!string.IsNullOrEmpty(m.Link) && (!string.IsNullOrEmpty(m.LinkTitle) || !string.IsNullOrEmpty(m.LinkDesc)))
                {
                    var host = Uri.TryCreate(m.Link.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? m.Link : "https://" + m.Link, UriKind.Absolute, out var u) ? u.Host : m.Link;
                    t.LinkPreview = new TdApi.LinkPreview
                    {
                        Url = m.Link,
                        DisplayUrl = m.Link,
                        SiteName = host,
                        Title = m.LinkTitle ?? "",
                        Description = Plain(m.LinkDesc ?? ""),
                        Author = "",
                    };
                }
                return t;
            }
            case "image":
            {
                var file = FileOf(jid, m);
                return new TdApi.MessageContent.MessagePhoto
                {
                    Photo = new TdApi.Photo
                    {
                        Minithumbnail = Mini(m),
                        Sizes = [new TdApi.PhotoSize { Type = "x", Photo = file, Width = w > 0 ? w : 800, Height = h > 0 ? h : 600, ProgressiveSizes = [] }],
                    },
                    Caption = caption,
                };
            }
            case "video":
                return new TdApi.MessageContent.MessageVideo
                {
                    Video = new TdApi.Video
                    {
                        Duration = m.Seconds, Width = w > 0 ? w : 640, Height = h > 0 ? h : 360,
                        FileName = m.FileName ?? "video" + ExtensionOf(m), MimeType = m.Mime ?? "video/mp4",
                        SupportsStreaming = false, Minithumbnail = Mini(m), Video_ = FileOf(jid, m),
                    },
                    Caption = caption,
                    AlternativeVideos = [],
                };
            case "gif":
                return new TdApi.MessageContent.MessageAnimation
                {
                    Animation = new TdApi.Animation
                    {
                        Duration = m.Seconds, Width = w > 0 ? w : 320, Height = h > 0 ? h : 240,
                        FileName = m.FileName ?? "animation.mp4", MimeType = m.Mime ?? "video/mp4",
                        Minithumbnail = Mini(m), Animation_ = FileOf(jid, m),
                    },
                    Caption = caption,
                };
            case "audio":
                return new TdApi.MessageContent.MessageAudio
                {
                    Audio = new TdApi.Audio
                    {
                        Duration = m.Seconds, Title = "", Performer = "", FileName = m.FileName ?? "audio" + ExtensionOf(m),
                        MimeType = m.Mime ?? "audio/mp4", ExternalAlbumCovers = [], Audio_ = FileOf(jid, m),
                    },
                    Caption = caption,
                };
            case "voice":
                return new TdApi.MessageContent.MessageVoiceNote
                {
                    VoiceNote = new TdApi.VoiceNote
                    {
                        Duration = m.Seconds, Waveform = PackWaveform(m.Waveform), MimeType = m.Mime ?? "audio/ogg", Voice = FileOf(jid, m),
                    },
                    Caption = Plain(""),
                    IsListened = true,
                };
            case "document":
                return new TdApi.MessageContent.MessageDocument
                {
                    Document = new TdApi.Document
                    {
                        FileName = m.FileName ?? "File", MimeType = m.Mime ?? "application/octet-stream",
                        Minithumbnail = Mini(m), Document_ = FileOf(jid, m),
                    },
                    Caption = caption,
                };
            case "sticker":
                return new TdApi.MessageContent.MessageSticker
                {
                    Sticker = new TdApi.Sticker
                    {
                        Width = w > 0 ? w : 512, Height = h > 0 ? h : 512, Emoji = "",
                        Format = new TdApi.StickerFormat.StickerFormatWebp(),
                        FullType = new TdApi.StickerFullType.StickerFullTypeRegular(),
                        Sticker_ = FileOf(jid, m),
                    },
                };
            case "location":
                return new TdApi.MessageContent.MessageLocation
                {
                    Location = new TdApi.Location { Latitude = m.Lat, Longitude = m.Lon },
                };
            case "video_note":
                return new TdApi.MessageContent.MessageVideoNote
                {
                    VideoNote = new TdApi.VideoNote
                    {
                        Duration = m.Seconds, Length = Math.Max(w, h) > 0 ? Math.Max(w, h) : 384,
                        Minithumbnail = Mini(m), Waveform = [], Video = FileOf(jid, m),
                    },
                    IsViewed = true,
                };
            case "ephemeral":
                return new TdApi.MessageContent.MessageChatSetMessageAutoDeleteTime
                {
                    MessageAutoDeleteTime = m.Expiration,
                    FromUserId = m.FromMe ? MyUserId : EnsureUser(SenderJidOf(jid, m)),
                };
            case "contact":
            {
                var phone = VcardPhone(m.Vcard);
                return new TdApi.MessageContent.MessageContact
                {
                    Contact = new TdApi.Contact { FirstName = m.Text.Length > 0 ? m.Text : "Contact", LastName = "", PhoneNumber = phone ?? "", Vcard = m.Vcard ?? "", UserId = 0 },
                };
            }
            case "poll":
                return PollContent(m);
            case "call":
                return CallContent(m);
            default:
                return new TdApi.MessageContent.MessageUnsupported();
        }
    }

    private static string? VcardPhone(string? vcard)
    {
        if (string.IsNullOrEmpty(vcard)) return null;
        foreach (var line in vcard.Split('\n'))
        {
            if (!line.StartsWith("TEL", StringComparison.OrdinalIgnoreCase)) continue;
            var colon = line.LastIndexOf(':');
            if (colon < 0) continue;
            var digits = new string(line[(colon + 1)..].Where(char.IsDigit).ToArray());
            if (digits.Length > 0) return digits;
        }
        return null;
    }

    /// <summary>Short plain text of a message (for reply quotes sent to WhatsApp).</summary>
    private static string QuoteTextOf(WaMessage m) => m.Kind switch
    {
        "text" => m.Text,
        "image" => string.IsNullOrEmpty(m.Caption) ? "Photo" : m.Caption,
        "video" => string.IsNullOrEmpty(m.Caption) ? "Video" : m.Caption,
        "gif" => "GIF",
        "audio" => "Audio",
        "voice" => "Voice message",
        "video_note" => "Video message",
        "document" => m.FileName ?? "File",
        "sticker" => "Sticker",
        "location" => "Location",
        "contact" => "Contact",
        "poll" => "Poll: " + m.Text,
        "call" => m.CallVideo ? "Video call" : "Call",
        _ => "Message",
    };

    // ---------------------------------------------------------------- incoming traffic

    private WaMessage ParseMessage(JsonElement e)
    {
        var m = new WaMessage
        {
            WaId = Str(e, "id"),
            Sender = J(Str(e, "sender")),
            FromMe = Bool(e, "from_me"),
            Ts = Num(e, "ts"),
            Kind = Str(e, "kind") is { Length: > 0 } k ? k : "unsupported",
            Text = Str(e, "text"),
            Caption = OptStr(e, "caption"),
            Mime = OptStr(e, "mime"),
            Size = Num(e, "size"),
            Width = (int)Num(e, "width"),
            Height = (int)Num(e, "height"),
            Seconds = (int)Num(e, "seconds"),
            Thumb = OptStr(e, "thumb"),
            Waveform = OptStr(e, "waveform"),
            FileName = OptStr(e, "file_name"),
            Lat = Dbl(e, "lat"),
            Lon = Dbl(e, "lon"),
            Vcard = OptStr(e, "vcard"),
            Link = OptStr(e, "link"),
            LinkTitle = OptStr(e, "link_title"),
            LinkDesc = OptStr(e, "link_desc"),
            Blob = OptStr(e, "blob"),
            ReplyTo = OptStr(e, "reply_to"),
            ReplySender = OptStr(e, "reply_sender"),
            ReplyText = OptStr(e, "reply_text"),
            Forwarded = Bool(e, "forwarded"),
            PollSecret = OptStr(e, "poll_secret"),
            PollMulti = Bool(e, "poll_multi"),
            PollOptions = e.TryGetProperty("poll_options", out var po) && po.ValueKind == JsonValueKind.Array
                ? po.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList() : null,
            Mentions = e.TryGetProperty("mentions", out var mn) && mn.ValueKind == JsonValueKind.Array
                ? mn.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList() : null,
            Live = Bool(e, "live"),
            Expiration = (int)Num(e, "expiration"),
        };
        if (m.Ts <= 0) m.Ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return m;
    }

    /// <summary>A live message (or one replayed in a history batch when <paramref name="live"/> is false).</summary>
    private void OnMessage(JsonElement e, bool live)
    {
        var jid = J(Str(e, "chat"));
        if (jid.Length == 0 || jid == "status@broadcast" || jid.EndsWith("@newsletter", StringComparison.Ordinal) || jid.EndsWith("@broadcast", StringComparison.Ordinal)) return;
        var kind = Str(e, "kind");
        var target = Str(e, "target");
        switch (kind)
        {
            case "revoke":
            {
                var m = _store.GetByWaId(jid, target);
                if (m == null) return;
                m.Revoked = true;
                m.Text = "";
                m.Caption = null;
                m.Blob = null;
                m.Reactions = null;
                _store.Update(jid, m);
                Publish(new TdApi.Update.UpdateMessageContent { ChatId = ChatIdFor(jid), MessageId = m.Id, NewContent = ContentOf(jid, m) });
                RefreshLastIf(jid, m);
                return;
            }
            case "edit":
            {
                var m = _store.GetByWaId(jid, target);
                if (m == null) return;
                if (m.Kind == "text") m.Text = Str(e, "text"); else m.Caption = Str(e, "text");
                m.EditTs = Math.Max(1, Num(e, "ts"));
                _store.Update(jid, m);
                var chatId = ChatIdFor(jid);
                Publish(new TdApi.Update.UpdateMessageContent { ChatId = chatId, MessageId = m.Id, NewContent = ContentOf(jid, m) });
                Publish(new TdApi.Update.UpdateMessageEdited { ChatId = chatId, MessageId = m.Id, EditDate = (int)m.EditTs });
                RefreshLastIf(jid, m);
                return;
            }
            case "poll_vote":
                OnPollVote(jid, e);
                return;
            case "reaction":
            {
                ApplyReaction(jid, target, e);
                return;
            }
        }

        var msg = ParseMessage(e);
        var pushName = Str(e, "push_name");
        if (!msg.FromMe && pushName.Length > 0)
        {
            var senderJid = msg.Sender.Length > 0 ? msg.Sender : jid;
            if (_store.SetName(senderJid, pushName)) RefreshUser(senderJid);
        }
        var c = _store.GetOrAddChat(jid, out var created);
        var stored = _store.Add(jid, msg, out var added);
        ApplyEmbeddedReactions(jid, stored, e);
        ApplyPendingReactions(jid, stored);
        if (!added) return;
        var isNewest = c.Last == null || stored.Id >= c.Last.Id;
        lock (_store.Gate)
        {
            if (isNewest) { c.Last = stored; c.LastTs = Math.Max(c.LastTs, stored.Ts); }
            if (live && !stored.FromMe && stored.Id > c.LastReadInbox) c.Unread++;
            if (live && stored.FromMe)
            {
                // Sent from the phone: WhatsApp treats the chat as read up to here.
                c.LastReadInbox = Math.Max(c.LastReadInbox, stored.Id);
                c.Unread = 0;
                c.MarkedUnread = false;
            }
            if (live && created && c.Archived) c.Archived = false;
            if (stored.Kind == "ephemeral") c.Ephemeral = stored.Expiration;
            else if (live && !stored.FromMe && stored.Expiration > 0 && c.Ephemeral == 0) c.Ephemeral = stored.Expiration;
        }
        _store.MarkChatsDirty();

        if (created)
        {
            PublishChat(c);
            if (IsGroupJid(jid)) _ = RefreshGroupAsync(jid);
        }
        if (live) Publish(new TdApi.Update.UpdateNewMessage { Message = ToMessage(jid, stored) });
        if (!created)
        {
            if (isNewest) PublishLastMessage(c);
            PublishReadInbox(c);
        }
        PublishUnreadCounts();
        if (live && !stored.FromMe) Notify(c, stored);
    }

    private void RefreshLastIf(string jid, WaMessage m)
    {
        var c = _store.GetChat(jid);
        if (c?.Last == null || c.Last.Id != m.Id) return;
        lock (_store.Gate) c.Last = m;
        _store.MarkChatsDirty();
        PublishLastMessage(c);
    }

    private static bool Has(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);

    /// <summary>
    /// One conversation from a history-sync chunk. WhatsApp sends several chunks (bootstrap,
    /// recent, full, on-demand) and later ones often omit state, so only fields that are present
    /// change the chat; an on-demand chunk only adds older messages.
    /// </summary>
    private void OnHistoryChat(JsonElement e)
    {
        var pnJid = NormalizeJid(Str(e, "pn"));
        var lidJid = NormalizeJid(Str(e, "lid"));
        if (pnJid.Length > 0 && lidJid.Length > 0) Alias(lidJid, pnJid);
        var jid = J(Str(e, "jid"));
        if (jid.Length == 0 || jid == "status@broadcast" || jid.EndsWith("@newsletter", StringComparison.Ordinal) || jid.EndsWith("@broadcast", StringComparison.Ordinal)) return;
        var onDemand = Str(e, "sync_type").Contains("ON_DEMAND", StringComparison.Ordinal);
        var c = _store.GetOrAddChat(jid, out var created);
        var added = new List<WaMessage>();
        if (e.TryGetProperty("messages", out var msgs) && msgs.ValueKind == JsonValueKind.Array)
            foreach (var me in msgs.EnumerateArray())
            {
                var kind = Str(me, "kind");
                if (kind is "revoke" or "edit" or "reaction") continue;
                if (kind == "poll_vote") { OnPollVote(jid, me); continue; }
                var m = ParseMessage(me);
                var stored = _store.Add(jid, m, out var isNew);
                ApplyEmbeddedReactions(jid, stored, me);
                ApplyPendingReactions(jid, stored);
                if (isNew) added.Add(stored);
            }
        if (msgs.ValueKind == JsonValueKind.Array)
            foreach (var me in msgs.EnumerateArray())
                if (Str(me, "kind") == "reaction") ApplyReaction(jid, Str(me, "target"), me);
        if (onDemand)
        {
            CompleteHistoryWaiter(jid, added.Count);
            if (created) PublishChat(c);
            if (added.Count > 0) Log.Debug("wa", $"Older history: {added.Count} messages");
            return;
        }
        lock (_store.Gate)
        {
            var name = Str(e, "name");
            if (name.Length > 0) c.Name = name;
            var description = Str(e, "description");
            if (description.Length > 0) c.Description = description;
            c.LastTs = Math.Max(c.LastTs, Num(e, "ts"));
            if (Has(e, "pinned")) c.PinnedTs = Num(e, "pinned") is var pinned and > 0 ? pinned : 0;
            if (Has(e, "mute_end") && c.MuteUpdatedAt == 0) c.MuteEnd = Num(e, "mute_end") is var mute and not 0 ? NormalizeMuteEnd(mute) : 0;
            if (Has(e, "archived")) c.Archived = Bool(e, "archived");
            if (Has(e, "read_only")) c.ReadOnly = Bool(e, "read_only");
            if (Has(e, "marked_unread")) c.MarkedUnread = Bool(e, "marked_unread");
            if (Has(e, "ephemeral")) c.Ephemeral = (int)Num(e, "ephemeral");
            var newest = _store.Newest(jid);
            if (newest != null && (c.Last == null || newest.Id >= c.Last.Id)) c.Last = newest;
            if (Has(e, "unread"))
            {
                var unread = (int)Num(e, "unread");
                var all = _store.All(jid);
                var incoming = all.Where(m => !m.FromMe).ToList();
                if (unread > 0 && incoming.Count > 0)
                {
                    var firstUnreadIndex = Math.Max(0, incoming.Count - unread);
                    c.LastReadInbox = firstUnreadIndex == 0 ? 0 : incoming[firstUnreadIndex - 1].Id;
                }
                else if (unread == 0)
                {
                    c.LastReadInbox = Math.Max(c.LastReadInbox, newest?.Id ?? 0);
                }
                c.Unread = Math.Max(unread, 0);
                var outgoing = all.LastOrDefault(m => m.FromMe);
                if (outgoing != null && c.LastReadOutbox == 0) { c.LastReadOutbox = outgoing.Id; c.LastDelivered = Math.Max(c.LastDelivered, outgoing.Id); } // history doesn't carry receipts
            }
        }
        _store.MarkChatsDirty();
        if (!string.IsNullOrEmpty(c.Name) && !IsGroupJid(jid)) RefreshUser(jid);
        if (created)
        {
            PublishChat(c);
        }
        else
        {
            var id = ChatIdFor(jid);
            Publish(new TdApi.Update.UpdateChatTitle { ChatId = id, Title = TitleOf(jid) });
            PublishLastMessage(c);
            PublishPositions(c);
            PublishReadInbox(c);
            Publish(new TdApi.Update.UpdateChatIsMarkedAsUnread { ChatId = id, IsMarkedAsUnread = c.MarkedUnread });
            Publish(new TdApi.Update.UpdateChatNotificationSettings { ChatId = id, NotificationSettings = NotificationSettingsOf(c) });
        }
        PublishUnreadCounts();
        if (added.Count > 0) Log.Debug("wa", $"History: {added.Count} messages for one chat");
    }

    private void OnReceipt(JsonElement e)
    {
        var jid = J(Str(e, "chat"));
        var c = _store.GetChat(jid);
        if (c == null) return;
        var type = Str(e, "type");
        var ids = e.TryGetProperty("ids", out var arr) && arr.ValueKind == JsonValueKind.Array
            ? arr.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList() : [];
        var messages = ids.Select(i => _store.GetByWaId(jid, i)).Where(m => m != null).Select(m => m!).ToList();
        if (messages.Count == 0) return;
        if (type.StartsWith("readself", StringComparison.Ordinal) || (Bool(e, "from_me") && type.StartsWith("read", StringComparison.Ordinal)))
        {
            // Read on another of the user's devices.
            var max = messages.Max(m => m.Id);
            if (max <= c.LastReadInbox) return;
            lock (_store.Gate)
            {
                c.LastReadInbox = max;
                RecomputeUnread(c);
                if (c.Unread == 0) c.MarkedUnread = false;
            }
            _store.MarkChatsDirty();
            PublishReadInbox(c);
            PublishUnreadCounts();
            if (c.Unread == 0) RemoveNotifications(c);
            return;
        }
        if (type is "playedself" or "inactive" or "sender" or "retry" or "servererror") return; // not about the other side
        if (type is "" or "delivered" or "delivery" || type.StartsWith("delivered", StringComparison.Ordinal))
        {
            OnDelivered(c, messages);
            return;
        }
        if (type.StartsWith("read", StringComparison.Ordinal) || type.StartsWith("played", StringComparison.Ordinal))
        {
            OnDelivered(c, messages);
            var max = messages.Where(m => m.FromMe).Select(m => m.Id).DefaultIfEmpty(0).Max();
            if (max <= c.LastReadOutbox) return;
            lock (_store.Gate) c.LastReadOutbox = max;
            _store.MarkChatsDirty();
            Publish(new TdApi.Update.UpdateChatReadOutbox { ChatId = ChatIdFor(jid), LastReadOutboxMessageId = max });
        }
    }

    // ---------------------------------------------------------------- notifications

    private readonly ConcurrentDictionary<long, List<int>> _activeNotifications = new();

    private void Notify(WaChat c, WaMessage m)
    {
        var chatId = ChatIdFor(c.Jid);
        if (m.Kind == "ephemeral" || !ShouldNotify(c, m, chatId)) return;
        var groupId = (int)(Math.Abs(chatId) % int.MaxValue);
        var nid = Interlocked.Increment(ref _notificationSeq);
        _activeNotifications.AddOrUpdate(chatId, _ => [nid], (_, l) => { lock (l) l.Add(nid); return l; });
        Publish(new TdApi.Update.UpdateNotificationGroup
        {
            NotificationGroupId = groupId,
            Type = new TdApi.NotificationGroupType.NotificationGroupTypeMessages(),
            ChatId = chatId,
            NotificationSettingsChatId = chatId,
            NotificationSoundId = 0,
            TotalCount = 1,
            AddedNotifications =
            [
                new TdApi.Notification
                {
                    Id = nid,
                    Date = (int)m.Ts,
                    IsSilent = false,
                    Type = new TdApi.NotificationType.NotificationTypeNewMessage { Message = ToMessage(c.Jid, m), ShowPreview = true },
                },
            ],
            RemovedNotificationIds = [],
        });
    }

    private void RemoveNotifications(WaChat c)
    {
        var chatId = ChatIdFor(c.Jid);
        _lastNotified.TryRemove(chatId, out _);
        if (!_activeNotifications.TryRemove(chatId, out var ids)) return;
        int[] removed;
        lock (ids) removed = ids.ToArray();
        Publish(new TdApi.Update.UpdateNotificationGroup
        {
            NotificationGroupId = (int)(Math.Abs(chatId) % int.MaxValue),
            Type = new TdApi.NotificationGroupType.NotificationGroupTypeMessages(),
            ChatId = chatId,
            NotificationSettingsChatId = chatId,
            TotalCount = 0,
            AddedNotifications = [],
            RemovedNotificationIds = removed,
        });
    }
}
