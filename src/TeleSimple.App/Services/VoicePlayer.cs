using System.Windows.Media;
using System.Windows.Threading;
using TeleSimple.Core;
using TeleSimple.Core.Diagnostics;
using TeleSimple.ViewModels;

namespace TeleSimple.Services;

/// <summary>
/// Plays voice messages and audio one at a time through Windows Media Foundation. Telegram voice
/// notes are Ogg/Opus; if the system lacks the Ogg source (Web Media Extensions), the file is
/// handed to the default Windows player instead.
/// </summary>
public static class VoicePlayer
{
    private static readonly MediaPlayer Player = new();
    private static readonly DispatcherTimer Timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private static DocumentModel? _current;
    private static bool _paused;

    static VoicePlayer()
    {
        Timer.Tick += (_, _) => Tick();
        Player.MediaEnded += (_, _) => Stop();
        Player.MediaFailed += (_, e) =>
        {
            Log.Warn("voice", "Media Foundation could not play the voice message", e.ErrorException);
            var path = _current?.File.LocalPath;
            Stop();
            if (path != null)
            {
                MainViewModel.Notify("Opening in your default player (this PC can't decode Ogg/Opus audio).");
                SafeFiles.Open(path);
            }
        };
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
        if (doc.File.IsDownloaded) Start(doc);
        else
        {
            void Ready(FileTransfer f) { f.Completed -= Ready; AppHost.Current.Post(() => { if (_current == doc) Start(doc); }); }
            doc.File.Completed += Ready;
            doc.File.Download();
        }
    }

    private static void Start(DocumentModel doc)
    {
        if (doc.File.LocalPath == null) return;
        Player.Open(new Uri(doc.File.LocalPath));
        Player.Play();
        _paused = false;
        doc.IsPlaying = true;
        Timer.Start();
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
    }
}
