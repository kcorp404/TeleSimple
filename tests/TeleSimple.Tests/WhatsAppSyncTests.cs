using System.Text.Json;
using System.Text.Json.Nodes;
using TdLib;
using TeleSimple.Core.Storage;
using TeleSimple.Core.WhatsApp;

namespace TeleSimple.Tests;

public sealed class WhatsAppSyncTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "telesimple-sync-" + Guid.NewGuid().ToString("N"));
    private readonly FakeBridge _bridge = new();
    private WaSession _session = null!;
    private const string Jid = "123@g.us";
    private static long ChatId => WaSession.ChatIdOf(Jid);

    public async Task InitializeAsync()
    {
        _session = new WaSession(new AppPaths(_dir), 0, bridge: _bridge);
        await _session.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _session.CloseAsync();
        Directory.Delete(_dir, true);
    }

    private void Emit(object value) => _bridge.Emit(value);
    private void History(object[]? messages = null, long? mute = null) => Emit(new { t = "chat", jid = Jid, name = "Test", mute_end = mute, messages = messages ?? [] });
    private static object Photo(string id) => new { id, kind = "image", from_me = true, ts = 1800000000L, width = 50, height = 50 };
    private static object Reaction(string emoji, long ts = 100) => new { kind = "reaction", target = "photo", sender = "9@s.whatsapp.net", emoji, timestamp_ms = ts };

    [Fact]
    public async Task Live_calls_match_the_local_attempt_and_keep_one_history_entry()
    {
        const string peer = "22@s.whatsapp.net";
        Emit(new { t = "ready", voip = true });
        Emit(new { t = "connected", me = "11@s.whatsapp.net" });
        Emit(new { t = "chat", jid = peer, name = "Test", messages = Array.Empty<object>() });
        var events = new List<WaCallEvent>();
        _session.CallChanged += events.Add;
        await _session.StartCallAsync(WaSession.ChatIdOf(peer), "local", "", true);
        void Media(string state, string token = "local") =>
            Emit(new { t = "voip", state, token, call_id = "test-call" });
        Media("calling");
        Media("ended", "stale");
        Media("connected");
        Media("ended");
        Media("connected");
        Emit(new { t = "call", kind = "terminate", from = peer, call_id = "test-call" });
        Assert.Equal(["calling", "connected", "ended"], events.Where(e => e.Token == "local").Select(e => e.State));
        Assert.DoesNotContain(events, e => e.Token == "stale");
        var entry = Assert.Single(await _session.GetCallLogAsync());
        Assert.True(entry.IsOutgoing);
        var call = Assert.IsType<TdApi.MessageContent.MessageCall>(entry.Content);
        Assert.True(call.IsVideo && call.Duration > 0);
    }

    [Fact]
    public void Only_live_supported_offers_ring()
    {
        Emit(new { t = "ready", voip = true });
        var events = new List<WaCallEvent>();
        _session.CallChanged += events.Add;
        const string from = "22@s.whatsapp.net";
        Emit(new { t = "call", kind = "offer", from, call_id = "old", offline = true });
        Emit(new { t = "call", kind = "offer", from, call_id = "video", group = Jid, video = true });
        Emit(new { t = "call", kind = "offer", from, call_id = "voice", group = Jid });
        Emit(new { t = "call", kind = "offer", from, call_id = "voice", group = Jid });
        Assert.Equal("voice", Assert.Single(events).Id);
    }

    [Fact]
    public void App_state_mute_survives_late_history_and_stale_updates()
    {
        Emit(new { t = "mute", jid = Jid, muted = true, until = -1, timestamp_ms = 200L });
        History(mute: 0);
        Assert.True(_session.Cache.GetChat(ChatId)!.NotificationSettings.MuteFor > 0);
        Emit(new { t = "mute", jid = Jid, muted = false, timestamp_ms = 100L });
        Assert.True(_session.Cache.GetChat(ChatId)!.NotificationSettings.MuteFor > 0);
        Emit(new { t = "mute", jid = Jid, muted = false, timestamp_ms = 300L });
        History(mute: -1);
        Assert.Equal(0, _session.Cache.GetChat(ChatId)!.NotificationSettings.MuteFor);
    }

    [Fact]
    public async Task Late_acknowledgement_does_not_overwrite_a_newer_phone_unmute()
    {
        History();
        _bridge.OnCall = (cmd, _) =>
        {
            if (cmd == "mute")
                Emit(new { t = "mute", jid = Jid, muted = false, timestamp_ms = DateTimeOffset.UtcNow.AddSeconds(1).ToUnixTimeMilliseconds() });
            return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
        };
        await _session.SetMuteAsync(ChatId, 3600);
        Assert.Equal(0, _session.Cache.GetChat(ChatId)!.NotificationSettings.MuteFor);
    }

    [Fact]
    public async Task Gallery_finishes_a_large_batch_across_history_pages_in_both_directions()
    {
        var noon = new DateTimeOffset(DateTime.Today.AddHours(12)).ToUnixTimeSeconds();
        object Image(int index) => new { id = $"photo{index}", kind = "image", sender = "5@s.whatsapp.net",
            ts = noon + index, width = 50, height = 50 };
        History([Image(-2), new { id = "break", kind = "text", text = "Trip", ts = noon - 1 },
            .. Enumerable.Range(0, 260).Select(Image), Image(400)]);
        var all = await _session.GetHistoryAsync(ChatId, 0, 0, 300);
        Assert.Equal(263, all.Count);
        var page = await _session.GetHistoryAsync(ChatId, all[130].Id, -25, 50);
        var gallery = await PhotoGallery.CompleteAsync(_session, page);
        Assert.Equal(all.Skip(1).Take(260).Select(m => m.Id), gallery.Select(m => m.Id));
    }

    [Fact]
    public async Task Gallery_respects_sender_direction_time_day_and_private_photos()
    {
        History([Photo("one"), Photo("two")]);
        var messages = await _session.GetHistoryAsync(ChatId, 0, 0, 2);
        var a = messages[0];
        var b = messages[1];
        a.Date = (int)new DateTimeOffset(DateTime.Today.AddHours(12)).ToUnixTimeSeconds();
        b.Date = a.Date + 120;
        Assert.True(PhotoGallery.CanJoin(a, b));
        b.Date++;
        Assert.False(PhotoGallery.CanJoin(a, b));
        b.Date = (int)new DateTimeOffset(DateTime.Today).ToUnixTimeSeconds();
        a.Date = b.Date - 1;
        Assert.False(PhotoGallery.CanJoin(a, b));
        a.Date = b.Date;
        b.IsOutgoing = !a.IsOutgoing;
        Assert.False(PhotoGallery.CanJoin(a, b));
        b.IsOutgoing = a.IsOutgoing;
        b.SenderId = new TdApi.MessageSender.MessageSenderUser { UserId = 999 };
        Assert.False(PhotoGallery.CanJoin(a, b));
        b.SenderId = a.SenderId;
        Assert.True(PhotoGallery.CanJoin(a, b));
        ((TdApi.MessageContent.MessagePhoto)b.Content).HasSpoiler = true;
        Assert.False(PhotoGallery.CanJoin(a, b));
    }

    [Fact]
    public async Task Gallery_search_includes_anchor_and_newer_items_without_repeating_older_pages()
    {
        History([Photo("one"), Photo("two"), Photo("three"), Photo("four"), Photo("five")]);
        var ids = (await _session.GetHistoryAsync(ChatId, 0, 0, 10)).Select(m => m.Id).Order().ToArray();
        async Task<long[]> Page(long from, int offset) =>
            (await _session.SendAsync(new TdApi.SearchChatMessages
            {
                ChatId = ChatId, FromMessageId = from, Offset = offset, Limit = 3,
                Filter = new TdApi.SearchMessagesFilter.SearchMessagesFilterPhotoAndVideo()
            })).Messages.Select(m => m.Id).ToArray();
        Assert.Equal([ids[3], ids[2], ids[1]], await Page(ids[2], -1));
        Assert.Equal([ids[1], ids[0]], await Page(ids[0], -1));
        Assert.Equal([ids[4], ids[3], ids[2]], await Page(ids[4], -1));
        Assert.Equal([ids[1], ids[0]], await Page(ids[2], 0));
    }

    [Fact]
    public async Task Gallery_search_around_a_document_returns_photos_on_both_sides()
    {
        History([Photo("one"), new { id = "pdf", kind = "document", ts = 1800000001L },
            new { id = "later", kind = "image", ts = 1800000002L },
            new { id = "latest", kind = "image", ts = 1800000003L }]);
        var ids = (await _session.GetHistoryAsync(ChatId, 0, 0, 10)).Select(m => m.Id).Order().ToArray();
        var found = await _session.SendAsync(new TdApi.SearchChatMessages
        {
            ChatId = ChatId, FromMessageId = ids[1], Offset = -1, Limit = 2,
            Filter = new TdApi.SearchMessagesFilter.SearchMessagesFilterPhotoAndVideo()
        });
        Assert.Equal([ids[2], ids[0]], found.Messages.Select(m => m.Id).ToArray());
    }

    [Fact]
    public void Timed_mute_expiry_refreshes_the_cache()
    {
        var until = DateTimeOffset.UtcNow.AddHours(8).ToUnixTimeMilliseconds();
        Emit(new { t = "mute", jid = Jid, muted = true, until, timestamp_ms = 200L });
        Assert.True(_session.Cache.GetChat(ChatId)!.NotificationSettings.MuteFor > 0);
        _session.ExpireMutes(until + 1);
        Assert.Equal(0, _session.Cache.GetChat(ChatId)!.NotificationSettings.MuteFor);
    }

    [Fact]
    public async Task History_reactions_are_applied_after_target_messages()
    {
        History([Reaction("❤️"), Photo("photo")]);
        var messages = await _session.GetHistoryAsync(ChatId, 0, 0, 50);
        Assert.Single(messages);
        AssertReaction(messages[0], "❤️");
    }

    [Fact]
    public async Task Reactions_arriving_before_the_target_are_retained_and_ordered()
    {
        Emit(new { t = "msg", chat = Jid, kind = "reaction", target = "photo", sender = "9@s.whatsapp.net", emoji = "❤️", timestamp_ms = 200L });
        Emit(new { t = "msg", chat = Jid, kind = "reaction", target = "photo", sender = "9@s.whatsapp.net", emoji = "👍", timestamp_ms = 100L });
        History([Photo("photo")]);
        AssertReaction((await _session.GetHistoryAsync(ChatId, 0, 0, 50)).Single(), "❤️");
        Emit(new { t = "msg", chat = Jid, kind = "reaction", target = "photo", sender = "9@s.whatsapp.net", emoji = "", timestamp_ms = 300L });
        History([Reaction("👍", 100), Photo("photo")]);
        Assert.Null((await _session.GetHistoryAsync(ChatId, 0, 0, 50)).Single().InteractionInfo);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Early_reaction_follows_private_id_when_phone_number_is_resolved(bool photoFirst)
    {
        const string lid = "555@lid", pn = "555@s.whatsapp.net";
        void SendPhoto() => Emit(new { t = "chat", jid = pn, messages = new[] { Photo("photo") } });
        Emit(new { t = "msg", chat = lid, kind = "reaction", target = "photo", sender = lid, emoji = "❤️", timestamp_ms = 200L });
        if (photoFirst) SendPhoto();
        Emit(new { t = "lid_map", maps = new[] { new { lid, pn } } });
        if (!photoFirst) SendPhoto();
        AssertReaction((await _session.GetHistoryAsync(WaSession.ChatIdOf(pn), 0, 0, 50)).Single(), "❤️");
    }

    [Fact]
    public async Task Embedded_reactions_update_existing_images_without_creating_bubbles()
    {
        History([Photo("photo")]);
        History([new { id = "photo", kind = "image", from_me = true, ts = 1800000000L, reactions = new[] { Reaction("😂") } }]);
        var messages = await _session.GetHistoryAsync(ChatId, 0, 0, 50);
        Assert.Single(messages);
        AssertReaction(messages[0], "😂");
    }

    [Fact]
    public void Send_acknowledgement_merges_an_early_image_echo_and_its_reactions()
    {
        var dir = Path.Combine(_dir, "race");
        long id;
        using (var store = new WaStore(dir))
        {
            var local = store.Add(Jid, new WaMessage { Ts = 100, Kind = "image", FromMe = true, Status = WaSendStatus.Pending, LocalPath = "photo.jpg" }, out _);
            id = local.Id;
            var echo = store.Add(Jid, new WaMessage { Ts = 101, Kind = "image", FromMe = true, WaId = "photo", Reactions = new() { ["friend"] = "❤️" } }, out _);
            Assert.Equal([echo.Id], store.CompleteSend(Jid, local, "photo"));
            Assert.Single(store.All(Jid));
            Assert.Equal("❤️", store.GetByWaId(Jid, "photo")!.Reactions!["friend"]);
        }
        using var reloaded = new WaStore(dir);
        var message = Assert.Single(reloaded.All(Jid));
        Assert.Equal(id, message.Id);
        Assert.Equal("photo.jpg", message.LocalPath);
        Assert.Equal("❤️", message.Reactions!["friend"]);
    }

    private static void AssertReaction(TdApi.Message message, string emoji)
    {
        var reaction = Assert.Single(message.InteractionInfo.Reactions.Reactions);
        Assert.Equal(emoji, Assert.IsType<TdApi.ReactionType.ReactionTypeEmoji>(reaction.Type).Emoji);
    }

    [Fact]
    public void Already_persisted_duplicate_photos_are_repaired_on_reload()
    {
        var dir = Path.Combine(_dir, "old-duplicates");
        long localId;
        using (var store = new WaStore(dir))
        {
            var local = store.Add(Jid, new WaMessage { Ts = 100, Kind = "image", FromMe = true, LocalPath = "photo.jpg" }, out _);
            localId = local.Id;
            store.Add(Jid, new WaMessage { Ts = 101, Kind = "image", FromMe = true, WaId = "photo", Reactions = new() { ["friend"] = "❤️" } }, out _);
            // Reproduce an old build assigning the server id after the echo was persisted.
            local.WaId = "photo";
            store.Update(Jid, local);
        }
        using (var reloaded = new WaStore(dir))
        {
            var message = Assert.Single(reloaded.All(Jid));
            Assert.Equal(localId, message.Id);
            Assert.Equal("photo.jpg", message.LocalPath);
            Assert.Equal("❤️", message.Reactions!["friend"]);
        }
        using var again = new WaStore(dir);
        Assert.Single(again.All(Jid));
    }

    [Fact]
    public void Alias_merge_preserves_the_newer_authoritative_unmute()
    {
        const string lid = "123@lid", pn = "123@s.whatsapp.net";
        Emit(new { t = "mute", jid = pn, muted = true, until = -1, timestamp_ms = 100L });
        Emit(new { t = "mute", jid = lid, muted = false, timestamp_ms = 200L });
        Emit(new { t = "lid_map", maps = new[] { new { lid, pn } } });
        Assert.Equal(0, _session.Cache.GetChat(WaSession.ChatIdOf(pn))!.NotificationSettings.MuteFor);
    }

    [Fact]
    public async Task Sent_photo_echo_with_reaction_is_one_message_through_the_session()
    {
        History();
        var path = Path.Combine(_dir, "photo.png");
        await File.WriteAllBytesAsync(path, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a3yQAAAAASUVORK5CYII="));
        var acknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _session.UpdateApplied += u => { if (u is TdApi.Update.UpdateMessageSendSucceeded) acknowledged.TrySetResult(); };
        _bridge.OnCall = (cmd, _) =>
        {
            if (cmd == "send_media")
            {
                Emit(new { t = "msg", chat = Jid, id = "photo", kind = "image", from_me = true, ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds() });
                Emit(new { t = "msg", chat = Jid, kind = "reaction", target = "photo", sender = "9@s.whatsapp.net", emoji = "❤️", timestamp_ms = 200L });
                return Task.FromResult(JsonSerializer.SerializeToElement(new { message_id = "photo" }));
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
        };
        await _session.SendFilesAsync(ChatId, [new TeleSimple.Core.Telegram.OutgoingAttachment(path)], null, false);
        await acknowledged.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var message = Assert.Single(await _session.GetHistoryAsync(ChatId, 0, 0, 50));
        Assert.IsType<TdApi.MessageContent.MessagePhoto>(message.Content);
        AssertReaction(message, "❤️");
    }

    [Fact]
    public async Task Lightweight_group_list_preserves_cached_members_and_description()
    {
        _bridge.OnCall = (cmd, _) => Task.FromResult(cmd switch
        {
            "group_info" => JsonSerializer.SerializeToElement(new { jid = Jid, subject = "Test", description = "Keep this", participants = new[] { new { jid = "9@s.whatsapp.net", admin = true } } }),
            "groups" => JsonSerializer.SerializeToElement(new { groups = new[] { new { jid = Jid, subject = "Updated", participant_count = 1 } } }),
            _ => JsonSerializer.SerializeToElement(new { }),
        });
        History();
        var before = await _session.SendAsync(new TdApi.GetBasicGroupFullInfo { BasicGroupId = WaSession.IdOf(Jid) });
        Assert.Single(before.Members);
        Emit(new { t = "connected", me = "1@s.whatsapp.net", name = "Me" });
        var after = await _session.SendAsync(new TdApi.GetBasicGroupFullInfo { BasicGroupId = WaSession.IdOf(Jid) });
        Assert.Single(after.Members);
        Assert.Equal("Keep this", after.Description);
        Assert.Equal("Updated", _session.Cache.GetChat(ChatId)!.Title);
    }

    [Fact]
    public async Task One_person_reacting_via_lid_then_phone_is_counted_once()
    {
        const string lid = "456@lid", pn = "456@s.whatsapp.net";
        History([Photo("photo")]);
        Emit(new { t = "msg", chat = Jid, kind = "reaction", target = "photo", sender = lid, emoji = "❤️", timestamp_ms = 100L });
        Emit(new { t = "lid_map", maps = new[] { new { lid, pn } } });
        Emit(new { t = "msg", chat = Jid, kind = "reaction", target = "photo", sender = pn, emoji = "👍", timestamp_ms = 200L });
        AssertReaction((await _session.GetHistoryAsync(ChatId, 0, 0, 50)).Single(), "👍");
        Emit(new { t = "msg", chat = Jid, kind = "reaction", target = "photo", sender = lid, emoji = "", timestamp_ms = 300L });
        Assert.Null((await _session.GetHistoryAsync(ChatId, 0, 0, 50)).Single().InteractionInfo);
    }

    [Fact]
    public void Alias_merge_keeps_reactions_on_an_already_stored_photo()
    {
        using var store = new WaStore(Path.Combine(_dir, "alias-photo"));
        const string lid = "456@lid", pn = "456@s.whatsapp.net";
        store.GetOrAddChat(lid, out _);
        store.GetOrAddChat(pn, out _);
        store.Add(pn, new WaMessage { WaId = "photo", Ts = 100, Kind = "image", LocalPath = "photo.jpg" }, out _);
        store.Add(lid, new WaMessage { WaId = "photo", Ts = 100, Kind = "image", Reactions = new() { ["friend"] = "❤️" } }, out _);
        store.Merge(lid, pn);
        var photo = Assert.Single(store.All(pn));
        Assert.Equal("photo.jpg", photo.LocalPath);
        Assert.Equal("❤️", photo.Reactions!["friend"]);
    }

    private sealed class FakeBridge : IMessengerBridge
    {
        public event Action<JsonElement>? EventReceived;
        public event Action<bool>? Exited;
        public bool IsRunning { get; private set; }
        public Func<string, JsonObject?, Task<JsonElement>>? OnCall;
        public void Start(string path, string? language = null) => IsRunning = true;
        public void Emit(object value)
        {
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(value));
            EventReceived?.Invoke(doc.RootElement.Clone());
        }
        public Task<JsonElement> CallAsync(string cmd, JsonObject? args = null, TimeSpan? timeout = null) => OnCall?.Invoke(cmd, args) ?? Task.FromResult(JsonSerializer.SerializeToElement(new { }));
        public void Post(string cmd, JsonObject? args = null) { }
        public Task StopAsync(TimeSpan timeout) { IsRunning = false; Exited?.Invoke(true); return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
