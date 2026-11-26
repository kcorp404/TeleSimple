using System.IO;
using System.Windows.Media;
using System.Windows.Threading;
using TeleSimple.Core;
using TeleSimple.Core.Diagnostics;
using TeleSimple.ViewModels;

namespace TeleSimple.Services;

/// <summary>
/// Plays voice messages and audio one at a time, inside TeleSimple. Formats Windows Media
/// Foundation lacks (Ogg/Opus voice notes from Telegram and WhatsApp, AMR, WebM audio) are first
/// decoded to a cached WAV by the bundled ffmpeg; anything Media Foundation still rejects gets the
/// same treatment. Only when ffmpeg is missing is the file handed to the default Windows player.
/// </summary>
public static class VoicePlayer
{
    private static readonly MediaPlayer Player = new();
    private static readonly DispatcherTimer Timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private static DocumentModel? _current;
    private static bool _paused;
    private static bool _decoded;      // the current source is ffmpeg's WAV
    private static int _token;

    static VoicePlayer()
    {
        Timer.Tick += (_, _) => Tick();
        Player.MediaEnded += (_, _) => Stop();
        Player.MediaFailed += (_, e) => _ = OnFailedAsync(e.ErrorException);
    }

    public static void Toggle(DocumentModel doc)
    {
        if (_current == doc)
        {
            if (_paused) { Player.Play(); _paused = false; doc.IsPlaying = true; Timer.Start(); }
            else { Player.Pause(); _paused = true; doc.IsPlaying = false; Timer.Stop(); }
            return;
        }
        Stop();
        _current = doc;
        doc.IsPlaying = true; // immediate feedback while downloading/decoding
        if (doc.File.IsDownloaded) _ = StartAsync(doc);
        else
        {
            void Ready(FileTransfer f) { f.Completed -= Ready; AppHost.Current.Post(() => { if (_current == doc) _ = StartAsync(doc); }); }
            doc.File.Completed += Ready;
            doc.File.Download();
        }
    }

    private static async Task StartAsync(DocumentModel doc)
    {
        var path = doc.File.LocalPath;
        if (path == null) return;
        var token = ++_token;
        _decoded = false;
        if (FfmpegAudio.IsAvailable && FfmpegAudio.NeedsDecoding(path))
        {
            var wav = await FfmpegAudio.ToWavAsync(path);
            if (token != _token || _current != doc) return;
            if (wav == null) { Fail(doc, path); return; }
            path = wav;
            _decoded = true;
        }
        Play(doc, path);
    }

    private static void Play(DocumentModel doc, string path)
    {
        Player.Open(new Uri(path));
        Player.Play();
        _paused = false;
        doc.IsPlaying = true;
        Timer.Start();
    }

    private static async Task OnFailedAsync(Exception? error)
    {
        var doc = _current;
        var original = doc?.File.LocalPath;
        if (doc == null || original == null) { Stop(); return; }
        if (!_decoded && FfmpegAudio.IsAvailable)
        {
            // Media Foundation rejected it (missing codec): decode with ffmpeg and try again.
            Log.Debug("voice", $"Media Foundation could not play the file ({error?.GetType().Name}); decoding with ffmpeg");
            var token = ++_token;
            var wav = await FfmpegAudio.ToWavAsync(original);
            if (token != _token || _current != doc) return;
            if (wav != null) { _decoded = true; Play(doc, wav); return; }
        }
        Log.Warn("voice", "The audio could not be played", error);
        Fail(doc, original);
    }

    private static void Fail(DocumentModel doc, string path)
    {
        Stop();
        if (FfmpegAudio.IsAvailable)
        {
            MainViewModel.Notify("This audio couldn't be played. It may be damaged or in an unsupported format.", isError: true,
                actionLabel: "Open externally", action: () => SafeFiles.Open(path));
        }
        else
        {
            MainViewModel.Notify("Opening in your default player (TeleSimple's audio decoder is missing from this installation).");
            SafeFiles.Open(path);
        }
        _ = doc;
    }

    private static void Tick()
    {
        if (_current == null) return;
        var total = Player.NaturalDuration.HasTimeSpan ? Player.NaturalDuration.TimeSpan.TotalSeconds : _current.Duration;
        if (total <= 0) return;
        var pos = Player.Position.TotalSeconds;
        _current.PlayProgress = Math.Clamp(pos / total, 0, 1);
        _current.DurationText = Formatting.Duration((int)pos);
    }

    public static void Stop()
    {
        _token++;
        Timer.Stop();
        Player.Stop();
        Player.Close();
        if (_current != null)
        {
            _current.IsPlaying = false;
            _current.PlayProgress = 0;
            _current.DurationText = Formatting.Duration(_current.Duration);
        }
        _current = null;
        _paused = false;
        _decoded = false;
    }

    /// <summary>Whether a file can be played here (used to route audio documents to the inline player).</summary>
    public static bool CanPlay(string? path) => path == null || !FfmpegAudio.NeedsDecoding(path) || FfmpegAudio.IsAvailable;

    internal static bool IsAudioFile(string name) =>
        Path.GetExtension(name).ToLowerInvariant() is ".mp3" or ".m4a" or ".aac" or ".wav" or ".ogg" or ".oga" or ".opus" or ".flac" or ".amr" or ".wma";
}
