using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TeleSimple.Core;
using TeleSimple.Core.Diagnostics;

namespace TeleSimple.Services;

/// <summary>
/// Draws emoji into cached bitmaps. When a colour bitmap font is present in TeleSimple's data
/// folder (<see cref="Core.Storage.AppPaths.EmojiFontFile"/>) it's used privately, without being
/// installed in Windows; anything it lacks, or everything if it's absent, comes from the Windows
/// emoji font through DirectWrite and Direct2D (WPF's text stack has no colour-font support).
/// The Windows font has no country flags, so without the bitmap font those are code tiles.
/// </summary>
public static unsafe class EmojiRenderer
{
    private const string FontFamily = "Segoe UI Emoji";
    private const long CacheBudget = 48L * 1024 * 1024;

    private static readonly object Gate = new();       // cache and support tables: held only briefly
    private static readonly object DrawGate = new();   // Direct2D work: can take milliseconds
    private static readonly Dictionary<(string, int), LinkedListNode<CacheItem>> Cache = new();
    private static readonly LinkedList<CacheItem> Lru = new();
    private static readonly Dictionary<int, Target> Targets = new();
    private static readonly Dictionary<string, bool> Support = new(StringComparer.Ordinal);
    private static long _cacheBytes;
    private static bool _initialized, _failed;
    private static nint _d2d, _dwrite, _wic, _face, _measureFormat;
    private static float _referenceWidth;
    private static ColorBitmapFont? _bitmapFont;
    private static bool _bitmapFontChecked;

    private sealed record CacheItem((string, int) Key, BitmapSource Bitmap, long Bytes);

    private sealed class Target
    {
        public nint Bitmap, Rt, TextBrush, TileBrush, EmojiFormat, TileFormat2, TileFormat3;
        public int Px;
    }

    // ---------------------------------------------------------------- public API

    /// <summary>The emoji as a bitmap <paramref name="px"/> device pixels square; null if it can't be drawn.</summary>
    public static bool UsesBitmapFont => BitmapFont != null;

    private static ColorBitmapFont? BitmapFont
    {
        get
        {
            lock (DrawGate)
            {
                if (_bitmapFontChecked) return _bitmapFont;
                _bitmapFontChecked = true;
                _bitmapFont = ColorBitmapFont.TryOpen(AppHost.Current?.Paths.EmojiFontFile, ex => Log.Warn("emoji", "The custom emoji font couldn't be opened", ex));
                if (_bitmapFont != null) Log.Info("emoji", "Using the custom colour emoji font");
                return _bitmapFont;
            }
        }
    }

    /// <summary>Closes the font file so it can be replaced.</summary>
    public static void CloseBitmapFont()
    {
        lock (DrawGate)
        {
            _bitmapFont?.Dispose();
            _bitmapFont = null;
            _bitmapFontChecked = true;
        }
    }

    /// <summary>Starts using a newly downloaded font for everything drawn from now on.</summary>
    public static void ReloadBitmapFont()
    {
        lock (DrawGate)
        {
            _bitmapFont?.Dispose();
            _bitmapFont = null;
            _bitmapFontChecked = false;
            lock (Gate)
            {
                Cache.Clear();
                Lru.Clear();
                Support.Clear();
                _cacheBytes = 0;
            }
        }
    }

    public static BitmapSource? Get(string emoji, int px)
    {
        px = Math.Clamp(px, 8, 256);
        var key = (emoji, px);
        if (Touch(key) is { } cached) return cached;
        lock (DrawGate)
        {
            // Another thread may have drawn it while this one waited.
            if (Touch(key) is { } ready) return ready;
            BitmapSource? bitmap;
            try
            {
                bitmap = DrawFromBitmapFont(emoji, px);
                if (bitmap == null)
                {
                    if (!EnsureInitialized()) return null;
                    bitmap = Draw(emoji, px);
                }
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException or NotSupportedException or System.IO.IOException)
            {
                Log.Warn("emoji", "Could not draw an emoji", ex);
                return null;
            }
            if (bitmap == null) return null;
            lock (Gate)
            {
                var item = new CacheItem(key, bitmap, px * px * 4L);
                Cache[key] = Lru.AddFirst(item);
                _cacheBytes += item.Bytes;
                while (_cacheBytes > CacheBudget && Lru.Last is { } last)
                {
                    Lru.RemoveLast();
                    Cache.Remove(last.Value.Key);
                    _cacheBytes -= last.Value.Bytes;
                }
            }
            return bitmap;
        }
    }

