using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using TdLib;
using TeleSimple.Core.Diagnostics;
using TeleSimple.Core.Telegram;

namespace TeleSimple.Core.WhatsApp;

/// <summary>Profile photos, blocking, the call log, polls and forwarding for WhatsApp accounts.</summary>
public sealed partial class WaSession
{
    // ---------------------------------------------------------------- profile photos

    private const long AvatarRefreshSeconds = 7 * 24 * 3600;   // like WA Web: cached, refreshed occasionally
    private const long AvatarNoneRetrySeconds = 24 * 3600;
    private readonly SemaphoreSlim _avatarGate = new(2, 2);       // a couple of fetches at a time, never a burst

    private int AvatarFileId(string jid) => _fileIds.GetOrAdd("avatar:" + jid, _ =>
    {
        var id = Interlocked.Increment(ref _nextFileId);
        _fileRefs[id] = new FileRef(jid, AvatarMarker);
        return id;
    });

    private const long AvatarMarker = long.MinValue;

    /// <summary>The photo file for a JID, or null when they have none (so the UI shows initials without asking again).</summary>
    private TdApi.File? AvatarFileOf(string jid)
    {
        if (jid.Length == 0) return null;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var a = _store.GetAvatar(jid);
        if (a is { None: true } && now - a.CheckedAt < AvatarNoneRetrySeconds) return null;
        var path = a?.Path is { } p && File.Exists(p) && now - a.CheckedAt < AvatarRefreshSeconds ? p : null;
        var size = path != null ? new FileInfo(path).Length : 0;
        return new TdApi.File
        {
            Id = AvatarFileId(jid),
            Size = size,
            ExpectedSize = size,
            Local = new TdApi.LocalFile
            {
                Path = path ?? "",
                CanBeDownloaded = path == null,
                IsDownloadingCompleted = path != null,
                DownloadedSize = size,
                DownloadedPrefixSize = size,
            },
            Remote = new TdApi.RemoteFile { Id = "", UniqueId = "avatar:" + jid, IsUploadingCompleted = true },
        };
    }

    private TdApi.ChatPhotoInfo? ChatPhotoOf(string jid)
    {
        var f = AvatarFileOf(jid);
        return f == null ? null : new TdApi.ChatPhotoInfo { Small = f, Big = f, HasAnimation = false, IsPersonal = false };
    }

    private async Task<string?> DownloadAvatarAsync(int fileId, string jid)
    {
        await _avatarGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var a = _store.GetAvatar(jid);
            var path = Path.Combine(_store.AvatarsDirectory, $"{IdOf(jid):x}_{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}.jpg");
            var r = await _bridge.CallAsync("avatar", new JsonObject
            {
                ["jid"] = jid, ["path"] = path, ["preview"] = true, ["known_id"] = a?.Path != null && File.Exists(a.Path) ? a.Id : "",
            }, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (Bool(r, "none"))
            {
                _store.SetAvatar(jid, new WaAvatar { None = true, CheckedAt = now });
                return null;
            }
            if (Bool(r, "unchanged") && a?.Path != null)
            {
                _store.SetAvatar(jid, new WaAvatar { Id = a.Id, Path = a.Path, CheckedAt = now });
                return a.Path;
            }
            var saved = Str(r, "path");
            if (saved.Length == 0 || !File.Exists(saved)) return null;
            if (a?.Path != null && a.Path != saved) { try { File.Delete(a.Path); } catch (IOException) { } }
            _store.SetAvatar(jid, new WaAvatar { Id = Str(r, "id"), Path = saved, CheckedAt = now });
            return saved;
        }
        catch (WaBridgeException ex)
        {
            // Hidden by their privacy settings answers as an error; treat like "no photo" for a day.
            Log.Debug("wa", $"Profile photo unavailable: {ex.Message}");
            _store.SetAvatar(jid, new WaAvatar { None = true, CheckedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() });
            return null;
        }
        finally
        {
            _avatarGate.Release();
            _downloads.TryRemove(fileId, out _);
            var f = AvatarFileOf(jid);
            if (f != null) Publish(new TdApi.Update.UpdateFile { File = f });
            else
            {
                RefreshUser(jid);
                if (_store.GetChat(jid) != null) Publish(new TdApi.Update.UpdateChatPhoto { ChatId = ChatIdFor(jid), Photo = null });
            }
        }
    }

