using System.Text.Json;
using System.Text.Json.Nodes;
using TdLib;
using TeleSimple.Core.Diagnostics;
using TeleSimple.Core.Telegram;

namespace TeleSimple.Core.WhatsApp;

/// <summary>Answers the TDLib functions the UI sends, using the bridge and the local store.</summary>
public sealed partial class WaSession
{
    public const string NotAvailable = "This isn't available for WhatsApp accounts in TeleSimple.";

    private static TdRequestException Unavailable() => TdErrors.External(NotAvailable, 400);
    private static TdRequestException NotFound(string what = "That message no longer exists.") => TdErrors.External(what, 404);

    public override async Task<T> SendAsync<T>(TdApi.Function<T> function)
    {
        try
        {
            var result = await HandleAsync(function).ConfigureAwait(false);
            return (T)result;
        }
        catch (WaBridgeException ex)
        {
            Log.Warn("wa", $"{function.GetType().Name} failed: {ex.Message}");
            throw TdErrors.External(ex.Message);
        }
        catch (TdRequestException ex) when (ex.Code != 404)
        {
            Log.Debug("wa", $"{function.GetType().Name}: {ex.Message}");
            throw;
        }
        catch (Exception ex) when (ex is not TdRequestException and not OperationCanceledException)
        {
            // Keep the UI's error handling uniform: every failure is a TdRequestException.
            Log.Error("wa", $"{function.GetType().Name} failed unexpectedly", ex);
            throw TdErrors.External("Something went wrong with WhatsApp. Try again.");
        }
    }

    private static TdApi.Ok Ok => new();

