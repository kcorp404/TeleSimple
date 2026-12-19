using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TdLib;
using TeleSimple.Core.Diagnostics;
using TeleSimple.Core.Telegram;

namespace TeleSimple.Core.WhatsApp;

/// <summary>
/// Daily-use robustness: connection supervision, calm status banner, ordered sending, older
/// history on demand, link previews and media metadata for what we send, mention names,
/// delivered ticks, LID/phone chat merging and coalesced unread counters.
/// </summary>
public sealed partial class WaSession
{
    // ---------------------------------------------------------------- status banner

    /// <summary>A persistent connection problem worth telling the user about (null = none).</summary>
    public string? Banner { get; private set; }
    /// <summary>True when the banner's problem can be fixed by reconnecting here.</summary>
    public bool BannerCanReconnect { get; private set; }
    /// <summary>Raised (bridge thread) when <see cref="Banner"/> changes.</summary>
    public event Action<WaSession>? BannerChanged;

    private void SetBanner(string? text, bool canReconnect = false)
    {
        if (Banner == text && BannerCanReconnect == canReconnect) return;
        Banner = text;
        BannerCanReconnect = canReconnect;
        try { BannerChanged?.Invoke(this); } catch (Exception ex) { Log.Error("wa", "Banner handler failed", ex); }
    }

    /// <summary>Reconnects now (after "connected elsewhere", a network change, or the user asking).</summary>
    public void Reconnect()
    {
        if (_closing) return;
        _replaced = false;
        SetBanner(null);
        Publish(new TdApi.Update.UpdateConnectionState { State = new TdApi.ConnectionState.ConnectionStateConnecting() });
        if (_bridge.IsRunning) _bridge.Post("reconnect");
        else RestartBridge();
    }

    // ---------------------------------------------------------------- bridge supervision

    private volatile bool _connected;
    private volatile bool _replaced;
    private bool _wantOnline;
    private readonly List<DateTimeOffset> _restarts = [];

    /// <summary>The bridge died on its own: restart it with backoff instead of failing the account.</summary>
    private void OnBridgeCrashed()
    {
        _connected = false;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        lock (_restarts)
        {
            _restarts.RemoveAll(t => now - t > TimeSpan.FromMinutes(10));
            _restarts.Add(now);
            if (_restarts.Count > 5)
            {
                PublishAuth(new AuthSnapshot(AuthStage.Failed)
                {
                    FailureMessage = "The WhatsApp connection keeps stopping. Restart TeleSimple; if it continues, reset local data for this account and link it again.",
                });
                return;
            }
        }
        var delay = TimeSpan.FromSeconds(Math.Min(30, 2 << Math.Min(4, _restarts.Count)));
        Log.Warn("wa", $"Bridge stopped unexpectedly; restarting in {delay.TotalSeconds:0} s");
        Publish(new TdApi.Update.UpdateConnectionState { State = new TdApi.ConnectionState.ConnectionStateConnecting() });
        _ = Task.Delay(delay).ContinueWith(_ => RestartBridge(), TaskScheduler.Default);
    }

    private void RestartBridge()
    {
        if (_closing) return;
        try
        {
            _bridge.Start(SessionPath, AcceptLanguage());
        }
        catch (Exception ex) when (ex is FileNotFoundException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log.Error("wa", "Bridge could not restart", ex);
            PublishAuth(new AuthSnapshot(AuthStage.Failed) { FailureMessage = ex.Message });
        }
    }

    private void OnConnectedDaily()
    {
        _connected = true;
        _replaced = false;
        SetBanner(null);
        // WhatsApp only sends typing/presence to clients that announce themselves available.
        if (_wantOnline) _bridge.Post("presence", new JsonObject { ["available"] = true });
    }

    private void OnConnectionProblem(string kind, JsonElement e)
    {
        switch (kind)
        {
            case "replaced":
                // Another client with these keys took over; don't fight it in a reconnect loop.
                _replaced = true;
                _connected = false;
                SetBanner("WhatsApp disconnected this PC because the same link is active elsewhere.", canReconnect: true);
                break;
            case "banned":
                _connected = false;
                SetBanner("WhatsApp has temporarily restricted this account. Use the phone app until it's lifted.");
                Log.Warn("wa", "Temporary ban reported");
                break;
            case "outdated":
                SetBanner("WhatsApp reports this client version as outdated. Update TeleSimple to keep this account working.");
                break;
        }
        _ = e;
    }

