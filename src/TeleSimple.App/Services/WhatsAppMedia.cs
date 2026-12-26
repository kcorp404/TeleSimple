using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Devices.Enumeration;
using Windows.Graphics.Imaging;
using Windows.Media;
using Windows.Media.Audio;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.Devices;
using Windows.Media.MediaProperties;
using Windows.Media.Render;
using WinRT;

namespace TeleSimple.Services;

internal sealed class WhatsAppMedia : IDisposable
{
    public string Token { get; } = Guid.NewGuid().ToString("N");
    private readonly NamedPipeServerStream _audio, _video;
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<byte[]> _send = Channel.CreateBounded<byte[]>(8);
    private readonly object _gate = new();
    private AudioGraph? _graph;
    private AudioFrameInputNode? _playback;
    private byte[] _packet = new byte[1921];
    private int _offset = 1;
    private volatile bool _muted;
    private MediaCapture? _camera;
    private MediaFrameReader? _reader;
    private int _processing;
    private long _lastFrame;
    public event Action<BitmapSource, bool, int>? Image;
    public event Action<string>? Failed;

    public WhatsAppMedia()
    {
        _audio = Pipe("TeleSimple-" + Token);
        _video = Pipe("TeleSimple-" + Token + "-video");
    }

    private static NamedPipeServerStream Pipe(string name) => new(name, PipeDirection.InOut, 1,
        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private static async Task<DeviceInformation?> DeviceAsync(bool input, string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return null;
        using var json = JsonDocument.Parse(raw);
        var uid = json.RootElement.GetProperty("uid").GetString();
        if (uid == "default") return null;
        var selector = input ? MediaDevice.GetAudioCaptureSelector() : MediaDevice.GetAudioRenderSelector();
        var devices = await DeviceInformation.FindAllAsync(selector);
        if (uid == "communications")
        {
            var id = input ? MediaDevice.GetDefaultAudioCaptureId(AudioDeviceRole.Communications)
                : MediaDevice.GetDefaultAudioRenderId(AudioDeviceRole.Communications);
            return devices.FirstOrDefault(d => d.Id == id);
        }
        return devices.FirstOrDefault(d => string.Equals(CallDevices.EndpointId(d.Id), uid, StringComparison.OrdinalIgnoreCase))
            ?? throw new IOException("Selected audio device unavailable.");
    }

    public async Task PrepareAsync()
    {
        var settings = AppHost.Current.Settings.Current;
        var speaker = await DeviceAsync(false, settings.CallSpeaker);
        var microphone = await DeviceAsync(true, settings.CallMicrophone);
        var config = new AudioGraphSettings(AudioRenderCategory.Communications);
        if (speaker != null) config.PrimaryRenderDevice = speaker;
        var result = await AudioGraph.CreateAsync(config);
        var graph = result.Graph ?? throw new IOException("Audio unavailable.");
        if (_stop.IsCancellationRequested) { graph.Dispose(); return; }
        _graph = graph;
        var output = await graph.CreateDeviceOutputNodeAsync();
        if (output.DeviceOutputNode == null) throw new IOException("Speaker unavailable.");
        _stop.Token.ThrowIfCancellationRequested();
        var input = microphone == null
            ? await graph.CreateDeviceInputNodeAsync(MediaCategory.Communications)
            : await graph.CreateDeviceInputNodeAsync(MediaCategory.Communications, graph.EncodingProperties, microphone);
        _stop.Token.ThrowIfCancellationRequested();
        if (input.DeviceInputNode == null) throw new IOException("Microphone unavailable.");
        // AudioGraph converts between the endpoint mix format and mono 16 kHz float samples.
        var format = AudioEncodingProperties.CreatePcm(16000, 1, 32);
        format.Subtype = MediaEncodingSubtypes.Float;
        var capture = graph.CreateFrameOutputNode(format);
        input.DeviceInputNode.AddOutgoingConnection(capture);
        _playback = graph.CreateFrameInputNode(format);
        _playback.AddOutgoingConnection(output.DeviceOutputNode);
        graph.QuantumProcessed += (_, _) => Capture(capture);
        graph.UnrecoverableErrorOccurred += (_, _) => Fail("Audio device disconnected.");
    }

    [ComImport, Guid("5b0d3235-4dba-4d44-865e-8f1d0e4fd04d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private unsafe interface IBufferAccess { void GetBuffer(out byte* data, out uint capacity); }

    private unsafe void Capture(AudioFrameOutputNode node)
    {
        if (_stop.IsCancellationRequested) return;
        try
        {
            using var frame = node.GetFrame();
            using var buffer = frame.LockBuffer(AudioBufferAccessMode.Read);
            using var reference = buffer.CreateReference();
            reference.As<IBufferAccess>().GetBuffer(out var ptr, out var capacity);
            var samples = new ReadOnlySpan<float>(ptr, (int)Math.Min(capacity, buffer.Length) / 4);
            lock (_gate)
            {
                foreach (var sample in samples)
                {
                    var value = _muted ? (short)0 : (short)(Math.Clamp(sample, -1f, 1f) * 32767);
                    BinaryPrimitives.WriteInt16LittleEndian(_packet.AsSpan(_offset), value);
                    _offset += 2;
                    if (_offset != _packet.Length) continue;
                    _send.Writer.TryWrite(_packet);
                    _packet = new byte[1921];
                    _offset = 1;
                }
            }
        }
        catch (Exception) { Fail("Microphone stopped."); }
    }

    private unsafe void Play(byte[] bytes)
    {
        if (_playback == null || _playback.QueuedSampleCount > 4800) return;
        var frame = new AudioFrame((uint)bytes.Length * 2);
        using (var buffer = frame.LockBuffer(AudioBufferAccessMode.Write))
        using (var reference = buffer.CreateReference())
        {
            reference.As<IBufferAccess>().GetBuffer(out var ptr, out var capacity);
            if (capacity < bytes.Length * 2) throw new IOException();
            var floats = new Span<float>(ptr, bytes.Length / 2);
            for (int i = 0; i < floats.Length; i++)
                floats[i] = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(2*i)) / 32768f;
            buffer.Length = (uint)bytes.Length * 2;
        }
        _playback.AddFrame(frame);
    }

    public void SetVolume(double volume)
    {
        if (!_stop.IsCancellationRequested && _playback != null) _playback.OutgoingGain = volume;
    }

    public void Mute(bool muted)
    {
        lock (_gate)
        {
            _muted = muted;
            if (muted) Array.Clear(_packet);
            Control(muted ? (byte)1 : (byte)2);
        }
    }

    public void Control(byte value)
    {
        if (!_send.Writer.TryWrite([value])) Fail("Call connection interrupted.");
    }

    public async Task ConnectAsync()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        await Task.WhenAll(_audio.WaitForConnectionAsync(timeout.Token), _video.WaitForConnectionAsync(timeout.Token));
        _graph!.Start();
        _ = Task.Run(() => RunAsync(SendAudioAsync));
        _ = Task.Run(() => RunAsync(ReceiveAudioAsync));
        _ = Task.Run(() => RunAsync(ReceiveVideoAsync));
    }

    private async Task RunAsync(Func<Task> work)
    {
        try { await work(); }
        catch (Exception) { Fail("Call ended."); }
    }

    private void Fail(string reason)
    {
        if (!_stop.IsCancellationRequested) Failed?.Invoke(reason);
    }

    private async Task SendAudioAsync()
    {
        await foreach (var packet in _send.Reader.ReadAllAsync(_stop.Token))
        {
            if (_muted && packet.Length > 1) Array.Clear(packet);
            await _audio.WriteAsync(packet, _stop.Token);
        }
    }

    private async Task ReceiveAudioAsync()
    {
        var data = new byte[1920];
        while (!_stop.IsCancellationRequested)
        {
            await _audio.ReadExactlyAsync(data, _stop.Token);
            Play(data);
        }
    }

    private async Task ReceiveVideoAsync()
    {
        var header = new byte[9];
        while (!_stop.IsCancellationRequested)
        {
            await _video.ReadExactlyAsync(header, _stop.Token);
            var width = BinaryPrimitives.ReadInt32LittleEndian(header);
            var height = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
            if (width is < 1 or > 1920 || height is < 1 or > 1920) throw new IOException();
            var pixels = new byte[width * height * 4];
            await _video.ReadExactlyAsync(pixels, _stop.Token);
            Publish(pixels, width, height, false, (header[8] & 3) * 90);
        }
    }

    private void Publish(byte[] pixels, int width, int height, bool local, int rotation)
    {
        var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        image.Freeze();
        Image?.Invoke(image, local, rotation);
    }

    public async Task StartCameraAsync()
    {
        var config = new MediaCaptureInitializationSettings
        {
            StreamingCaptureMode = StreamingCaptureMode.Video, MemoryPreference = MediaCaptureMemoryPreference.Cpu
        };
        if (AppHost.Current.Settings.Current.CallCamera is { Length: > 0 } raw)
        {
            using var json = JsonDocument.Parse(raw);
            var path = json.RootElement.GetProperty("id").GetString();
            var devices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
            var selected = devices.FirstOrDefault(d => string.Equals(d.Id, path, StringComparison.OrdinalIgnoreCase));
            if (selected == null) throw new IOException("Camera unavailable.");
            config.VideoDeviceId = selected.Id;
        }
        _stop.Token.ThrowIfCancellationRequested();
        var capture = _camera = new MediaCapture();
        await capture.InitializeAsync(config);
        var source = capture.FrameSources.Values.First(s => s.Info.SourceKind == MediaFrameSourceKind.Color &&
            s.Info.MediaStreamType is MediaStreamType.VideoPreview or MediaStreamType.VideoRecord);
        var width = source.CurrentFormat.VideoFormat.Width;
        var height = source.CurrentFormat.VideoFormat.Height;
        var scale = Math.Min(1, 640d / Math.Max(width, height));
        var size = new BitmapSize { Width = (uint)(width * scale) & ~1u, Height = (uint)(height * scale) & ~1u };
        var reader = await capture.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Bgra8, size);
        if (_stop.IsCancellationRequested || capture != _camera) { reader.Dispose(); throw new OperationCanceledException(); }
        _reader = reader;
        reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
        reader.FrameArrived += OnFrame;
        if (await reader.StartAsync() != MediaFrameReaderStartStatus.Success) throw new IOException("Camera unavailable.");
    }