    private static BitmapSource? Touch((string, int) key)
    {
        lock (Gate)
        {
            if (!Cache.TryGetValue(key, out var hit)) return null;
            Lru.Remove(hit);
            Lru.AddFirst(hit);
            return hit.Value.Bitmap;
        }
    }

    /// <summary>Returns a cached bitmap without drawing.</summary>
    public static BitmapSource? Peek(string emoji, int px)
    {
        lock (Gate) return Cache.TryGetValue((emoji, Math.Clamp(px, 8, 256)), out var hit) ? hit.Value.Bitmap : null;
    }

    public static Task<BitmapSource?> GetAsync(string emoji, int px) => Task.Run(() => Get(emoji, px));

    /// <summary>Whether this emoji can be shown: the font has it as one glyph, or it's a flag (drawn as a tile).</summary>
    public static bool CanShow(string emoji) => EmojiCatalog.FlagCode(emoji) != null || HasGlyph(emoji);

    /// <summary>Whether the installed emoji font draws this sequence as a single emoji.</summary>
    public static bool HasGlyph(string emoji)
    {
        lock (Gate)
            if (Support.TryGetValue(emoji, out var known)) return known;
        lock (DrawGate)
        {
            if (BitmapFont?.Has(emoji) == true)
            {
                lock (Gate) Support[emoji] = true;
                return true;
            }
            if (!EnsureInitialized()) return false;
            var ok = false;
            try { ok = MeasureSupport(emoji); }
            catch (COMException ex) { Log.Debug("emoji", ex.GetType().Name); }
            lock (Gate) Support[emoji] = ok;
            return ok;
        }
    }

    // ---------------------------------------------------------------- setup

    private static bool EnsureInitialized()
    {
        if (_initialized) return true;
        if (_failed) return false;
        try
        {
            var d2dIid = new Guid("06152247-6f50-465a-9245-118bfd3b6007");
            Check(D2D1CreateFactory(1 /* multi-threaded */, &d2dIid, null, out _d2d));
            var dwIid = new Guid("b859ee5a-d838-4b5b-a2e8-1adc7d93db48");
            Check(DWriteCreateFactory(0 /* shared */, &dwIid, out _dwrite));
            var wicClsid = new Guid("cacaf262-9370-4615-a13b-9f5539da4c0a");
            var wicIid = new Guid("ec5ec8a9-c395-4314-9c77-54d7a935ff70");
            Check(CoCreateInstance(&wicClsid, 0, 1 /* in-proc */, &wicIid, out _wic));

            // Font face, used to check which code points the font has.
            nint collection, family, font;
            Check(((delegate* unmanaged[Stdcall]<nint, nint*, int, int>)Slot(_dwrite, 3))(_dwrite, &collection, 0));
            uint index;
            int exists;
            fixed (char* name = FontFamily)
                Check(((delegate* unmanaged[Stdcall]<nint, char*, uint*, int*, int>)Slot(collection, 5))(collection, name, &index, &exists));
            if (exists == 0) throw new InvalidOperationException("Segoe UI Emoji isn't installed.");
            Check(((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(collection, 4))(collection, index, &family));
            Check(((delegate* unmanaged[Stdcall]<nint, int, int, int, nint*, int>)Slot(family, 7))(family, 400, 5, 0, &font));
            nint face;
            Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(font, 13))(font, &face));
            _face = face;
            Release(font);
            Release(family);
            Release(collection);

            _measureFormat = CreateFormat(FontFamily, 400, 100f, center: false);
            _referenceWidth = MeasureWidth("\U0001F600");
            _initialized = true;
            return true;
        }
        catch (Exception ex) when (ex is COMException or DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
        {
            _failed = true;
            Log.Warn("emoji", "Colour emoji rendering is unavailable", ex);
            return false;
        }
    }

