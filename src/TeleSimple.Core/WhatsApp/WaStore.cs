using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TeleSimple.Core.Diagnostics;

namespace TeleSimple.Core.WhatsApp;

public enum WaSendStatus { Sent, Pending, Failed }

/// <summary>One WhatsApp message as TeleSimple stores it locally.</summary>
public sealed class WaMessage
{
    public long Id { get; set; }                 // TeleSimple's numeric id (time-ordered)
    public string WaId { get; set; } = "";       // WhatsApp's message id
    public string Sender { get; set; } = "";     // sender JID ("" for me in 1:1 history)
    public bool FromMe { get; set; }
    public long Ts { get; set; }
    public string Kind { get; set; } = "text";
    public string Text { get; set; } = "";
    public string? Caption { get; set; }
    public string? Mime { get; set; }
    public long Size { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int Seconds { get; set; }
    public string? Thumb { get; set; }           // base64 JPEG
    public string? Waveform { get; set; }        // base64
    public string? FileName { get; set; }
    public double Lat { get; set; }
    public double Lon { get; set; }
    public string? Vcard { get; set; }
    public string? Link { get; set; }
    public string? LinkTitle { get; set; }
    public string? LinkDesc { get; set; }
    public string? Blob { get; set; }            // base64 media message (keys for download)
    public string? ReplyTo { get; set; }
    public string? ReplySender { get; set; }
    public string? ReplyText { get; set; }
    public bool Forwarded { get; set; }
    public long EditTs { get; set; }
    public bool Revoked { get; set; }
    public Dictionary<string, string>? Reactions { get; set; } // sender JID ("me" for self) → emoji
    public Dictionary<string, long>? ReactionTimestamps { get; set; } // sender → last mutation ms (including removals)
    public string? LocalPath { get; set; }
    public WaSendStatus Status { get; set; }
    public string? Error { get; set; }
    // Polls
    public List<string>? PollOptions { get; set; }
    public bool PollMulti { get; set; }
    public string? PollSecret { get; set; }       // base64 message secret (needed to vote / decrypt votes)
    public Dictionary<string, string[]>? PollVotes { get; set; }   // voter JID → [payload, iv] (base64)
    public Dictionary<string, List<string>>? PollResults { get; set; } // option → voter JIDs
    public List<string>? MyVote { get; set; }
    // Calls (WhatsApp call log entries)
    public string? CallId { get; set; }
    public bool CallVideo { get; set; }
    public string? CallResult { get; set; }       // "missed" | "declined" | "ended" | "elsewhere"
    // Mentions (JIDs tagged with @ in the text), live locations, disappearing-timer changes
    public List<string>? Mentions { get; set; }
    public bool Live { get; set; }
    public int Expiration { get; set; }           // seconds, for "ephemeral" setting messages

    [JsonIgnore] public bool HasMedia => Kind is "image" or "video" or "gif" or "audio" or "voice" or "document" or "sticker" or "video_note";
}

/// <summary>One conversation's metadata.</summary>
public sealed class WaChat
{
    public string Jid { get; set; } = "";
    public string Name { get; set; } = "";
    public long LastTs { get; set; }
    public int Unread { get; set; }
    public bool MarkedUnread { get; set; }
    public long PinnedTs { get; set; }
    public long MuteEnd { get; set; }             // unix ms; -1 = forever
    public long MuteUpdatedAt { get; set; }       // authoritative app-state timestamp; history must not overwrite it
    public bool Archived { get; set; }
    public bool ReadOnly { get; set; }
    public string Description { get; set; } = "";
    public long LastReadInbox { get; set; }
    public long LastReadOutbox { get; set; }
    public string Draft { get; set; } = "";
    public WaMessage? Last { get; set; }
    /// <summary>Newest own message the other side's device has received (grey double tick).</summary>
    public long LastDelivered { get; set; }
    /// <summary>Disappearing-messages timer in seconds (0 = off); applied to messages we send.</summary>
    public int Ephemeral { get; set; }
    /// <summary>The phone has answered an older-history request with nothing older.</summary>
    public bool HistoryExhausted { get; set; }

