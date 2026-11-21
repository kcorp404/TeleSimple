using TdLib;
using TeleSimple.Core.Accounts;
using TeleSimple.Core.Storage;
using TeleSimple.Core.WhatsApp;

namespace TeleSimple.Tests;

public sealed class WaFormattingTests
{
    private static TdApi.TextEntity E(int offset, int length, TdApi.TextEntityType type) => new() { Offset = offset, Length = length, Type = type };

    [Fact]
    public void Entities_become_whatsapp_markup()
    {
        var text = new TdApi.FormattedText
        {
            Text = "bold italic strike code",
            Entities =
            [
                E(0, 4, new TdApi.TextEntityType.TextEntityTypeBold()),
                E(5, 6, new TdApi.TextEntityType.TextEntityTypeItalic()),
                E(12, 6, new TdApi.TextEntityType.TextEntityTypeStrikethrough()),
                E(19, 4, new TdApi.TextEntityType.TextEntityTypeCode()),
            ],
        };
        Assert.Equal("*bold* _italic_ ~strike~ `code`", WaFormatting.ToWhatsApp(text));
    }

    [Fact]
    public void Nested_entities_close_inside_out()
    {
        var text = new TdApi.FormattedText
        {
            Text = "both",
            Entities = [E(0, 4, new TdApi.TextEntityType.TextEntityTypeBold()), E(0, 4, new TdApi.TextEntityType.TextEntityTypeItalic())],
        };
        var markup = WaFormatting.ToWhatsApp(text);
        Assert.True(markup is "*_both_*" or "_*both*_", markup);
        var back = WaFormatting.FromWhatsApp(markup);
        Assert.Equal("both", back.Text);
        Assert.Contains(back.Entities, e => e.Type is TdApi.TextEntityType.TextEntityTypeBold && e.Offset == 0 && e.Length == 4);
        Assert.Contains(back.Entities, e => e.Type is TdApi.TextEntityType.TextEntityTypeItalic && e.Offset == 0 && e.Length == 4);
    }

    [Fact]
    public void Text_links_keep_their_url()
    {
        var text = new TdApi.FormattedText { Text = "docs", Entities = [E(0, 4, new TdApi.TextEntityType.TextEntityTypeTextUrl { Url = "https://example.com" })] };
        Assert.Equal("docs (https://example.com)", WaFormatting.ToWhatsApp(text));
    }

    [Fact]
    public void Markup_is_parsed_with_correct_offsets()
    {
        var t = WaFormatting.FromWhatsApp("say *hi* to _you_ and ~that~");
        Assert.Equal("say hi to you and that", t.Text);
        Assert.Contains(t.Entities, e => e.Type is TdApi.TextEntityType.TextEntityTypeBold && e.Offset == 4 && e.Length == 2);
        Assert.Contains(t.Entities, e => e.Type is TdApi.TextEntityType.TextEntityTypeItalic && e.Offset == 10 && e.Length == 3);
        Assert.Contains(t.Entities, e => e.Type is TdApi.TextEntityType.TextEntityTypeStrikethrough && e.Offset == 18 && e.Length == 4);
    }

    [Fact]
    public void Markers_inside_words_and_code_stay_literal()
    {
        var t = WaFormatting.FromWhatsApp("snake_case_name and `*not bold*`");
        Assert.Equal("snake_case_name and *not bold*", t.Text);
        Assert.DoesNotContain(t.Entities, e => e.Type is TdApi.TextEntityType.TextEntityTypeBold or TdApi.TextEntityType.TextEntityTypeItalic);
        Assert.Contains(t.Entities, e => e.Type is TdApi.TextEntityType.TextEntityTypeCode && e.Offset == 20 && e.Length == 10);
    }

