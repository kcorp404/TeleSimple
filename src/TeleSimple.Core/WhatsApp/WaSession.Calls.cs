using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TeleSimple.Core.WhatsApp;

public record WaCallEvent(string State, string Id, string Token, long ChatId, bool Video);

public sealed partial class WaSession
{
    private sealed record LocalCall(string Peer, bool Outgoing, bool Video)
    {
        public long Connected;
    }

    private readonly ConcurrentDictionary<string, LocalCall> _calls = new();
    public bool SupportsCalls { get; private set; }
    public event Action<WaCallEvent>? CallChanged;
    public event Action? CallAvailabilityChanged;

    public async Task StartCallAsync(long chatId, string token, string offer, bool video)
    {
        var peer = RequireJid(chatId);
        if (!SupportsCalls || !_connected || (video && IsGroupJid(peer)) || peer == _myJid)
            throw new InvalidOperationException("WhatsApp calling is unavailable for this chat.");
        _calls[token] = new(peer, offer.Length == 0, video);
        try
        {
            await _bridge.CallAsync("voip", new JsonObject
            {
                ["chat"] = peer, ["token"] = token, ["offer"] = offer, ["video"] = video
            }, TimeSpan.FromSeconds(12));
        }
        catch
        {
            _calls.TryRemove(token, out _);
            throw;
        }
    }

    public Task DeclineCallAsync(string offer) => _bridge.CallAsync("voip",
        new JsonObject { ["offer"] = offer, ["decline"] = true }, TimeSpan.FromSeconds(8));

    private void ResetCalls()
    {
        _calls.Clear();
        CallChanged?.Invoke(new("disconnected", "", "", 0, false));
    }

    private void OnMediaState(JsonElement e)
    {
        var token = Str(e, "token");
        if (!_calls.TryGetValue(token, out var call)) return;
        var id = Str(e, "call_id");
        var state = Str(e, "state");
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var peer = call.Peer;
        var chatId = ChatIdFor(peer);
        if (state == "calling" && call.Outgoing)
        {
            var chat = _store.GetOrAddChat(peer, out var created);
            AddCallMessage(chat, peer, new WaMessage
            {
                Kind = "call", CallId = id, CallVideo = call.Video, Sender = _myJid,
                FromMe = true, Ts = now, WaId = "call:" + id
            }, created, live: true);
        }
        if (state == "connected") call.Connected = now;
        if (state is "ended" or "failed" or "timeout")
        {
            _calls.TryRemove(token, out _);
            if (_store.GetByWaId(peer, "call:" + id) is { } entry)
            {
                if (call.Connected != 0)
                {
                    entry.CallResult = "ended";
                    entry.Seconds = (int)Math.Max(1, now - call.Connected);
                }
                else entry.CallResult ??= "missed";
                _store.Update(peer, entry);
                Publish(new TdLib.TdApi.Update.UpdateMessageContent
                    { ChatId = chatId, MessageId = entry.Id, NewContent = ContentOf(peer, entry) });
                RefreshLastIf(peer, entry);
            }
        }
        CallChanged?.Invoke(new(state, id, token, chatId, call.Video));
    }
}