    [JsonIgnore] public bool IsGroup => Jid.EndsWith("@g.us", StringComparison.Ordinal);
}

/// <summary>Cached profile photo state for a JID (WhatsApp Web caches these the same way).</summary>
public sealed class WaAvatar
{
    public string? Id { get; set; }
    public string? Path { get; set; }
    public long CheckedAt { get; set; }      // unix seconds
    public bool None { get; set; }           // no photo, or hidden by their privacy settings
}

public sealed class WaProfile
{
    public string Jid { get; set; } = "";
    public string Name { get; set; } = "";
    public string About { get; set; } = "";
}

/// <summary>
/// TeleSimple's local copy of WhatsApp chats and history. WhatsApp keeps no server-side history
/// for linked devices beyond the initial sync, so everything shown is persisted here: chat
/// metadata in chats.json, names in names.json and each chat's messages in an append-only JSON
/// lines file (last record per message wins; compacted on load).
///
/// With a key, every file and every history line is sealed with AES-256-GCM ("E1:" prefix); the
/// key itself is protected by Windows DPAPI. Older plaintext data is still read and is rewritten
/// sealed the next time a chat is compacted. Only a bounded number of chats' messages stay in
/// memory; the rest are read from disk when needed.
/// </summary>
public sealed class WaStore : IDisposable
{
    public const int MaxCachedChats = 24;
    private const string SealPrefix = "E1:";
    private readonly byte[]? _key;
    private readonly Dictionary<string, long> _lastUse = new(StringComparer.Ordinal);
    private long _useClock;
    private bool _warnedUnreadable;
    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _dir;
    private readonly object _gate = new();
    private readonly Dictionary<string, WaChat> _chats = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ChatMessages> _messages = new(StringComparer.Ordinal);
    private Timer? _saveTimer;
    private bool _chatsDirty, _namesDirty;

    public WaProfile Profile { get; private set; } = new();

    /// <summary>Names from the phone's address book (app-state contact sync): the names the user saved.</summary>
    private readonly Dictionary<string, string> _contactNames = new(StringComparer.Ordinal);
    /// <summary>LID → phone-number JID, so one person is one chat however WhatsApp addresses them.</summary>
    private readonly Dictionary<string, string> _aliases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WaAvatar> _avatars = new(StringComparer.Ordinal);
    private bool _contactsDirty, _avatarsDirty;

    private sealed class ChatMessages
    {
        public readonly SortedList<long, WaMessage> ById = new();
        public readonly Dictionary<string, WaMessage> ByWaId = new(StringComparer.Ordinal);
        public int LinesOnDisk;
        public bool HasPlaintext;
    }

    public WaStore(string directory, byte[]? key = null)
    {
        _dir = directory;
        _key = key is { Length: 32 } ? key : null;
        Directory.CreateDirectory(_dir);
        Directory.CreateDirectory(MessagesDirectory);
        Directory.CreateDirectory(FilesDirectory);
        Directory.CreateDirectory(AvatarsDirectory);
        Load();
    }

    public string FilesDirectory => Path.Combine(_dir, "files");
    private string MessagesDirectory => Path.Combine(_dir, "messages");
    private string ChatsFile => Path.Combine(_dir, "chats.json");
    private string NamesFile => Path.Combine(_dir, "names.json");
    private string ProfileFile => Path.Combine(_dir, "me.json");
    private string ContactsFile => Path.Combine(_dir, "contacts.json");
    private string AvatarsFile => Path.Combine(_dir, "avatars.json");
    public string AvatarsDirectory => Path.Combine(_dir, "avatars");

    private sealed class ContactsDoc
    {
        public Dictionary<string, string> Names { get; set; } = new();
        public Dictionary<string, string> Aliases { get; set; } = new();
    }

