using System.Collections.Concurrent;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Text.Json.Nodes;
using TdLib;
using TeleSimple.Core.Accounts;
using TeleSimple.Core.Diagnostics;
using TeleSimple.Core.Storage;
using TeleSimple.Core.Telegram;

namespace TeleSimple.Core.WhatsApp;

/// <summary>
/// A WhatsApp account presented through the same session API as Telegram. It runs the
/// whatsapp-rust bridge, keeps history in a local <see cref="WaStore"/>, and answers the TDLib
/// functions the UI sends by translating them to WhatsApp operations. State reaches the UI as
/// ordinary TDLib updates through <see cref="TdCache"/>, so views stay platform-agnostic; the few
/// places where WhatsApp behaves differently check <see cref="TdSession.IsLinkedDevice"/>.
/// </summary>
public sealed partial class WaSession : TdSession
{
    private readonly IMessengerBridge _bridge;
    private readonly Platform _platform;
    private readonly WaStore _store;
    private readonly ConcurrentDictionary<long, string> _chatJids = new();   // chat id → jid
    private readonly ConcurrentDictionary<long, string> _userJids = new();   // user id → jid
    private readonly ConcurrentDictionary<long, TdApi.User> _users = new();
    private readonly ConcurrentDictionary<string, int> _groupMembers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, List<(string Jid, bool Admin)>> _groupParticipants = new(StringComparer.Ordinal);
    private volatile bool _closing;
    private bool _started;
    private bool _everConnected;
    private long _openChatId;
    private string _myJid = "";
    private int _notificationSeq;
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<string, bool> _scopeMuted = new() { ["private"] = false, ["group"] = false, ["channel"] = false };

    /// <summary>A WhatsApp account (whatsapp-rust bridge), or with a Signal bridge a Signal account.</summary>
    public WaSession(AppPaths paths, int slot, Platform platform = Platform.WhatsApp, IMessengerBridge? bridge = null) : base(paths, slot)
    {
        _platform = platform;
        _bridge = bridge ?? new WaBridge();
        // Local history is sealed with a per-account key protected by Windows DPAPI (like the
        // Telegram database key); existing plaintext data is encrypted once.
        var keyFile = Path.Combine(paths.AccountDirectory(slot), "wa.key");
        Directory.CreateDirectory(paths.AccountDirectory(slot));
        var fresh = !File.Exists(keyFile);
        byte[]? key = null;
        try { key = SecretStore.GetOrCreateKey(keyFile); }
        catch (Exception ex) when (ex is IOException or System.Security.Cryptography.CryptographicException or UnauthorizedAccessException)
        {
            Log.Warn("wa", "Could not create the local encryption key; history stays unencrypted", ex);
        }
        _store = new WaStore(paths.WhatsAppDataDirectory(slot), key);
        if (fresh && key != null) _store.SealExisting();
        Cache.IsLinkedDevice = true;
    }

    public override Platform Platform => _platform;

    /// <summary>Where the backend keeps its keys: whatsapp-rust's database, or signal-cli's data folder.</summary>
    private string SessionPath => _platform == Platform.Signal ? Paths.SignalDataDirectory(Slot) : Paths.WhatsAppSessionFile(Slot);

    /// <summary>Whether this slot has been linked before (opens offline-first).</summary>
    private bool HasLinkedSession => _platform == Platform.Signal
        ? File.Exists(Path.Combine(SessionPath, "data", "accounts.json"))
        : File.Exists(SessionPath);
    public override bool IsRunning => _started && !_closing && Auth.Stage is not (AuthStage.Closed or AuthStage.Failed);
    public string FilesDirectory => _store.FilesDirectory;

    // ---------------------------------------------------------------- ids

    /// <summary>Stable 53-bit id for a JID (FNV-1a), positive so it doubles as a user id.</summary>
    public static long IdOf(string jid)
    {
        unchecked
        {
            var h = 14695981039346656037UL;
            foreach (var ch in jid.ToLowerInvariant())
            {
                h ^= ch;
                h *= 1099511628211UL;
            }
            var v = (long)(h & 0x1F_FFFF_FFFF_FFFFUL);
            return v == 0 ? 1 : v;
        }
    }

    public static bool IsGroupJid(string jid) => jid.EndsWith("@g.us", StringComparison.Ordinal);

    public static long ChatIdOf(string jid) => IsGroupJid(jid) ? -IdOf(jid) : IdOf(jid);

    private long ChatIdFor(string jid)
    {
        var id = ChatIdOf(jid);
        _chatJids[id] = jid;
        return id;
    }