    // ---------------------------------------------------------------- blocking

    private readonly ConcurrentDictionary<string, bool> _blocked = new(StringComparer.Ordinal);

    private async Task RefreshBlocklistAsync()
    {
        try
        {
            var r = await _bridge.CallAsync("blocklist").ConfigureAwait(false);
            var now = new HashSet<string>(StringComparer.Ordinal);
            if (r.TryGetProperty("jids", out var arr) && arr.ValueKind == JsonValueKind.Array)
                foreach (var j in arr.EnumerateArray()) now.Add(J(j.GetString()));
            foreach (var old in _blocked.Keys.Where(k => !now.Contains(k)).ToList()) SetBlockedLocally(old, false);
            foreach (var j in now) SetBlockedLocally(j, true);
        }
        catch (WaBridgeException ex)
        {
            Log.Debug("wa", $"blocklist failed: {ex.Message}");
        }
    }

    private void SetBlockedLocally(string jid, bool blocked)
    {
        if (blocked) _blocked[jid] = true; else _blocked.TryRemove(jid, out _);
        if (_store.GetChat(jid) != null)
            Publish(new TdApi.Update.UpdateChatBlockList { ChatId = ChatIdFor(jid), BlockList = blocked ? new TdApi.BlockList.BlockListMain() : null });
    }

    private async Task SetBlockedCoreAsync(TdApi.MessageSender sender, bool blocked)
    {
        var jid = sender switch
        {
            TdApi.MessageSender.MessageSenderUser u => _userJids.GetValueOrDefault(u.UserId),
            TdApi.MessageSender.MessageSenderChat c => JidOfChat(c.ChatId),
            _ => null,
        } ?? throw NotFound("That contact isn't available.");
        if (IsGroupJid(jid)) throw TdErrors.External("Groups can't be blocked. Leave the group instead.", 400);
        await _bridge.CallAsync(blocked ? "block" : "unblock", new JsonObject { ["jid"] = jid }).ConfigureAwait(false);
        SetBlockedLocally(jid, blocked);
    }

    private TdApi.MessageSenders BlockedSenders()
    {
        var senders = _blocked.Keys.Select(j => (TdApi.MessageSender)new TdApi.MessageSender.MessageSenderUser { UserId = EnsureUser(j) }).ToArray();
        return new TdApi.MessageSenders { TotalCount = senders.Length, Senders = senders };
    }

    // ---------------------------------------------------------------- calls

    private void OnCall(JsonElement e)
    {
        var kind = Str(e, "kind");
        var from = J(Str(e, "from"));
        var group = J(Str(e, "group"));
        var chatJid = group.Length > 0 ? group : from;
        var callId = Str(e, "call_id");
        if (chatJid.Length == 0 || callId.Length == 0) return;
        var c = _store.GetOrAddChat(chatJid, out var created);
        var existing = _store.GetByWaId(chatJid, "call:" + callId);
        if (kind is "missed" or "reject" or "terminate" or "elsewhere" or "accept")
            CallChanged?.Invoke(new(kind, callId, "", ChatIdFor(chatJid), false));
        switch (kind)
        {
            case "offer":
            {
                if (existing != null) return;
                var m = new WaMessage
                {
                    Kind = "call", CallId = callId, CallVideo = Bool(e, "video"), Sender = from, FromMe = from == _myJid,
                    Ts = Num(e, "ts") is > 0 and var ts ? ts : DateTimeOffset.UtcNow.ToUnixTimeSeconds(), WaId = "call:" + callId,
                };
                AddCallMessage(c, chatJid, m, created, live: !Bool(e, "offline"));
                var groupCall = group.Length > 0 || Bool(e, "group_call");
                if (!Bool(e, "offline") && !m.FromMe && (!groupCall || (group.Length > 0 && !m.CallVideo)) && SupportsCalls && CallChanged != null)
                    CallChanged.Invoke(new("offer", callId, "", ChatIdFor(chatJid), m.CallVideo));
                else if (!Bool(e, "offline") && !m.FromMe)
                    Publish(new TdApi.Update.UpdateServiceNotification
                    {
                        Type = "WHATSAPP_CALL",
                        Content = new TdApi.MessageContent.MessageText
                        {
                            Text = Plain($"Incoming WhatsApp {(m.CallVideo ? "video call" : "call")} from {DisplayNameOf(from)} — answer it on your phone."),
                        },
                    });
                break;
            }
            case "missed" or "reject" or "terminate" or "elsewhere" or "accept":
            {
                if (existing == null || existing.CallResult == "ended") return;
                existing.CallResult = kind switch
                {
                    "missed" => "missed",
                    "reject" => "declined",
                    "elsewhere" => "elsewhere",
                    "accept" => "answered",
                    _ => existing.CallResult == "answered" ? "ended" : existing.CallResult ?? "missed",
                };
                if (kind == "terminate" && existing.CallResult == "ended")
                    existing.Seconds = (int)Math.Max(0, (Num(e, "ts") is > 0 and var t ? t : DateTimeOffset.UtcNow.ToUnixTimeSeconds()) - existing.Ts);
                _store.Update(chatJid, existing);
                Publish(new TdApi.Update.UpdateMessageContent { ChatId = ChatIdFor(chatJid), MessageId = existing.Id, NewContent = ContentOf(chatJid, existing) });
                RefreshLastIf(chatJid, existing);
                break;
            }
        }
    }