    public object Gate => _gate;

    private void Load()
    {
        try
        {
            if (File.Exists(ChatsFile))
                foreach (var c in JsonSerializer.Deserialize<List<WaChat>>(ReadText(ChatsFile), Json) ?? [])
                    if (!string.IsNullOrEmpty(c.Jid)) _chats[c.Jid] = c;
            if (File.Exists(NamesFile))
                foreach (var (k, v) in JsonSerializer.Deserialize<Dictionary<string, string>>(ReadText(NamesFile), Json) ?? [])
                    _names[k] = v;
            if (File.Exists(ProfileFile))
                Profile = JsonSerializer.Deserialize<WaProfile>(ReadText(ProfileFile), Json) ?? new WaProfile();
            if (File.Exists(ContactsFile) && JsonSerializer.Deserialize<ContactsDoc>(ReadText(ContactsFile), Json) is { } doc)
            {
                foreach (var (k, v) in doc.Names) _contactNames[k] = v;
                foreach (var (k, v) in doc.Aliases) _aliases[k] = v;
            }
            if (File.Exists(AvatarsFile))
                foreach (var (k, v) in JsonSerializer.Deserialize<Dictionary<string, WaAvatar>>(ReadText(AvatarsFile), Json) ?? [])
                    _avatars[k] = v;
        }
        catch (Exception ex) when (ex is IOException or JsonException or CryptographicException)
        {
            Log.Warn("wa", "Local WhatsApp data unreadable; starting fresh", ex);
        }
    }

    // ---------------------------------------------------------------- sealing

    public bool IsEncrypted => _key != null;

    /// <summary>AES-256-GCM seal: "E1:" + base64(nonce ‖ tag ‖ ciphertext).</summary>
    public string Seal(string plain)
    {
        if (_key == null) return plain;
        var data = Encoding.UTF8.GetBytes(plain);
        var blob = new byte[12 + 16 + data.Length];
        var nonce = blob.AsSpan(0, 12);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(_key, 16);
        aes.Encrypt(nonce, data, blob.AsSpan(28), blob.AsSpan(12, 16));
        return SealPrefix + Convert.ToBase64String(blob);
    }

    /// <summary>Opens sealed text; plaintext (older data) passes through. Null when it can't be opened.</summary>
    public string? Open(string text)
    {
        if (!text.StartsWith(SealPrefix, StringComparison.Ordinal)) return text;
        if (_key == null) return null;
        try
        {
            var blob = Convert.FromBase64String(text[SealPrefix.Length..]);
            if (blob.Length < 28) return null;
            var plain = new byte[blob.Length - 28];
            using var aes = new AesGcm(_key, 16);
            aes.Decrypt(blob.AsSpan(0, 12), blob.AsSpan(28), blob.AsSpan(12, 16), plain);
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            if (!_warnedUnreadable)
            {
                _warnedUnreadable = true;
                Log.Warn("wa", "Some local WhatsApp data couldn't be decrypted (key changed?); it was skipped");
            }
            return null;
        }
    }

    private string ReadText(string path) => Open(File.ReadAllText(path).Trim()) ?? throw new CryptographicException("unreadable");

    public IReadOnlyCollection<WaChat> Chats { get { lock (_gate) return _chats.Values.ToList(); } }

    public WaChat? GetChat(string jid) { lock (_gate) return _chats.GetValueOrDefault(jid); }

    public WaChat GetOrAddChat(string jid, out bool created)
    {
        lock (_gate)
        {
            created = false;
            if (_chats.TryGetValue(jid, out var c)) return c;
            c = new WaChat { Jid = jid };
            _chats[jid] = c;
            created = true;
            MarkChatsDirty();
            return c;
        }
    }

    public void RemoveChat(string jid)
    {
        lock (_gate)
        {
            _chats.Remove(jid);
            _messages.Remove(jid);
            try { File.Delete(MessageFile(jid)); } catch (IOException) { }
            MarkChatsDirty();
        }
    }

