using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TdLib;
using TeleSimple.Core.Diagnostics;
using TeleSimple.Core.WhatsApp;

namespace TeleSimple.Core.Signal;

/// <summary>
/// Runs signal-cli (AsamK/signal-cli, JSON-RPC over stdio) as a linked Signal device and presents
/// it to the messaging engine with the same JSON-lines protocol the WhatsApp bridge speaks: the
/// engine's commands (send_text, react, mark_read, …) become signal-cli methods, and signal-cli's
/// receive notifications become the engine's events (msg, receipt, typing, …). So Signal accounts
/// get the same local history, unread state, ticks, notifications and media handling as WhatsApp.
///
/// Identities: a person is "&lt;digits&gt;@s.whatsapp.net" when Signal shares their number and
/// "&lt;uuid&gt;@lid" otherwise (the engine merges the two once both are known, exactly as it does for
/// WhatsApp's private ids); a group is "&lt;groupId&gt;@g.us". A message's id is its Signal timestamp.
/// </summary>
public sealed class SignalBridge : IMessengerBridge
{
    private const string Unsupported = "Signal doesn't support this in TeleSimple.";
    private readonly SignalInstall _runtime;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly ConcurrentDictionary<string, bool> _aliased = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, string> _chatByTs = new();   // message timestamp → chat (for receipts/read sync)
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private Process? _process;
    private string _dataDir = "";
    private string? _account;          // +number or ACI, once linked
    private string _myJid = "";
    private long _nextId;
    private volatile bool _stopping;
    private Process? _replaced;        // the linking process, stopped on purpose after linking
    private CancellationTokenSource? _linkCts;

    public SignalBridge(SignalInstall runtime) => _runtime = runtime;

    public event Action<JsonElement>? EventReceived;
    public event Action<bool>? Exited;

    public bool IsRunning => _process is { HasExited: false };

    // ---------------------------------------------------------------- process

    public void Start(string sessionPath, string? acceptLanguage = null)
    {
        _dataDir = sessionPath;
        Directory.CreateDirectory(_dataDir);
        _stopping = false;
        _account = ReadLinkedAccount(_dataDir);
        Launch(_account);
        if (_account == null) _ = LinkLoopAsync();
        else _ = AfterConnectAsync();
    }

