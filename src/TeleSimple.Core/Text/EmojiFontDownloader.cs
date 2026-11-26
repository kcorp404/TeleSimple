using System.Security.Cryptography;
using TeleSimple.Core.Diagnostics;

namespace TeleSimple.Core;

/// <summary>
/// Fetches the Apple Color Emoji font from its third-party GitHub release. The installer downloads
/// it on every install; the app uses this to restore it when it's missing. The download is
/// checked against a pinned SHA-256 and only replaces the font once it's complete.
/// </summary>
public static class EmojiFontDownloader
{
    public const string Url = "https://github.com/samuelngs/apple-emoji-ttf/releases/download/macos-26-20260722-484daf4e/AppleColorEmoji-Windows.ttf";
    public const string Sha256 = "18e48f1785564fbf511241e0963b265057bfe742036d8543406c6ce07e48ec0b";
    public const long Size = 256391076;

    public const string Disclaimer =
        "Emoji use Apple Color Emoji, downloaded from the third-party project samuelngs/apple-emoji-ttf on GitHub. " +
        "Apple's emoji artwork is copyright Apple Inc. TeleSimple isn't affiliated with, endorsed or licensed by Apple, " +
        "and Apple's terms may restrict its use on non-Apple devices, so use it at your own risk.";

    /// <summary>A quick check that doesn't read the whole file.</summary>
    public static bool IsPresent(string path)
    {
        try { return new FileInfo(path) is { Exists: true, Length: Size }; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Downloads to a temporary file, verifies it and moves it into place. False on any failure.</summary>
    public static async Task<bool> DownloadAsync(string path, HttpClient? client = null, string url = Url, string sha256 = Sha256, CancellationToken ct = default)
    {
        var partial = path + ".part";
        var ownClient = client == null;
        var http = client ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var target = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
            {
                var buffer = new byte[1 << 16];
                int read;
                while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                    await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }
            }
            if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(sha256, StringComparison.OrdinalIgnoreCase))
            {
                Log.Warn("emoji", "The downloaded emoji font failed its checksum");
                TryDelete(partial);
                return false;
            }
            File.Move(partial, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            Log.Warn("emoji", "The emoji font couldn't be downloaded", ex);
            TryDelete(partial);
            return false;
        }
        finally
        {
            if (ownClient) http.Dispose();
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Debug("emoji", ex.GetType().Name); }
    }
}
