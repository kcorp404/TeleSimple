using System.Text.Json;
using System.Text.Json.Nodes;
using TdLib;
using TeleSimple.Core.Diagnostics;

namespace TeleSimple.Core.WhatsApp;

public sealed partial class WaSession
{
    private Timer? _muteTimer;
    private readonly SemaphoreSlim _stateSyncGate = new(1, 1);

    /// <summary>Refreshes settings from WhatsApp; first upgrade replays a server snapshot to repair the local mirror.</summary>
    public async Task ResyncChatStateAsync(bool forceSnapshot = false)
    {
        if (_platform != Accounts.Platform.WhatsApp) return;
        if (_closing || !_bridge.IsRunning)
        {
            if (forceSnapshot) throw new WaBridgeException("Connect to WhatsApp before refreshing chat settings.");
            return;
        }
        if (forceSnapshot) await _stateSyncGate.WaitAsync().ConfigureAwait(false);
        else if (!await _stateSyncGate.WaitAsync(0).ConfigureAwait(false)) return;
        try
        {
            var marker = Path.Combine(Paths.AccountDirectory(Slot), "chat-settings-v2.synced");
            var snapshot = forceSnapshot || !File.Exists(marker);
            await _bridge.CallAsync("sync_chat_state", new JsonObject { ["snapshot"] = snapshot }, TimeSpan.FromMinutes(2)).ConfigureAwait(false);
            if (!_closing && snapshot) await File.WriteAllTextAsync(marker, "0.8.0").ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WaBridgeException or IOException or UnauthorizedAccessException)
        {
            Log.Warn("wa", "Chat settings sync did not finish; it will retry on reconnect", ex);
            if (forceSnapshot) throw;
        }
        finally { _stateSyncGate.Release(); }
    }

    internal void ExpireMutes(long nowMs)
    {
        lock (_store.Gate)
        {
            if (_closing) return;
            foreach (var c in _store.Chats.Where(c => c.MuteEnd > 0 && c.MuteEnd <= nowMs).ToArray())
                MutateChat(c.Jid, c => c.MuteEnd = 0, notifications: true);
        }
    }

    // Reactions can precede their target during history sync or while a send is acknowledged.
    private readonly Dictionary<(string Chat, string Target, string Sender), JsonElement> _pendingReactions = new();

    private string ReactionSender(JsonElement e, string jid) =>
        Bool(e, "from_me") || (_myJid.Length > 0 && J(Str(e, "sender")) == _myJid) ? "me"
            : J(Str(e, "sender")) is { Length: > 0 } sender ? sender : jid;

    private string CanonicalReactionSender(string sender) => sender == "me" || (_myJid.Length > 0 && J(sender) == _myJid) ? "me" : J(sender);

    private void ApplyReaction(string jid, string target, JsonElement e)
    {
        if (target.Length == 0) return;
        var who = ReactionSender(e, jid);
        var timestamp = Num(e, "timestamp_ms");
        WaMessage? m;
        lock (_store.Gate)
        {
            m = _store.GetByWaId(jid, target);
            if (m == null)
            {
                var key = (jid, target, who);
                if (_pendingReactions.TryGetValue(key, out var previous) && Num(previous, "timestamp_ms") > timestamp) return;
                if (_pendingReactions.Count >= 4096) _pendingReactions.Remove(_pendingReactions.Keys.First());
                _pendingReactions[key] = e.Clone();
                return;
            }
            m.ReactionTimestamps ??= new(StringComparer.Ordinal);
            m.Reactions ??= new(StringComparer.Ordinal);
            var aliases = m.ReactionTimestamps.Keys.Concat(m.Reactions.Keys).Where(k => CanonicalReactionSender(k) == who).Distinct().ToArray();
            if (aliases.Any(k => m.ReactionTimestamps.GetValueOrDefault(k) > timestamp)) return;
            foreach (var alias in aliases.Where(k => k != who)) { m.ReactionTimestamps.Remove(alias); m.Reactions.Remove(alias); }
            m.ReactionTimestamps[who] = timestamp;
            var emoji = Str(e, "emoji");
            if (emoji.Length == 0) m.Reactions.Remove(who); else m.Reactions[who] = emoji;
            _store.Update(jid, m);
        }
        Publish(new TdApi.Update.UpdateMessageInteractionInfo { ChatId = ChatIdFor(jid), MessageId = m.Id, InteractionInfo = InteractionOf(m) });
        RefreshLastIf(jid, m);
    }

    // A reaction can be the only event under a private ID, before either chat exists.
    private void ReconcilePendingReactions(string lid, string pn)
    {
        lock (_store.Gate)
        {
            var pending = _pendingReactions.Where(p => p.Key.Chat == lid || p.Key.Chat == pn).ToArray();
            foreach (var pair in pending) _pendingReactions.Remove(pair.Key);
            foreach (var pair in pending) ApplyReaction(pn, pair.Key.Target, pair.Value);
        }
    }

    private void ApplyPendingReactions(string jid, WaMessage m)
    {
        lock (_store.Gate)
        {
            foreach (var key in _pendingReactions.Keys.Where(k => k.Chat == jid && k.Target == m.WaId).ToArray())
            {
                var reaction = _pendingReactions[key];
                _pendingReactions.Remove(key);
                ApplyReaction(jid, m.WaId, reaction);
            }
        }
    }

    private void ApplyEmbeddedReactions(string jid, WaMessage m, JsonElement e)
    {
        if (e.TryGetProperty("reactions", out var reactions) && reactions.ValueKind == JsonValueKind.Array)
            foreach (var reaction in reactions.EnumerateArray()) ApplyReaction(jid, m.WaId, reaction);
    }
}
