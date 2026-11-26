using TdLib;

namespace TeleSimple.Core;

public static class TextTools
{
    public const int MaxMessageLength = 4096;

    /// <summary>
    /// Splits formatted text into chunks of at most <paramref name="max"/> UTF-16 units, preferring
    /// line breaks, then spaces, and re-basing entity offsets for each chunk.
    /// </summary>
    public static List<TdApi.FormattedText> Split(TdApi.FormattedText text, int max = MaxMessageLength)
    {
        if ((text.Text?.Length ?? 0) <= max) return [text];
        var result = new List<TdApi.FormattedText>();
        var s = text.Text!;
        var start = 0;
        while (start < s.Length)
        {
            var len = Math.Min(max, s.Length - start);
            if (start + len < s.Length)
            {
                var cut = s.LastIndexOf('\n', start + len - 1, len);
                if (cut <= start) cut = s.LastIndexOf(' ', start + len - 1, len);
                if (cut > start) len = cut - start + 1;
                // Never split a surrogate pair.
                if (char.IsHighSurrogate(s[start + len - 1])) len--;
            }
            var entities = (text.Entities ?? [])
                .Where(e => e.Offset < start + len && e.Offset + e.Length > start)
                .Select(e => new TdApi.TextEntity
                {
                    Type = e.Type,
                    Offset = Math.Max(0, e.Offset - start),
                    Length = Math.Min(e.Offset + e.Length, start + len) - Math.Max(e.Offset, start),
                }).ToArray();
            result.Add(new TdApi.FormattedText { Text = s.Substring(start, len), Entities = entities });
            start += len;
        }
        return result;
    }

    /// <summary>Shortens text to at most <paramref name="max"/> UTF-16 units without cutting a character or emoji in half.</summary>
    public static string TruncateSafe(string text, int max)
    {
        if (text.Length <= max) return text;
        var end = 0;
        while (end < text.Length)
        {
            var next = end + System.Globalization.StringInfo.GetNextTextElementLength(text.AsSpan(end));
            if (next > max) break;
            end = next;
        }
        return text[..end];
    }

    /// <summary>Decodes Telegram's 5-bit packed voice waveform into <paramref name="bars"/> values in 0.1..1.</summary>
    public static double[] DecodeWaveform(byte[]? data, int bars)
    {
        if (data == null || data.Length == 0) return Enumerable.Repeat(0.15, bars).ToArray();
        var count = data.Length * 8 / 5;
        var values = new int[count];
        for (var i = 0; i < count; i++)
        {
            var bit = i * 5;
            var b = bit / 8;
            var shift = bit % 8;
            int v = data[b] >> shift;
            if (shift > 3 && b + 1 < data.Length) v |= data[b + 1] << (8 - shift);
            values[i] = v & 31;
        }
        var result = new double[bars];
        for (var i = 0; i < bars; i++)
        {
            var from = i * count / bars;
            var to = Math.Max(from + 1, (i + 1) * count / bars);
            var max = 0;
            for (var j = from; j < to && j < count; j++) max = Math.Max(max, values[j]);
            result[i] = Math.Max(0.1, max / 31.0);
        }
        return result;
    }
}
