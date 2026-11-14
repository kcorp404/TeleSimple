using System.IO;
using Concentus;
using Concentus.Enums;
using Concentus.Oggfile;
using NAudio.Wave;
using TeleSimple.Core.Diagnostics;

namespace TeleSimple.Services;

/// <summary>A finished voice message: OGG/Opus file, duration and a 5-bit packed waveform (Telegram format).</summary>
public sealed record VoiceRecording(string Path, int DurationSeconds, byte[] Waveform);

/// <summary>
/// Records voice messages the way the official apps send them: 48 kHz mono Opus in an OGG
/// container (Telegram and WhatsApp both expect exactly this for voice notes).
/// </summary>
public sealed class VoiceRecorder : IDisposable
{
    private const int SampleRate = 48000;
    private readonly WaveInEvent _wave;
    private readonly FileStream _file;
    private readonly OpusOggWriteStream _ogg;
    private readonly List<float> _levels = [];
    private readonly object _gate = new();
    private float _peak;
    private int _peakSamples;
    private long _samples;
    private bool _stopped;

    public string Path { get; }
    public TimeSpan Elapsed => TimeSpan.FromSeconds((double)Interlocked.Read(ref _samples) / SampleRate);
    /// <summary>Latest input level 0..1, for the recording indicator.</summary>
    public float Level { get; private set; }

    public VoiceRecorder(string tempDirectory)
    {
        Directory.CreateDirectory(tempDirectory);
        Path = System.IO.Path.Combine(tempDirectory, $"voice-{Guid.NewGuid():N}.ogg");
        _file = File.Create(Path);
        var encoder = OpusCodecFactory.CreateEncoder(SampleRate, 1, OpusApplication.OPUS_APPLICATION_VOIP);
        encoder.Bitrate = 32000;
        _ogg = new OpusOggWriteStream(encoder, _file, new OpusTags(), SampleRate, 5, leaveOpen: true);
        _wave = new WaveInEvent { WaveFormat = new WaveFormat(SampleRate, 16, 1), BufferMilliseconds = 60 };
        _wave.DataAvailable += OnData;
    }

    public static bool HasMicrophone => WaveInEvent.DeviceCount > 0;

    public void Start() => _wave.StartRecording();

    private void OnData(object? sender, WaveInEventArgs e)
    {
        var count = e.BytesRecorded / 2;
        var pcm = new short[count];
        Buffer.BlockCopy(e.Buffer, 0, pcm, 0, count * 2);
        lock (_gate)
        {
            if (_stopped) return;
            _ogg.WriteSamples(pcm, 0, count);
            float max = 0;
            foreach (var s in pcm)
            {
                var a = Math.Abs(s / 32768f);
                if (a > max) max = a;
                if (a > _peak) _peak = a;
                // One waveform bucket per 100 ms.
                if (++_peakSamples >= SampleRate / 10) { _levels.Add(_peak); _peak = 0; _peakSamples = 0; }
            }
            Level = max;
            Interlocked.Add(ref _samples, count);
        }
    }

    /// <summary>Stops and returns the finished recording, or null when it's too short to send.</summary>
    public VoiceRecording? Stop()
    {
        _wave.StopRecording();
        lock (_gate)
        {
            if (_stopped) return null;
            _stopped = true;
            try { _ogg.Finish(); } catch (Exception ex) when (ex is IOException or InvalidOperationException) { Log.Warn("voice", "Finishing the recording failed", ex); }
            _file.Dispose();
        }
        var seconds = (int)Math.Round(Elapsed.TotalSeconds);
        if (Elapsed.TotalSeconds < 0.8) { Discard(); return null; }
        return new VoiceRecording(Path, Math.Max(1, seconds), PackWaveform(_levels));
    }

    public void Cancel()
    {
        _wave.StopRecording();
        lock (_gate)
        {
            if (!_stopped)
            {
                _stopped = true;
                _file.Dispose();
            }
        }
        Discard();
    }

    private void Discard()
    {
        try { File.Delete(Path); } catch (IOException) { }
    }

    /// <summary>100 buckets of 5-bit amplitude, packed little-endian, as Telegram clients encode it.</summary>
    internal static byte[] PackWaveform(IReadOnlyList<float> levels)
    {
        const int buckets = 100;
        if (levels.Count == 0) return [];
        var values = new int[buckets];
        var max = Math.Max(levels.Max(), 0.0001f);
        for (var i = 0; i < buckets; i++)
        {
            var from = i * levels.Count / buckets;
            var to = Math.Max(from + 1, (i + 1) * levels.Count / buckets);
            float peak = 0;
            for (var j = from; j < to && j < levels.Count; j++) peak = Math.Max(peak, levels[j]);
            values[i] = (int)Math.Round(peak / max * 31);
        }
        var bytes = new byte[(buckets * 5 + 7) / 8];
        for (var i = 0; i < buckets; i++)
            for (var b = 0; b < 5; b++)
                if ((values[i] & (1 << b)) != 0) bytes[(i * 5 + b) / 8] |= (byte)(1 << ((i * 5 + b) % 8));
        return bytes;
    }

    public void Dispose()
    {
        _wave.DataAvailable -= OnData;
        _wave.Dispose();
        if (!_stopped) Cancel();
    }
}
