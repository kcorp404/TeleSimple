using System.Text.Json;
using TeleSimple.Core.Accounts;
using TeleSimple.Core.Signal;
using TeleSimple.Core.Storage;

namespace TeleSimple.Tests;

public sealed class SignalBridgeTests
{
    private static JsonElement Json(string s)
    {
        using var doc = JsonDocument.Parse(s);
        return doc.RootElement.Clone();
    }

    private static string Jid(string? number, string? uuid) =>
        !string.IsNullOrEmpty(number) ? number.TrimStart('+') + "@s.whatsapp.net" : uuid + "@lid";

    [Fact]
    public void Signal_styles_become_markup()
    {
        var dm = Json("""{"message":"bold and code","textStyles":[{"start":0,"length":4,"style":"BOLD"},{"start":9,"length":4,"style":"MONOSPACE"}]}""");
        var mentions = new List<string>();
        Assert.Equal("*bold* and `code`", SignalBridge.ToMarkup("bold and code", dm, mentions, Jid));
        Assert.Empty(mentions);
    }

    [Fact]
    public void Nested_styles_close_inside_out()
    {
        var dm = Json("""{"textStyles":[{"start":0,"length":9,"style":"BOLD"},{"start":5,"length":4,"style":"ITALIC"}]}""");
        Assert.Equal("*very _good_*", SignalBridge.ToMarkup("very good", dm, [], Jid));
    }

    [Fact]
    public void Mentions_with_a_number_become_at_digits()
    {
        // Signal puts U+FFFC where the mention goes.
        var dm = Json("""{"mentions":[{"start":3,"length":1,"number":"+15551234567","uuid":"abc","name":"Ann"}]}""");
        var mentions = new List<string>();
        Assert.Equal("hi @15551234567!", SignalBridge.ToMarkup("hi ￼!", dm, mentions, Jid));
        Assert.Equal(["15551234567@s.whatsapp.net"], mentions);
    }

    [Fact]
    public void Mentions_without_a_number_use_the_name()
    {
        var dm = Json("""{"mentions":[{"start":0,"length":1,"uuid":"abc","name":"Ann"}]}""");
        var mentions = new List<string>();
        Assert.Equal("@Ann hello", SignalBridge.ToMarkup("￼ hello", dm, mentions, Jid));
        Assert.Empty(mentions);
    }

    [Fact]
    public void Markup_becomes_signal_styles()
    {
        var (text, styles) = SignalBridge.FromMarkup("*bold* and ~gone~");
        Assert.Equal("bold and gone", text);
        Assert.Equal(["0:4:BOLD", "9:4:STRIKETHROUGH"], styles.Select(s => s!.GetValue<string>()).ToArray());
    }

    [Fact]
    public void Chat_ids_map_to_signal_targets()
    {
        Assert.Equal("+15551234567", SignalBridge.Target("15551234567@s.whatsapp.net")["recipient"]!.GetValue<string>());
        Assert.Equal("0f1e2d3c-aaaa-bbbb-cccc-0123456789ab", SignalBridge.Target("0f1e2d3c-aaaa-bbbb-cccc-0123456789ab@lid")["recipient"]!.GetValue<string>());
        var group = SignalBridge.Target("dGVzdGdyb3VwaWQ=@g.us");
        Assert.Equal("dGVzdGdyb3VwaWQ=", group["groupId"]!.GetValue<string>());
        Assert.Null(group["recipient"]);
    }

    [Fact]
    public void Signal_slots_are_recognised_from_their_data()
    {
        var root = Path.Combine(Path.GetTempPath(), "ts-signal-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            Directory.CreateDirectory(paths.SignalDataDirectory(2));
            var registry = new AccountRegistry(paths);
            Assert.Contains(registry.Accounts, a => a.Slot == 2 && a.Platform == Platform.Signal);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }
}