    private long UserIdFor(string jid)
    {
        var id = IdOf(jid);
        _userJids[id] = jid;
        return id;
    }

    private string? JidOfChat(long chatId)
    {
        if (_chatJids.TryGetValue(chatId, out var j)) return j;
        if (chatId > 0 && _userJids.TryGetValue(chatId, out j)) return j;
        return null;
    }

    private string RequireJid(long chatId) =>
        JidOfChat(chatId) ?? throw TdErrors.External("That chat isn't available.", 404);

    public (string Account, string Chat) CompanionAddress(long chatId)
    {
        if (_platform != Platform.WhatsApp || !_myJid.EndsWith("@s.whatsapp.net", StringComparison.Ordinal))
            throw TdErrors.External("Connect your WhatsApp account first.");
        return (_myJid, J(RequireJid(chatId)));
    }

    private long MyUserId => _myJid.Length > 0 ? IdOf(_myJid) : 0;

    /// <summary>Normalised JID, with LIDs mapped to the person's phone-number JID once WhatsApp has told us.</summary>
    private string J(string? raw)
    {
        var j = NormalizeJid(raw);
        return j.EndsWith("@lid", StringComparison.Ordinal) && _store.GetAlias(j) is { } pn ? pn : j;
    }

    /// <summary>Accept-Language as Chrome would send it for the Windows display language.</summary>
    private static string AcceptLanguage()
    {
        var c = System.Globalization.CultureInfo.CurrentUICulture;
        var lang = c.TwoLetterISOLanguageName;
        return string.IsNullOrEmpty(c.Name) || c.Name == lang ? $"{lang};q=0.9" : $"{c.Name},{lang};q=0.9" + (lang == "en" ? "" : ",en;q=0.8");
    }

    /// <summary>Strips device suffixes so "123:4@s.whatsapp.net" and "123@s.whatsapp.net" match.</summary>
    public static string NormalizeJid(string? jid)
    {
        if (string.IsNullOrEmpty(jid)) return "";
        var at = jid.IndexOf('@');
        if (at < 0) return jid;
        var user = jid[..at];
        var colon = user.IndexOf(':');
        if (colon >= 0) user = user[..colon];
        var dot = user.IndexOf('.');
        if (dot >= 0 && jid.EndsWith("@s.whatsapp.net", StringComparison.Ordinal)) user = user[..dot];
        return user + jid[at..].ToLowerInvariant();
    }

    // ---------------------------------------------------------------- lifecycle

    public override Task StartAsync()
    {
        if (_started) throw new InvalidOperationException("Session already started.");
        _started = true;
        ConfigureNativeLogging(Paths);
        Directory.CreateDirectory(Paths.AccountDirectory(Slot));
        _bridge.EventReceived += OnBridgeEvent;
        _bridge.Exited += OnBridgeExited;
        Publish(new TdApi.Update.UpdateConnectionState { State = new TdApi.ConnectionState.ConnectionStateConnecting() });

        // Offline-first: a previously linked account opens straight into its local history.
        var profile = _store.Profile;
        if (HasLinkedSession && profile.Jid.Length > 0)
        {
            _myJid = profile.Jid;
            PublishSelf();
            PublishAllChats();
            PublishAuth(new AuthSnapshot(AuthStage.Ready));
        }

        try
        {
            _bridge.Start(SessionPath, AcceptLanguage());
        }
        catch (Exception ex) when (ex is FileNotFoundException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log.Error("wa", "Bridge could not start", ex);
            PublishAuth(new AuthSnapshot(AuthStage.Failed) { FailureMessage = ex.Message });
        }
        NetworkChange.NetworkAvailabilityChanged += OnNetworkChanged;
        _muteTimer = new Timer(_ => { if (!_closing) ExpireMutes(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); }, null, 1000, 1000);
        Log.Info("wa", $"WhatsApp session started for slot {Slot}");
        return Task.CompletedTask;
    }

