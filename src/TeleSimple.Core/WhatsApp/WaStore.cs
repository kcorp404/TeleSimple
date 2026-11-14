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

    [JsonIgnore] public bool HasMedia => Kind is "image" or "video" or "gif" or "audio" or "voice" or "document" or "sticker";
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
    public bool Archived { get; set; }
    public bool ReadOnly { get; set; }
    public string Description { get; set; } = "";
    public long LastReadInbox { get; set; }
    public long LastReadOutbox { get; set; }
    public string Draft { get; set; } = "";
    public WaMessage? Last { get; set; }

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
/// </summary>
public sealed class WaStore
{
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
    }

    public WaStore(string directory)
    {
        _dir = directory;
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
                foreach (var c in JsonSerializer.Deserialize<List<WaChat>>(File.ReadAllText(ChatsFile), Json) ?? [])
                    if (!string.IsNullOrEmpty(c.Jid)) _chats[c.Jid] = c;
            if (File.Exists(NamesFile))
                foreach (var (k, v) in JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(NamesFile), Json) ?? [])
                    _names[k] = v;
            if (File.Exists(ProfileFile))
                Profile = JsonSerializer.Deserialize<WaProfile>(File.ReadAllText(ProfileFile), Json) ?? new WaProfile();
            if (File.Exists(ContactsFile) && JsonSerializer.Deserialize<ContactsDoc>(File.ReadAllText(ContactsFile), Json) is { } doc)
            {
                foreach (var (k, v) in doc.Names) _contactNames[k] = v;
                foreach (var (k, v) in doc.Aliases) _aliases[k] = v;
            }
            if (File.Exists(AvatarsFile))
                foreach (var (k, v) in JsonSerializer.Deserialize<Dictionary<string, WaAvatar>>(File.ReadAllText(AvatarsFile), Json) ?? [])
                    _avatars[k] = v;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            Log.Warn("wa", "Local WhatsApp data unreadable; starting fresh", ex);
        }
    }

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
        WriteAtomic(ProfileFile, JsonSerializer.Serialize(profile, Json));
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
        if (_messages.TryGetValue(jid, out var cm)) return cm;
        cm = new ChatMessages();
        var path = MessageFile(jid);
        if (File.Exists(path))
        {
            try
            {
                foreach (var line in File.ReadLines(path))
                {
                    if (line.Length == 0) continue;
                    cm.LinesOnDisk++;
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
            if (cm.LinesOnDisk > cm.ById.Count * 2 + 50) Compact(jid, cm);
        }
        _messages[jid] = cm;
        return cm;
    }

    private void Compact(string jid, ChatMessages cm)
    {
        try
        {
            var path = MessageFile(jid);
            WriteAtomic(path, string.Join('\n', cm.ById.Values.Select(m => JsonSerializer.Serialize(m, Json))) + "\n");
            cm.LinesOnDisk = cm.ById.Count;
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
            if (!cm.ById.ContainsKey(m.Id)) return;
            if (m.WaId.Length > 0) cm.ByWaId[m.WaId] = m;
            Append(jid, cm, m);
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
            File.AppendAllText(MessageFile(jid), JsonSerializer.Serialize(m, Json) + "\n");
            cm.LinesOnDisk++;
        }
        catch (IOException ex)
        {
            Log.Warn("wa", "Could not save a message locally", ex);
        }
    }

    public WaMessage? Get(string jid, long id) { lock (_gate) return Messages(jid).ById.GetValueOrDefault(id); }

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

    private static void WriteAtomic(string path, string content)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, content);
        File.Move(tmp, path, overwrite: true);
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