    [Fact]
    public void Monospace_blocks_and_urls()
    {
        var t = WaFormatting.FromWhatsApp("```a *b*``` see https://example.com/x.");
        Assert.Equal("a *b* see https://example.com/x.", t.Text);
        Assert.Contains(t.Entities, e => e.Type is TdApi.TextEntityType.TextEntityTypePre && e.Offset == 0 && e.Length == 5);
        Assert.Contains(t.Entities, e => e.Type is TdApi.TextEntityType.TextEntityTypeUrl && t.Text.Substring(e.Offset, e.Length) == "https://example.com/x");
    }

    [Fact]
    public void Plain_text_round_trips_unchanged()
    {
        const string s = "2 * 3 = 6, and 5_000 people ~ roughly";
        Assert.Equal(s, WaFormatting.FromWhatsApp(s).Text);
        Assert.Equal(s, WaFormatting.ToWhatsApp(new TdApi.FormattedText { Text = s, Entities = [] }));
    }
}

public sealed class WaStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "telesimple-wa-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static WaMessage Msg(string id, long ts, bool fromMe = false) => new() { WaId = id, Ts = ts, FromMe = fromMe, Kind = "text", Text = id };

    [Fact]
    public void Ids_are_time_ordered_and_unique()
    {
        var store = new WaStore(_dir);
        var a = store.Add("1@s.whatsapp.net", Msg("A", 100), out _);
        var b = store.Add("1@s.whatsapp.net", Msg("B", 100), out _);
        var c = store.Add("1@s.whatsapp.net", Msg("C", 50), out _);
        Assert.NotEqual(a.Id, b.Id);
        Assert.True(c.Id < a.Id && a.Id < b.Id);
        store.Add("1@s.whatsapp.net", Msg("A", 100), out var added);
        Assert.False(added);
    }

    [Fact]
    public void History_follows_tdlib_paging()
    {
        var store = new WaStore(_dir);
        const string jid = "2@s.whatsapp.net";
        var ids = Enumerable.Range(1, 10).Select(i => store.Add(jid, Msg("m" + i, i * 10), out _).Id).ToList();
        var newest = store.History(jid, 0, 0, 3);
        Assert.Equal(new[] { ids[9], ids[8], ids[7] }, newest.Select(m => m.Id));
        var older = store.History(jid, ids[7], 0, 3); // from_message_id included with offset 0
        Assert.Equal(new[] { ids[7], ids[6], ids[5] }, older.Select(m => m.Id));
        var around = store.History(jid, ids[4], -2, 5); // two newer, then older
        Assert.Equal(new[] { ids[6], ids[5], ids[4], ids[3], ids[2] }, around.Select(m => m.Id));
    }

    [Fact]
    public void Messages_survive_reload_with_last_write_winning()
    {
        const string jid = "3@g.us";
        long id;
        {
            var store = new WaStore(_dir);
            var m = store.Add(jid, Msg("X", 1000), out _);
            id = m.Id;
            m.Text = "edited";
            store.Update(jid, m);
            store.Add(jid, Msg("Y", 2000), out _);
            store.Delete(jid, store.GetByWaId(jid, "Y")!.Id);
            store.GetOrAddChat(jid, out _).Name = "Family";
            store.MarkChatsDirty();
            store.Dispose();
        }
        var again = new WaStore(_dir);
        Assert.Equal("edited", again.Get(jid, id)?.Text);
        Assert.Null(again.GetByWaId(jid, "Y"));
        Assert.Equal("Family", again.GetChat(jid)?.Name);
    }
}

