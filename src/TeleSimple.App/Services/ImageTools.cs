using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TeleSimple.Services;

public static class ImageTools
{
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