    private static nint CreateFormat(string family, int weight, float size, bool center)
    {
        nint format;
        fixed (char* name = family)
        fixed (char* locale = "en-us")
            Check(((delegate* unmanaged[Stdcall]<nint, char*, nint, int, int, int, float, char*, nint*, int>)Slot(_dwrite, 15))(
                _dwrite, name, 0, weight, 0 /* normal */, 5 /* normal */, size, locale, &format));
        Check(((delegate* unmanaged[Stdcall]<nint, int, int>)Slot(format, 5))(format, 1)); // no wrapping
        if (center)
        {
            Check(((delegate* unmanaged[Stdcall]<nint, int, int>)Slot(format, 3))(format, 2));
            Check(((delegate* unmanaged[Stdcall]<nint, int, int>)Slot(format, 4))(format, 2));
        }
        return format;
    }

    private static Target TargetFor(int px)
    {
        if (Targets.TryGetValue(px, out var t)) return t;
        // A handful of sizes are ever used; drop them all rather than track usage if that changes.
        if (Targets.Count >= 16)
        {
            foreach (var old in Targets.Values) ReleaseTarget(old);
            Targets.Clear();
        }
        t = new Target { Px = px };
        var pbgra = new Guid("6fddc324-4e03-4bfe-b185-3d77768dc910");
        nint bitmap, rt, text, tile;
        Check(((delegate* unmanaged[Stdcall]<nint, uint, uint, Guid*, int, nint*, int>)Slot(_wic, 17))(_wic, (uint)px, (uint)px, &pbgra, 2 /* on load */, &bitmap));
        var props = new RenderTargetProperties { Type = 1 /* software */, Format = 87 /* BGRA */, Alpha = 1 /* premultiplied */, DpiX = 96, DpiY = 96 };
        Check(((delegate* unmanaged[Stdcall]<nint, nint, RenderTargetProperties*, nint*, int>)Slot(_d2d, 13))(_d2d, bitmap, &props, &rt));
        ((delegate* unmanaged[Stdcall]<nint, int, void>)Slot(rt, 34))(rt, 2); // grayscale text: the target is transparent
        var white = new ColorF(1, 1, 1, 1);
        var slate = new ColorF(0.33f, 0.37f, 0.43f, 1);
        Check(((delegate* unmanaged[Stdcall]<nint, ColorF*, nint, nint*, int>)Slot(rt, 8))(rt, &white, 0, &text));
        Check(((delegate* unmanaged[Stdcall]<nint, ColorF*, nint, nint*, int>)Slot(rt, 8))(rt, &slate, 0, &tile));
        t.Bitmap = bitmap;
        t.Rt = rt;
        t.TextBrush = text;
        t.TileBrush = tile;
        // The font's glyphs are ~1.36 em wide: this size makes an emoji fill the square.
        t.EmojiFormat = CreateFormat(FontFamily, 400, px * 0.72f, center: true);
        t.TileFormat2 = CreateFormat("Segoe UI", 700, px * 0.42f, center: true);
        t.TileFormat3 = CreateFormat("Segoe UI", 700, px * 0.32f, center: true);
        Targets[px] = t;
        return t;
    }

    private static void ReleaseTarget(Target t)
    {
        foreach (var p in new[] { t.TileFormat3, t.TileFormat2, t.EmojiFormat, t.TileBrush, t.TextBrush, t.Rt, t.Bitmap })
            if (p != 0) Release(p);
    }

    // ---------------------------------------------------------------- drawing