public sealed class WaStoreContactTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "telesimple-wa-contacts-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Fact]
    public void Phone_contact_names_aliases_and_avatars_persist()
    {
        {
            var store = new WaStore(_dir);
            Assert.True(store.SetContactName("4479@s.whatsapp.net", "Mum"));
            Assert.False(store.SetContactName("4479@s.whatsapp.net", "Mum"));
            Assert.True(store.SetAlias("123@lid", "4479@s.whatsapp.net"));
            store.SetAvatar("4479@s.whatsapp.net", new WaAvatar { None = true, CheckedAt = 42 });
            store.Dispose();
        }
        var again = new WaStore(_dir);
        Assert.Equal("Mum", again.GetContactName("4479@s.whatsapp.net"));
        Assert.Equal("4479@s.whatsapp.net", again.GetAlias("123@lid"));
        Assert.True(again.GetAvatar("4479@s.whatsapp.net")?.None);
        Assert.True(again.SetContactName("4479@s.whatsapp.net", null));
        Assert.Null(again.GetContactName("4479@s.whatsapp.net"));
    }

    [Fact]
    public void Poll_and_call_fields_round_trip()
    {
        const string jid = "9@s.whatsapp.net";
        long pollId, callId;
        {
            var store = new WaStore(_dir);
            pollId = store.Add(jid, new WaMessage { WaId = "P", Ts = 10, Kind = "poll", Text = "Lunch?", PollOptions = ["Yes", "No"], PollSecret = "c2VjcmV0" }, out _).Id;
            var poll = store.Get(jid, pollId)!;
            poll.PollResults = new() { ["Yes"] = ["a@s.whatsapp.net"] };
            store.Update(jid, poll);
            callId = store.Add(jid, new WaMessage { WaId = "call:1", Ts = 20, Kind = "call", CallVideo = true, CallResult = "missed" }, out _).Id;
            store.Dispose();
        }
        var again = new WaStore(_dir);
        var p = again.Get(jid, pollId)!;
        Assert.Equal(["Yes", "No"], p.PollOptions);
        Assert.Single(p.PollResults!["Yes"]);
        var c = again.Get(jid, callId)!;
        Assert.True(c.CallVideo);
        Assert.Equal("missed", c.CallResult);
    }
}

public sealed class WaSessionHelperTests
{
    [Fact]
    public void Jids_normalise_devices_and_case()
    {
        Assert.Equal("4479@s.whatsapp.net", WaSession.NormalizeJid("4479:12@S.WhatsApp.Net"));
        Assert.Equal("123@lid", WaSession.NormalizeJid("123:3@lid"));
        Assert.Equal("", WaSession.NormalizeJid(null));
    }

    [Fact]
    public void Ids_are_stable_positive_and_groups_negative()
    {
        var u = WaSession.IdOf("4479@s.whatsapp.net");
        Assert.True(u > 0 && u < (1L << 53));
        Assert.Equal(u, WaSession.IdOf("4479@s.whatsapp.net"));
        Assert.Equal(u, WaSession.ChatIdOf("4479@s.whatsapp.net"));
        Assert.True(WaSession.ChatIdOf("1203@g.us") < 0);
    }

    [Fact]
    public void Waveform_packs_to_five_bits()
    {
        var samples = new byte[64];
        for (var i = 0; i < 64; i++) samples[i] = (byte)(i % 2 == 0 ? 100 : 0);
        var packed = WaSession.PackWaveform(Convert.ToBase64String(samples));
        Assert.Equal(40, packed.Length); // 64 * 5 bits
        Assert.Equal(31, packed[0] & 31); // first sample full height
    }

