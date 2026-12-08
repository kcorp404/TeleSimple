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

    private sealed class FakeBridge : IMessengerBridge
    {
        public event Action<JsonElement>? EventReceived;
        public event Action<bool>? Exited;
        public bool IsRunning { get; private set; }
        public void Start(string path, string? language = null) => IsRunning = true;
        public void Emit(object value)
        {
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(value));
            EventReceived?.Invoke(doc.RootElement.Clone());
        }
        public Task<JsonElement> CallAsync(string cmd, JsonObject? args = null, TimeSpan? timeout = null) => Task.FromResult(JsonSerializer.SerializeToElement(new { }));
        public void Post(string cmd, JsonObject? args = null) { }
        public Task StopAsync(TimeSpan timeout) { IsRunning = false; Exited?.Invoke(true); return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