    private void OnCallLog(JsonElement r)
    {
        var callId = Str(r, "call_id");
        var group = J(Str(r, "group"));
        var creator = J(Str(r, "creator"));
        var chatJid = group.Length > 0 ? group : creator == _myJid ? "" : creator;
        if (callId.Length == 0 || chatJid.Length == 0) return;
        if (_store.GetByWaId(chatJid, "call:" + callId) != null) return;
        var c = _store.GetOrAddChat(chatJid, out var created);
        // CallLogRecord.CallResult: 0 connected, 1 rejected, 2 cancelled, 3 accepted elsewhere, 4 missed …
        var result = (int)Num(r, "result") switch { 0 => "ended", 1 => "declined", 3 => "elsewhere", 2 => "missed", _ => "missed" };
        var startMs = Num(r, "ts");
        var m = new WaMessage
        {
            Kind = "call", CallId = callId, CallVideo = Bool(r, "video"), FromMe = !Bool(r, "incoming"), Sender = Bool(r, "incoming") ? creator : _myJid,
            Ts = startMs > 100_000_000_000 ? startMs / 1000 : startMs, Seconds = (int)Num(r, "duration"), CallResult = result, WaId = "call:" + callId,
        };
        if (m.Ts <= 0) return;
        AddCallMessage(c, chatJid, m, created, live: false);
    }

    private void AddCallMessage(WaChat c, string chatJid, WaMessage m, bool created, bool live)
    {
        var stored = _store.Add(chatJid, m, out var added);
        if (!added) return;
        var isNewest = c.Last == null || stored.Id >= c.Last.Id;
        lock (_store.Gate)
        {
            if (isNewest) { c.Last = stored; c.LastTs = Math.Max(c.LastTs, stored.Ts); }
        }
        _store.MarkChatsDirty();
        if (created) PublishChat(c);
        if (live) Publish(new TdApi.Update.UpdateNewMessage { Message = ToMessage(chatJid, stored) });
        if (!created && isNewest) PublishLastMessage(c);
    }

    private TdApi.MessageContent.MessageCall CallContent(WaMessage m) => new()
    {
        IsVideo = m.CallVideo,
        Duration = m.CallResult == "ended" ? m.Seconds : 0,
        DiscardReason = m.CallResult switch
        {
            "missed" => new TdApi.CallDiscardReason.CallDiscardReasonMissed(),
            "declined" => new TdApi.CallDiscardReason.CallDiscardReasonDeclined(),
            _ => new TdApi.CallDiscardReason.CallDiscardReasonHungUp(),
        },
    };

    // ---------------------------------------------------------------- polls

    private void OnPollVote(string jid, JsonElement e)
    {
        var poll = _store.GetByWaId(jid, Str(e, "target"));
        if (poll is not { Kind: "poll" } || string.IsNullOrEmpty(poll.PollSecret)) return;
        var voter = Bool(e, "from_me") ? _myJid : J(Str(e, "sender")) is { Length: > 0 } s ? s : jid;
        poll.PollVotes ??= new Dictionary<string, string[]>(StringComparer.Ordinal);
        poll.PollVotes[voter] = [Str(e, "enc_payload"), Str(e, "enc_iv")];
        _store.Update(jid, poll);
        _ = TallyAsync(jid, poll);
    }

