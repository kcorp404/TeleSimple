using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;

namespace TeleSimple.Core;

/// <summary>One PNG emoji image from a colour bitmap font.</summary>
public sealed record BitmapGlyph(byte[] Png, int Ppem, int Width, int Height);

/// <summary>
/// Minimal reader for a CBDT/CBLC colour bitmap font, used privately by the app (the font is never
/// installed in Windows). The file is memory-mapped, so a font of hundreds of megabytes only costs
/// the few pages actually read. Sequences resolve through the font's own cmap and GSUB ligatures.
/// </summary>
public sealed unsafe class ColorBitmapFont : IDisposable
{
    private readonly record struct Strike(int Ppem, uint ArrayOffset, uint SubtableCount);

    private readonly MemoryMappedFile _file;
    private readonly MemoryMappedViewAccessor _view;
    private readonly byte* _data;
    private readonly long _length;
    private readonly long _cblc, _cbdt;
    private readonly List<(uint Start, uint End, uint Glyph)> _cmap = [];
    private readonly Dictionary<ushort, List<(ushort[] Tail, ushort Glyph)>> _ligatures = [];
    private readonly List<Strike> _strikes = [];
    private bool _disposed;

    private ColorBitmapFont(string path)
    {
        var length = new FileInfo(path).Length;
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        _file = MemoryMappedFile.CreateFromFile(stream, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: false);
        _view = _file.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
        byte* pointer = null;
        _view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
        _data = pointer + _view.PointerOffset;
        _length = length;

        try
        {
            var tables = new Dictionary<string, long>(StringComparer.Ordinal);
            int count = U16(4);
            for (var i = 0; i < count; i++)
            {
                var record = 12 + 16L * i;
                Need(record, 16);
                var tag = new string([(char)_data[record], (char)_data[record + 1], (char)_data[record + 2], (char)_data[record + 3]]);
                tables[tag] = U32(record + 8);
            }
            if (!tables.TryGetValue("cmap", out var cmap) || !tables.TryGetValue("GSUB", out var gsub)
                || !tables.TryGetValue("CBLC", out _cblc) || !tables.TryGetValue("CBDT", out _cbdt))
                throw new InvalidDataException("Not a CBDT colour font.");
            ReadCmap(cmap);
            ReadLigatures(gsub);
            ReadStrikes();
            if (_cmap.Count == 0 || _strikes.Count == 0) throw new InvalidDataException("The font has no emoji tables.");
        }
        catch
        {
            // A rejected file must not stay mapped and locked.
            Dispose();
            throw;
        }
    }

    /// <summary>Opens the font, or returns null if it's missing or isn't a usable colour bitmap font.</summary>
    public static ColorBitmapFont? TryOpen(string? path, Action<Exception>? onError = null)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        try { return new ColorBitmapFont(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            onError?.Invoke(ex);
            return null;
        }
    }

    // ---------------------------------------------------------------- lookups

    /// <summary>The glyph drawing this whole emoji sequence, or 0 if the font has no single glyph for it.</summary>
    public ushort Resolve(string emoji)
    {
        var points = emoji.EnumerateRunes().Select(r => (uint)r.Value).ToArray();
        var glyph = ResolveSequence(points);
        if (glyph != 0 || !points.Contains(0xFE0FU)) return glyph;
        return ResolveSequence(points.Where(p => p != 0xFE0F).ToArray());
    }

    private ushort ResolveSequence(uint[] points)
    {
        if (points.Length == 0) return 0;
        var glyphs = new ushort[points.Length];
        for (var i = 0; i < points.Length; i++)
            if ((glyphs[i] = GlyphOf(points[i])) == 0) return 0;
        if (glyphs.Length == 1) return glyphs[0];
        if (!_ligatures.TryGetValue(glyphs[0], out var options)) return 0;
        foreach (var (rest, result) in options)
            if (rest.AsSpan().SequenceEqual(glyphs.AsSpan(1))) return result;
        return 0;
    }