    private void OnNetworkChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (!e.IsAvailable)
        {
            _connected = false;
            Publish(new TdApi.Update.UpdateConnectionState { State = new TdApi.ConnectionState.ConnectionStateWaitingForNetwork() });
            return;
        }
        // Back online (or a different network): the old socket is usually dead, so reconnect now
        // instead of waiting for keep-alives to time out. Never fight another client that took over.
        if (_replaced || _closing) return;
        Publish(new TdApi.Update.UpdateConnectionState { State = new TdApi.ConnectionState.ConnectionStateConnecting() });
        if (_bridge.IsRunning) _bridge.Post("reconnect");
    }

    private void OnBridgeExited(bool requested)
    {
        if (requested || _closing) { _stopped.TrySetResult(); return; }
        OnBridgeCrashed();
    }

    public override async Task CloseAsync(TimeSpan? timeout = null)
    {
        if (!_started || _closing) return;
        _closing = true;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkChanged;
        _bridge.EventReceived -= OnBridgeEvent;
        await _bridge.StopAsync(timeout ?? TimeSpan.FromSeconds(4)).ConfigureAwait(false);
        _countsTimer?.Dispose();
        _muteTimer?.Dispose();
        _store.Dispose();
        if (Auth.Stage != AuthStage.Closed) PublishAuth(new AuthSnapshot(AuthStage.Closed));
        Log.Info("wa", $"WhatsApp session closed for slot {Slot}");
    }

    public override void SetOnline(bool online)
    {
        _wantOnline = online;
        if (!IsReady || !_bridge.IsRunning || !_connected) return;
        _bridge.Post("presence", new JsonObject { ["available"] = online });
    }

    // ---------------------------------------------------------------- bridge events

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static long Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? (v.TryGetInt64(out var l) ? l : (long)v.GetDouble()) : 0;

    private static double Dbl(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;

    private static bool Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static string? OptStr(JsonElement e, string name)
    {
        var s = Str(e, name);
        return s.Length == 0 ? null : s;
    }

    private void OnBridgeEvent(JsonElement e)
    {
        if (_closing) return;
        switch (Str(e, "t"))
        {
            case "ready":
                break;
            case "qr":
                if (!IsReady) PublishAuth(new AuthSnapshot(AuthStage.WaitOtherDeviceConfirmation) { QrLink = Str(e, "code") });
                break;
            case "pair_code":
                if (!IsReady) PublishAuth(new AuthSnapshot(AuthStage.WaitCode) { PairCode = Str(e, "code") });
                break;
            case "pair_error":
                Log.Warn("wa", "Pairing failed");
                if (!IsReady) PublishAuth(new AuthSnapshot(AuthStage.WaitOtherDeviceConfirmation)
                {
                    QrLink = Auth.QrLink,
                    FailureMessage = "Linking didn't complete. Try again from WhatsApp on your phone.",
                });
                break;
            case "paired":
                Log.Info("wa", "Device linked");
                if (!IsReady) PublishAuth(new AuthSnapshot(AuthStage.Initializing));
                break;
            case "connected":
                OnConnected(Str(e, "me"), Str(e, "name"));
                break;
            case "disconnected":
                _connected = false;
                Publish(new TdApi.Update.UpdateConnectionState { State = new TdApi.ConnectionState.ConnectionStateConnecting() });
                break;
            case "replaced" or "banned" or "outdated":
                OnConnectionProblem(Str(e, "t"), e);
                break;
            case "logged_out":
                _ = HandleLoggedOutAsync();
                break;
            case "error":
                Log.Warn("wa", "Bridge reported an error");
                Publish(new TdApi.Update.UpdateServiceNotification
                {
                    Type = "WHATSAPP",
                    Content = new TdApi.MessageContent.MessageText { Text = new TdApi.FormattedText { Text = Str(e, "error"), Entities = [] } },
                });
                break;
            case "fatal":
                PublishAuth(new AuthSnapshot(AuthStage.Failed) { FailureMessage = Str(e, "error") });
                break;
            case "msg":
                OnMessage(e, live: true);
                break;
            case "chat":
                OnHistoryChat(e);
                break;
            case "receipt":
                OnReceipt(e);
                break;
            case "typing":
                OnTyping(e);
                break;
            case "presence":
                OnPresence(e);
                break;
            case "pushnames":
                if (e.TryGetProperty("names", out var names) && names.ValueKind == JsonValueKind.Array)
                    foreach (var n in names.EnumerateArray())
                    {
                        var jid = J(Str(n, "jid"));
                        if (jid.Length > 0 && _store.SetName(jid, Str(n, "name"))) RefreshUser(jid);
                    }
                break;
            case "self_name":
            {
                var p = _store.Profile;
                _store.SaveProfile(new WaProfile { Jid = p.Jid, Name = Str(e, "name"), About = p.About });
                PublishSelf();
                break;
            }
            case "pin":
                MutateChat(Str(e, "jid"), c => c.PinnedTs = Bool(e, "pinned") ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() : 0, positions: true);
                break;
            case "mute":
                ApplyMute(e);
                break;
            case "archive":
                MutateChat(Str(e, "jid"), c => c.Archived = Bool(e, "archived"), positions: true);
                break;
            case "chat_read":
            {
                var jid = J(Str(e, "jid"));
                if (e.TryGetProperty("read", out var r) && r.ValueKind == JsonValueKind.False)
                    MutateChat(jid, c => c.MarkedUnread = true, unread: true);
                else
                    MarkReadLocally(jid);
                break;
            }
            case "chat_deleted":
                RemoveChatLocally(J(Str(e, "jid")));
                break;
            case "chat_cleared":
                ClearChatLocally(J(Str(e, "jid")));
                break;
            case "contact":
            {
                // Saved address-book name from the phone. Record it under both addressings.
                var jid = J(Str(e, "jid"));
                var name = Str(e, "full_name") is { Length: > 0 } full ? full : Str(e, "first_name");
                var lid = NormalizeJid(Str(e, "lid"));
                var pn = NormalizeJid(Str(e, "pn"));
                if (lid.Length > 0 && pn.Length > 0) Alias(lid, pn);
                foreach (var target in new[] { jid, pn, lid }.Where(x => x.Length > 0).Distinct())
                    if (_store.SetContactName(target, name)) RefreshUser(target);
                break;
            }
            case "number_changed":
            {
                var oldJid = J(Str(e, "old"));
                var newJid = J(Str(e, "new"));
                if (_store.GetContactName(oldJid) is { } n && _store.SetContactName(newJid, n)) RefreshUser(newJid);
                break;
            }
            case "lid_map":
                if (e.TryGetProperty("maps", out var maps) && maps.ValueKind == JsonValueKind.Array)
                    foreach (var m in maps.EnumerateArray())
                        Alias(Str(m, "lid"), Str(m, "pn"));
                break;
            case "call_log":
                if (e.TryGetProperty("calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
                    foreach (var c in calls.EnumerateArray()) OnCallLog(c);
                break;
            case "call":
                OnCall(e);
                break;
            case "group_changed":
                _ = RefreshGroupAsync(J(Str(e, "jid")));
                break;
        }
    }

    private static long NormalizeMuteEnd(long raw) => raw switch
    {
        < 0 => -1,
        0 => -1,                       // muted without an end: forever
        < 100_000_000_000 => raw * 1000, // seconds
        _ => raw,                      // milliseconds
    };

    private void ApplyMute(JsonElement e)
    {
        var timestamp = Num(e, "timestamp_ms");
        MutateChat(Str(e, "jid"), c =>
        {
            if (timestamp > 0 && timestamp < c.MuteUpdatedAt) return;
            c.MuteEnd = Bool(e, "muted") ? NormalizeMuteEnd(Num(e, "until")) : 0;
            c.MuteUpdatedAt = Math.Max(c.MuteUpdatedAt, Math.Max(1, timestamp));
        }, notifications: true);
    }

    private void OnConnected(string me, string name)
    {
        me = J(me);
        var firstLink = _myJid.Length == 0;
        if (me.Length > 0)
        {
            _myJid = me;
            var p = _store.Profile;
            if (p.Jid != me || (name.Length > 0 && p.Name != name))
                _store.SaveProfile(new WaProfile { Jid = me, Name = name.Length > 0 ? name : p.Name, About = p.About });
        }
        PublishSelf();
        if (firstLink) PublishAllChats();
        OnConnectedDaily();
        if (_platform == Platform.WhatsApp) _ = ResyncChatStateAsync();
        Publish(new TdApi.Update.UpdateConnectionState { State = new TdApi.ConnectionState.ConnectionStateReady() });
        if (!IsReady) PublishAuth(new AuthSnapshot(AuthStage.Ready));
        if (!_everConnected)
        {
            _everConnected = true;
            _ = RefreshAllGroupsAsync();
            _ = RefreshBlocklistAsync();
        }
    }

    private async Task HandleLoggedOutAsync()
    {
        Log.Info("wa", "Linked device was logged out");
        PublishAuth(new AuthSnapshot(AuthStage.LoggingOut));
        _closing = true;
        await _bridge.StopAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        _store.Dispose();
        DeleteLocalData();
        PublishAuth(new AuthSnapshot(AuthStage.Closed));
    }

    private void DeleteLocalData()
    {
        try
        {
            var db = Paths.WhatsAppSessionFile(Slot);
            foreach (var f in new[] { db, db + "-wal", db + "-shm" })
                if (File.Exists(f)) File.Delete(f);
            var dir = Paths.WhatsAppDataDirectory(Slot);
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            var signal = Paths.SignalDataDirectory(Slot);
            if (Directory.Exists(signal)) Directory.Delete(signal, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn("wa", "Could not delete local WhatsApp data after logout", ex);
        }
    }

    // ---------------------------------------------------------------- users

    private string DisplayNameOf(string jid)
    {
        if (jid == _myJid) return _store.Profile.Name.Length > 0 ? _store.Profile.Name : "You";
        // Phone address-book names first, exactly as the phone shows them.
        if (_store.GetContactName(jid) is { Length: > 0 } saved) return saved;
        if (!IsGroupJid(jid) && _store.GetChat(jid) is { Name.Length: > 0 } c) return c.Name;
        if (_store.GetName(jid) is { Length: > 0 } n) return n;
        return PhoneOf(jid) is { } phone ? "+" + phone : "WhatsApp user";
    }

    private static string? PhoneOf(string jid)
    {
        if (!jid.EndsWith("@s.whatsapp.net", StringComparison.Ordinal)) return null;
        var user = jid[..jid.IndexOf('@')];
        return user.Length > 0 && user.All(char.IsDigit) ? user : null;
    }

    private TdApi.User BuildUser(string jid)
    {
        var id = UserIdFor(jid);
        var name = DisplayNameOf(jid);
        var known = _store.GetContactName(jid) != null;
        var status = _users.TryGetValue(id, out var old) ? old.Status : new TdApi.UserStatus.UserStatusEmpty();
        var photo = AvatarFileOf(jid);
        return new TdApi.User
        {
            Id = id,
            FirstName = name,
            LastName = "",
            PhoneNumber = PhoneOf(jid) ?? "",
            Status = status,
            AccentColorId = (int)(id % 7),
            IsContact = known,
            IsMutualContact = known,
            HaveAccess = true,
            ProfilePhoto = photo == null ? null : new TdApi.ProfilePhoto { Id = IdOf(_store.GetAvatar(jid)?.Id ?? jid), Small = photo, Big = photo, HasAnimation = false, IsPersonal = false },
            Type = new TdApi.UserType.UserTypeRegular(),
            LanguageCode = "",
        };
    }

    /// <summary>Returns the user for a JID, publishing it the first time it's seen.</summary>
    private long EnsureUser(string jid)
    {
        if (jid.Length == 0) return 0;
        var id = UserIdFor(jid);
        if (!_users.ContainsKey(id)) RefreshUser(jid);
        return id;
    }

    private void RefreshUser(string jid)
    {
        var user = BuildUser(jid);
        if (_users.TryGetValue(user.Id, out var old) && old.FirstName == user.FirstName && old.IsContact == user.IsContact
            && (old.ProfilePhoto == null) == (user.ProfilePhoto == null)) return;
        _users[user.Id] = user;
        Publish(new TdApi.Update.UpdateUser { User = user });
        // A private chat's title follows the contact's name.
        if (!IsGroupJid(jid) && _store.GetChat(jid) != null && old != null && old.FirstName != user.FirstName)
            Publish(new TdApi.Update.UpdateChatTitle { ChatId = ChatIdFor(jid), Title = TitleOf(jid) });
        if (_store.GetChat(jid) != null && old != null && (old.ProfilePhoto == null) != (user.ProfilePhoto == null))
            Publish(new TdApi.Update.UpdateChatPhoto { ChatId = ChatIdFor(jid), Photo = ChatPhotoOf(jid) });
    }

    private void PublishSelf()
    {
        if (_myJid.Length == 0) return;
        var id = UserIdFor(_myJid);
        _users.TryRemove(id, out _);
        RefreshUser(_myJid);
        Publish(new TdApi.Update.UpdateOption { Name = "my_id", Value = new TdApi.OptionValue.OptionValueInteger { Value = id } });
    }

    private void OnPresence(JsonElement e)
    {
        var jid = J(Str(e, "jid"));
        if (jid.Length == 0) return;
        var id = EnsureUser(jid);
        TdApi.UserStatus status = Str(e, "status") == "available"
            ? new TdApi.UserStatus.UserStatusOnline { Expires = (int)DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds() }
            : Num(e, "last_seen") is var seen and > 0
                ? new TdApi.UserStatus.UserStatusOffline { WasOnline = (int)seen }
                : new TdApi.UserStatus.UserStatusRecently();
        if (_users.TryGetValue(id, out var u)) u.Status = status;
        Publish(new TdApi.Update.UpdateUserStatus { UserId = id, Status = status });
    }

    private void OnTyping(JsonElement e)
    {
        var chatJid = J(Str(e, "chat"));
        var sender = J(Str(e, "sender"));
        if (chatJid.Length == 0 || _store.GetChat(chatJid) == null) return;
        if (sender.Length == 0) sender = chatJid;
        if (sender == _myJid) return;
        var state = Str(e, "state");
        TdApi.ChatAction action = state.Contains("record", StringComparison.Ordinal) || state.Contains("audio", StringComparison.Ordinal)
            ? new TdApi.ChatAction.ChatActionRecordingVoiceNote()
            : state.Contains("compos", StringComparison.Ordinal) || state.Contains("typ", StringComparison.Ordinal)
                ? new TdApi.ChatAction.ChatActionTyping()
                : new TdApi.ChatAction.ChatActionCancel();
        Publish(new TdApi.Update.UpdateChatAction
        {
            ChatId = ChatIdFor(chatJid),
            SenderId = new TdApi.MessageSender.MessageSenderUser { UserId = EnsureUser(sender) },
            Action = action,
        });
    }

    // ---------------------------------------------------------------- groups

    private async Task RefreshAllGroupsAsync()
    {
        try
        {
            var r = await _bridge.CallAsync("groups", timeout: TimeSpan.FromSeconds(90)).ConfigureAwait(false);
            if (r.ValueKind == JsonValueKind.Object && r.TryGetProperty("groups", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var g in list.EnumerateArray()) ApplyGroup(g);
        }
        catch (WaBridgeException ex)
        {
            Log.Warn("wa", $"Could not load group list: {ex.Message}");
        }
    }

    private async Task RefreshGroupAsync(string jid)
    {
        if (jid.Length == 0) return;
        try
        {
            var g = await _bridge.CallAsync("group_info", new JsonObject { ["jid"] = jid }).ConfigureAwait(false);
            ApplyGroup(g);
        }
        catch (WaBridgeException ex)
        {
            Log.Debug("wa", $"group_info failed: {ex.Message}");
        }
    }

    private void ApplyGroup(JsonElement g)
    {
        var jid = J(Str(g, "jid"));
        if (jid.Length == 0) return;
        var participants = new List<(string, bool)>();
        if (g.TryGetProperty("participants", out var ps) && ps.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in ps.EnumerateArray())
            {
                var pj = J(Str(p, "jid"));
                if (pj.Length == 0) continue;
                participants.Add((pj, Bool(p, "admin")));
                var pn = J(Str(p, "pn"));
                // LID participants: remember the phone-number name under the LID too.
                if (pn.Length > 0 && pn != pj && _store.GetName(pj) == null && _store.GetName(pn) is { } pnName) _store.SetName(pj, pnName);
            }
            _groupParticipants[jid] = participants;
            _groupMembers[jid] = participants.Count;
        }
        else if (Has(g, "participant_count")) _groupMembers[jid] = (int)Num(g, "participant_count");
        var subject = Str(g, "subject");
        var description = Str(g, "description");
        var c = _store.GetOrAddChat(jid, out var created);
        var titleChanged = subject.Length > 0 && c.Name != subject;
        lock (_store.Gate)
        {
            if (subject.Length > 0) c.Name = subject;
            if (Has(g, "description")) c.Description = description;
        }
        _store.MarkChatsDirty();
        if (created) PublishChat(c);
        else
        {
            PublishBasicGroup(jid, c);
            if (titleChanged) Publish(new TdApi.Update.UpdateChatTitle { ChatId = ChatIdFor(jid), Title = TitleOf(jid) });
        }
    }

    private void PublishBasicGroup(string jid, WaChat c)
    {
        var me = _myJid.Length > 0 && _groupParticipants.TryGetValue(jid, out var list) ? list.FirstOrDefault(p => p.Jid == _myJid) : default;
        Publish(new TdApi.Update.UpdateBasicGroup
        {
            BasicGroup = new TdApi.BasicGroup
            {
                Id = IdOf(jid),
                MemberCount = _groupMembers.GetValueOrDefault(jid),
                Status = me.Admin ? new TdApi.ChatMemberStatus.ChatMemberStatusAdministrator { Rights = new TdApi.ChatAdministratorRights(), CanBeEdited = false }
                    : new TdApi.ChatMemberStatus.ChatMemberStatusMember(),
                IsActive = true,
                UpgradedToSupergroupId = 0,
            },
        });
    }
}