    private async Task TallyAsync(string jid, WaMessage poll)
    {
        if (poll.PollOptions is not { Count: > 0 } options || poll.PollVotes is not { Count: > 0 } votes || poll.PollSecret == null) return;
        try
        {
            var arr = new JsonArray();
            foreach (var (voter, v) in votes)
                arr.Add(new JsonObject { ["voter"] = voter, ["payload"] = v[0], ["iv"] = v[1] });
            var opts = new JsonArray();
            foreach (var o in options) opts.Add(o);
            var r = await _bridge.CallAsync("poll_tally", new JsonObject
            {
                ["options"] = opts, ["votes"] = arr, ["secret"] = poll.PollSecret, ["target"] = poll.WaId,
                ["creator"] = poll.FromMe ? _myJid : SenderJidOf(jid, poll),
            }).ConfigureAwait(false);
            var results = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            if (r.TryGetProperty("results", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var x in list.EnumerateArray())
                    results[Str(x, "name")] = x.TryGetProperty("voters", out var vs) && vs.ValueKind == JsonValueKind.Array
                        ? vs.EnumerateArray().Select(v => J(v.GetString())).ToList() : [];
            poll.PollResults = results;
            poll.MyVote = results.Where(kv => kv.Value.Contains(_myJid)).Select(kv => kv.Key).ToList();
            _store.Update(jid, poll);
            Publish(new TdApi.Update.UpdateMessageContent { ChatId = ChatIdFor(jid), MessageId = poll.Id, NewContent = ContentOf(jid, poll) });
        }
        catch (WaBridgeException ex)
        {
            Log.Debug("wa", $"poll tally failed: {ex.Message}");
        }
    }

    private TdApi.MessageContent PollContent(WaMessage m)
    {
        var options = m.PollOptions ?? [];
        var counts = options.Select(o => m.PollResults?.GetValueOrDefault(o)?.Count ?? 0).ToArray();
        var voters = m.PollResults?.Values.SelectMany(v => v).Distinct().Count() ?? 0;
        var total = Math.Max(1, counts.Sum());
        return new TdApi.MessageContent.MessagePoll
        {
            Poll = new TdApi.Poll
            {
                Id = m.Id,
                Question = Plain(m.Text.Length > 0 ? m.Text : "Poll"),
                Options = options.Select((o, i) => new TdApi.PollOption
                {
                    Text = Plain(o),
                    VoterCount = counts[i],
                    VotePercentage = counts[i] * 100 / total,
                    IsChosen = m.MyVote?.Contains(o) == true,
                    IsBeingChosen = false,
                }).ToArray(),
                TotalVoterCount = voters,
                RecentVoterIds = [],
                IsAnonymous = false,
                Type = new TdApi.PollType.PollTypeRegular(),
                AllowsMultipleAnswers = m.PollMulti,
                AllowsRevoting = true,
                CanSeeResults = true,
                IsClosed = false,
            },
        };
    }

    private async Task VoteAsync(long chatId, long messageId, int[] optionIds)
    {
        var jid = RequireJid(chatId);
        var poll = _store.Get(jid, messageId);
        if (poll is not { Kind: "poll" } || poll.PollOptions == null || string.IsNullOrEmpty(poll.PollSecret))
            throw TdErrors.External("This poll can't be voted on from here.", 400);
        var chosen = optionIds.Where(i => i >= 0 && i < poll.PollOptions.Count).Select(i => poll.PollOptions[i]).ToList();
        var opts = new JsonArray();
        foreach (var o in chosen) opts.Add(o);
        await _bridge.CallAsync("poll_vote", new JsonObject
        {
            ["chat"] = jid, ["target"] = poll.WaId, ["creator"] = poll.FromMe ? _myJid : SenderJidOf(jid, poll),
            ["secret"] = poll.PollSecret, ["options"] = opts,
        }).ConfigureAwait(false);
        // Our own vote, as the phone would show it immediately.
        poll.PollResults ??= new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var list in poll.PollResults.Values) list.Remove(_myJid);
        foreach (var o in chosen)
        {
            if (!poll.PollResults.TryGetValue(o, out var l)) poll.PollResults[o] = l = [];
            l.Add(_myJid);
        }
        poll.MyVote = chosen;
        _store.Update(jid, poll);
        Publish(new TdApi.Update.UpdateMessageContent { ChatId = chatId, MessageId = messageId, NewContent = ContentOf(jid, poll) });
    }

