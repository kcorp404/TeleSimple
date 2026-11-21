using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TeleSimple.Services;

public static class ImageTools
{
    /// <summary>Pixel size of an image file plus a small JPEG preview (≤ 100 px, as WhatsApp sends).</summary>
    public static (int Width, int Height, byte[]? Jpeg) Probe(string path)
    {
        using var fs = File.OpenRead(path);
        var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        return (frame.PixelWidth, frame.PixelHeight, Thumbnail(frame, 100));
    }

    /// <summary>Small JPEG preview from encoded image bytes (link-preview images).</summary>
    public static byte[]? ThumbnailFromBytes(byte[] data)
    {
        try
        {
            using var ms = new MemoryStream(data);
            var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
            return Thumbnail(decoder.Frames[0], 160);
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or InvalidOperationException or ArgumentException or IOException)
        {
            return null;
        }
    }

    private static byte[]? Thumbnail(BitmapSource source, int max)
    {
        if (source.PixelWidth <= 0 || source.PixelHeight <= 0) return null;
        var scale = Math.Min(1.0, (double)max / Math.Max(source.PixelWidth, source.PixelHeight));
        BitmapSource scaled = scale < 1 ? new TransformedBitmap(source, new ScaleTransform(scale, scale)) : source;
        // JPEG has no alpha: flatten transparent images onto white.
        var rgb = new FormatConvertedBitmap(scaled, PixelFormats.Bgr24, null, 0);
        var encoder = new JpegBitmapEncoder { QualityLevel = 72 };
        encoder.Frames.Add(BitmapFrame.Create(rgb));
        using var outStream = new MemoryStream();
        encoder.Save(outStream);
        return outStream.ToArray();
    }

    /// <summary>Centre-crops an image to a square, scales it to <paramref name="size"/> px and saves it as JPEG.</summary>
    public static string SquareJpeg(string source, int size, string tempDirectory)
    {
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.UriSource = new Uri(source);
        bmp.EndInit();
        bmp.Freeze();
        var side = Math.Min(bmp.PixelWidth, bmp.PixelHeight);
        var crop = new CroppedBitmap(bmp, new Int32Rect((bmp.PixelWidth - side) / 2, (bmp.PixelHeight - side) / 2, side, side));
        var scale = (double)size / side;
        var scaled = new TransformedBitmap(crop, new ScaleTransform(scale, scale));
        var encoder = new JpegBitmapEncoder { QualityLevel = 90 };
        encoder.Frames.Add(BitmapFrame.Create(scaled));
        Directory.CreateDirectory(tempDirectory);
        var path = Path.Combine(tempDirectory, $"photo-{Guid.NewGuid():N}.jpg");
        using var fs = File.Create(path);
        encoder.Save(fs);
        return path;
    }
}