    private async Task<TdApi.Object> HandleAsync(TdApi.Object function)
    {
        switch (function)
        {
            // ---- auth
            case TdApi.SetAuthenticationPhoneNumber p:
            {
                var digits = new string((p.PhoneNumber ?? "").Where(char.IsDigit).ToArray());
                var paired = await _bridge.CallAsync("pair_phone", new JsonObject { ["phone"] = digits }, TimeSpan.FromSeconds(45)).ConfigureAwait(false);
                var code = Str(paired, "code");
                if (code.Length > 0) PublishAuth(new AuthSnapshot(AuthStage.WaitCode) { PairCode = code, PhoneNumber = "+" + digits });
                return Ok;
            }
            case TdApi.RequestQrCodeAuthentication:
                if (Auth.QrLink != null) PublishAuth(new AuthSnapshot(AuthStage.WaitOtherDeviceConfirmation) { QrLink = Auth.QrLink });
                return Ok;
            case TdApi.LogOut:
                await LogOutCoreAsync().ConfigureAwait(false);
                return Ok;
            case TdApi.Close:
                return Ok;
            case TdApi.GetMe:
                return _myJid.Length > 0 && _users.TryGetValue(MyUserId, out var me) ? me : throw TdErrors.External("Not signed in yet.", 400);

            // ---- chat list
            case TdApi.LoadChats:
                throw NotFound("All chats are loaded."); // everything is published up front
            case TdApi.GetChat g:
                return Cache.GetChat(g.ChatId) ?? throw NotFound("That chat isn't available.");
            case TdApi.OpenChat o:
            {
                _openChatId = o.ChatId;
                if (JidOfChat(o.ChatId) is { } jid && !IsGroupJid(jid) && jid != _myJid) _bridge.Post("subscribe", new JsonObject { ["jid"] = jid });
                return Ok;
            }
            case TdApi.CloseChat cc:
                if (_openChatId == cc.ChatId) _openChatId = 0;
                return Ok;
            case TdApi.ToggleChatIsPinned p:
            {
                var jid = RequireJid(p.ChatId);
                await _bridge.CallAsync(p.IsPinned ? "pin" : "unpin", new JsonObject { ["jid"] = jid }).ConfigureAwait(false);
                MutateChat(jid, c => c.PinnedTs = p.IsPinned ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() : 0, positions: true);
                return Ok;
            }
            case TdApi.SetPinnedChats:
                return Ok; // WhatsApp orders pins by time pinned
            case TdApi.AddChatToList a:
            {
                var jid = RequireJid(a.ChatId);
                var archive = a.ChatList is TdApi.ChatList.ChatListArchive;
                if (a.ChatList is TdApi.ChatList.ChatListFolder) throw Unavailable();
                await _bridge.CallAsync(archive ? "archive" : "unarchive", new JsonObject { ["jid"] = jid }).ConfigureAwait(false);
                MutateChat(jid, c => { c.Archived = archive; if (archive) c.PinnedTs = 0; }, positions: true);
                return Ok;
            }
            case TdApi.SetChatNotificationSettings n:
            {
                var jid = RequireJid(n.ChatId);
                var seconds = n.NotificationSettings?.MuteFor ?? 0;
                var requestedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (seconds <= 0)
                {
                    await _bridge.CallAsync("unmute", new JsonObject { ["jid"] = jid }).ConfigureAwait(false);
                    MutateChat(jid, c => { if (c.MuteUpdatedAt > requestedAt) return; c.MuteEnd = 0; c.MuteUpdatedAt = requestedAt; }, notifications: true);
                }
                else
                {
                    var forever = seconds >= 366 * 24 * 3600;
                    var until = forever ? 0 : DateTimeOffset.UtcNow.AddSeconds(seconds).ToUnixTimeMilliseconds();
                    await _bridge.CallAsync("mute", new JsonObject { ["jid"] = jid, ["until_ms"] = until }).ConfigureAwait(false);
                    MutateChat(jid, c => { if (c.MuteUpdatedAt > requestedAt) return; c.MuteEnd = forever ? -1 : until; c.MuteUpdatedAt = requestedAt; }, notifications: true);
                }
                return Ok;
            }
            case TdApi.ToggleChatIsMarkedAsUnread u:
            {
                var jid = RequireJid(u.ChatId);
                // App-state mutation, so the phone shows the same read/unread state.
                await _bridge.CallAsync("mark_chat_read", WithLastRange(jid, new JsonObject { ["jid"] = jid, ["read"] = !u.IsMarkedAsUnread })).ConfigureAwait(false);
                MutateChat(jid, c => c.MarkedUnread = u.IsMarkedAsUnread, unread: true);
                return Ok;
            }
            case TdApi.ViewMessages v:
                ViewMessagesCore(v.ChatId, v.MessageIds ?? [], v.ForceRead || v.Source is TdApi.MessageSource.MessageSourceChatList);
                return Ok;
            case TdApi.ReadAllChatMentions or TdApi.ReadAllChatReactions:
                return Ok;
            case TdApi.SetChatDraftMessage d:
            {
                var jid = JidOfChat(d.ChatId);
                if (jid == null) return Ok;
                var text = d.DraftMessage?.Content is TdApi.DraftMessageContent.DraftMessageContentText t ? t.Text?.Text ?? "" : "";
                var c = _store.GetOrAddChat(jid, out _);
                if (c.Draft == text) return Ok;
                lock (_store.Gate)
                {
                    c.Draft = text;
                    if (text.Length > 0) c.LastTs = Math.Max(c.LastTs, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                }
                _store.MarkChatsDirty();
                Publish(new TdApi.Update.UpdateChatDraftMessage { ChatId = d.ChatId, DraftMessage = DraftOf(c), Positions = PositionsOf(c) });
                return Ok;
            }
            case TdApi.SendChatAction a:
            {
                var jid = JidOfChat(a.ChatId);
                if (jid == null || jid == _myJid) return Ok;
                var on = a.Action is TdApi.ChatAction.ChatActionTyping or TdApi.ChatAction.ChatActionRecordingVoiceNote;
                _bridge.Post("typing", new JsonObject { ["chat"] = jid, ["on"] = on });
                return Ok;
            }
            case TdApi.SetOption o when o.Name == "online":
                SetOnline(o.Value is TdApi.OptionValue.OptionValueBoolean { Value: true });
                return Ok;
            case TdApi.SetOption or TdApi.SetNetworkType:
                return Ok;
            case TdApi.DeleteChatHistory h:
            {
                var jid = RequireJid(h.ChatId);
                // Synced like WA Web: the chat is deleted / cleared on the phone and other devices too.
                await _bridge.CallAsync(h.RemoveFromChatList ? "delete_chat" : "clear_chat", WithLastRange(jid, new JsonObject { ["jid"] = jid })).ConfigureAwait(false);
                if (h.RemoveFromChatList) RemoveChatLocally(jid); else ClearChatLocally(jid);
                return Ok;
            }
            case TdApi.LeaveChat l:
            {
                var jid = RequireJid(l.ChatId);
                if (!IsGroupJid(jid)) throw Unavailable();
                await _bridge.CallAsync("leave_group", new JsonObject { ["jid"] = jid }).ConfigureAwait(false);
                MutateChat(jid, c => c.ReadOnly = true);
                Publish(new TdApi.Update.UpdateBasicGroup { BasicGroup = new TdApi.BasicGroup { Id = IdOf(jid), MemberCount = Math.Max(0, _groupMembers.GetValueOrDefault(jid) - 1), Status = new TdApi.ChatMemberStatus.ChatMemberStatusLeft(), IsActive = true } });
                return Ok;
            }
            case TdApi.SetChatTitle t:
            {
                var jid = RequireJid(t.ChatId);
                if (!IsGroupJid(jid)) throw Unavailable();
                await _bridge.CallAsync("set_subject", new JsonObject { ["jid"] = jid, ["subject"] = t.Title ?? "" }).ConfigureAwait(false);
                MutateChat(jid, c => c.Name = t.Title ?? c.Name);
                Publish(new TdApi.Update.UpdateChatTitle { ChatId = t.ChatId, Title = TitleOf(jid) });
                return Ok;
            }
            case TdApi.CreateNewBasicGroupChat g:
            {
                var members = new JsonArray();
                foreach (var uid in g.UserIds ?? [])
                    if (_userJids.TryGetValue(uid, out var uj) && !IsGroupJid(uj)) members.Add(uj);
                var created = await _bridge.CallAsync("create_group", new JsonObject { ["subject"] = g.Title ?? "", ["participants"] = members }, TimeSpan.FromSeconds(60)).ConfigureAwait(false);
                ApplyGroup(created);
                var gj = J(Str(created, "jid"));
                MutateChat(gj, c => c.LastTs = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), positions: true);
                return new TdApi.CreatedBasicGroupChat { ChatId = ChatIdFor(gj), FailedToAddMembers = null };
            }
            case TdApi.SetMessageSenderBlockList b:
                await SetBlockedCoreAsync(b.SenderId, b.BlockList != null).ConfigureAwait(false);
                return Ok;
            case TdApi.GetBlockedMessageSenders:
                await RefreshBlocklistAsync().ConfigureAwait(false);
                return BlockedSenders();
            case TdApi.ForwardMessages f:
                return await ForwardAsync(f.ChatId, f.FromChatId, f.MessageIds ?? []).ConfigureAwait(false);
            case TdApi.SetPollAnswer pa:
                await VoteAsync(pa.ChatId, pa.MessageId, pa.OptionIds ?? []).ConfigureAwait(false);
                return Ok;
            case TdApi.SetProfilePhoto sp when sp.Photo is TdApi.InputChatPhoto.InputChatPhotoStatic { Photo: TdApi.InputFile.InputFileLocal local }:
            {
                // WhatsApp expects a square JPEG; the app prepares one before calling this.
                await _bridge.CallAsync("set_photo", new JsonObject { ["path"] = local.Path }).ConfigureAwait(false);
                _store.SetAvatar(_myJid, new WaAvatar { CheckedAt = 0 });
                RefreshUser(_myJid);
                return Ok;
            }
            case TdApi.CreatePrivateChat p:
            {
                var jid = p.UserId == MyUserId ? _myJid : _userJids.GetValueOrDefault(p.UserId);
                if (string.IsNullOrEmpty(jid)) throw NotFound("That contact isn't available.");
                var c = _store.GetOrAddChat(jid, out var created);
                if (created || Cache.GetChat(ChatIdFor(jid)) == null) PublishChat(c);
                return Cache.GetChat(ChatIdFor(jid)) ?? BuildChat(c);
            }
            case TdApi.SearchUserByPhoneNumber s:
            {
                var digits = new string((s.PhoneNumber ?? "").Where(char.IsDigit).ToArray());
                if (digits.Length < 6) throw TdErrors.External("Enter the full number including the country code.", 400);
                var jid = digits + "@s.whatsapp.net";
                EnsureUser(jid);
                return _users[IdOf(jid)];
            }

            // ---- history
            case TdApi.GetChatHistory h:
            {
                var jid = RequireJid(h.ChatId);
                var list = _store.History(jid, h.FromMessageId, h.Offset, h.Limit);
                // Scrolled past the oldest stored message: ask the phone for older ones in the
                // background; OlderHistoryArrived tells the open chat to page again.
                if (list.Count < h.Limit && h.FromMessageId != 0 && h.Offset >= 0 && !h.OnlyLocal) RequestOlderHistory(jid);
                return new TdApi.Messages { TotalCount = list.Count, Messages_ = list.Select(m => ToMessage(jid, m)).ToArray() };
            }
            case TdApi.GetMessage g:
            {
                var jid = RequireJid(g.ChatId);
                var m = _store.Get(jid, g.MessageId) ?? throw NotFound();
                return ToMessage(jid, m);
            }
            case TdApi.GetRepliedMessage rq:
            {
                var jid = RequireJid(rq.ChatId);
                var m = _store.Get(jid, rq.MessageId) ?? throw NotFound();
                if (string.IsNullOrEmpty(m.ReplyTo)) throw NotFound();
                if (_store.GetByWaId(jid, m.ReplyTo) is { } target) return ToMessage(jid, target);
                // Quoted message isn't stored locally: show WhatsApp's embedded quote.
                var rs = J(m.ReplySender);
                return new TdApi.Message
                {
                    Id = 0, ChatId = rq.ChatId, Date = (int)m.Ts,
                    IsOutgoing = rs == _myJid,
                    SenderId = new TdApi.MessageSender.MessageSenderUser { UserId = rs.Length == 0 || rs == _myJid ? MyUserId : EnsureUser(rs) },
                    Content = new TdApi.MessageContent.MessageText { Text = WaFormatting.FromWhatsApp(m.ReplyText ?? "") },
                    AuthorSignature = ""
                };
            }
            case TdApi.GetMessageProperties p:
            {
                var jid = RequireJid(p.ChatId);
                var m = _store.Get(jid, p.MessageId) ?? throw NotFound();
                var age = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - m.Ts;
                var sent = m.Status == WaSendStatus.Sent && m.WaId.Length > 0;
                return new TdApi.MessageProperties
                {
                    CanBeDeletedOnlyForSelf = true,
                    CanBeDeletedForAllUsers = m.FromMe && sent && !m.Revoked && age < 2 * 24 * 3600,
                    CanBeEdited = m.FromMe && sent && !m.Revoked && age < 15 * 60 && m.Kind is "text" or "image" or "video" or "document",
                    CanBeReplied = !m.Revoked && sent,
                    CanBeSaved = !m.Revoked,
                    CanBeForwarded = sent && !m.Revoked && m.Kind is not ("call" or "poll" or "unsupported") && (!m.HasMedia || !string.IsNullOrEmpty(m.Blob)),
                    CanBePinned = false,
                    CanGetLink = false,
                };
            }
            case TdApi.GetMessageAvailableReactions:
                return new TdApi.AvailableReactions
                {
                    TopReactions = QuickReactions.Select(x => new TdApi.AvailableReaction { Type = new TdApi.ReactionType.ReactionTypeEmoji { Emoji = x }, NeedsPremium = false }).ToArray(),
                    RecentReactions = [],
                    PopularReactions = [],
                    AllowCustomEmoji = false,
                    AreTags = false,
                };
            case TdApi.AddMessageReaction a when a.ReactionType is TdApi.ReactionType.ReactionTypeEmoji emoji:
                await ReactAsync(a.ChatId, a.MessageId, emoji.Emoji).ConfigureAwait(false);
                return Ok;
            case TdApi.RemoveMessageReaction rr:
                await ReactAsync(rr.ChatId, rr.MessageId, "").ConfigureAwait(false);
                return Ok;
            case TdApi.GetChatPinnedMessage:
                throw NotFound("No pinned message.");
            case TdApi.GetChatScheduledMessages:
                return new TdApi.Messages { TotalCount = 0, Messages_ = [] };
            case TdApi.GetChatMessageByDate d:
            {
                var jid = RequireJid(d.ChatId);
                var m = _store.All(jid).LastOrDefault(x => x.Ts <= d.Date) ?? throw NotFound();
                return ToMessage(jid, m);
            }

            // ---- sending
            case TdApi.SendMessage s:
                return SendNew(s.ChatId, s.InputMessageContent, s.ReplyTo is TdApi.InputMessageReplyTo.InputMessageReplyToMessage sr ? sr.MessageId : 0);
            case TdApi.SendMessageAlbum a:
            {
                var sent = new List<TdApi.Message>();
                var first = true;
                foreach (var content in a.InputMessageContents ?? [])
                {
                    sent.Add(SendNew(a.ChatId, content, first && a.ReplyTo is TdApi.InputMessageReplyTo.InputMessageReplyToMessage ar ? ar.MessageId : 0));
                    first = false;
                }
                return new TdApi.Messages { TotalCount = sent.Count, Messages_ = sent.ToArray() };
            }
            case TdApi.ResendMessages rs:
                Resend(rs.ChatId, rs.MessageIds ?? []);
                return new TdApi.Messages { TotalCount = 0, Messages_ = [] };
            case TdApi.EditMessageText e when e.InputMessageContent is TdApi.InputMessageContent.InputMessageText t:
                return await EditAsync(e.ChatId, e.MessageId, t.Text).ConfigureAwait(false);
            case TdApi.EditMessageCaption e:
                return await EditAsync(e.ChatId, e.MessageId, e.Caption).ConfigureAwait(false);
            case TdApi.DeleteMessages d:
                await DeleteAsync(d.ChatId, d.MessageIds ?? [], d.Revoke).ConfigureAwait(false);
                return Ok;

            // ---- files
            case TdApi.GetFile f:
                return FileById(f.FileId) ?? throw NotFound("That file isn't available.");
            case TdApi.DownloadFile d:
            {
                var task = StartDownload(d.FileId, d.Priority >= DownloadPriority.UserRequested);
                if (!d.Synchronous) return FileById(d.FileId) ?? throw NotFound("That file isn't available.");
                var path = await task.ConfigureAwait(false);
                var file = FileById(d.FileId) ?? throw NotFound("That file isn't available.");
                if (path == null) throw TdErrors.External("The file couldn't be downloaded from WhatsApp.");
                return file;
            }
            case TdApi.CancelDownloadFile or TdApi.CancelPreliminaryUploadFile:
                return Ok;
            case TdApi.AddFileToDownloads a:
                return FileById(a.FileId) ?? throw NotFound("That file isn't available.");
            case TdApi.DeleteFile f:
            {
                if (FileById(f.FileId) is { Local.Path: { Length: > 0 } path })
                {
                    try { File.Delete(path); } catch (IOException) { }
                    PublishFile(f.FileId);
                }
                return Ok;
            }
            case TdApi.SearchFileDownloads:
                return new TdApi.FoundFileDownloads { TotalCounts = new TdApi.DownloadedFileCounts(), Files = [], NextOffset = "" };
            case TdApi.GetStorageStatisticsFast:
                return new TdApi.StorageStatisticsFast
                {
                    FilesSize = _store.FilesSize(),
                    FileCount = _store.FilesCount(),
                    DatabaseSize = _store.DataSize() + (_platform == Accounts.Platform.Signal ? 0 : SizeOf(Paths.WhatsAppSessionFile(Slot))),
                    LanguagePackDatabaseSize = 0,
                    LogSize = 0,
                };
            case TdApi.GetStorageStatistics:
                return new TdApi.StorageStatistics { Size = _store.FilesSize(), Count = _store.FilesCount(), ByChat = [] };
            case TdApi.OptimizeStorage:
            {
                var (size, count) = _store.ClearFiles();
                return new TdApi.StorageStatistics { Size = size, Count = count, ByChat = [] };
            }

            // ---- people & search
            case TdApi.GetUser u:
                return _users.TryGetValue(u.UserId, out var user) ? user : throw NotFound("That contact isn't available.");
            case TdApi.GetUserFullInfo u:
            {
                var about = u.UserId == MyUserId ? _store.Profile.About : "";
                var full = new TdApi.UserFullInfo
                {
                    Bio = new TdApi.FormattedText { Text = about, Entities = [] },
                    CanBeCalled = false,
                    GroupInCommonCount = 0,
                };
                Publish(new TdApi.Update.UpdateUserFullInfo { UserId = u.UserId, UserFullInfo = full });
                return full;
            }
            case TdApi.GetBasicGroupFullInfo b:
            {
                var jid = _chatJids.GetValueOrDefault(-b.BasicGroupId) ?? throw NotFound("That group isn't available.");
                if (!_groupParticipants.ContainsKey(jid)) await RefreshGroupAsync(jid).ConfigureAwait(false);
                var c = _store.GetChat(jid);
                var members = _groupParticipants.TryGetValue(jid, out var ps)
                    ? ps.Select(p => new TdApi.ChatMember
                    {
                        MemberId = new TdApi.MessageSender.MessageSenderUser { UserId = p.Jid == _myJid ? MyUserId : EnsureUser(p.Jid) },
                        Status = p.Admin
                            ? new TdApi.ChatMemberStatus.ChatMemberStatusAdministrator { Rights = new TdApi.ChatAdministratorRights() }
                            : new TdApi.ChatMemberStatus.ChatMemberStatusMember(),
                    }).ToArray()
                    : [];
                var full = new TdApi.BasicGroupFullInfo { Description = c?.Description ?? "", Members = members, BotCommands = [], CreatorUserId = 0 };
                Publish(new TdApi.Update.UpdateBasicGroupFullInfo { BasicGroupId = b.BasicGroupId, BasicGroupFullInfo = full });
                return full;
            }
            case TdApi.GetContacts:
                return new TdApi.Users
                {
                    UserIds = _users.Values.Where(x => x.IsContact && x.Id != MyUserId).OrderBy(x => x.FirstName, StringComparer.CurrentCultureIgnoreCase).Select(x => x.Id).ToArray(),
                };
            case TdApi.SearchContacts s:
            {
                var q = (s.Query ?? "").Trim();
                var ids = _users.Values.Where(x => x.Id != MyUserId && x.IsContact && (q.Length == 0 || x.FirstName.Contains(q, StringComparison.CurrentCultureIgnoreCase) || x.PhoneNumber.Contains(q.TrimStart('+'), StringComparison.Ordinal)))
                    .Take(Math.Max(1, s.Limit)).Select(x => x.Id).ToArray();
                return new TdApi.Users { TotalCount = ids.Length, UserIds = ids };
            }
            case TdApi.SearchChats s:
            {
                var q = (s.Query ?? "").Trim();
                var ids = Cache.AllChats.Where(c => q.Length == 0 || c.Title.Contains(q, StringComparison.CurrentCultureIgnoreCase))
                    .OrderByDescending(c => c.LastMessage?.Date ?? 0).Take(Math.Max(1, s.Limit)).Select(c => c.Id).ToArray();
                return new TdApi.Chats { TotalCount = ids.Length, ChatIds = ids };
            }
            case TdApi.SearchChatsOnServer or TdApi.SearchPublicChats or TdApi.GetTopChats:
                return new TdApi.Chats { TotalCount = 0, ChatIds = [] };
            case TdApi.SearchMessages s:
            {
                var q = (s.Query ?? "").Trim();
                if (q.Length < 2) return new TdApi.FoundMessages { TotalCount = 0, Messages = [], NextOffset = "" };
                var found = new List<TdApi.Message>();
                foreach (var c in _store.Chats)
                    foreach (var m in _store.Scan(c.Jid))
                        if (Matches(m, q)) found.Add(ToMessage(c.Jid, m));
                var page = found.OrderByDescending(m => m.Date).Take(Math.Max(1, s.Limit)).ToArray();
                return new TdApi.FoundMessages { TotalCount = found.Count, Messages = page, NextOffset = "" };
            }
            case TdApi.SearchChatMessages s:
            {
                var jid = RequireJid(s.ChatId);
                var q = (s.Query ?? "").Trim();
                var all = _store.All(jid).Where(m => FilterMatches(m, s.Filter) && (q.Length == 0 || Matches(m, q))).ToList();
                // Offset zero pages strictly backwards. Negative offsets include the
                // anchor and newer matches so viewers can browse in both directions.
                var end = all.Count;
                if (s.FromMessageId != 0)
                {
                    var anchor = all.FindIndex(m => m.Id >= s.FromMessageId);
                    if (anchor >= 0)
                        end = s.Offset < 0
                            ? (int)Math.Min(all.Count, (long)anchor + (all[anchor].Id == s.FromMessageId ? 1 : 0) - s.Offset)
                            : anchor;
                }
                var older = all.Take(end).TakeLast(Math.Max(1, s.Limit)).Reverse().ToList();
                return new TdApi.FoundChatMessages
                {
                    TotalCount = all.Count,
                    Messages = older.Select(m => ToMessage(jid, m)).ToArray(),
                    NextFromMessageId = older.Count > 0 && all.Any(m => m.Id < older[^1].Id) ? older[^1].Id : 0,
                };
            }
            case TdApi.SearchCallMessages sc:
            {
                var calls = new List<TdApi.Message>();
                foreach (var ch in _store.Chats)
                    foreach (var m in _store.Scan(ch.Jid))
                        if (m.Kind == "call" && (!sc.OnlyMissed || m.CallResult == "missed")) calls.Add(ToMessage(ch.Jid, m));
                var page = calls.OrderByDescending(m => m.Date).Take(Math.Max(1, sc.Limit)).ToArray();
                return new TdApi.FoundMessages { TotalCount = calls.Count, Messages = page, NextOffset = "" };
            }

            // ---- profile
            case TdApi.SetName n:
            {
                var name = $"{n.FirstName} {n.LastName}".Trim();
                if (name.Length == 0) throw TdErrors.External("Enter a name.", 400);
                await _bridge.CallAsync("set_name", new JsonObject { ["name"] = name }).ConfigureAwait(false);
                var p = _store.Profile;
                _store.SaveProfile(new WaProfile { Jid = p.Jid, Name = name, About = p.About });
                PublishSelf();
                return Ok;
            }
            case TdApi.SetBio b:
            {
                await _bridge.CallAsync("set_about", new JsonObject { ["text"] = b.Bio ?? "" }).ConfigureAwait(false);
                var p = _store.Profile;
                _store.SaveProfile(new WaProfile { Jid = p.Jid, Name = p.Name, About = b.Bio ?? "" });
                Publish(new TdApi.Update.UpdateUserFullInfo { UserId = MyUserId, UserFullInfo = new TdApi.UserFullInfo { Bio = new TdApi.FormattedText { Text = b.Bio ?? "", Entities = [] } } });
                return Ok;
            }

            // ---- notification scopes (kept locally; WhatsApp has no per-scope server setting for linked devices)
            case TdApi.GetScopeNotificationSettings g:
                return ScopeSettings(TdCache.ScopeKey(g.Scope));
            case TdApi.SetScopeNotificationSettings s:
            {
                var key = TdCache.ScopeKey(s.Scope);
                _scopeMuted[key] = (s.NotificationSettings?.MuteFor ?? 0) > 0;
                Publish(new TdApi.Update.UpdateScopeNotificationSettings { Scope = s.Scope, NotificationSettings = ScopeSettings(key) });
                return Ok;
            }
            case TdApi.RemoveNotificationGroup or TdApi.RemoveNotification:
                return Ok;

            // ---- stickers/GIF panels: WhatsApp sticker packs aren't exposed to linked devices
            case TdApi.GetInstalledStickerSets:
                return new TdApi.StickerSets { TotalCount = 0, Sets = [] };
            case TdApi.GetRecentStickers:
                return new TdApi.Stickers { Stickers_ = [] };
            case TdApi.GetSavedAnimations:
                return new TdApi.Animations { Animations_ = [] };
            case TdApi.GetMessageLink:
                throw Unavailable();

            default:
                throw Unavailable();
        }
    }