    [Fact]
    public void Account_platform_defaults_to_telegram_for_old_files()
    {
        var dir = Path.Combine(Path.GetTempPath(), "telesimple-acc-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(dir);
            File.WriteAllText(paths.AccountsFile, "[{\"Slot\":0,\"UserId\":5,\"DisplayName\":\"K\",\"IsAuthorized\":true}]");
            var reg = new AccountRegistry(paths);
            Assert.Equal(Platform.Telegram, reg.Get(0).Platform);
            var wa = reg.AddSlot(Platform.WhatsApp);
            Assert.Equal(Platform.WhatsApp, new AccountRegistry(paths).Get(wa.Slot).Platform);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }
}

public sealed class WaStoreDailyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "telesimple-wa-daily-" + Guid.NewGuid().ToString("N"));
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static WaMessage Msg(string id, long ts) => new() { WaId = id, Ts = ts, Kind = "text", Text = "secret " + id };

    [Fact]
    public void Sealed_history_is_unreadable_on_disk_and_survives_reload()
    {
        const string jid = "1@s.whatsapp.net";
        var store = new WaStore(_dir, Key);
        store.Add(jid, Msg("A", 100), out _);
        store.GetOrAddChat(jid, out _).Name = "Alice";
        store.MarkChatsDirty();
        store.Dispose();
        foreach (var f in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories))
            Assert.DoesNotContain("secret", File.ReadAllText(f));
        var again = new WaStore(_dir, Key);
        Assert.Equal("secret A", again.GetByWaId(jid, "A")?.Text);
        Assert.Equal("Alice", again.GetChat(jid)?.Name);
    }

    [Fact]
    public void Plaintext_history_is_migrated_when_a_key_appears()
    {
        const string jid = "2@s.whatsapp.net";
        var plain = new WaStore(_dir);
        plain.Add(jid, Msg("B", 200), out _);
        plain.GetOrAddChat(jid, out _).Name = "Bob";
        plain.MarkChatsDirty();
        plain.Dispose();
        var sealedStore = new WaStore(_dir, Key);
        sealedStore.SealExisting();
        Assert.Equal("secret B", sealedStore.GetByWaId(jid, "B")?.Text);
        foreach (var f in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories))
            Assert.DoesNotContain("secret", File.ReadAllText(f));
        Assert.Equal("Bob", new WaStore(_dir, Key).GetChat(jid)?.Name);
    }

    [Fact]
    public void Updates_to_objects_held_across_eviction_stay_consistent()
    {
        var store = new WaStore(_dir, Key);
        var held = store.Add("held@s.whatsapp.net", Msg("H", 10), out _);
        // Touch enough other chats to evict the first one from memory.
        for (var i = 0; i < WaStore.MaxCachedChats + 2; i++) store.Add($"{i}@s.whatsapp.net", Msg("x" + i, 10), out _);
        held.Text = "changed";
        held.WaId = "H2";
        store.Update("held@s.whatsapp.net", held);
        Assert.Equal("changed", store.Get("held@s.whatsapp.net", held.Id)?.Text);
        Assert.Same(store.Get("held@s.whatsapp.net", held.Id), store.GetByWaId("held@s.whatsapp.net", "H2"));
        Assert.Null(store.GetByWaId("held@s.whatsapp.net", "H"));
    }

    [Fact]
    public void Lid_chat_merges_into_phone_number_chat()
    {
        var store = new WaStore(_dir, Key);
        const string lid = "999@lid", pn = "4479@s.whatsapp.net";
        store.Add(lid, Msg("L1", 100), out _);
        store.Add(lid, Msg("Dup", 150), out _);
        store.Add(pn, Msg("Dup", 150), out _);
        store.Add(pn, Msg("P1", 200), out _);
        var c = store.GetOrAddChat(lid, out _);
        c.Unread = 2;
        var moved = store.Merge(lid, pn);
        Assert.Equal(2, moved.Length);
        Assert.Null(store.GetChat(lid));
        var merged = store.All(pn).Select(m => m.WaId).ToList();
        Assert.Equal(["L1", "Dup", "P1"], merged);
        Assert.Equal(2, store.GetChat(pn)?.Unread);
        Assert.Equal("P1", store.GetChat(pn)?.Last?.WaId);
    }

    [Fact]
    public void Scan_reads_without_keeping_chats_in_memory()
    {
        var store = new WaStore(_dir, Key);
        store.Add("scan@s.whatsapp.net", Msg("S", 1), out _);
        store.Dispose();
        var fresh = new WaStore(_dir, Key);
        Assert.Single(fresh.Scan("scan@s.whatsapp.net"));
    }

    [Fact]
    public void Waveform_round_trips_between_whatsapp_and_tdlib()
    {
        var samples = Enumerable.Range(0, 64).Select(i => (byte)(i * 100 / 63)).ToArray();
        var packed = WaSession.PackWaveform(Convert.ToBase64String(samples));
        var back = Convert.FromBase64String(WaSession.UnpackWaveform(packed)!);
        Assert.Equal(64, back.Length);
        Assert.True(back[0] <= 5 && back[^1] >= 90);
    }
}
