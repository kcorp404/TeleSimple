using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using TeleSimple.Core.Diagnostics;

namespace TeleSimple.Services;

/// <summary>
/// Decodes audio Windows can't play itself (Ogg/Opus voice messages from Telegram and WhatsApp,
/// AMR, WebM/Matroska audio, ...) to a cached 16-bit WAV with the bundled audio-only ffmpeg.exe
/// (LGPL, built by native/ffmpeg/build-ffmpeg.sh), so playback stays inside TeleSimple.
/// </summary>
public static class FfmpegAudio
{
    private static readonly string[] NeedsDecodingExtensions = [".ogg", ".oga", ".opus", ".amr", ".awb", ".webm", ".mka", ".caf", ".spx"];
    private static readonly SemaphoreSlim Gate = new(2, 2);

    public static string? Executable
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("TELESIMPLE_FFMPEG");
            if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;
            var local = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
            return File.Exists(local) ? local : null;
        }
    }

    public static bool IsAvailable => Executable != null;

    /// <summary>True for containers/codecs Media Foundation doesn't ship with.</summary>
    public static bool NeedsDecoding(string path) =>
        NeedsDecodingExtensions.Contains(Path.GetExtension(path).ToLowerInvariant()) || LooksLikeOgg(path);

    private static bool LooksLikeOgg(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            Span<byte> head = stackalloc byte[4];
            return fs.Read(head) == 4 && head.SequenceEqual("OggS"u8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string CacheDirectory => Path.Combine(AppHost.Current.Paths.TempDirectory, "audio");

    /// <summary>Returns a playable WAV for <paramref name="input"/> (cached by file identity), or null.</summary>
    public static async Task<string?> ToWavAsync(string input, CancellationToken ct = default)
    {
        var exe = Executable;
        if (exe == null || !File.Exists(input)) return null;
        var info = new FileInfo(input);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}")))[..24];
        Directory.CreateDirectory(CacheDirectory);
        var output = Path.Combine(CacheDirectory, key + ".wav");
        if (File.Exists(output) && new FileInfo(output).Length > 44) return output;

        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (File.Exists(output) && new FileInfo(output).Length > 44) return output;
            var partial = output + ".part";
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            foreach (var a in new[] { "-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-i", input, "-vn", "-ar", "48000", "-c:a", "pcm_s16le", "-f", "wav", partial })
                psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p == null) return null;
            var stderr = p.StandardError.ReadToEndAsync(ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            try
            {
                await p.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                TryDelete(partial);
                return null;
            }
            if (p.ExitCode != 0 || !File.Exists(partial))
            {
                var err = (await stderr.ConfigureAwait(false)).Trim();
                Log.Warn("audio", $"ffmpeg could not decode the audio (exit {p.ExitCode}): {(err.Length > 200 ? err[..200] : err)}");
                TryDelete(partial);
                return null;
            }
            File.Move(partial, output, overwrite: true);
            Prune();
            return output;
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log.Warn("audio", "ffmpeg failed to start", ex);
            return null;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>Keeps the decoded-audio cache under ~200 MB, oldest first.</summary>
    private static void Prune()
    {
        try
        {
            var files = new DirectoryInfo(CacheDirectory).GetFiles("*.wav").OrderByDescending(f => f.LastAccessTimeUtc).ToList();
            long total = 0;
            foreach (var f in files)
            {
                total += f.Length;
                if (total > 200L * 1024 * 1024) TryDelete(f.FullName);
            }
        }
        catch (IOException) { }
    }
}