    private TdApi.ScopeNotificationSettings ScopeSettings(string key) => new()
    {
        MuteFor = _scopeMuted.GetValueOrDefault(key) ? MuteForever : 0,
        ShowPreview = true,
        UseDefaultMuteStories = true,
        ShowStoryPoster = false,
        DisablePinnedMessageNotifications = false,
        DisableMentionNotifications = false,
    };

    private static long SizeOf(string path)
    {
        try { return File.Exists(path) ? new FileInfo(path).Length : 0; } catch (IOException) { return 0; }
    }

    private static bool Matches(WaMessage m, string q) =>
        !m.Revoked && (m.Text.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                       || (m.Caption?.Contains(q, StringComparison.CurrentCultureIgnoreCase) ?? false)
                       || (m.FileName?.Contains(q, StringComparison.CurrentCultureIgnoreCase) ?? false));

    private static bool FilterMatches(WaMessage m, TdApi.SearchMessagesFilter? f) => !m.Revoked && f switch
    {
        null or TdApi.SearchMessagesFilter.SearchMessagesFilterEmpty => true,
        TdApi.SearchMessagesFilter.SearchMessagesFilterPhoto => m.Kind == "image",
        TdApi.SearchMessagesFilter.SearchMessagesFilterVideo => m.Kind == "video",
        TdApi.SearchMessagesFilter.SearchMessagesFilterPhotoAndVideo => m.Kind is "image" or "video",
        TdApi.SearchMessagesFilter.SearchMessagesFilterDocument => m.Kind == "document",
        TdApi.SearchMessagesFilter.SearchMessagesFilterAudio => m.Kind == "audio",
        TdApi.SearchMessagesFilter.SearchMessagesFilterVoiceNote => m.Kind == "voice",
        TdApi.SearchMessagesFilter.SearchMessagesFilterVideoNote => m.Kind == "video_note",
        TdApi.SearchMessagesFilter.SearchMessagesFilterAnimation => m.Kind == "gif",
        TdApi.SearchMessagesFilter.SearchMessagesFilterUrl => m.Kind == "text" && (m.Link != null || m.Text.Contains("http", StringComparison.OrdinalIgnoreCase) || m.Text.Contains("www.", StringComparison.OrdinalIgnoreCase)),
        _ => false,
    };