    // ---------------------------------------------------------------- coalesced unread counters

    private Timer? _countsTimer;
    private int _countsPending;

    /// <summary>History sync can touch hundreds of chats a second; recompute totals at most every 150 ms.</summary>
    private void PublishUnreadCountsSoon()
    {
        if (Interlocked.Exchange(ref _countsPending, 1) == 1) return;
        _countsTimer ??= new Timer(_ =>
        {
            Interlocked.Exchange(ref _countsPending, 0);
            if (!_closing) PublishUnreadCountsNow();
        }, null, Timeout.Infinite, Timeout.Infinite);
        _countsTimer.Change(150, Timeout.Infinite);
    }

    // ---------------------------------------------------------------- ordered sending

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sendQueues = new(StringComparer.Ordinal);

    /// <summary>Messages to one chat go out one at a time, in the order they were written.</summary>
    private async Task InOrder(string jid, Func<Task> send)
    {
        var gate = _sendQueues.GetOrAdd(jid, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync().ConfigureAwait(false);
        try { await send().ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    // ---------------------------------------------------------------- older history from the phone

    /// <summary>Raised when the phone delivered older messages for a chat (chat id).</summary>
    public event Action<long>? OlderHistoryArrived;

    private readonly ConcurrentDictionary<string, TaskCompletionSource<int>> _historyWaiters = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _historyAsked = new(StringComparer.Ordinal);
    private DateTimeOffset _lastHistoryRequest;

    /// <summary>
    /// The local archive ran out while scrolling up: ask the phone for older messages (it must be
    /// online). Rate-limited per chat and overall, never repeated once the phone says there's nothing.
    /// </summary>
    private void RequestOlderHistory(string jid)
    {
        // Signal never shares history with a linked device: only what arrives after linking exists.
        if (!_connected || _closing || jid == "status@broadcast" || _platform == Accounts.Platform.Signal) return;
        var c = _store.GetChat(jid);
        if (c == null || c.HistoryExhausted) return;
        var now = DateTimeOffset.UtcNow;
        if (_historyAsked.TryGetValue(jid, out var asked) && now - asked < TimeSpan.FromSeconds(45)) return;
        if (now - _lastHistoryRequest < TimeSpan.FromSeconds(4)) return;
        var oldest = _store.Scan(jid).FirstOrDefault(m => m.WaId.Length > 0 && !m.WaId.StartsWith("call:", StringComparison.Ordinal) && m.Status == WaSendStatus.Sent);
        if (oldest == null) return;
        _historyAsked[jid] = now;
        _lastHistoryRequest = now;
        var waiter = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _historyWaiters[jid] = waiter;
        _ = Task.Run(async () =>
        {
            try
            {
                await _bridge.CallAsync("fetch_history", new JsonObject
                {
                    ["chat"] = jid, ["oldest_id"] = oldest.WaId, ["from_me"] = oldest.FromMe, ["ts_ms"] = oldest.Ts * 1000, ["count"] = 50,
                }).ConfigureAwait(false);
                var done = await Task.WhenAny(waiter.Task, Task.Delay(TimeSpan.FromSeconds(40))).ConfigureAwait(false);
                if (done != waiter.Task) { Log.Debug("wa", "Older history: no answer from the phone"); return; }
                var added = await waiter.Task.ConfigureAwait(false);
                if (added == 0)
                {
                    lock (_store.Gate) c.HistoryExhausted = true;
                    _store.MarkChatsDirty();
                }
                else OlderHistoryArrived?.Invoke(ChatIdFor(jid));
            }
            catch (WaBridgeException ex)
            {
                Log.Debug("wa", $"Older history request failed: {ex.Message}");
            }
            finally
            {
                _historyWaiters.TryRemove(jid, out _);
            }
        });
    }

    private void CompleteHistoryWaiter(string jid, int added)
    {
        if (_historyWaiters.TryGetValue(jid, out var w)) w.TrySetResult(added);
    }

    // ---------------------------------------------------------------- LID ⇄ phone number

    /// <summary>
    /// Records a LID → phone-number mapping and folds a chat that was created under the LID into
    /// the phone-number chat, so one person is one chat.
    /// </summary>
    private void Alias(string lid, string pn)
    {
        lid = NormalizeJid(lid);
        pn = NormalizeJid(pn);
        if (lid.Length == 0 || pn.Length == 0 || lid == pn) return;
        _store.SetAlias(lid, pn);
        if (_store.GetChat(lid) is not { } old)
        {
            ReconcilePendingReactions(lid, pn);
            return;
        }
        var oldChatId = ChatIdOf(lid);
        var list = ListOf(old);
        var existed = _store.GetChat(pn) != null;
        var moved = _store.Merge(lid, pn);
        ReconcilePendingReactions(lid, pn);
        Publish(new TdApi.Update.UpdateChatPosition { ChatId = oldChatId, Position = new TdApi.ChatPosition { List = list, Order = 0 } });
        if (moved.Length > 0) Publish(new TdApi.Update.UpdateDeleteMessages { ChatId = oldChatId, MessageIds = moved, IsPermanent = true, FromCache = false });
        if (_store.GetChat(pn) is { } merged)
        {
            if (!existed || Cache.GetChat(ChatIdFor(pn)) == null) PublishChat(merged);
            else
            {
                PublishLastMessage(merged);
                PublishReadInbox(merged);
                PublishPositions(merged);
                Publish(new TdApi.Update.UpdateChatNotificationSettings { ChatId = ChatIdFor(pn), NotificationSettings = NotificationSettingsOf(merged) });
            }
        }
        RefreshUser(pn);
        foreach (var message in _store.All(pn).Where(m => m.Reactions != null))
            Publish(new TdApi.Update.UpdateMessageInteractionInfo { ChatId = ChatIdFor(pn), MessageId = message.Id, InteractionInfo = InteractionOf(message) });
        PublishUnreadCountsSoon();
        Log.Info("wa", "Merged a chat that WhatsApp addressed by its private id");
    }

    // ---------------------------------------------------------------- delivered ticks

    /// <summary>Newest own message in a chat that reached the other device (for grey double ticks).</summary>
    public long LastDeliveredOf(long chatId) => JidOfChat(chatId) is { } jid && _store.GetChat(jid) is { } c ? c.LastDelivered : 0;

    private void OnDelivered(WaChat c, List<WaMessage> messages)
    {
        var max = messages.Where(m => m.FromMe).Select(m => m.Id).DefaultIfEmpty(0).Max();
        if (max <= c.LastDelivered) return;
        lock (_store.Gate) c.LastDelivered = max;
        _store.MarkChatsDirty();
        // Re-announcing the read position makes open views refresh their ticks.
        Publish(new TdApi.Update.UpdateChatReadOutbox { ChatId = ChatIdFor(c.Jid), LastReadOutboxMessageId = c.LastReadOutbox });
    }

    // ---------------------------------------------------------------- mentions

    [GeneratedRegex(@"@(\d{5,})")]
    private static partial Regex MentionToken();

    /// <summary>"@15551234567" in WhatsApp text → "@Name" with a clickable mention entity.</summary>
    private TdApi.FormattedText WithMentions(string raw, List<string>? mentions)
    {
        if (mentions is not { Count: > 0 } || raw.IndexOf('@') < 0) return WaFormatting.FromWhatsApp(raw);
        var byUser = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var m in mentions)
        {
            var jid = NormalizeJid(m);
            var at = jid.IndexOf('@');
            if (at > 0) byUser[jid[..at]] = jid;
        }
        var resolved = new List<(string Label, long UserId)>();
        var text = MentionToken().Replace(raw, match =>
        {
            if (!byUser.TryGetValue(match.Groups[1].Value, out var jid)) return match.Value;
            var person = J(jid);
            var name = person == _myJid ? (_store.Profile.Name.Length > 0 ? _store.Profile.Name : "You") : DisplayNameOf(person);
            var label = "@" + name;
            resolved.Add((label, person == _myJid ? MyUserId : EnsureUser(person)));
            return label;
        });
        var ft = WaFormatting.FromWhatsApp(text);
        if (resolved.Count == 0) return ft;
        var entities = ft.Entities.ToList();
        var from = 0;
        foreach (var (label, userId) in resolved)
        {
            var i = ft.Text.IndexOf(label, from, StringComparison.Ordinal);
            if (i < 0) continue;
            entities.Add(new TdApi.TextEntity { Offset = i, Length = label.Length, Type = new TdApi.TextEntityType.TextEntityTypeMentionName { UserId = userId } });
            from = i + label.Length;
        }
        ft.Entities = entities.OrderBy(e => e.Offset).ThenByDescending(e => e.Length).ToArray();
        return ft;
    }

    /// <summary>Whether a message tags the user or replies to them (these notify even in muted groups).</summary>
    private bool IsForMe(WaMessage m)
    {
        if (m.FromMe || _myJid.Length == 0) return false;
        if (m.Mentions?.Any(x => J(x) == _myJid) == true) return true;
        return m.ReplySender != null && J(m.ReplySender) == _myJid;
    }

    // ---------------------------------------------------------------- notification pacing

    /// <summary>One notification per chat, then quiet for 10 minutes until the chat is read.</summary>
    public bool QuietRepeatNotifications { get; set; }
    private readonly ConcurrentDictionary<long, DateTimeOffset> _lastNotified = new();

    private bool ShouldNotify(WaChat c, WaMessage m, long chatId)
    {
        var forMe = IsForMe(m);
        if (MuteForSeconds(c) > 0 && !(c.IsGroup && forMe)) return false;
        if (_scopeMuted[c.IsGroup ? "group" : "private"] && !forMe) return false;
        if (m.Ts < DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 600) return false; // offline backlog
        if (QuietRepeatNotifications && !forMe && _lastNotified.TryGetValue(chatId, out var last)
            && DateTimeOffset.UtcNow - last < TimeSpan.FromMinutes(10)) return false;
        _lastNotified[chatId] = DateTimeOffset.UtcNow;
        return true;
    }

    // ---------------------------------------------------------------- media metadata for sending

    /// <summary>Set by the app: reads an image's pixel size and makes a small JPEG preview (WPF imaging).</summary>
    public static Func<string, (int Width, int Height, byte[]? Jpeg)>? ImageProbe { get; set; }
    /// <summary>Set by the app: turns downloaded image bytes into a small JPEG preview.</summary>
    public static Func<byte[], byte[]?>? ThumbnailFromBytes { get; set; }

    private static void ProbeImage(WaMessage m, string path, out string? thumb)
    {
        thumb = null;
        if (ImageProbe == null) return;
        try
        {
            var (w, h, jpeg) = ImageProbe(path);
            if (w > 0 && h > 0) { m.Width = w; m.Height = h; }
            if (jpeg is { Length: > 0 }) thumb = Convert.ToBase64String(jpeg);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Debug("wa", $"Image probe failed: {ex.GetType().Name}");
        }
    }

    /// <summary>TDLib 5-bit packed waveform → WhatsApp's 64 samples of 0–100.</summary>
    public static string? UnpackWaveform(byte[]? packed)
    {
        if (packed is not { Length: > 0 }) return null;
        var count = packed.Length * 8 / 5;
        if (count == 0) return null;
        var values = new int[count];
        for (var i = 0; i < count; i++)
        {
            var bit = i * 5;
            int v = packed[bit / 8] >> (bit % 8);
            if (bit % 8 > 3 && bit / 8 + 1 < packed.Length) v |= packed[bit / 8 + 1] << (8 - bit % 8);
            values[i] = v & 31;
        }
        // Resample to WhatsApp's 64 samples (peak per bucket), scaled 0–100.
        var bytes = new byte[64];
        for (var i = 0; i < 64; i++)
        {
            var from = i * count / 64;
            var to = Math.Max(from + 1, (i + 1) * count / 64);
            var max = 0;
            for (var j = from; j < to && j < count; j++) max = Math.Max(max, values[j]);
            bytes[i] = (byte)(max * 100 / 31);
        }
        return Convert.ToBase64String(bytes);
    }

    // ---------------------------------------------------------------- link previews

    private static readonly HttpClient PreviewHttp = CreatePreviewHttp();

    private static HttpClient CreatePreviewHttp()
    {
        var http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 4,
            ConnectTimeout = TimeSpan.FromSeconds(4),
            AutomaticDecompression = System.Net.DecompressionMethods.All,
        }) { Timeout = TimeSpan.FromSeconds(6) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        http.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/xhtml+xml");
        return http;
    }

    [GeneratedRegex(@"https?://[^\s<>""]+", RegexOptions.IgnoreCase)]
    private static partial Regex FirstUrl();
    [GeneratedRegex(@"<meta\s+[^>]*?(?:property|name)\s*=\s*[""'](?<k>og:title|og:description|og:image|twitter:title|twitter:description|twitter:image|description)[""'][^>]*?content\s*=\s*[""'](?<v>[^""']*)[""'][^>]*>|<meta\s+[^>]*?content\s*=\s*[""'](?<v>[^""']*)[""'][^>]*?(?:property|name)\s*=\s*[""'](?<k>og:title|og:description|og:image|twitter:title|twitter:description|twitter:image|description)[""'][^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex MetaTag();
    [GeneratedRegex(@"<title[^>]*>(?<t>[^<]{1,300})</title>", RegexOptions.IgnoreCase)]
    private static partial Regex TitleTag();

    /// <summary>
    /// Builds the preview WhatsApp Web would attach for the first link in a message: fetched from
    /// this PC (only public http/https pages, size- and time-limited), never through a third party.
    /// </summary>
    internal static async Task<(string Url, string? Title, string? Description, byte[]? Thumb)?> FetchLinkPreviewAsync(string text, CancellationToken ct)
    {
        var match = FirstUrl().Match(text);
        if (!match.Success) return null;
        var url = match.Value.TrimEnd('.', ',', ')', '!', '?', ';', ':', '\'', '"');
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || IsPrivateHost(uri)) return null;
        try
        {
            using var resp = await PreviewHttp.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode || resp.Content.Headers.ContentType?.MediaType is not ("text/html" or "application/xhtml+xml")) return null;
            if (resp.RequestMessage?.RequestUri is { } final && IsPrivateHost(final)) return null;
            var html = await ReadLimitedAsync(resp.Content, 512 * 1024, ct).ConfigureAwait(false);
            string? title = null, desc = null, image = null;
            foreach (Match m in MetaTag().Matches(html))
            {
                var k = m.Groups["k"].Value.ToLowerInvariant();
                var v = System.Net.WebUtility.HtmlDecode(m.Groups["v"].Value).Trim();
                if (v.Length == 0) continue;
                if (k.EndsWith("title", StringComparison.Ordinal)) title ??= v;
                else if (k.EndsWith("description", StringComparison.Ordinal)) desc ??= v;
                else if (k.EndsWith("image", StringComparison.Ordinal)) image ??= v;
            }
            title ??= TitleTag().Match(html) is { Success: true } t ? System.Net.WebUtility.HtmlDecode(t.Groups["t"].Value).Trim() : null;
            if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(desc)) return null;
            byte[]? thumb = null;
            if (image != null && ThumbnailFromBytes != null && Uri.TryCreate(uri, image, out var img) && img.Scheme is "http" or "https" && !IsPrivateHost(img))
            {
                try
                {
                    using var ir = await PreviewHttp.GetAsync(img, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    if (ir.IsSuccessStatusCode && ir.Content.Headers.ContentType?.MediaType?.StartsWith("image/", StringComparison.Ordinal) == true)
                    {
                        var bytes = await ReadLimitedBytesAsync(ir.Content, 2 * 1024 * 1024, ct).ConfigureAwait(false);
                        if (bytes != null) thumb = ThumbnailFromBytes(bytes);
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException) { }
            }
            return (url, Trim(title, 200), Trim(desc, 300), thumb);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? Trim(string? s, int max) => string.IsNullOrWhiteSpace(s) ? null : s.Length <= max ? s : TextTools.TruncateSafe(s, max) + "…";

    /// <summary>Don't let a link make this PC fetch something on the local network.</summary>
    private static bool IsPrivateHost(Uri uri)
    {
        var host = uri.IdnHost;
        if (host is "localhost" || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".lan", StringComparison.OrdinalIgnoreCase)) return true;
        if (!System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var ip)) return !host.Contains('.');
        if (System.Net.IPAddress.IsLoopback(ip) || ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal) return true;
        var b = ip.MapToIPv4().GetAddressBytes();
        return ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
               (b[0] == 10 || b[0] == 127 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) || b[0] == 0);
    }

    private static async Task<string> ReadLimitedAsync(HttpContent content, int max, CancellationToken ct)
    {
        var bytes = await ReadLimitedBytesAsync(content, max, ct, truncate: true).ConfigureAwait(false) ?? [];
        return System.Text.Encoding.UTF8.GetString(bytes);
    }

    private static async Task<byte[]?> ReadLimitedBytesAsync(HttpContent content, int max, CancellationToken ct, bool truncate = false)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int n;
        while ((n = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + n > max)
            {
                if (!truncate) return null;
                ms.Write(buffer, 0, (int)(max - ms.Length));
                break;
            }
            ms.Write(buffer, 0, n);
        }
        return ms.ToArray();
    }
}