    private ushort GlyphOf(uint codePoint)
    {
        int lo = 0, hi = _cmap.Count - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            var g = _cmap[mid];
            if (codePoint < g.Start) hi = mid - 1;
            else if (codePoint > g.End) lo = mid + 1;
            else return (ushort)(g.Glyph + codePoint - g.Start);
        }
        return 0;
    }

    /// <summary>Whether a colour image exists for this emoji.</summary>
    public bool Has(string emoji)
    {
        var glyph = Resolve(emoji);
        return glyph != 0 && _strikes.Any(s => Locate(s, glyph) != 0);
    }

    /// <summary>The image from the smallest size at least <paramref name="px"/> pixels (or the largest there is).</summary>
    public BitmapGlyph? GetImage(string emoji, int px)
    {
        var glyph = Resolve(emoji);
        if (glyph == 0) return null;
        var ordered = _strikes.Where(s => s.Ppem >= px).OrderBy(s => s.Ppem)
            .Concat(_strikes.Where(s => s.Ppem < px).OrderByDescending(s => s.Ppem));
        foreach (var strike in ordered)
        {
            var at = Locate(strike, glyph);
            if (at == 0) continue;
            Need(at, 9);
            int height = _data[at], width = _data[at + 1];
            var size = U32(at + 5);
            if (size == 0 || size > 16 * 1024 * 1024) continue;
            Need(at + 9, size);
            var png = new byte[size];
            Marshal.Copy((nint)(_data + at + 9), png, 0, (int)size);
            return new BitmapGlyph(png, strike.Ppem, width, height);
        }
        return null;
    }

    /// <summary>File position of a glyph's small-metrics + PNG record in a strike (0 = none).</summary>
    private long Locate(Strike strike, ushort glyph)
    {
        var array = _cblc + strike.ArrayOffset;
        for (var i = 0; i < strike.SubtableCount; i++)
        {
            var entry = array + 8L * i;
            int first = U16(entry), last = U16(entry + 2);
            if (glyph < first || glyph > last) continue;
            var sub = array + U32(entry + 4);
            int indexFormat = U16(sub), imageFormat = U16(sub + 2);
            if (indexFormat != 1 || imageFormat != 17) return 0;
            var imageData = U32(sub + 4);
            var slot = sub + 8 + 4L * (glyph - first);
            var from = U32(slot);
            var to = U32(slot + 4);
            return to > from ? _cbdt + imageData + from : 0;
        }
        return 0;
    }

    // ---------------------------------------------------------------- table parsing

    private void ReadCmap(long cmap)
    {
        int count = U16(cmap + 2);
        long best = 0;
        for (var i = 0; i < count; i++)
        {
            var record = cmap + 4 + 8L * i;
            int platform = U16(record), encoding = U16(record + 2);
            var sub = cmap + U32(record + 4);
            if (U16(sub) == 12 && ((platform == 3 && encoding == 10) || platform == 0 || best == 0)) best = sub;
        }
        if (best == 0) throw new InvalidDataException("No full-Unicode cmap.");
        var groups = U32(best + 12);
        Need(best + 16, groups * 12L);
        for (var i = 0L; i < groups; i++)
        {
            var g = best + 16 + 12 * i;
            _cmap.Add((U32(g), U32(g + 4), U32(g + 8)));
        }
    }

    private void ReadLigatures(long gsub)
    {
        var lookups = gsub + U16(gsub + 8);
        int lookupCount = U16(lookups);
        for (var l = 0; l < lookupCount; l++)
        {
            var lookup = lookups + U16(lookups + 2 + 2L * l);
            int type = U16(lookup), subCount = U16(lookup + 4);
            for (var s = 0; s < subCount; s++)
            {
                var sub = lookup + U16(lookup + 6 + 2L * s);
                var subType = type;
                if (type == 7)
                {
                    subType = U16(sub + 2);
                    sub += U32(sub + 4);
                }
                if (subType == 4 && U16(sub) == 1) ReadLigatureSubtable(sub);
            }
        }
    }

    private void ReadLigatureSubtable(long sub)
    {
        var coverage = ReadCoverage(sub + U16(sub + 2));
        int setCount = U16(sub + 4);
        for (var i = 0; i < setCount && i < coverage.Count; i++)
        {
            var set = sub + U16(sub + 6 + 2L * i);
            int count = U16(set);
            if (!_ligatures.TryGetValue(coverage[i], out var list)) _ligatures[coverage[i]] = list = [];
            for (var j = 0; j < count; j++)
            {
                var lig = set + U16(set + 2 + 2L * j);
                var result = U16(lig);
                int components = U16(lig + 2);
                if (components < 1) continue;
                var rest = new ushort[components - 1];
                for (var k = 0; k < rest.Length; k++) rest[k] = U16(lig + 4 + 2L * k);
                list.Add((rest, result));
            }
        }
    }

    private List<ushort> ReadCoverage(long at)
    {
        var list = new List<ushort>();
        int format = U16(at), count = U16(at + 2);
        if (format == 1)
        {
            for (var i = 0; i < count; i++) list.Add(U16(at + 4 + 2L * i));
        }
        else if (format == 2)
        {
            for (var i = 0; i < count; i++)
            {
                var range = at + 4 + 6L * i;
                int start = U16(range), end = U16(range + 2);
                for (var g = start; g <= end; g++) list.Add((ushort)g);
            }
        }
        return list;
    }

    private void ReadStrikes()
    {
        var count = U32(_cblc + 4);
        for (var i = 0L; i < count; i++)
        {
            var strike = _cblc + 8 + 48 * i;
            Need(strike, 48);
            _strikes.Add(new Strike(_data[strike + 45], U32(strike), U32(strike + 8)));
        }
    }

    private void Need(long offset, long count)
    {
        if (offset < 0 || count < 0 || offset + count > _length) throw new InvalidDataException("Truncated font.");
    }

    private ushort U16(long at)
    {
        Need(at, 2);
        return (ushort)(_data[at] << 8 | _data[at + 1]);
    }

    private uint U32(long at)
    {
        Need(at, 4);
        return (uint)(_data[at] << 24 | _data[at + 1] << 16 | _data[at + 2] << 8 | _data[at + 3]);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _view.SafeMemoryMappedViewHandle.ReleasePointer();
        _view.Dispose();
        _file.Dispose();
    }
}