    // ---------------------------------------------------------------- reading

    private void ViewMessagesCore(long chatId, long[] ids, bool readAll)
    {
        var jid = JidOfChat(chatId);
        if (jid == null) return;
        var c = _store.GetChat(jid);
        if (c == null) return;
        var max = ids.Length > 0 ? ids.Max() : 0;
        if (readAll) max = Math.Max(max, _store.Newest(jid)?.Id ?? 0);
        if (max <= c.LastReadInbox && !c.MarkedUnread) return;
        var unreadIncoming = _store.All(jid).Where(m => !m.FromMe && m.Id > c.LastReadInbox && m.Id <= max && m.WaId.Length > 0).ToList();
        lock (_store.Gate)
        {
            c.LastReadInbox = Math.Max(c.LastReadInbox, max);
            c.MarkedUnread = false;
            RecomputeUnread(c);
        }
        _store.MarkChatsDirty();
        PublishReadInbox(c);
        Publish(new TdApi.Update.UpdateChatIsMarkedAsUnread { ChatId = chatId, IsMarkedAsUnread = false });
        PublishUnreadCounts();
        if (c.Unread == 0) RemoveNotifications(c);
        // An explicit "mark as read" from the chat list is also an app-state mutation, as in WA Web.
        if (readAll) _bridge.Post("mark_chat_read", WithLastRange(jid, new JsonObject { ["jid"] = jid, ["read"] = true }));
        if (unreadIncoming.Count == 0) return;
        // Read receipts go out exactly as WhatsApp's own clients send them; the bridge applies the
        // account's read-receipt privacy setting (sending "read-self" when they're turned off), so
        // the phone and other devices clear the chat and its notifications either way.
        // Groups need the participant of each message; 1:1 chats don't.
        foreach (var bySender in unreadIncoming.GroupBy(m => IsGroupJid(jid) ? J(m.Sender) : ""))
        {
            var arr = new JsonArray();
            foreach (var m in bySender.TakeLast(50)) arr.Add(m.WaId);
            _bridge.Post("mark_read", new JsonObject { ["chat"] = jid, ["sender"] = bySender.Key, ["ids"] = arr });
        }
    }

