using TeleSimple.Core;
using TeleSimple.Core.Diagnostics;
using TeleSimple.ViewModels;

namespace TeleSimple.Services;

/// <summary>Restores the Apple emoji font in the background if the installer couldn't fetch it or it was removed.</summary>
public static class EmojiFontService
{
    public static async Task EnsureAsync()
    {
        var path = AppHost.Current.Paths.EmojiFontFile;
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TELESIMPLE_EMOJI_FONT")) || EmojiFontDownloader.IsPresent(path)) return;
        // Let startup finish first: this is a 256 MB download.
        await Task.Delay(TimeSpan.FromSeconds(5));
        Log.Info("emoji", "Downloading the Apple emoji font");
        if (System.IO.File.Exists(path)) EmojiRenderer.CloseBitmapFont();
        if (!await EmojiFontDownloader.DownloadAsync(path))
        {
            EmojiRenderer.ReloadBitmapFont();
            return;
        }
        EmojiRenderer.ReloadBitmapFont();
        Log.Info("emoji", "Apple emoji font ready");
        MainViewModel.Notify("Apple emoji are ready. Restart TeleSimple to see them everywhere.");
    }
}
