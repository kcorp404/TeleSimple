using TeleSimple.Core;

namespace TeleSimple.Tests;

public sealed class EmojiCatalogTests
{
    private static string[] Emoji(string text) =>
        EmojiCatalog.Split(text).Where(p => p.IsEmoji).Select(p => text.Substring(p.Start, p.Length)).ToArray();

    [Theory]
    [InlineData("😀")]                     // basic
    [InlineData("👍🏽")]                     // skin tone
    [InlineData("❤️")]                     // variation selector
    [InlineData("1️⃣")]                     // keycap
    [InlineData("🇨🇦")]                     // flag
    [InlineData("🏴\U000E0067\U000E0062\U000E0065\U000E006E\U000E0067\U000E007F")] // England
    [InlineData("👨‍👩‍👧‍👦")]                  // family
    [InlineData("🧑🏻‍❤️‍💋‍🧑🏿")]               // mixed tones
    [InlineData("🐦‍🔥")]                    // Emoji 15.1
    [InlineData("🏃🏽‍♀️‍➡️")]                 // Emoji 15.1, gender + tone + direction
    [InlineData("\U0001FAE9")]             // Emoji 16: face with bags under eyes
    [InlineData("\U0001FAEA")]             // Emoji 17: distorted face
    [InlineData("🧑🏿‍🩰")]                   // Emoji 17: ballet dancer with tone
    public void Whole_sequences_are_one_emoji(string emoji)
    {
        Assert.Equal(emoji.Length, EmojiCatalog.MatchLength(emoji, 0));
        Assert.Equal([emoji], Emoji(emoji));
        Assert.NotNull(EmojiCatalog.Find(emoji));
    }

    [Theory]
    [InlineData("Plain text, 123 #tag * 5")]
    [InlineData("© 2026 Acme™ → next")]
    [InlineData("♠ ♥ ✔")]
    public void Ordinary_text_is_not_emoji(string text) => Assert.Empty(Emoji(text));

    [Fact]
    public void Text_style_selector_is_respected()
    {
        Assert.Empty(Emoji("❤\uFE0E"));
        Assert.Single(Emoji("❤"));
        Assert.Single(Emoji("©\uFE0F"));
    }

    [Fact]
    public void Mixed_text_keeps_every_character()
    {
        const string text = "hi 😀 there 👨‍👩‍👧 end";
        var rebuilt = string.Concat(EmojiCatalog.Split(text).Select(p => text.Substring(p.Start, p.Length)));
        Assert.Equal(text, rebuilt);
        Assert.Equal(["😀", "👨‍👩‍👧"], Emoji(text));
    }

    [Fact]
    public void Catalogue_is_complete_and_has_no_duplicates()
    {
        Assert.Equal(9, EmojiCatalog.Groups.Count);
        Assert.True(EmojiCatalog.Count >= 3900, EmojiCatalog.Count.ToString());
        var all = EmojiCatalog.Groups.SelectMany(g => g.Entries).SelectMany(e => new[] { e }.Concat(e.Variants)).Select(e => EmojiCatalog.Normalize(e.Text)).ToList();
        Assert.Equal(all.Count, all.Distinct().Count());
        Assert.Equal(EmojiCatalog.Count, all.Count);
    }

    [Fact]
    public void Skin_tones_resolve_to_the_right_variant()
    {
        var wave = EmojiCatalog.Find("👋")!;
        Assert.Equal(5, wave.Variants.Count);
        Assert.Equal("👋🏿", EmojiCatalog.WithTone(wave, 5).Text);
        Assert.Equal("👋", EmojiCatalog.WithTone(wave, 0).Text);
        Assert.Same(wave, EmojiCatalog.Find("👋🏻")!.Root);
        var plain = EmojiCatalog.Find("🍕")!;
        Assert.Same(plain, EmojiCatalog.WithTone(plain, 3));
    }

    [Fact]
    public void Search_finds_by_name_and_by_pasted_emoji()
    {
        Assert.Contains(EmojiCatalog.Search("phoenix"), e => e.Text == "🐦‍🔥");
        Assert.Equal("🍕", EmojiCatalog.Search("pizza")[0].Text);
        Assert.Contains(EmojiCatalog.Search("flag canada"), e => e.Text == "🇨🇦");
        Assert.Equal("👍", EmojiCatalog.Search("👍🏽")[0].Text);
        Assert.Empty(EmojiCatalog.Search("zzzznotanemoji"));
    }

    [Theory]
    [InlineData("🇨🇦", "CA")]
    [InlineData("🏴\U000E0067\U000E0062\U000E0073\U000E0063\U000E0074\U000E007F", "SCT")]
    [InlineData("🏁", null)]
    [InlineData("😀", null)]
    public void Flag_codes(string emoji, string? code) => Assert.Equal(code, EmojiCatalog.FlagCode(emoji));

    [Theory]
    [InlineData("abc💪", 4, "abc")]              // would split a surrogate pair
    [InlineData("a👨‍👩‍👧b", 5, "a")]              // would split a family
    [InlineData("👍🏽x", 4, "👍🏽")]
    [InlineData("short", 10, "short")]
    public void Truncation_never_splits_an_emoji(string text, int max, string expected) =>
        Assert.Equal(expected, TextTools.TruncateSafe(text, max));

    [Fact]
    public void Previews_are_cut_on_a_whole_emoji()
    {
        var preview = MessagePreview.OneLine(new string('x', 159) + "💪💪");
        Assert.Equal(new string('x', 159), preview);
    }

    [Fact]
    public void Missing_or_invalid_font_falls_back_quietly()
    {
        Assert.Null(ColorBitmapFont.TryOpen(null));
        Assert.Null(ColorBitmapFont.TryOpen(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".ttf")));
        var junk = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(junk, new byte[256]);
            Assert.Null(ColorBitmapFont.TryOpen(junk));
        }
        finally { File.Delete(junk); }
    }

    private sealed class FixedHandler(byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
    }

    [Fact]
    public async Task Font_download_only_replaces_the_file_when_the_checksum_matches()
    {
        var dir = Path.Combine(Path.GetTempPath(), "telesimple-font-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "font.ttf");
        var body = new byte[] { 1, 2, 3, 4, 5 };
        var good = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(body));
        try
        {
            using var http = new HttpClient(new FixedHandler(body));
            Assert.False(await EmojiFontDownloader.DownloadAsync(path, http, "https://example.invalid/f", new string('0', 64)));
            Assert.False(File.Exists(path));
            Assert.False(File.Exists(path + ".part"));
            Assert.True(await EmojiFontDownloader.DownloadAsync(path, http, "https://example.invalid/f", good));
            Assert.Equal(body, File.ReadAllBytes(path));
            Assert.False(File.Exists(path + ".part"));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Only_emoji_is_counted_for_jumbo_messages()
    {
        Assert.Equal(2, EmojiCatalog.CountIfOnlyEmoji("😀 👨‍👩‍👧"));
        Assert.Null(EmojiCatalog.CountIfOnlyEmoji("😀 hi"));
        Assert.Null(EmojiCatalog.CountIfOnlyEmoji("   "));
    }
}
