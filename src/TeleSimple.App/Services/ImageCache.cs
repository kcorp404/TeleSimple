using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TeleSimple.Core.Diagnostics;

namespace TeleSimple.Services;

/// <summary>
/// Decodes images off the UI thread at the size they are displayed (DecodePixelWidth), freezes
/// them, and keeps a bounded LRU so scrolling back doesn't re-decode. Never decodes full-size
/// photos for thumbnails.
/// </summary>
public static class ImageCache
{
    private const int Capacity = 400;
    private const long PixelBudget = 48_000_000;
    private static long _cachedPixels;
    private static readonly LinkedList<(string Key, ImageSource Image)> Lru = new();
    private static readonly Dictionary<string, LinkedListNode<(string Key, ImageSource Image)>> Map = new();
    private static readonly SemaphoreSlim DecodeGate = new(Math.Max(2, Environment.ProcessorCount / 2));
    private static readonly object Gate = new();

    public static ImageSource? TryGet(string path, int decodeWidth)
    {
        var key = Key(path, decodeWidth);
        lock (Gate)
        {
            if (!Map.TryGetValue(key, out var node)) return null;
            Lru.Remove(node);
            Lru.AddFirst(node);
            return node.Value.Image;
        }
    }

    public static async Task<ImageSource?> LoadAsync(string? path, int decodeWidth)
    {
        if (string.IsNullOrEmpty(path)) return null;
        var cached = TryGet(path, decodeWidth);
        if (cached != null) return cached;

        await DecodeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var image = await Task.Run(() => Decode(path, decodeWidth)).ConfigureAwait(false);
            if (image != null) Put(Key(path, decodeWidth), image);
            return image;
        }
        finally
        {
            DecodeGate.Release();
        }
    }

    private static ImageSource? Decode(string path, int decodeWidth)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            if (decodeWidth > 0) bmp.DecodePixelWidth = decodeWidth;
            bmp.StreamSource = stream;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            // Unsupported codec (e.g. WebP codec missing), truncated or locked file: show placeholder.
            Log.Debug("images", $"Could not decode image ({ex.GetType().Name})");
            return null;
        }
    }

    /// <summary>Decodes TDLib's tiny inline JPEG previews (shown blurred while the real image loads).</summary>
    public static ImageSource? FromBytes(byte[]? data)
    {
        if (data == null || data.Length == 0) return null;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = new MemoryStream(data);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    public static void Clear()
    {
        lock (Gate) { Lru.Clear(); Map.Clear(); _cachedPixels = 0; }
    }

    private static void Put(string key, ImageSource image)
    {
        lock (Gate)
        {
            static long Pixels(ImageSource source) => source is BitmapSource bmp ? (long)bmp.PixelWidth * bmp.PixelHeight : 0;
            if (Map.TryGetValue(key, out var existing))
            {
                _cachedPixels -= Pixels(existing.Value.Image);
                Lru.Remove(existing);
            }
            _cachedPixels += Pixels(image);
            var node = Lru.AddFirst((key, image));
            Map[key] = node;
            while (Lru.Count > Capacity || _cachedPixels > PixelBudget)
            {
                var last = Lru.Last!;
                _cachedPixels -= Pixels(last.Value.Image);
                Lru.RemoveLast();
                Map.Remove(last.Value.Key);
            }
        }
    }

    private static string Key(string path, int w) => w + "|" + path;
}
