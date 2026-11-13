using TdLib;
using TeleSimple.Core;

namespace TeleSimple.Tests;

public sealed class TextToolsTests
{
    [Fact]
    public void Short_text_is_not_split()
    {
        var ft = new TdApi.FormattedText { Text = "hello", Entities = [] };
        Assert.Single(TextTools.Split(ft));
    }

    [Fact]
    public void Long_text_splits_on_line_breaks_and_rebases_entities()
    {
        var para = new string('a', 3000);
        var text = para + "\n" + new string('b', 3000);
        var ft = new TdApi.FormattedText
        {
            Text = text,
            Entities = [new TdApi.TextEntity { Offset = 3001, Length = 10, Type = new TdApi.TextEntityType.TextEntityTypeBold() }],
        };
        var parts = TextTools.Split(ft, 4096);
        Assert.Equal(2, parts.Count);
        Assert.Equal(para + "\n", parts[0].Text);
        Assert.Equal(new string('b', 3000), parts[1].Text);
        Assert.Empty(parts[0].Entities);
        Assert.Single(parts[1].Entities);
        Assert.Equal(0, parts[1].Entities[0].Offset);
        Assert.Equal(text, string.Concat(parts.Select(p => p.Text)));
    }

    [Fact]
    public void Entities_spanning_a_split_are_clipped_into_both_parts()
    {
        var text = new string('x', 5000);
        var ft = new TdApi.FormattedText
        {
            Text = text,
            Entities = [new TdApi.TextEntity { Offset = 4000, Length = 200, Type = new TdApi.TextEntityType.TextEntityTypeItalic() }],
        };
        var parts = TextTools.Split(ft, 4096);
        Assert.Equal(2, parts.Count);
        Assert.All(parts, p => Assert.True(p.Text.Length <= 4096));
        Assert.Equal(96, parts[0].Entities.Single().Length);
        Assert.Equal(104, parts[1].Entities.Single().Length);
    }

    [Fact]
    public void Split_never_breaks_surrogate_pairs()
    {
        var text = new string('a', 4095) + "😀" + "tail";
        var parts = TextTools.Split(new TdApi.FormattedText { Text = text, Entities = [] }, 4096);
        Assert.All(parts, p => Assert.False(char.IsHighSurrogate(p.Text[^1])));
        Assert.Equal(text, string.Concat(parts.Select(p => p.Text)));
    }

    [Fact]
    public void Waveform_decodes_5bit_values()
    {
        // 8 samples of value 31 packed into 5 bytes of 0xFF.
        var bars = TextTools.DecodeWaveform([0xFF, 0xFF, 0xFF, 0xFF, 0xFF], 8);
        Assert.All(bars, b => Assert.Equal(1.0, b, 3));
        var empty = TextTools.DecodeWaveform(null, 10);
        Assert.Equal(10, empty.Length);
        var zeros = TextTools.DecodeWaveform([0, 0, 0, 0, 0], 4);
        Assert.All(zeros, b => Assert.Equal(0.1, b, 3));
    }
}
