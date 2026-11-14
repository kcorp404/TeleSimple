using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SkiaSharp;
using SkiaSharp.Skottie;
using TeleSimple.Core.Diagnostics;

namespace TeleSimple.Controls;

/// <summary>
/// Plays Telegram animated stickers (TGS: gzip-compressed Lottie JSON) with Skottie, into a
/// WriteableBitmap. Runs only while loaded and visible, capped at 30 fps, and loops.
/// </summary>
public sealed class LottieView : Image
{
    public static readonly DependencyProperty PathProperty = DependencyProperty.Register(nameof(Path), typeof(string), typeof(LottieView),
        new PropertyMetadata(null, (d, _) => ((LottieView)d).Reload()));

    public string? Path { get => (string?)GetValue(PathProperty); set => SetValue(PathProperty, value); }

    private Animation? _animation;
    private WriteableBitmap? _bitmap;
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Render);
    private DateTime _started;

    public LottieView()
    {
        Stretch = Stretch.Uniform;
        _timer.Tick += (_, _) => RenderFrame();
        Loaded += (_, _) => UpdateRunning();
        Unloaded += (_, _) => _timer.Stop();
        IsVisibleChanged += (_, _) => UpdateRunning();
    }

    private void Reload()
    {
        _timer.Stop();
        _animation?.Dispose();
        _animation = null;
        Source = null;
        var path = Path;
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        try
        {
            string json;
            using (var fs = File.OpenRead(path))
            {
                var gz = fs.ReadByte() == 0x1F;
                fs.Position = 0;
                using var reader = new StreamReader(gz ? new GZipStream(fs, CompressionMode.Decompress) : fs);
                json = reader.ReadToEnd();
            }
            if (!Animation.TryParse(json, out var animation) || animation == null) return;
            _animation = animation;
            var px = (int)Math.Clamp(Math.Max(Width is > 0 ? Width : 200, 120) * 1.25, 96, 384);
            _bitmap = new WriteableBitmap(px, px, 96, 96, PixelFormats.Pbgra32, null);
            Source = _bitmap;
            _timer.Interval = TimeSpan.FromSeconds(1.0 / Math.Clamp(animation.Fps, 10, 30));
            _started = DateTime.UtcNow;
            RenderFrame();
            UpdateRunning();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
        {
            Log.Debug("sticker", "Animated sticker couldn't be played: " + ex.GetType().Name);
        }
    }

    private void UpdateRunning()
    {
        if (_animation != null && IsLoaded && IsVisible) _timer.Start(); else _timer.Stop();
    }

    private void RenderFrame()
    {
        var a = _animation;
        var bmp = _bitmap;
        if (a == null || bmp == null) return;
        var duration = a.Duration.TotalSeconds;
        var t = duration > 0 ? (DateTime.UtcNow - _started).TotalSeconds % duration : 0;
        a.SeekFrameTime(t);
        bmp.Lock();
        try
        {
            var info = new SKImageInfo(bmp.PixelWidth, bmp.PixelHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info, bmp.BackBuffer, bmp.BackBufferStride);
            surface.Canvas.Clear(SKColors.Transparent);
            a.Render(surface.Canvas, new SKRect(0, 0, bmp.PixelWidth, bmp.PixelHeight));
            bmp.AddDirtyRect(new Int32Rect(0, 0, bmp.PixelWidth, bmp.PixelHeight));
        }
        finally
        {
            bmp.Unlock();
        }
    }
}