    // ---------------------------------------------------------------- forwarding

    private async Task<TdApi.Messages> ForwardAsync(long toChatId, long fromChatId, long[] ids)
    {
        var toJid = RequireJid(toChatId);
        var fromJid = RequireJid(fromChatId);
        var c = _store.GetOrAddChat(toJid, out var created);
        if (created) PublishChat(c);
        var sent = new List<TdApi.Message>();
        foreach (var id in ids.Order())
        {
            var src = _store.Get(fromJid, id);
            if (src == null || src.Revoked || src.Kind is "call" or "poll" or "unsupported") continue;
            if (src.HasMedia && string.IsNullOrEmpty(src.Blob)) continue;
            var m = new WaMessage
            {
                FromMe = true, Sender = _myJid, Ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Status = WaSendStatus.Pending, Forwarded = true,
                Kind = src.Kind, Text = src.Text, Caption = src.Caption, Mime = src.Mime, Size = src.Size, Width = src.Width, Height = src.Height,
                Seconds = src.Seconds, Thumb = src.Thumb, Waveform = src.Waveform, FileName = src.FileName, Lat = src.Lat, Lon = src.Lon,
                Vcard = src.Vcard, Blob = src.Blob, LocalPath = src.LocalPath,
            };
            if (m.Kind is "location" or "contact")
            {
                // Sent as text so nothing about the original sender's message leaks unchanged.
                m.Kind = "text";
                m.Text = src.Kind == "location" ? $"https://maps.google.com/?q={src.Lat.ToString(System.Globalization.CultureInfo.InvariantCulture)},{src.Lon.ToString(System.Globalization.CultureInfo.InvariantCulture)}" : src.Text;
            }
            var stored = _store.Add(toJid, m, out _);
            lock (_store.Gate) { c.Last = stored; c.LastTs = stored.Ts; }
            _store.MarkChatsDirty();
            var msg = ToMessage(toJid, stored);
            Publish(new TdApi.Update.UpdateNewMessage { Message = msg });
            PublishLastMessage(c);
            sent.Add(msg);
            _ = DeliverForwardAsync(toJid, stored);
        }
        await Task.CompletedTask.ConfigureAwait(false);
        return new TdApi.Messages { TotalCount = sent.Count, Messages_ = sent.ToArray() };
    }

    private async Task DeliverForwardAsync(string jid, WaMessage m)
    {
        try
        {
            var args = new JsonObject { ["chat"] = jid };
            if (m.Kind == "text") args["text"] = m.Text; else args["blob"] = m.Blob;
            var r = await _bridge.CallAsync("forward", args).ConfigureAwait(false);
            m.WaId = Str(r, "message_id");
            m.Status = WaSendStatus.Sent;
            _store.Update(jid, m);
            Publish(new TdApi.Update.UpdateMessageSendSucceeded { Message = ToMessage(jid, m), OldMessageId = m.Id });
        }
        catch (WaBridgeException ex)
        {
            m.Status = WaSendStatus.Failed;
            m.Error = ex.Message;
            _store.Update(jid, m);
            Publish(new TdApi.Update.UpdateMessageSendFailed { Message = ToMessage(jid, m), OldMessageId = m.Id, Error = new TdApi.Error { Code = TdErrors.ExternalCode, Message = ex.Message } });
        }
    }

    // ---------------------------------------------------------------- app-state helpers

    /// <summary>The chat's newest message as the message range WA Web attaches to chat mutations.</summary>
    private JsonObject WithLastRange(string jid, JsonObject args)
    {
        var last = _store.All(jid).LastOrDefault(m => m.WaId.Length > 0 && !m.WaId.StartsWith("call:", StringComparison.Ordinal));
        if (last != null)
        {
            args["last_id"] = last.WaId;
            args["last_ts"] = last.Ts;
            args["last_from_me"] = last.FromMe;
            args["last_sender"] = last.FromMe ? "" : SenderJidOf(jid, last);
        }
        return args;
    }
}