    private async void OnFrame(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
    {
        if (_stop.IsCancellationRequested || sender != _reader || Environment.TickCount64 - _lastFrame < 66 ||
            Interlocked.Exchange(ref _processing, 1) != 0) return;
        try
        {
            if (!_video.IsConnected) return;
            using var frame = sender.TryAcquireLatestFrame();
            using var bitmap = frame?.VideoMediaFrame?.SoftwareBitmap;
            if (bitmap == null) return;
            _lastFrame = Environment.TickCount64;
            var w = bitmap.PixelWidth;
            var h = bitmap.PixelHeight;
            var pixels = new byte[w*h*4];
            bitmap.CopyToBuffer(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(pixels));
            if (sender != _reader) return;
            Publish(pixels, w, h, true, 0);
            var header = new byte[8];
            BinaryPrimitives.WriteInt32LittleEndian(header, w);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), h);
            await _video.WriteAsync(header, _stop.Token);
            await _video.WriteAsync(pixels, _stop.Token);
        }
        catch (Exception) { if (sender == _reader) Fail("Camera stopped."); }
        finally { Volatile.Write(ref _processing, 0); }
    }

    public void StopCamera()
    {
        var reader = _reader;
        _reader = null;
        if (reader != null) { reader.FrameArrived -= OnFrame; reader.Dispose(); }
        _camera?.Dispose();
        _camera = null;
    }

    public void Dispose()
    {
        if (_stop.IsCancellationRequested) return;
        _stop.Cancel();
        _send.Writer.TryComplete();
        _audio.Dispose();
        _video.Dispose();
        _graph?.Dispose();
        StopCamera();
    }
}
