using System.Text;
using System.Text.RegularExpressions;
using TdLib;

namespace TeleSimple.Core.WhatsApp;

/// <summary>
/// Converts between TDLib formatted text (what the composer and message renderer use) and
/// WhatsApp's inline markup: *bold*, _italic_, ~strikethrough~, `code` and ```monospace```.
/// </summary>
public static partial class WaFormatting
{
    /// <summary>Formatted text → WhatsApp markup. Unsupported entity types are dropped (text is kept).</summary>
    public static string ToWhatsApp(TdApi.FormattedText? text)
    {
        var s = text?.Text ?? "";
        var entities = text?.Entities ?? [];
        if (entities.Length == 0) return s;

        // (position, isClose, order, marker): closings sort before openings at the same position,
        // inner entities close before outer ones.
        var inserts = new List<(int Pos, int Rank, int Len, int Index, string Marker)>();
        for (var index = 0; index < entities.Length; index++)
        {
            var e = entities[index];
            if (e.Length <= 0 || e.Offset < 0 || e.Offset + e.Length > s.Length) continue;
            string? open = null, close = null;
            switch (e.Type)
            {
                case TdApi.TextEntityType.TextEntityTypeBold: open = close = "*"; break;
                case TdApi.TextEntityType.TextEntityTypeItalic: open = close = "_"; break;
                case TdApi.TextEntityType.TextEntityTypeStrikethrough: open = close = "~"; break;
                case TdApi.TextEntityType.TextEntityTypeCode: open = close = "`"; break;
                case TdApi.TextEntityType.TextEntityTypePre:
                case TdApi.TextEntityType.TextEntityTypePreCode: open = close = "```"; break;
                case TdApi.TextEntityType.TextEntityTypeTextUrl u:
                    open = "";
                    close = $" ({u.Url})";
                    break;
            }
            if (open == null || close == null) continue;
            inserts.Add((e.Offset, 1, e.Length, index, open));
            inserts.Add((e.Offset + e.Length, 0, e.Length, index, close));
        }
        if (inserts.Count == 0) return s;
        inserts.Sort((a, b) =>
        {
            var c = a.Pos.CompareTo(b.Pos);
            if (c != 0) return c;
            c = a.Rank.CompareTo(b.Rank);
            if (c != 0) return c;
            // openings: longer (outer) first; closings: shorter (inner) first; equal spans nest by order
            if (a.Rank == 1)
            {
                c = b.Len.CompareTo(a.Len);
                return c != 0 ? c : a.Index.CompareTo(b.Index);
            }
            c = a.Len.CompareTo(b.Len);
            return c != 0 ? c : b.Index.CompareTo(a.Index);
        });
        var sb = new StringBuilder(s.Length + inserts.Count * 2);
        var at = 0;
        foreach (var (pos, _, _, _, marker) in inserts)
        {
            sb.Append(s, at, pos - at);
            sb.Append(marker);
            at = pos;
        }
        sb.Append(s, at, s.Length - at);
        return sb.ToString();
    }

    private sealed class Span(int offset, int length, TdApi.TextEntityType type)
    {
        public int Offset = offset;
        public int Length = length;
        public readonly TdApi.TextEntityType Type = type;
    }