    /// <summary>Decodes the font's PNG and scales it into a transparent square.</summary>
    private static BitmapSource? DrawFromBitmapFont(string emoji, int px)
    {
        if (BitmapFont?.GetImage(emoji, px) is not { } glyph) return null;
        using var stream = new System.IO.MemoryStream(glyph.Png);
        var frame = new PngBitmapDecoder(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0];
        BitmapSource source = frame.Format == PixelFormats.Pbgra32 ? frame : new FormatConvertedBitmap(frame, PixelFormats.Pbgra32, null, 0);
        int sw = source.PixelWidth, sh = source.PixelHeight;
        var src = new byte[sw * sh * 4];
        source.CopyPixels(src, sw * 4, 0);

        var scale = (double)px / Math.Max(glyph.Ppem, Math.Max(sw, sh));
        var dw = Math.Clamp((int)Math.Round(sw * scale), 1, px);
        var dh = Math.Clamp((int)Math.Round(sh * scale), 1, px);
        var dst = new byte[px * px * 4];
        var ox = (px - dw) / 2;
        var oy = (px - dh) / 2;
        // Area-weighted resampling on premultiplied pixels keeps edges clean at small sizes.
        for (var y = 0; y < dh; y++)
        {
            var y0 = (double)y * sh / dh;
            var y1 = (double)(y + 1) * sh / dh;
            for (var x = 0; x < dw; x++)
            {
                var x0 = (double)x * sw / dw;
                var x1 = (double)(x + 1) * sw / dw;
                double b = 0, g = 0, r = 0, a = 0, total = 0;
                for (var sy = (int)y0; sy < Math.Min(sh, (int)Math.Ceiling(y1)); sy++)
                {
                    var wy = Math.Min(sy + 1, y1) - Math.Max(sy, y0);
                    for (var sx = (int)x0; sx < Math.Min(sw, (int)Math.Ceiling(x1)); sx++)
                    {
                        var weight = wy * (Math.Min(sx + 1, x1) - Math.Max(sx, x0));
                        var i = (sy * sw + sx) * 4;
                        b += src[i] * weight;
                        g += src[i + 1] * weight;
                        r += src[i + 2] * weight;
                        a += src[i + 3] * weight;
                        total += weight;
                    }
                }
                if (total <= 0) continue;
                var o = ((y + oy) * px + x + ox) * 4;
                dst[o] = (byte)Math.Round(b / total);
                dst[o + 1] = (byte)Math.Round(g / total);
                dst[o + 2] = (byte)Math.Round(r / total);
                dst[o + 3] = (byte)Math.Round(a / total);
            }
        }
        var bitmap = BitmapSource.Create(px, px, 96, 96, PixelFormats.Pbgra32, null, dst, px * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static BitmapSource? Draw(string emoji, int px)
    {
        var t = TargetFor(px);
        var rt = t.Rt;
        var tile = EmojiCatalog.FlagCode(emoji) is { } code && !MeasureSupport(emoji) ? code : null;
        var clear = new ColorF(0, 0, 0, 0);
        var rect = new RectF(0, 0, px, px);
        ((delegate* unmanaged[Stdcall]<nint, void>)Slot(rt, 48))(rt);
        ((delegate* unmanaged[Stdcall]<nint, ColorF*, void>)Slot(rt, 47))(rt, &clear);
        if (tile != null)
        {
            var inset = px * 0.08f;
            var rounded = new RoundedRectF(new RectF(inset, px * 0.17f, px - inset, px * 0.83f), px * 0.14f, px * 0.14f);
            ((delegate* unmanaged[Stdcall]<nint, RoundedRectF*, nint, void>)Slot(rt, 19))(rt, &rounded, t.TileBrush);
            fixed (char* s = tile)
                ((delegate* unmanaged[Stdcall]<nint, char*, uint, nint, RectF*, nint, int, int, void>)Slot(rt, 27))(
                    rt, s, (uint)tile.Length, tile.Length > 2 ? t.TileFormat3 : t.TileFormat2, &rect, t.TextBrush, 0, 0);
        }
        else
        {
            fixed (char* s = emoji)
                ((delegate* unmanaged[Stdcall]<nint, char*, uint, nint, RectF*, nint, int, int, void>)Slot(rt, 27))(
                    rt, s, (uint)emoji.Length, t.EmojiFormat, &rect, t.TextBrush, 4 /* enable colour fonts */, 0);
        }
        ulong tag1, tag2;
        Check(((delegate* unmanaged[Stdcall]<nint, ulong*, ulong*, int>)Slot(rt, 49))(rt, &tag1, &tag2));

        var stride = px * 4;
        var pixels = new byte[stride * px];
        var box = new WicRect { X = 0, Y = 0, Width = px, Height = px };
        fixed (byte* p = pixels)
            Check(((delegate* unmanaged[Stdcall]<nint, WicRect*, uint, uint, byte*, int>)Slot(t.Bitmap, 7))(t.Bitmap, &box, (uint)stride, (uint)pixels.Length, p));
        var bitmap = BitmapSource.Create(px, px, 96, 96, PixelFormats.Pbgra32, null, pixels, stride);
        bitmap.Freeze();
        return bitmap;
    }

    // ---------------------------------------------------------------- coverage

    /// <summary>All code points are in the font and shaping merged them into one emoji-wide glyph.</summary>
    private static bool MeasureSupport(string emoji)
    {
        var points = emoji.EnumerateRunes().Select(r => (uint)r.Value).Where(v => v is not (0x200D or 0xFE0F or 0x20E3)).ToArray();
        if (points.Length == 0) return false;
        var glyphs = new ushort[points.Length];
        fixed (uint* cps = points)
        fixed (ushort* g = glyphs)
            Check(((delegate* unmanaged[Stdcall]<nint, uint*, uint, ushort*, int>)Slot(_face, 11))(_face, cps, (uint)points.Length, g));
        if (glyphs.Any(x => x == 0)) return false;
        var width = MeasureWidth(emoji);
        // Windows' font has plain letter glyphs for regional indicators: a pair is only a real
        // flag if shaping merged the two letters into one glyph.
        if (points.Length == 2 && points.All(v => v is >= 0x1F1E6 and <= 0x1F1FF))
            return width < (MeasureWidth(char.ConvertFromUtf32((int)points[0])) + MeasureWidth(char.ConvertFromUtf32((int)points[1]))) * 0.75f;
        return width <= _referenceWidth * 1.2f;
    }

    private static float MeasureWidth(string text)
    {
        nint layout;
        fixed (char* s = text)
            Check(((delegate* unmanaged[Stdcall]<nint, char*, uint, nint, float, float, nint*, int>)Slot(_dwrite, 18))(
                _dwrite, s, (uint)text.Length, _measureFormat, 4096f, 512f, &layout));
        try
        {
            TextMetrics m;
            Check(((delegate* unmanaged[Stdcall]<nint, TextMetrics*, int>)Slot(layout, 60))(layout, &m));
            return m.WidthIncludingTrailingWhitespace;
        }
        finally
        {
            Release(layout);
        }
    }

    // ---------------------------------------------------------------- interop

    private static nint Slot(nint com, int index) => (*(nint**)com)[index];

    private static void Release(nint com) => ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(com, 2))(com);

    private static void Check(int hr)
    {
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);
    }

    [DllImport("d2d1.dll")] private static extern int D2D1CreateFactory(int type, Guid* iid, void* options, out nint factory);
    [DllImport("dwrite.dll")] private static extern int DWriteCreateFactory(int type, Guid* iid, out nint factory);
    [DllImport("ole32.dll")] private static extern int CoCreateInstance(Guid* clsid, nint outer, int context, Guid* iid, out nint instance);

    [StructLayout(LayoutKind.Sequential)]
    private struct ColorF(float r, float g, float b, float a) { public float R = r, G = g, B = b, A = a; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectF(float left, float top, float right, float bottom) { public float Left = left, Top = top, Right = right, Bottom = bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RoundedRectF(RectF rect, float rx, float ry) { public RectF Rect = rect; public float RadiusX = rx, RadiusY = ry; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WicRect { public int X, Y, Width, Height; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RenderTargetProperties
    {
        public int Type, Format, Alpha;
        public float DpiX, DpiY;
        public int Usage, MinLevel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TextMetrics
    {
        public float Left, Top, Width, WidthIncludingTrailingWhitespace, Height, LayoutWidth, LayoutHeight;
        public uint MaxBidiReorderingDepth, LineCount;
    }
}