    public string? GetName(string jid) { lock (_gate) return _names.GetValueOrDefault(jid); }

    public bool SetName(string jid, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        lock (_gate)
        {
            if (_names.TryGetValue(jid, out var old) && old == name) return false;
            _names[jid] = name;
            _namesDirty = true;
            ScheduleSave();
            return true;
        }
    }

    public IReadOnlyDictionary<string, string> Names { get { lock (_gate) return new Dictionary<string, string>(_names); } }

    public string? GetContactName(string jid) { lock (_gate) return _contactNames.GetValueOrDefault(jid); }

    public bool SetContactName(string jid, string? name)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                if (!_contactNames.Remove(jid)) return false;
            }
            else
            {
                if (_contactNames.TryGetValue(jid, out var old) && old == name) return false;
                _contactNames[jid] = name.Trim();
            }
            _contactsDirty = true;
            ScheduleSave();
            return true;
        }
    }

    public IReadOnlyCollection<string> ContactJids { get { lock (_gate) return _contactNames.Keys.ToList(); } }

    /// <summary>Phone-number JID for a LID, when WhatsApp has told us the mapping.</summary>
    public string? GetAlias(string lid) { lock (_gate) return _aliases.GetValueOrDefault(lid); }

    public bool SetAlias(string lid, string pn)
    {
        if (lid.Length == 0 || pn.Length == 0 || lid == pn) return false;
        lock (_gate)
        {
            if (_aliases.TryGetValue(lid, out var old) && old == pn) return false;
            _aliases[lid] = pn;
            _contactsDirty = true;
            ScheduleSave();
            return true;
        }
    }

    public WaAvatar? GetAvatar(string jid) { lock (_gate) return _avatars.GetValueOrDefault(jid); }

    public void SetAvatar(string jid, WaAvatar avatar)
    {
        lock (_gate)
        {
            _avatars[jid] = avatar;
            _avatarsDirty = true;
            ScheduleSave();
        }
    }

    public void SaveProfile(WaProfile profile)
    {
        lock (_gate) Profile = profile;
        try { WriteAtomic(ProfileFile, JsonSerializer.Serialize(profile, Json)); }
        catch (IOException ex) { Log.Warn("wa", "Could not save the WhatsApp profile", ex); }
    }

    public void MarkChatsDirty()
    {
        lock (_gate)
        {
            _chatsDirty = true;
            ScheduleSave();
        }
    }

    // ---------------------------------------------------------------- messages

    private static string FileKey(string jid)
    {
        var safe = new string(jid.Select(ch => char.IsLetterOrDigit(ch) ? ch : '_').ToArray());
        return safe.Length > 80 ? safe[..80] : safe;
    }

    private string MessageFile(string jid) => Path.Combine(MessagesDirectory, FileKey(jid) + ".jsonl");

    private ChatMessages Messages(string jid)
    {
        _lastUse[jid] = ++_useClock;
        if (_messages.TryGetValue(jid, out var cached)) return cached;
        var cm = ReadMessages(jid);
        if (cm.LinesOnDisk > cm.ById.Count * 2 + 50 || (cm.HasPlaintext && _key != null)) Compact(jid, cm);
        _messages[jid] = cm;
        Evict();
        return cm;
    }

    /// <summary>Keeps only the most recently used chats' messages in memory.</summary>
    private void Evict()
    {
        while (_messages.Count > MaxCachedChats)
        {
            var victim = _messages.Keys.OrderBy(k => _lastUse.GetValueOrDefault(k)).First();
            _messages.Remove(victim);
        }
    }

    private ChatMessages ReadMessages(string jid)
    {
        var cm = new ChatMessages();
        var path = MessageFile(jid);
        if (File.Exists(path))
        {
            try
            {
                foreach (var raw in File.ReadLines(path))
                {
                    if (raw.Length == 0) continue;
                    cm.LinesOnDisk++;
                    if (raw[0] == '{') cm.HasPlaintext = true;
                    var line = Open(raw);
                    if (line == null) continue;
                    WaMessage? m;
                    try { m = JsonSerializer.Deserialize<WaMessage>(line, Json); }
                    catch (JsonException) { continue; }
                    if (m == null || m.Id == 0) continue;
                    if (m.Kind == "deleted")
                    {
                        if (cm.ById.Remove(m.Id, out var gone)) cm.ByWaId.Remove(gone.WaId);
                        continue;
                    }
                    if (cm.ById.TryGetValue(m.Id, out var prev)) cm.ByWaId.Remove(prev.WaId);
                    cm.ById[m.Id] = m;
                    if (m.WaId.Length > 0) cm.ByWaId[m.WaId] = m;
                }
            }
            catch (IOException ex)
            {
                Log.Warn("wa", "Could not read local chat history", ex);
            }
        }
        // Older builds could persist both a pending local image and its device echo.
        // Repair by WhatsApp id, preserving the local file and reaction state.
        var repaired = false;
        foreach (var group in cm.ById.Values.Where(m => m.WaId.Length > 0).GroupBy(m => m.WaId).Where(g => g.Count() > 1).ToArray())
        {
            var keep = group.OrderByDescending(m => m.LocalPath != null).ThenBy(m => m.Id).First();
            foreach (var duplicate in group.Where(m => m.Id != keep.Id))
            {
                MergeMessageState(keep, duplicate);
                cm.ById.Remove(duplicate.Id);
            }
            if (_chats.TryGetValue(jid, out var chat) && chat.Last?.WaId == keep.WaId) chat.Last = keep;
            repaired = true;
        }
        cm.ByWaId.Clear();
        foreach (var m in cm.ById.Values) if (m.WaId.Length > 0) cm.ByWaId[m.WaId] = m;
        if (repaired) { Compact(jid, cm); MarkChatsDirty(); }
        return cm;
    }

    /// <summary>Messages of a chat for one-off scans (search, call log) without caching them.</summary>
    public List<WaMessage> Scan(string jid)
    {
        lock (_gate)
            return _messages.TryGetValue(jid, out var cm) ? cm.ById.Values.ToList() : ReadMessages(jid).ById.Values.ToList();
    }

    private void Compact(string jid, ChatMessages cm)
    {
        try
        {
            var path = MessageFile(jid);
            WriteAtomic(path, string.Join('\n', cm.ById.Values.Select(m => Seal(JsonSerializer.Serialize(m, Json)))) + "\n", seal: false);
            cm.LinesOnDisk = cm.ById.Count;
            cm.HasPlaintext = false;
        }
        catch (IOException ex)
        {
            Log.Warn("wa", "Could not compact chat history", ex);
        }
    }

    /// <summary>Allocates a unique, time-ordered id for a message in this chat.</summary>
    private static long AllocateId(ChatMessages cm, long ts)
    {
        var id = Math.Max(1, ts) * 1000;
        while (cm.ById.ContainsKey(id)) id++;
        return id;
    }

    /// <summary>Adds a message (or returns the existing one with the same WhatsApp id).</summary>
    public WaMessage Add(string jid, WaMessage m, out bool added)
    {
        lock (_gate)
        {
            var cm = Messages(jid);
            if (m.WaId.Length > 0 && cm.ByWaId.TryGetValue(m.WaId, out var existing))
            {
                added = false;
                return existing;
            }
            m.Id = AllocateId(cm, m.Ts);
            cm.ById[m.Id] = m;
            if (m.WaId.Length > 0) cm.ByWaId[m.WaId] = m;
            Append(jid, cm, m);
            added = true;
            return m;
        }
    }

    /// <summary>Persists changes made to a message object owned by the store.</summary>
    public void Update(string jid, WaMessage m)
    {
        lock (_gate)
        {
            var cm = Messages(jid);
            if (!cm.ById.TryGetValue(m.Id, out var current)) return;
            // The caller may hold an object from before the chat was evicted and reloaded:
            // make it the live one again so both indexes agree.
            if (!ReferenceEquals(current, m))
            {
                if (current.WaId.Length > 0 && current.WaId != m.WaId) cm.ByWaId.Remove(current.WaId);
                cm.ById[m.Id] = m;
            }
            if (m.WaId.Length > 0) cm.ByWaId[m.WaId] = m;
            Append(jid, cm, m);
        }
    }

    /// <summary>Assigns the acknowledged WhatsApp id, folding an early device echo into the local send.</summary>
    public long[] CompleteSend(string jid, WaMessage m, string waId)
    {
        if (waId.Length == 0) throw new InvalidDataException("WhatsApp returned an empty message id.");
        lock (_gate)
        {
            var cm = Messages(jid);
            var duplicates = cm.ById.Values.Where(x => x.Id != m.Id && x.WaId == waId).ToArray();
            foreach (var echo in duplicates)
            {
                MergeMessageState(m, echo);
                cm.ById.Remove(echo.Id);
                Append(jid, cm, new WaMessage { Id = echo.Id, Kind = "deleted" });
            }
            if (m.WaId.Length > 0 && m.WaId != waId) cm.ByWaId.Remove(m.WaId);
            m.WaId = waId;
            m.Status = WaSendStatus.Sent;
            m.Error = null;
            Update(jid, m);
            if (_chats.TryGetValue(jid, out var c) && (c.Last?.WaId == waId || c.Last?.Id == m.Id))
            {
                c.Last = m;
                MarkChatsDirty();
            }
            return duplicates.Select(x => x.Id).ToArray();
        }
    }

    private static void MergeMessageState(WaMessage target, WaMessage source)
    {
        target.LocalPath ??= source.LocalPath;
        target.Blob ??= source.Blob;
        target.Thumb ??= source.Thumb;
        foreach (var who in (source.Reactions?.Keys ?? Enumerable.Empty<string>()).Concat(source.ReactionTimestamps?.Keys ?? Enumerable.Empty<string>()).Distinct())
        {
            var timestamp = source.ReactionTimestamps?.GetValueOrDefault(who) ?? 0;
            if (timestamp < (target.ReactionTimestamps?.GetValueOrDefault(who) ?? 0)) continue;
            target.ReactionTimestamps ??= new(StringComparer.Ordinal);
            target.ReactionTimestamps[who] = timestamp;
            target.Reactions ??= new(StringComparer.Ordinal);
            if (source.Reactions?.TryGetValue(who, out var emoji) == true) target.Reactions[who] = emoji;
            else target.Reactions.Remove(who);
        }
    }

    public bool Delete(string jid, long id)
    {
        lock (_gate)
        {
            var cm = Messages(jid);
            if (!cm.ById.Remove(id, out var m)) return false;
            cm.ByWaId.Remove(m.WaId);
            Append(jid, cm, new WaMessage { Id = id, Kind = "deleted" });
            return true;
        }
    }

    public void Clear(string jid)
    {
        lock (_gate)
        {
            var cm = Messages(jid);
            cm.ById.Clear();
            cm.ByWaId.Clear();
            try { File.Delete(MessageFile(jid)); } catch (IOException) { }
            cm.LinesOnDisk = 0;
        }
    }

    private void Append(string jid, ChatMessages cm, WaMessage m)
    {
        try
        {
            File.AppendAllText(MessageFile(jid), Seal(JsonSerializer.Serialize(m, Json)) + "\n");
            cm.LinesOnDisk++;
        }
        catch (IOException ex)
        {
            Log.Warn("wa", "Could not save a message locally", ex);
        }
    }

    /// <summary>
    /// Moves a chat's history and state into another chat (the same person addressed two ways).
    /// Returns the ids the source chat's messages had, so the UI can drop them.
    /// </summary>
    public long[] Merge(string fromJid, string toJid)
    {
        lock (_gate)
        {
            if (fromJid == toJid || !_chats.TryGetValue(fromJid, out var from)) return [];
            var target = GetOrAddChat(toJid, out _);
            var source = Messages(fromJid);
            var dest = Messages(toJid);
            var oldIds = source.ById.Keys.ToArray();
            foreach (var m in source.ById.Values.ToList())
            {
                if (m.WaId.Length > 0 && dest.ByWaId.TryGetValue(m.WaId, out var existing))
                {
                    MergeMessageState(existing, m);
                    Append(toJid, dest, existing);
                    continue;
                }
                m.Id = AllocateId(dest, m.Ts);
                dest.ById[m.Id] = m;
                if (m.WaId.Length > 0) dest.ByWaId[m.WaId] = m;
                Append(toJid, dest, m);
            }
            if (string.IsNullOrEmpty(target.Name)) target.Name = from.Name;
            target.Unread += from.Unread;
            target.MarkedUnread |= from.MarkedUnread;
            target.PinnedTs = Math.Max(target.PinnedTs, from.PinnedTs);
            if (from.MuteUpdatedAt > target.MuteUpdatedAt || (target.MuteUpdatedAt == 0 && target.MuteEnd == 0))
            {
                target.MuteEnd = from.MuteEnd;
                target.MuteUpdatedAt = from.MuteUpdatedAt;
            }
            target.LastTs = Math.Max(target.LastTs, from.LastTs);
            if (target.Draft.Length == 0) target.Draft = from.Draft;
            if (target.Ephemeral == 0) target.Ephemeral = from.Ephemeral;
            target.Last = dest.ById.Count > 0 ? dest.ById.Values[^1] : target.Last;
            _chats.Remove(fromJid);
            _messages.Remove(fromJid);
            try { File.Delete(MessageFile(fromJid)); } catch (IOException) { }
            MarkChatsDirty();
            return oldIds;
        }
    }

    public WaMessage? Get(string jid, long id) { lock (_gate) return Messages(jid).ById.GetValueOrDefault(id); }

    public WaMessage? Oldest(string jid) { lock (_gate) { var l = Messages(jid).ById; return l.Count == 0 ? null : l.Values[0]; } }

    public int Count(string jid) { lock (_gate) return Messages(jid).ById.Count; }

    public WaMessage? GetByWaId(string jid, string waId) { lock (_gate) return Messages(jid).ByWaId.GetValueOrDefault(waId); }

    public WaMessage? Newest(string jid) { lock (_gate) { var l = Messages(jid).ById; return l.Count == 0 ? null : l.Values[^1]; } }

    /// <summary>Messages in ascending id order (a snapshot).</summary>
    public List<WaMessage> All(string jid) { lock (_gate) return Messages(jid).ById.Values.ToList(); }

    /// <summary>TDLib getChatHistory semantics: newest first, starting at fromId (0 = newest), with a negative offset reaching into newer messages.</summary>
    public List<WaMessage> History(string jid, long fromId, int offset, int limit)
    {
        lock (_gate)
        {
            var list = Messages(jid).ById;
            if (list.Count == 0 || limit <= 0) return [];
            var keys = list.Keys;
            int pos;
            if (fromId == 0) pos = list.Count - 1;
            else
            {
                // index of the last message with id <= fromId
                int lo = 0, hi = keys.Count - 1;
                pos = -1;
                while (lo <= hi)
                {
                    var mid = (lo + hi) / 2;
                    if (keys[mid] <= fromId) { pos = mid; lo = mid + 1; } else hi = mid - 1;
                }
            }
            var top = Math.Min(list.Count - 1, pos - offset);
            var result = new List<WaMessage>(limit);
            for (var i = top; i >= 0 && result.Count < limit; i--) result.Add(list.Values[i]);
            return result;
        }
    }

    // ---------------------------------------------------------------- persistence

    private void ScheduleSave()
    {
        _saveTimer ??= new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
        _saveTimer.Change(1500, Timeout.Infinite);
    }

    public void Flush()
    {
        string? chats = null, names = null, contacts = null, avatars = null;
        lock (_gate)
        {
            if (_chatsDirty) { chats = JsonSerializer.Serialize(_chats.Values.ToList(), Json); _chatsDirty = false; }
            if (_namesDirty) { names = JsonSerializer.Serialize(_names, Json); _namesDirty = false; }
            if (_contactsDirty) { contacts = JsonSerializer.Serialize(new ContactsDoc { Names = new(_contactNames), Aliases = new(_aliases) }, Json); _contactsDirty = false; }
            if (_avatarsDirty) { avatars = JsonSerializer.Serialize(_avatars, Json); _avatarsDirty = false; }
        }
        try
        {
            if (chats != null) WriteAtomic(ChatsFile, chats);
            if (names != null) WriteAtomic(NamesFile, names);
            if (contacts != null) WriteAtomic(ContactsFile, contacts);
            if (avatars != null) WriteAtomic(AvatarsFile, avatars);
        }
        catch (IOException ex)
        {
            Log.Warn("wa", "Could not save WhatsApp chat list", ex);
        }
    }

    private void WriteAtomic(string path, string content, bool seal = true)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, seal ? Seal(content) : content);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Rewrites every file sealed (used once when encryption is first enabled).</summary>
    public void SealExisting()
    {
        if (_key == null) return;
        lock (_gate)
        {
            _chatsDirty = _namesDirty = _contactsDirty = _avatarsDirty = true;
            if (File.Exists(ProfileFile)) WriteAtomic(ProfileFile, JsonSerializer.Serialize(Profile, Json));
        }
        Flush();
        foreach (var file in Directory.EnumerateFiles(MessagesDirectory, "*.jsonl"))
        {
            try
            {
                if (!File.ReadLines(file).Any(l => l.StartsWith('{'))) continue;
                var lines = File.ReadLines(file).Where(l => l.Length > 0).Select(l => l.StartsWith('{') ? Seal(l) : l).ToList();
                WriteAtomic(file, string.Join('\n', lines) + "\n", seal: false);
            }
            catch (IOException ex)
            {
                Log.Warn("wa", "Could not encrypt a local chat file", ex);
            }
        }
    }

    public void Dispose()
    {
        _saveTimer?.Dispose();
        _saveTimer = null;
        Flush();
    }

    public long FilesSize()
    {
        try { return new DirectoryInfo(FilesDirectory).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); }
        catch (IOException) { return 0; }
    }

    public int FilesCount()
    {
        try { return new DirectoryInfo(FilesDirectory).EnumerateFiles("*", SearchOption.AllDirectories).Count(); }
        catch (IOException) { return 0; }
    }

    public long DataSize()
    {
        try { return new DirectoryInfo(_dir).EnumerateFiles("*", SearchOption.AllDirectories).Where(f => !f.FullName.StartsWith(FilesDirectory, StringComparison.OrdinalIgnoreCase)).Sum(f => f.Length); }
        catch (IOException) { return 0; }
    }

    /// <summary>Deletes downloaded media; messages keep their keys so files can be downloaded again.</summary>
    public (long Size, int Count) ClearFiles()
    {
        long size = 0;
        var count = 0;
        try
        {
            foreach (var f in new DirectoryInfo(FilesDirectory).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                try { size += f.Length; f.Delete(); count++; } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        lock (_gate)
            foreach (var cm in _messages.Values)
                foreach (var m in cm.ById.Values)
                    if (m.LocalPath != null && !File.Exists(m.LocalPath)) m.LocalPath = null;
        return (size, count);
    }
}