    /// <summary>WhatsApp markup → formatted text with bold/italic/strike/code/pre entities.</summary>
    public static TdApi.FormattedText FromWhatsApp(string? text)
    {
        var s = text ?? "";
        var spans = new List<Span>();
        if (s.IndexOfAny(['*', '_', '~', '`']) >= 0)
        {
            s = Strip(s, PreRegex(), 3, () => new TdApi.TextEntityType.TextEntityTypePre(), spans);
            s = Strip(s, CodeRegex(), 1, () => new TdApi.TextEntityType.TextEntityTypeCode(), spans);
            // Repeat so nested markup (*_bold italic_*) resolves from the outside in.
            for (var pass = 0; pass < 3; pass++)
            {
                var before = s;
                s = Strip(s, BoldRegex(), 1, () => new TdApi.TextEntityType.TextEntityTypeBold(), spans);
                s = Strip(s, ItalicRegex(), 1, () => new TdApi.TextEntityType.TextEntityTypeItalic(), spans);
                s = Strip(s, StrikeRegex(), 1, () => new TdApi.TextEntityType.TextEntityTypeStrikethrough(), spans);
                if (before == s) break;
            }
        }
        var entities = spans.Where(e => e.Length > 0)
            .Select(e => new TdApi.TextEntity { Offset = e.Offset, Length = e.Length, Type = e.Type })
            .ToList();
        entities.AddRange(DetectLinks(s, entities));
        return new TdApi.FormattedText { Text = s, Entities = entities.OrderBy(e => e.Offset).ThenByDescending(e => e.Length).ToArray() };
    }

    private static string Strip(string s, Regex regex, int markerLength, Func<TdApi.TextEntityType> type, List<Span> spans)
    {
        while (true)
        {
            var m = regex.Match(s);
            // Markers inside code/pre are literal text.
            while (m.Success && spans.Any(e => e.Type is TdApi.TextEntityType.TextEntityTypeCode or TdApi.TextEntityType.TextEntityTypePre
                                               && m.Index >= e.Offset && m.Index < e.Offset + e.Length))
                m = m.NextMatch();
            if (!m.Success) return s;
            var open = m.Index;                       // first marker char
            var close = m.Index + m.Length - markerLength; // first char of closing marker (original positions)
            int Map(int p) => p - (p > open ? Math.Min(markerLength, p - open) : 0) - (p > close ? Math.Min(markerLength, p - close) : 0);
            foreach (var e in spans)
            {
                var end = e.Offset + e.Length;
                e.Offset = Map(e.Offset);
                e.Length = Map(end) - e.Offset;
            }
            s = s.Remove(close, markerLength).Remove(open, markerLength);
            spans.Add(new Span(open, m.Length - 2 * markerLength, type()));
        }
    }

    private static IEnumerable<TdApi.TextEntity> DetectLinks(string s, List<TdApi.TextEntity> existing)
    {
        foreach (Match m in UrlRegex().Matches(s))
        {
            var value = m.Value.TrimEnd('.', ',', ')', '!', '?', ';', ':', '\'', '"');
            if (value.Length == 0) continue;
            if (existing.Any(e => e.Type is TdApi.TextEntityType.TextEntityTypeCode or TdApi.TextEntityType.TextEntityTypePre
                                  && m.Index >= e.Offset && m.Index < e.Offset + e.Length)) continue;
            yield return new TdApi.TextEntity { Offset = m.Index, Length = value.Length, Type = new TdApi.TextEntityType.TextEntityTypeUrl() };
        }
    }

    // Marker rules follow WhatsApp: the opening marker is not preceded by a word character, the
    // content does not start or end with whitespace, and the closing marker is not followed by one.
    [GeneratedRegex(@"```([\s\S]+?)```")]
    private static partial Regex PreRegex();
    [GeneratedRegex(@"(?<![\w`])`(?=[^`\s])([^`\n]*?[^`\s])?`(?![\w`])")]
    private static partial Regex CodeRegex();
    [GeneratedRegex(@"(?<![\w*])\*(?=[^*\s])([^*\n]*?[^*\s])?\*(?![\w*])")]
    private static partial Regex BoldRegex();
    [GeneratedRegex(@"(?<![\w_])_(?=[^_\s])([^_\n]*?[^_\s])?_(?![\w_])")]
    private static partial Regex ItalicRegex();
    [GeneratedRegex(@"(?<![\w~])~(?=[^~\s])([^~\n]*?[^~\s])?~(?![\w~])")]
    private static partial Regex StrikeRegex();
    [GeneratedRegex(@"\b(?:https?://|www\.)[^\s<>]+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlRegex();
}
