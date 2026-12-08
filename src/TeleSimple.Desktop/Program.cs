using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using SkiaSharp;
using TeleSimple.Core.WhatsApp;

namespace TeleSimple.Desktop;

internal static class Program
{
    internal static bool SmokeTest;
    [STAThread]
    public static void Main(string[] args)
    {
        SmokeTest = args.Contains("--smoke-test");
        AppBuilder.Configure<DesktopApp>().UsePlatformDetect().LogToTrace().StartWithClassicDesktopLifetime(args);
    }
}

public sealed class DesktopApp : Application
{
    public override void Initialize()
    {
        RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
        Styles.Add(new FluentTheme());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (Program.SmokeTest && OperatingSystem.IsMacOS())
        {
            TeleSimple.Core.Telegram.TdSession.ConfigureNativeLogging(new TeleSimple.Core.Storage.AppPaths());
            if (WaBridge.FindExecutable() == null) throw new FileNotFoundException("The packaged WhatsApp helper is missing.");
        }
        WaSession.ImageProbe = path =>
        {
            using var image = SKBitmap.Decode(path);
            if (image == null) return (0, 0, null);
            var scale = Math.Min(1d, 320d / Math.Max(image.Width, image.Height));
            using var thumbnail = image.Resize(new SKImageInfo(Math.Max(1, (int)(image.Width * scale)), Math.Max(1, (int)(image.Height * scale))), SKFilterQuality.Medium);
            if (thumbnail == null) return (image.Width, image.Height, null);
            using var frame = SKImage.FromBitmap(thumbnail);
            using var jpeg = frame.Encode(SKEncodedImageFormat.Jpeg, 80);
            return (image.Width, image.Height, jpeg?.ToArray());
        };
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new MainWindow();
        base.OnFrameworkInitializationCompleted();
    }
}