    // ---------------------------------------------------------------- sending

    private static string MimeOf(string path, string kind)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".bmp" => "image/bmp",
            ".mp4" or ".m4v" => "video/mp4",
            ".mov" => "video/quicktime",
            ".webm" => "video/webm",
            ".mkv" => "video/x-matroska",
            ".avi" => "video/x-msvideo",
            ".mp3" => "audio/mpeg",
            ".m4a" => "audio/mp4",
            ".aac" => "audio/aac",
            ".ogg" or ".opus" => kind == "voice" ? "audio/ogg; codecs=opus" : "audio/ogg",
            ".wav" => "audio/wav",
            ".flac" => "audio/flac",
            ".pdf" => "application/pdf",
            ".zip" => "application/zip",
            ".txt" => "text/plain",
            ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            _ => "application/octet-stream",
        };
    }

    private TdApi.Message SendNew(long chatId, TdApi.InputMessageContent content, long replyToId)
    {
        var jid = RequireJid(chatId);
        if (_store.GetChat(jid) is { ReadOnly: true }) throw TdErrors.External("Only admins can send messages in this group.", 403);
        var c = _store.GetOrAddChat(jid, out var created);
        var m = new WaMessage { FromMe = true, Sender = _myJid, Ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Status = WaSendStatus.Pending };
        string? source = null;
        var wantPreview = false;
        switch (content)
        {
            case TdApi.InputMessageContent.InputMessageText t:
                m.Kind = "text";
                m.Text = WaFormatting.ToWhatsApp(t.Text);
                if (m.Text.Trim().Length == 0) throw TdErrors.External("The message is empty.", 400);
                wantPreview = t.LinkPreviewOptions?.IsDisabled != true;
                break;
            case TdApi.InputMessageContent.InputMessagePhoto p:
                m.Kind = "image"; source = LocalPathOf(p.Photo?.Photo); m.Caption = CaptionText(p.Caption);
                m.Width = p.Photo?.Width ?? 0; m.Height = p.Photo?.Height ?? 0;
                if (source != null && Path.GetExtension(source).ToLowerInvariant() is ".gif") m.Kind = "document";
                break;
            case TdApi.InputMessageContent.InputMessageVideo v:
                m.Kind = "video"; source = LocalPathOf(v.Video?.Video); m.Caption = CaptionText(v.Caption);
                m.Width = v.Video?.Width ?? 0; m.Height = v.Video?.Height ?? 0; m.Seconds = v.Video?.Duration ?? 0;
                break;
            case TdApi.InputMessageContent.InputMessageAnimation a:
                // WhatsApp GIFs are MP4s with gif_playback; a .gif file goes as a document.
                m.Kind = "document"; source = LocalPathOf(a.Animation?.Animation); m.Caption = CaptionText(a.Caption);
                break;
            case TdApi.InputMessageContent.InputMessageAudio au:
                m.Kind = "audio"; source = LocalPathOf(au.Audio?.Audio); m.Seconds = au.Audio?.Duration ?? 0;
                break;
            case TdApi.InputMessageContent.InputMessageVoiceNote vn:
                m.Kind = "voice"; source = LocalPathOf(vn.VoiceNote?.VoiceNote); m.Seconds = vn.VoiceNote?.Duration ?? 0;
                m.Waveform = UnpackWaveform(vn.VoiceNote?.Waveform);
                break;
            case TdApi.InputMessageContent.InputMessageDocument d:
                m.Kind = "document"; source = LocalPathOf(d.Document?.Document); m.Caption = CaptionText(d.Caption);
                break;
            default:
                throw TdErrors.External("This kind of message can't be sent to WhatsApp from TeleSimple.", 400);
        }
        if (m.HasMedia)
        {
            if (source == null || !File.Exists(source)) throw TdErrors.External("The file to send couldn't be found.", 400);
            var info = new FileInfo(source);
            if (info.Length > 100L * 1024 * 1024 && m.Kind != "document") m.Kind = "document";
            if (info.Length > 2000L * 1024 * 1024) throw TdErrors.External("WhatsApp files are limited to 2 GB.", 400);
            m.FileName = info.Name;
            m.Size = info.Length;
            m.Mime = MimeOf(source, m.Kind);
            // Recipients see the right shape and a blurred preview before downloading.
            if (m.Kind == "image" || (m.Kind == "document" && m.Mime.StartsWith("image/", StringComparison.Ordinal)))
            {
                ProbeImage(m, source, out var thumb);
                m.Thumb = thumb;
            }
        }
        if (replyToId != 0 && _store.Get(jid, replyToId) is { WaId.Length: > 0 } reply)
        {
            m.ReplyTo = reply.WaId;
            m.ReplySender = reply.FromMe ? _myJid : SenderJidOf(jid, reply);
            m.ReplyText = QuoteTextOf(reply);
        }
        var stored = _store.Add(jid, m, out _);
        if (source != null)
        {
            // Keep our own copy: the original may be a temp file (paste, screenshot, recorder).
            var copy = DefaultPathOf(jid, stored);
            try { File.Copy(source, copy, overwrite: true); stored.LocalPath = copy; }
            catch (IOException) { stored.LocalPath = source; }
            _store.Update(jid, stored);
        }
        lock (_store.Gate)
        {
            c.Last = stored;
            c.LastTs = stored.Ts;
            c.Draft = "";
            c.LastReadInbox = Math.Max(c.LastReadInbox, stored.Id);
            c.Unread = 0;
            if (c.Archived) c.Archived = false;
        }
        _store.MarkChatsDirty();
        if (created) PublishChat(c);
        var msg = ToMessage(jid, stored);
        Publish(new TdApi.Update.UpdateNewMessage { Message = msg });
        Publish(new TdApi.Update.UpdateChatDraftMessage { ChatId = chatId, DraftMessage = null, Positions = PositionsOf(c) });
        PublishLastMessage(c);
        PublishReadInbox(c);
        _ = DeliverAsync(jid, stored, wantPreview);
        return msg;
    }

    private static string? LocalPathOf(TdApi.InputFile? f) => f is TdApi.InputFile.InputFileLocal l ? l.Path : null;

    private static string? CaptionText(TdApi.FormattedText? t) => t?.Text is { Length: > 0 } ? WaFormatting.ToWhatsApp(t) : null;

    private Task DeliverAsync(string jid, WaMessage m, bool linkPreview = false) => InOrder(jid, () => DeliverCoreAsync(jid, m, linkPreview));

    private async Task DeliverCoreAsync(string jid, WaMessage m, bool linkPreview)
    {
        var chatId = ChatIdFor(jid);
        try
        {
            JsonElement r;
            var args = new JsonObject { ["chat"] = jid };
            if (m.ReplyTo != null)
            {
                args["reply_to"] = m.ReplyTo;
                args["reply_sender"] = m.ReplySender ?? "";
                args["reply_text"] = m.ReplyText ?? "";
            }
            if (_store.GetChat(jid) is { Ephemeral: > 0 } eph) args["expiration"] = eph.Ephemeral;
            if (m.Kind == "text")
            {
                args["text"] = m.Text;
                if (linkPreview)
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                    if (await FetchLinkPreviewAsync(m.Text, cts.Token).ConfigureAwait(false) is { } lp)
                    {
                        args["link_url"] = lp.Url;
                        if (lp.Title != null) args["link_title"] = lp.Title;
                        if (lp.Description != null) args["link_desc"] = lp.Description;
                        if (lp.Thumb != null) args["link_thumb"] = Convert.ToBase64String(lp.Thumb);
                        m.Link = lp.Url;
                        m.LinkTitle = lp.Title;
                        m.LinkDesc = lp.Description;
                    }
                }
                r = await _bridge.CallAsync("send_text", args).ConfigureAwait(false);
            }
            else
            {
                var bridgeKind = m.Kind is "image" or "video" or "audio" or "voice" ? m.Kind : "document";
                args["path"] = m.LocalPath ?? "";
                args["kind"] = bridgeKind;
                args["mime"] = m.Mime ?? "application/octet-stream";
                args["caption"] = m.Caption ?? "";
                args["file_name"] = m.FileName ?? "file";
                if (m.Width > 0 && m.Height > 0) { args["width"] = m.Width; args["height"] = m.Height; }
                if (m.Seconds > 0) args["seconds"] = m.Seconds;
                if (m.Thumb != null) args["thumb"] = m.Thumb;
                if (m.Waveform != null && bridgeKind == "voice") args["waveform"] = m.Waveform;
                r = await _bridge.CallAsync("send_media", args, TimeSpan.FromMinutes(15)).ConfigureAwait(false);
                m.Blob = OptStr(r, "blob");
            }
            var duplicateIds = _store.CompleteSend(jid, m, Str(r, "message_id"));
            if (duplicateIds.Length > 0)
                Publish(new TdApi.Update.UpdateDeleteMessages { ChatId = chatId, MessageIds = duplicateIds, IsPermanent = true, FromCache = false });
            ApplyPendingReactions(jid, m);
            Publish(new TdApi.Update.UpdateMessageSendSucceeded { Message = ToMessage(jid, m), OldMessageId = m.Id });
            if (m.Link != null) Publish(new TdApi.Update.UpdateMessageContent { ChatId = chatId, MessageId = m.Id, NewContent = ContentOf(jid, m) });
            if (m.HasMedia) PublishFile(FileIdOf(jid, m));
        }
        catch (Exception ex) when (ex is WaBridgeException or IOException)
        {
            Log.Warn("wa", $"Send failed: {ex.Message}");
            m.Status = WaSendStatus.Failed;
            m.Error = ex.Message;
            _store.Update(jid, m);
            Publish(new TdApi.Update.UpdateMessageSendFailed
            {
                Message = ToMessage(jid, m),
                OldMessageId = m.Id,
                Error = new TdApi.Error { Code = TdErrors.ExternalCode, Message = ex.Message },
            });
        }
        if (_store.GetChat(jid) is { } c && c.Last?.Id == m.Id) PublishLastMessage(c);
        _ = chatId;
    }

    private void Resend(long chatId, long[] ids)
    {
        var jid = RequireJid(chatId);
        foreach (var id in ids)
        {
            var m = _store.Get(jid, id);
            if (m is not { FromMe: true, Status: WaSendStatus.Failed }) continue;
            m.Status = WaSendStatus.Pending;
            m.Error = null;
            _store.Update(jid, m);
            Publish(new TdApi.Update.UpdateDeleteMessages { ChatId = chatId, MessageIds = [id], IsPermanent = true, FromCache = false });
            Publish(new TdApi.Update.UpdateNewMessage { Message = ToMessage(jid, m) });
            _ = DeliverAsync(jid, m);
        }
    }

    private async Task<TdApi.Message> EditAsync(long chatId, long messageId, TdApi.FormattedText? text)
    {
        var jid = RequireJid(chatId);
        var m = _store.Get(jid, messageId) ?? throw NotFound();
        if (!m.FromMe || m.WaId.Length == 0) throw TdErrors.External("This message can't be edited.", 400);
        var markup = WaFormatting.ToWhatsApp(text);
        if (m.Kind == "text" && markup.Trim().Length == 0) throw TdErrors.External("The message is empty.", 400);
        await _bridge.CallAsync("edit", new JsonObject { ["chat"] = jid, ["target"] = m.WaId, ["text"] = markup }).ConfigureAwait(false);
        if (m.Kind == "text") m.Text = markup; else m.Caption = markup;
        m.EditTs = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        _store.Update(jid, m);
        Publish(new TdApi.Update.UpdateMessageContent { ChatId = chatId, MessageId = m.Id, NewContent = ContentOf(jid, m) });
        Publish(new TdApi.Update.UpdateMessageEdited { ChatId = chatId, MessageId = m.Id, EditDate = (int)m.EditTs });
        RefreshLastIf(jid, m);
        return ToMessage(jid, m);
    }

    private async Task DeleteAsync(long chatId, long[] ids, bool revoke)
    {
        var jid = RequireJid(chatId);
        var deleted = new List<long>();
        foreach (var id in ids)
        {
            var m = _store.Get(jid, id);
            if (m == null) continue;
            if (revoke && m.FromMe && m.WaId.Length > 0 && !m.Revoked)
            {
                await _bridge.CallAsync("revoke", new JsonObject { ["chat"] = jid, ["target"] = m.WaId }).ConfigureAwait(false);
                m.Revoked = true;
                m.Text = "";
                m.Caption = null;
                m.Blob = null;
                _store.Update(jid, m);
                Publish(new TdApi.Update.UpdateMessageContent { ChatId = chatId, MessageId = id, NewContent = ContentOf(jid, m) });
                RefreshLastIf(jid, m);
                continue;
            }
            if (m.WaId.Length > 0 && !m.WaId.StartsWith("call:", StringComparison.Ordinal))
            {
                // "Delete for me" syncs to the phone and other linked devices.
                _bridge.Post("delete_for_me", new JsonObject
                {
                    ["chat"] = jid, ["target"] = m.WaId, ["from_me"] = m.FromMe, ["sender"] = m.FromMe ? "" : SenderJidOf(jid, m), ["ts"] = m.Ts,
                });
            }
            if (m.LocalPath != null && m.LocalPath.StartsWith(_store.FilesDirectory, StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(m.LocalPath); } catch (IOException) { }
            }
            if (_store.Delete(jid, id)) deleted.Add(id);
        }
        if (deleted.Count == 0) return;
        Publish(new TdApi.Update.UpdateDeleteMessages { ChatId = chatId, MessageIds = deleted.ToArray(), IsPermanent = true, FromCache = false });
        if (_store.GetChat(jid) is { } c && (c.Last == null || deleted.Contains(c.Last.Id)))
        {
            lock (_store.Gate) c.Last = _store.Newest(jid);
            _store.MarkChatsDirty();
            PublishLastMessage(c);
        }
    }

    private async Task ReactAsync(long chatId, long messageId, string emoji)
    {
        var jid = RequireJid(chatId);
        var m = _store.Get(jid, messageId) ?? throw NotFound();
        if (m.WaId.Length == 0) throw TdErrors.External("Wait until the message is sent.", 400);
        await _bridge.CallAsync("react", new JsonObject
        {
            ["chat"] = jid, ["target"] = m.WaId, ["from_me"] = m.FromMe, ["sender"] = m.FromMe ? "" : J(m.Sender), ["emoji"] = emoji,
            // Signal removes a reaction by naming it.
            ["old_emoji"] = m.Reactions?.GetValueOrDefault("me") ?? "",
        }).ConfigureAwait(false);
        using var reaction = JsonDocument.Parse(JsonSerializer.Serialize(new { from_me = true, emoji, timestamp_ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }));
        ApplyReaction(jid, m.WaId, reaction.RootElement);
    }

    // ---------------------------------------------------------------- files

    private TdApi.File? FileById(int fileId)
    {
        if (!_fileRefs.TryGetValue(fileId, out var r)) return null;
        if (r.MessageId == AvatarMarker) return AvatarFileOf(r.Jid);
        var m = _store.Get(r.Jid, r.MessageId);
        return m == null ? null : FileOf(r.Jid, m);
    }

    private void PublishFile(int fileId)
    {
        var f = FileById(fileId);
        if (f != null) Publish(new TdApi.Update.UpdateFile { File = f });
    }

    private Task<string?> StartDownload(int fileId, bool userRequested = false)
    {
        if (!_fileRefs.TryGetValue(fileId, out var r)) return Task.FromResult<string?>(null);
        if (r.MessageId == AvatarMarker)
        {
            if (AvatarFileOf(r.Jid) is { Local.IsDownloadingCompleted: true } ready) return Task.FromResult<string?>(ready.Local.Path);
            return _downloads.GetOrAdd(fileId, _ => DownloadAvatarAsync(fileId, r.Jid));
        }
        var m = _store.Get(r.Jid, r.MessageId);
        if (m == null) return Task.FromResult<string?>(null);
        if (ExistingPathOf(r.Jid, m) is { } existing) return Task.FromResult<string?>(existing);
        if (string.IsNullOrEmpty(m.Blob)) return Task.FromResult<string?>(null);
        return _downloads.GetOrAdd(fileId, _ => DownloadCoreAsync(fileId, r.Jid, m, userRequested));
    }

    private async Task<string?> DownloadCoreAsync(int fileId, string jid, WaMessage m, bool userRequested)
    {
        await Task.Yield();
        PublishFile(fileId); // shows as downloading
        var path = DefaultPathOf(jid, m);
        var partial = path + ".part";
        try
        {
            var r = await _bridge.CallAsync("download", new JsonObject
            {
                ["blob"] = m.Blob, ["path"] = partial, ["chat"] = jid, ["msg_id"] = m.WaId, ["from_me"] = m.FromMe,
                ["sender"] = IsGroupJid(jid) && !m.FromMe ? SenderJidOf(jid, m) : "",
            }, TimeSpan.FromMinutes(30)).ConfigureAwait(false);
            File.Move(partial, path, overwrite: true);
            if (OptStr(r, "blob") is { } refreshed) m.Blob = refreshed; // re-uploaded by the sender's phone
            m.LocalPath = path;
            _store.Update(jid, m);
            return path;
        }
        catch (Exception ex) when (ex is WaBridgeException or IOException)
        {
            Log.Warn("wa", $"Media download failed: {ex.Message}");
            try { File.Delete(partial); } catch (IOException) { }
            if (userRequested && ex is WaBridgeException)
                Publish(new TdApi.Update.UpdateServiceNotification
                {
                    Type = "WHATSAPP",
                    Content = new TdApi.MessageContent.MessageText { Text = new TdApi.FormattedText { Text = ex.Message.Contains("media", StringComparison.OrdinalIgnoreCase) ? ex.Message : "The file couldn't be downloaded. Check your connection and try again.", Entities = [] } },
                });
            return null;
        }
        finally
        {
            _downloads.TryRemove(fileId, out _);
            PublishFile(fileId);
        }
    }

    // ---------------------------------------------------------------- logout

    private async Task LogOutCoreAsync()
    {
        PublishAuth(new AuthSnapshot(AuthStage.LoggingOut));
        try
        {
            await _bridge.CallAsync("logout", timeout: TimeSpan.FromSeconds(20)).ConfigureAwait(false);
        }
        catch (WaBridgeException ex)
        {
            // Offline: the phone still lists this device until it's removed there.
            Log.Warn("wa", $"Logout request failed: {ex.Message}");
        }
        _closing = true;
        _bridge.EventReceived -= OnBridgeEvent;
        await _bridge.StopAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        _store.Dispose();
        DeleteLocalData();
        PublishAuth(new AuthSnapshot(AuthStage.Closed));
    }
}