    /// <summary>signal-cli's own record of the linked account (data/accounts.json).</summary>
    private static string? ReadLinkedAccount(string dataDir)
    {
        try
        {
            var file = Path.Combine(dataDir, "data", "accounts.json");
            if (!File.Exists(file)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            foreach (var a in doc.RootElement.GetProperty("accounts").EnumerateArray())
            {
                var number = a.TryGetProperty("number", out var n) ? n.GetString() : null;
                var uuid = a.TryGetProperty("uuid", out var u) ? u.GetString() : null;
                if (!string.IsNullOrEmpty(number)) return number;
                if (!string.IsNullOrEmpty(uuid)) return uuid;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            Log.Warn("signal", "Couldn't read the linked Signal account", ex);
        }
        return null;
    }

    private void Launch(string? account)
    {
        var psi = new ProcessStartInfo(_runtime.JavaExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            StandardInputEncoding = new UTF8Encoding(false),
            WorkingDirectory = _dataDir,
        };
        // Small, steady footprint: signal-cli needs little heap; the serial collector idles quietly.
        foreach (var a in new[] { "-Xmx512m", "-XX:+UseSerialGC", "--enable-native-access=ALL-UNNAMED", "-cp", Path.Combine(_runtime.LibDirectory, "*"), "org.asamk.signal.Main", "--data-dir", _dataDir, "-o", "json" })
            psi.ArgumentList.Add(a);
        if (account != null) { psi.ArgumentList.Add("-a"); psi.ArgumentList.Add(account); }
        psi.ArgumentList.Add("jsonRpc");
        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        p.Exited += (_, _) =>
        {
            if (ReferenceEquals(p, _replaced)) return;
            foreach (var (id, tcs) in _pending)
                if (_pending.TryRemove(id, out _)) tcs.TrySetException(new WaBridgeException("Signal stopped."));
            try { Exited?.Invoke(_stopping); } catch (Exception ex) { Log.Error("signal", "Exit handler failed", ex); }
        };
        if (!p.Start()) throw new InvalidOperationException("Could not start signal-cli.");
        _process = p;
        Log.Info("signal", $"signal-cli {_runtime.Version} started (pid {p.Id}, {(account == null ? "linking" : "linked")})");
        new Thread(() => ReadLoop(p)) { IsBackground = true, Name = "signal-cli" }.Start();
        new Thread(() => ErrorLoop(p)) { IsBackground = true, Name = "signal-cli-stderr" }.Start();
    }

    private void ReadLoop(Process p)
    {
        try
        {
            string? line;
            while ((line = p.StandardOutput.ReadLine()) != null)
            {
                if (line.Length == 0 || line[0] != '{') continue;
                JsonElement root;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    root = doc.RootElement.Clone();
                }
                catch (JsonException) { continue; }
                if (root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number && _pending.TryRemove(idEl.GetInt64(), out var tcs))
                {
                    if (root.TryGetProperty("error", out var err))
                        tcs.TrySetException(new WaBridgeException(err.TryGetProperty("message", out var m) ? Humanize(m.GetString()) : "Signal request failed"));
                    else
                        tcs.TrySetResult(root.TryGetProperty("result", out var r) ? r.Clone() : default);
                    continue;
                }
                if (root.TryGetProperty("method", out var method) && method.GetString() == "receive" && root.TryGetProperty("params", out var prm))
                {
                    var env = prm.TryGetProperty("envelope", out var e) ? e
                        : prm.TryGetProperty("result", out var res) && res.TryGetProperty("envelope", out var e2) ? e2 : default;
                    if (env.ValueKind == JsonValueKind.Object)
                    {
                        try { OnEnvelope(env); }
                        catch (Exception ex) when (ex is not OutOfMemoryException) { Log.Error("signal", "Handling a Signal message failed", ex); }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            if (!_stopping) Log.Warn("signal", "signal-cli output closed", ex);
        }
    }

    private static void ErrorLoop(Process p)
    {
        try
        {
            string? line;
            while ((line = p.StandardError.ReadLine()) != null)
                Log.Debug("signal-cli", line.Length > 160 ? line[..160] : line);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
    }

    private static string Humanize(string? message)
    {
        var m = message ?? "Signal request failed";
        if (m.Contains("Unregistered user", StringComparison.OrdinalIgnoreCase)) return "That person isn't on Signal.";
        if (m.Contains("rate limit", StringComparison.OrdinalIgnoreCase) || m.Contains("Retry-After", StringComparison.OrdinalIgnoreCase)) return "Signal is limiting how fast this account can send. Try again in a little while.";
        if (m.Contains("captcha", StringComparison.OrdinalIgnoreCase)) return "Signal wants a captcha for this account. Send a message from your phone first, then try again.";
        return m.Length > 200 ? m[..200] : m;
    }

    private async Task<JsonElement> RpcAsync(string method, JsonObject? prm = null, TimeSpan? timeout = null)
    {
        var p = _process;
        if (p == null || p.HasExited) throw new WaBridgeException("Signal isn't running.");
        var id = Interlocked.Increment(ref _nextId);
        var req = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
        if (prm != null) req["params"] = prm;
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await p.StandardInput.WriteLineAsync(req.ToJsonString()).ConfigureAwait(false);
            await p.StandardInput.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            _pending.TryRemove(id, out _);
            throw new WaBridgeException("Signal isn't running.");
        }
        finally
        {
            _writeGate.Release();
        }
        var done = await Task.WhenAny(tcs.Task, Task.Delay(timeout ?? TimeSpan.FromSeconds(60))).ConfigureAwait(false);
        if (done != tcs.Task)
        {
            _pending.TryRemove(id, out _);
            throw new WaBridgeException("Signal didn't respond in time. Check your connection and try again.");
        }
        return await tcs.Task.ConfigureAwait(false);
    }

    public async Task StopAsync(TimeSpan timeout)
    {
        _stopping = true;
        _linkCts?.Cancel();
        await StopProcessAsync(timeout).ConfigureAwait(false);
    }

    private async Task StopProcessAsync(TimeSpan timeout)
    {
        var p = _process;
        if (p == null) return;
        try { p.StandardInput.Close(); } catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
        try
        {
            using var cts = new CancellationTokenSource(timeout);
            await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        p.Dispose();
        _process = null;
    }

    public async ValueTask DisposeAsync() => await StopAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);

    public void Post(string command, JsonObject? args = null) =>
        _ = CallAsync(command, args).ContinueWith(t => Log.Debug("signal", $"{command} failed: {t.Exception?.GetBaseException().Message}"),
            TaskContinuationOptions.OnlyOnFaulted);

    // ---------------------------------------------------------------- linking and startup

    private void Emit(JsonObject e)
    {
        using var doc = JsonDocument.Parse(e.ToJsonString());
        var root = doc.RootElement.Clone();
        try { EventReceived?.Invoke(root); } catch (Exception ex) { Log.Error("signal", "Event handler failed", ex); }
    }

    /// <summary>Shows link QR codes until the phone links this PC (each code is valid for a short time).</summary>
    private async Task LinkLoopAsync()
    {
        _linkCts = new CancellationTokenSource();
        var ct = _linkCts.Token;
        while (!ct.IsCancellationRequested && !_stopping)
        {
            try
            {
                var start = await RpcAsync("startLink").ConfigureAwait(false);
                var uri = start.GetProperty("deviceLinkUri").GetString()!;
                Emit(new JsonObject { ["t"] = "qr", ["code"] = uri, ["timeout"] = 90 });
                var done = await RpcAsync("finishLink", new JsonObject { ["deviceLinkUri"] = uri, ["deviceName"] = "TeleSimple (Windows)" }, TimeSpan.FromMinutes(3)).ConfigureAwait(false);
                var number = done.TryGetProperty("number", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                var aci = done.TryGetProperty("aci", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
                _account = number ?? aci;
                if (_account == null) continue;
                Emit(new JsonObject { ["t"] = "paired" });
                Log.Info("signal", "Device linked");
                // Restart as a single-account process: it then receives for the new account.
                _replaced = _process;
                await StopProcessAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
                Launch(_account);
                await RpcAsync("sendSyncRequest").ConfigureAwait(false);   // ask the phone for contacts and groups
                await AfterConnectAsync().ConfigureAwait(false);
                return;
            }
            catch (WaBridgeException ex)
            {
                if (_stopping) return;
                // The code expired unscanned (or the network blinked): show a fresh one.
                Log.Debug("signal", $"Link attempt ended: {ex.Message}");
                await Task.Delay(1000, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <summary>After start or linking: announce the account, then load contacts' names.</summary>
    private async Task AfterConnectAsync()
    {
        var account = _account!;
        _myJid = account.StartsWith('+') ? Digits(account) + "@s.whatsapp.net" : account.ToLowerInvariant() + "@lid";
        var myName = "";
        try
        {
            var contacts = await RpcAsync("listContacts", new JsonObject { ["detailed"] = true }, TimeSpan.FromSeconds(60)).ConfigureAwait(false);
            if (contacts.ValueKind == JsonValueKind.Array)
            {
                var names = new JsonArray();
                foreach (var c in contacts.EnumerateArray())
                {
                    var jid = UserJid(Str(c, "number"), Str(c, "uuid"));
                    if (jid.Length == 0) continue;
                    var saved = Str(c, "name");
                    if (saved.Length == 0) saved = $"{Str(c, "givenName")} {Str(c, "familyName")}".Trim();
                    var profile = c.TryGetProperty("profile", out var pr) && pr.ValueKind == JsonValueKind.Object
                        ? $"{Str(pr, "givenName")} {Str(pr, "familyName")}".Trim() : "";
                    if (jid == _myJid) { myName = profile.Length > 0 ? profile : saved; continue; }
                    if (saved.Length > 0)
                        Emit(new JsonObject { ["t"] = "contact", ["jid"] = jid, ["full_name"] = saved });
                    if (profile.Length > 0) names.Add(new JsonObject { ["jid"] = jid, ["name"] = profile });
                }
                if (names.Count > 0) Emit(new JsonObject { ["t"] = "pushnames", ["names"] = names });
            }
        }
        catch (WaBridgeException ex)
        {
            Log.Debug("signal", $"listContacts failed: {ex.Message}");
        }
        Emit(new JsonObject { ["t"] = "connected", ["me"] = _myJid, ["name"] = myName });
    }

    // ---------------------------------------------------------------- identities

    private static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static long Num(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l) ? l : 0;

    private static bool Bool(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static JsonElement Obj(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v : default;

    private static IEnumerable<JsonElement> Arr(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : [];

    private static string Digits(string s) => new(s.Where(char.IsDigit).ToArray());

    /// <summary>Chat/user id for a Signal address; reports number⇄uuid pairs so the engine merges them.</summary>
    private string UserJid(string? number, string? uuid)
    {
        var digits = string.IsNullOrEmpty(number) ? "" : Digits(number);
        var lid = string.IsNullOrEmpty(uuid) ? "" : uuid.ToLowerInvariant() + "@lid";
        if (digits.Length >= 5)
        {
            var pn = digits + "@s.whatsapp.net";
            if (lid.Length > 0 && _aliased.TryAdd(lid, true))
                Emit(new JsonObject { ["t"] = "lid_map", ["maps"] = new JsonArray(new JsonObject { ["lid"] = lid, ["pn"] = pn }) });
            return pn;
        }
        return lid;
    }

    private string SourceJid(JsonElement env) => UserJid(Str(env, "sourceNumber"), Str(env, "sourceUuid") is { Length: > 0 } u ? u : Str(env, "source"));

    private static string GroupJid(string groupId) => groupId + "@g.us";

    /// <summary>signal-cli target parameters for a chat id.</summary>
    internal static JsonObject Target(string jid, JsonObject? into = null)
    {
        var o = into ?? new JsonObject();
        var at = jid.LastIndexOf('@');
        if (at < 0) throw new WaBridgeException("Unknown Signal chat.");
        var user = jid[..at];
        var domain = jid[(at + 1)..];
        if (domain == "g.us") o["groupId"] = user;
        else o["recipient"] = domain == "s.whatsapp.net" ? "+" + user : user; // a single value also fills list parameters
        return o;
    }

    private static string Address(string jid)
    {
        var at = jid.LastIndexOf('@');
        if (at < 0) return jid;
        return jid[(at + 1)..] == "s.whatsapp.net" ? "+" + jid[..at] : jid[..at];
    }

    private void Remember(long ts, string chat)
    {
        _chatByTs[ts] = chat;
        if (_chatByTs.Count > 20000)
            foreach (var k in _chatByTs.Keys.OrderBy(k => k).Take(5000)) _chatByTs.TryRemove(k, out _);
    }

    // ---------------------------------------------------------------- text: Signal styles/mentions ⇄ markup

    /// <summary>Signal body + style ranges + mentions → the engine's WhatsApp-style markup.</summary>
    internal static string ToMarkup(string text, JsonElement owner, List<string> mentionJids, Func<string?, string?, string> jidOf)
    {
        if (text.Length == 0) return text;
        var styles = Arr(owner, "textStyles").Select(s => (Start: (int)Num(s, "start"), Len: (int)Num(s, "length"), Style: Str(s, "style")))
            .Where(s => s.Len > 0 && s.Start >= 0 && s.Start + s.Len <= text.Length)
            .Select(s => (s.Start, s.Len, Marker: s.Style switch { "BOLD" => "*", "ITALIC" => "_", "STRIKETHROUGH" => "~", "MONOSPACE" => "`", _ => "" }))
            .Where(s => s.Marker.Length > 0).ToList();
        var mentions = Arr(owner, "mentions").Select(m => (Start: (int)Num(m, "start"), Len: Math.Max(1, (int)Num(m, "length")), Number: Str(m, "number"), Uuid: Str(m, "uuid"), Name: Str(m, "name")))
            .Where(m => m.Start >= 0 && m.Start < text.Length).ToDictionary(m => m.Start, m => m);
        if (styles.Count == 0 && mentions.Count == 0) return text;
        var sb = new StringBuilder(text.Length + 16);
        for (var i = 0; i <= text.Length; i++)
        {
            foreach (var s in styles.Where(s => s.Start + s.Len == i).OrderBy(s => s.Len)) sb.Append(s.Marker);
            if (i == text.Length) break;
            foreach (var s in styles.Where(s => s.Start == i).OrderByDescending(s => s.Len)) sb.Append(s.Marker);
            if (mentions.TryGetValue(i, out var m))
            {
                var digits = Digits(m.Number);
                if (digits.Length >= 5)
                {
                    sb.Append('@').Append(digits);
                    mentionJids.Add(jidOf(m.Number, m.Uuid));
                }
                else sb.Append('@').Append(m.Name.Length > 0 ? m.Name : "someone");
                i += m.Len - 1;
                continue;
            }
            sb.Append(text[i]);
        }
        return sb.ToString();
    }

    /// <summary>Engine markup → plain text and Signal style ranges ("start:length:STYLE").</summary>
    internal static (string Text, JsonArray Styles) FromMarkup(string markup)
    {
        var ft = WaFormatting.FromWhatsApp(markup);
        var styles = new JsonArray();
        foreach (var e in ft.Entities ?? [])
        {
            var style = e.Type switch
            {
                TdApi.TextEntityType.TextEntityTypeBold => "BOLD",
                TdApi.TextEntityType.TextEntityTypeItalic => "ITALIC",
                TdApi.TextEntityType.TextEntityTypeStrikethrough => "STRIKETHROUGH",
                TdApi.TextEntityType.TextEntityTypeCode or TdApi.TextEntityType.TextEntityTypePre => "MONOSPACE",
                _ => null,
            };
            if (style != null) styles.Add($"{e.Offset}:{e.Length}:{style}");
        }
        return (ft.Text ?? "", styles);
    }

    // ---------------------------------------------------------------- incoming

    private void OnEnvelope(JsonElement env)
    {
        var source = SourceJid(env);
        if (source.Length == 0) return;
        if (Obj(env, "dataMessage") is { ValueKind: JsonValueKind.Object } dm)
        {
            var group = Str(Obj(dm, "groupInfo"), "groupId");
            OnData(dm, group.Length > 0 ? GroupJid(group) : source, source, fromMe: false, Str(env, "sourceName"));
        }
        if (Obj(env, "editMessage") is { ValueKind: JsonValueKind.Object } em)
        {
            var inner = Obj(em, "dataMessage");
            var group = Str(Obj(inner, "groupInfo"), "groupId");
            OnEdit(group.Length > 0 ? GroupJid(group) : source, source, false, Num(em, "targetSentTimestamp"), inner);
        }
        if (Obj(env, "syncMessage") is { ValueKind: JsonValueKind.Object } sync) OnSync(sync);
        if (Obj(env, "receiptMessage") is { ValueKind: JsonValueKind.Object } rm) OnReceipt(rm, source);
        if (Obj(env, "typingMessage") is { ValueKind: JsonValueKind.Object } tm)
        {
            var group = Str(tm, "groupId");
            Emit(new JsonObject
            {
                ["t"] = "typing", ["chat"] = group.Length > 0 ? GroupJid(group) : source, ["sender"] = source,
                ["state"] = Str(tm, "action") == "STARTED" ? "composing" : "paused",
            });
        }
    }

    private void OnSync(JsonElement sync)
    {
        if (Obj(sync, "sentMessage") is { ValueKind: JsonValueKind.Object } sent)
        {
            var group = Str(Obj(sent, "groupInfo"), "groupId");
            var chat = group.Length > 0 ? GroupJid(group) : UserJid(Str(sent, "destinationNumber"), Str(sent, "destinationUuid") is { Length: > 0 } u ? u : Str(sent, "destination"));
            if (chat.Length == 0) chat = _myJid; // note to self
            if (Obj(sent, "editMessage") is { ValueKind: JsonValueKind.Object } em)
                OnEdit(chat, _myJid, true, Num(em, "targetSentTimestamp"), Obj(em, "dataMessage"));
            else
                OnData(sent, chat, _myJid, fromMe: true, "");
        }
        var reads = Arr(sync, "readMessages").ToList();
        if (reads.Count > 0)
        {
            // Read on the phone (or another linked device): the engine clears unread and notifications.
            foreach (var byChat in reads.GroupBy(r =>
                     {
                         var t = Num(r, "timestamp");
                         return _chatByTs.TryGetValue(t, out var c) ? c : UserJid(Str(r, "senderNumber"), Str(r, "senderUuid") is { Length: > 0 } u ? u : Str(r, "sender"));
                     }))
            {
                if (byChat.Key.Length == 0) continue;
                var ids = new JsonArray();
                foreach (var r in byChat) ids.Add(Num(r, "timestamp").ToString(System.Globalization.CultureInfo.InvariantCulture));
                Emit(new JsonObject { ["t"] = "receipt", ["chat"] = byChat.Key, ["sender"] = "", ["from_me"] = true, ["ids"] = ids, ["type"] = "readself" });
            }
        }
    }

    private void OnReceipt(JsonElement rm, string source)
    {
        var type = Bool(rm, "isRead") ? "read" : Bool(rm, "isViewed") ? "played" : Bool(rm, "isDelivery") ? "delivered" : "";
        if (type.Length == 0) return;
        foreach (var byChat in Arr(rm, "timestamps").Select(t => t.GetInt64()).GroupBy(t => _chatByTs.TryGetValue(t, out var c) ? c : source))
        {
            var ids = new JsonArray();
            foreach (var t in byChat) ids.Add(t.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Emit(new JsonObject { ["t"] = "receipt", ["chat"] = byChat.Key, ["sender"] = source, ["from_me"] = false, ["ids"] = ids, ["type"] = type });
        }
    }

    private void OnEdit(string chat, string sender, bool fromMe, long target, JsonElement inner)
    {
        if (target == 0 || inner.ValueKind != JsonValueKind.Object) return;
        var mentions = new List<string>();
        var text = ToMarkup(Str(inner, "message"), inner, mentions, UserJid);
        Emit(new JsonObject
        {
            ["t"] = "msg", ["kind"] = "edit", ["chat"] = chat, ["sender"] = sender, ["from_me"] = fromMe,
            ["id"] = Num(inner, "timestamp").ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["target"] = target.ToString(System.Globalization.CultureInfo.InvariantCulture), ["text"] = text,
            ["ts"] = Num(inner, "timestamp") / 1000,
        });
    }

    private void OnData(JsonElement dm, string chat, string sender, bool fromMe, string pushName)
    {
        var ts = Num(dm, "timestamp");
        if (ts == 0) return;
        Remember(ts, chat);
        var id = ts.ToString(System.Globalization.CultureInfo.InvariantCulture);
        JsonObject Base() => new()
        {
            ["t"] = "msg", ["chat"] = chat, ["id"] = id, ["sender"] = sender, ["from_me"] = fromMe, ["ts"] = ts / 1000, ["push_name"] = pushName,
        };

        if (Obj(dm, "reaction") is { ValueKind: JsonValueKind.Object } re)
        {
            var e = Base();
            e["kind"] = "reaction";
            e["target"] = Num(re, "targetSentTimestamp").ToString(System.Globalization.CultureInfo.InvariantCulture);
            e["emoji"] = Bool(re, "isRemove") ? "" : Str(re, "emoji");
            Emit(e);
            return;
        }
        if (Obj(dm, "remoteDelete") is { ValueKind: JsonValueKind.Object } rd)
        {
            var e = Base();
            e["kind"] = "revoke";
            var target = Num(rd, "targetTimestamp");
            e["target"] = (target != 0 ? target : Num(rd, "timestamp")).ToString(System.Globalization.CultureInfo.InvariantCulture);
            Emit(e);
            return;
        }
        if (Bool(dm, "isExpirationUpdate"))
        {
            var e = Base();
            e["kind"] = "ephemeral";
            e["expiration"] = Num(dm, "expiresInSeconds");
            Emit(e);
            return;
        }

        var mentions = new List<string>();
        var text = ToMarkup(Str(dm, "message"), dm, mentions, UserJid);
        var attachments = Arr(dm, "attachments").ToList();
        var group = Obj(dm, "groupInfo");
        if (text.Length == 0 && attachments.Count == 0)
        {
            // Group changes (name, members) arrive as empty group messages.
            if (group.ValueKind == JsonValueKind.Object) Emit(new JsonObject { ["t"] = "group_changed", ["jid"] = chat });
            if (Obj(dm, "sticker").ValueKind != JsonValueKind.Object) return;
        }

        void Decorate(JsonObject e)
        {
            if (Obj(dm, "quote") is { ValueKind: JsonValueKind.Object } q)
            {
                e["reply_to"] = Num(q, "id").ToString(System.Globalization.CultureInfo.InvariantCulture);
                var qa = UserJid(Str(q, "authorNumber"), Str(q, "authorUuid") is { Length: > 0 } u ? u : Str(q, "author"));
                if (qa.Length > 0) e["reply_sender"] = qa;
                e["reply_text"] = Str(q, "text");
            }
            if (mentions.Count > 0) e["mentions"] = new JsonArray(mentions.Select(m => (JsonNode?)JsonValue.Create(m)).ToArray());
            if (Num(dm, "expiresInSeconds") is var exp and > 0) e["expiration"] = exp;
            if (Arr(dm, "previews").FirstOrDefault() is { ValueKind: JsonValueKind.Object } pv)
            {
                e["link"] = Str(pv, "url");
                if (Str(pv, "title") is { Length: > 0 } title) e["link_title"] = title;
                if (Str(pv, "description") is { Length: > 0 } desc) e["link_desc"] = desc;
            }
        }

        if (attachments.Count == 0)
        {
            var e = Base();
            var sticker = Obj(dm, "sticker").ValueKind == JsonValueKind.Object;
            e["kind"] = sticker ? "unsupported" : "text";
            e["text"] = sticker ? "Sticker" : text;
            Decorate(e);
            Emit(e);
            return;
        }
        for (var i = 0; i < attachments.Count; i++)
        {
            var a = attachments[i];
            var mime = Str(a, "contentType");
            var e = Base();
            if (i > 0) e["id"] = $"{id}#{i}"; // reactions and receipts address the first part
            e["kind"] = Obj(dm, "sticker").ValueKind == JsonValueKind.Object ? "sticker"
                : mime.StartsWith("image/", StringComparison.Ordinal) ? "image"
                : mime.StartsWith("video/", StringComparison.Ordinal) ? "video"
                : mime.StartsWith("audio/", StringComparison.Ordinal) ? (Bool(a, "isVoiceNote") ? "voice" : "audio")
                : "document";
            e["mime"] = mime;
            e["size"] = Num(a, "size");
            e["width"] = Num(a, "width");
            e["height"] = Num(a, "height");
            if (Str(a, "filename") is { Length: > 0 } fn) e["file_name"] = fn;
            e["blob"] = Str(a, "id");     // the engine passes this back to "download"
            var caption = i == 0 ? text : Str(a, "caption");
            if (caption.Length > 0) e["caption"] = caption;
            if (i == 0) Decorate(e);
            Emit(e);
        }
    }

    // ---------------------------------------------------------------- commands

    private static string S(JsonObject? a, string k) => a?[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
    private static bool B(JsonObject? a, string k) => a?[k] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
    private static long L(JsonObject? a, string k) => a?[k] is JsonValue v && (v.TryGetValue<long>(out var l) || (v.TryGetValue<string>(out var s) && long.TryParse(s, out l))) ? l : 0;

    private static JsonElement Ok(JsonObject? data = null)
    {
        using var doc = JsonDocument.Parse((data ?? new JsonObject()).ToJsonString());
        return doc.RootElement.Clone();
    }

    private static long TimestampOf(string id)
    {
        var hash = id.IndexOf('#');
        return long.TryParse(hash >= 0 ? id[..hash] : id, out var ts) ? ts : 0;
    }

    public async Task<JsonElement> CallAsync(string command, JsonObject? args = null, TimeSpan? timeout = null)
    {
        switch (command)
        {
            case "send_text":
            {
                var chat = S(args, "chat");
                var (text, styles) = FromMarkup(S(args, "text"));
                var p = Target(chat, new JsonObject { ["message"] = text });
                if (styles.Count > 0) p["textStyles"] = styles;
                AddQuote(p, args);
                if (S(args, "link_url") is { Length: > 0 } url)
                {
                    p["previewUrl"] = url;
                    if (S(args, "link_title") is { Length: > 0 } t) p["previewTitle"] = t;
                    if (S(args, "link_desc") is { Length: > 0 } d) p["previewDescription"] = d;
                }
                var r = await RpcAsync("send", p, timeout).ConfigureAwait(false);
                return SentOk(r, chat, null);
            }
            case "send_media":
            {
                var chat = S(args, "chat");
                var (text, styles) = FromMarkup(S(args, "caption"));
                var path = S(args, "path");
                var p = Target(chat, new JsonObject { ["message"] = text, ["attachments"] = new JsonArray(path) });
                if (styles.Count > 0) p["textStyles"] = styles;
                if (S(args, "kind") == "voice") p["voiceNote"] = true;
                AddQuote(p, args);
                var r = await RpcAsync("send", p, timeout ?? TimeSpan.FromMinutes(15)).ConfigureAwait(false);
                return SentOk(r, chat, "file:" + path);
            }
            case "forward":
            {
                var chat = S(args, "chat");
                var blob = S(args, "blob");
                var p = Target(chat, new JsonObject { ["message"] = S(args, "text") });
                if (blob.Length > 0) p["attachments"] = new JsonArray(AttachmentPath(blob) ?? throw new WaBridgeException("The file to forward isn't on this PC."));
                var r = await RpcAsync("send", p, TimeSpan.FromMinutes(10)).ConfigureAwait(false);
                return SentOk(r, chat, null);
            }
            case "edit":
            {
                var chat = S(args, "chat");
                var (text, styles) = FromMarkup(S(args, "text"));
                var p = Target(chat, new JsonObject { ["message"] = text, ["editTimestamp"] = TimestampOf(S(args, "target")) });
                if (styles.Count > 0) p["textStyles"] = styles;
                var r = await RpcAsync("send", p).ConfigureAwait(false);
                return SentOk(r, chat, null);
            }
            case "revoke":
                await RpcAsync("remoteDelete", Target(S(args, "chat"), new JsonObject { ["targetTimestamp"] = TimestampOf(S(args, "target")) })).ConfigureAwait(false);
                return Ok();
            case "react":
            {
                var chat = S(args, "chat");
                var emoji = S(args, "emoji");
                var remove = emoji.Length == 0;
                if (remove) emoji = S(args, "old_emoji");
                if (emoji.Length == 0) return Ok();
                var author = B(args, "from_me") ? Address(_myJid) : Address(S(args, "sender").Length > 0 ? S(args, "sender") : chat);
                var p = Target(chat, new JsonObject
                {
                    ["emoji"] = emoji, ["targetAuthor"] = author, ["targetTimestamp"] = TimestampOf(S(args, "target")), ["remove"] = remove,
                });
                await RpcAsync("sendReaction", p).ConfigureAwait(false);
                return Ok();
            }
            case "mark_read":
            {
                var chat = S(args, "chat");
                var sender = S(args, "sender");
                var ids = new JsonArray();
                foreach (var n in args?["ids"]?.AsArray() ?? [])
                    if (n?.GetValue<string>() is { } id && TimestampOf(id) is var t and > 0) ids.Add(t);
                if (ids.Count == 0) return Ok();
                await RpcAsync("sendReceipt", new JsonObject
                {
                    ["recipient"] = Address(sender.Length > 0 ? sender : chat), ["targetTimestamps"] = ids, ["type"] = "read",
                }).ConfigureAwait(false);
                return Ok();
            }
            case "typing":
                await RpcAsync("sendTyping", Target(S(args, "chat"), new JsonObject { ["stop"] = !B(args, "on") })).ConfigureAwait(false);
                return Ok();
            case "set_name":
                await RpcAsync("updateProfile", new JsonObject { ["givenName"] = S(args, "name") }).ConfigureAwait(false);
                return Ok();
            case "set_about":
                await RpcAsync("updateProfile", new JsonObject { ["about"] = S(args, "text") }).ConfigureAwait(false);
                return Ok();
            case "set_photo":
                await RpcAsync("updateProfile", new JsonObject { ["avatar"] = S(args, "path") }).ConfigureAwait(false);
                return Ok();
            case "download":
            {
                var target = S(args, "path");
                var source = AttachmentPath(S(args, "blob"));
                if (source != null)
                {
                    File.Copy(source, target, overwrite: true);
                    return Ok(new JsonObject { ["path"] = target, ["size"] = new FileInfo(target).Length });
                }
                // Not kept by signal-cli (older than this link or cleaned up): ask for the bytes.
                var p = Target(S(args, "chat"), new JsonObject { ["id"] = S(args, "blob") });
                var r = await RpcAsync("getAttachment", p, TimeSpan.FromMinutes(5)).ConfigureAwait(false);
                var data = r.ValueKind == JsonValueKind.Object && r.TryGetProperty("data", out var d) ? d.GetString() : r.ValueKind == JsonValueKind.String ? r.GetString() : null;
                if (string.IsNullOrEmpty(data)) throw new WaBridgeException("This attachment is no longer available.");
                await File.WriteAllBytesAsync(target, Convert.FromBase64String(data)).ConfigureAwait(false);
                return Ok(new JsonObject { ["path"] = target, ["size"] = new FileInfo(target).Length });
            }
            case "groups":
            case "group_info":
            {
                var p = new JsonObject { ["detailed"] = true };
                if (command == "group_info") p["groupId"] = S(args, "jid").Replace("@g.us", "", StringComparison.Ordinal);
                var r = await RpcAsync("listGroups", p, TimeSpan.FromSeconds(90)).ConfigureAwait(false);
                var list = new JsonArray();
                foreach (var g in r.ValueKind == JsonValueKind.Array ? r.EnumerateArray() : [])
                {
                    if (g.TryGetProperty("isMember", out var member) && member.ValueKind == JsonValueKind.False) continue;
                    var admins = Arr(g, "admins").Select(a => UserJid(Str(a, "number"), Str(a, "uuid"))).ToHashSet();
                    var participants = new JsonArray();
                    foreach (var m in Arr(g, "members"))
                    {
                        var jid = UserJid(Str(m, "number"), Str(m, "uuid"));
                        if (jid.Length > 0) participants.Add(new JsonObject { ["jid"] = jid, ["admin"] = admins.Contains(jid) });
                    }
                    list.Add(new JsonObject { ["jid"] = GroupJid(Str(g, "id")), ["subject"] = Str(g, "name"), ["description"] = Str(g, "description"), ["participants"] = participants });
                }
                if (command == "groups") return Ok(new JsonObject { ["groups"] = list });
                return list.Count > 0 ? Ok(list[0]!.AsObject().DeepClone().AsObject()) : throw new WaBridgeException("That group isn't available.");
            }
            case "create_group":
            {
                var members = new JsonArray();
                foreach (var n in args?["participants"]?.AsArray() ?? []) if (n?.GetValue<string>() is { } j) members.Add(Address(j));
                var r = await RpcAsync("updateGroup", new JsonObject { ["name"] = S(args, "subject"), ["members"] = members }).ConfigureAwait(false);
                var gid = r.ValueKind == JsonValueKind.Object ? Str(r, "groupId") : "";
                if (gid.Length == 0) throw new WaBridgeException("Signal didn't return the new group.");
                return Ok(new JsonObject { ["jid"] = GroupJid(gid), ["subject"] = S(args, "subject"), ["participants"] = new JsonArray() });
            }
            case "set_subject":
                await RpcAsync("updateGroup", new JsonObject { ["groupId"] = S(args, "jid").Replace("@g.us", "", StringComparison.Ordinal), ["name"] = S(args, "subject") }).ConfigureAwait(false);
                return Ok();
            case "leave_group":
                await RpcAsync("quitGroup", new JsonObject { ["groupId"] = S(args, "jid").Replace("@g.us", "", StringComparison.Ordinal) }).ConfigureAwait(false);
                return Ok();
            case "block":
            case "unblock":
                await RpcAsync(command, Target(S(args, "jid"))).ConfigureAwait(false);
                return Ok();
            case "blocklist":
            {
                var r = await RpcAsync("listContacts", new JsonObject { ["blocked"] = true }).ConfigureAwait(false);
                var jids = new JsonArray();
                foreach (var c in r.ValueKind == JsonValueKind.Array ? r.EnumerateArray() : [])
                    if (UserJid(Str(c, "number"), Str(c, "uuid")) is { Length: > 0 } j) jids.Add(j);
                return Ok(new JsonObject { ["jids"] = jids });
            }
            case "avatar":
            {
                var jid = S(args, "jid");
                var p = jid.EndsWith("@g.us", StringComparison.Ordinal)
                    ? new JsonObject { ["groupId"] = jid[..^5] }
                    : jid == _myJid ? new JsonObject { ["profile"] = Address(jid) } : new JsonObject { ["contact"] = Address(jid) };
                try
                {
                    var r = await RpcAsync("getAvatar", p).ConfigureAwait(false);
                    var data = r.ValueKind == JsonValueKind.Object && r.TryGetProperty("data", out var d) ? d.GetString() : null;
                    if (string.IsNullOrEmpty(data)) return Ok(new JsonObject { ["none"] = true });
                    var bytes = Convert.FromBase64String(data);
                    var id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))[..16];
                    if (S(args, "known_id") == id) return Ok(new JsonObject { ["id"] = id, ["unchanged"] = true });
                    await File.WriteAllBytesAsync(S(args, "path"), bytes).ConfigureAwait(false);
                    return Ok(new JsonObject { ["id"] = id, ["path"] = S(args, "path") });
                }
                catch (WaBridgeException)
                {
                    return Ok(new JsonObject { ["none"] = true });
                }
            }
            case "logout":
                // A linked device can't unlink itself from the phone through signal-cli; the engine
                // deletes this PC's data, and the user removes "TeleSimple" under Linked devices.
                return Ok();
            // Local-only on Signal for linked devices (no app-state sync through signal-cli).
            case "presence" or "subscribe" or "pin" or "unpin" or "mute" or "unmute" or "archive" or "unarchive"
                or "mark_chat_read" or "delete_chat" or "clear_chat" or "delete_for_me" or "reconnect":
                return Ok();
            case "pair_phone":
                throw new WaBridgeException("Signal links with a QR code: scan it with Signal on your phone.");
            default:
                throw new WaBridgeException(Unsupported);
        }
    }

    private static void AddQuote(JsonObject p, JsonObject? args)
    {
        var reply = S(args, "reply_to");
        if (reply.Length == 0) return;
        p["quoteTimestamp"] = TimestampOf(reply);
        if (S(args, "reply_sender") is { Length: > 0 } rs) p["quoteAuthor"] = Address(rs);
        if (S(args, "reply_text") is { Length: > 0 } rt) p["quoteMessage"] = rt;
    }

    private JsonElement SentOk(JsonElement r, string chat, string? blob)
    {
        var ts = r.ValueKind == JsonValueKind.Object ? Num(r, "timestamp") : 0;
        if (ts == 0) throw new WaBridgeException("Signal didn't confirm the message.");
        Remember(ts, chat);
        var data = new JsonObject { ["message_id"] = ts.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        if (blob != null) data["blob"] = blob;
        return Ok(data);
    }

    /// <summary>Where signal-cli saved an attachment (or the local file we sent).</summary>
    private string? AttachmentPath(string blob)
    {
        if (blob.StartsWith("file:", StringComparison.Ordinal)) return File.Exists(blob[5..]) ? blob[5..] : null;
        if (blob.Length == 0 || blob.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        var path = Path.Combine(_dataDir, "attachments", blob);
        return File.Exists(path) ? path : null;
    }
}
