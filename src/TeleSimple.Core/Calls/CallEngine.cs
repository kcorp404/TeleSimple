using System.Runtime.InteropServices;
using System.Text;
using TdLib;
using TeleSimple.Core.Diagnostics;

namespace TeleSimple.Core.Calls;

public enum CallConnection { Connecting, Connected, Failed, Closed }

public sealed record CallDevice(string Name, string Id);

public sealed record CallDeviceList(IReadOnlyList<CallDevice> Microphones, IReadOnlyList<CallDevice> Speakers, IReadOnlyList<CallDevice> Cameras)
{
    public static readonly CallDeviceList Empty = new([], [], []);
}

/// <summary>Device choice for one call. Null ids mean "system default" (the first device).</summary>
public sealed record CallMedia(string? Microphone, string? Speaker, string? Camera, bool Video);

/// <summary>A decoded video frame in BGRA32 (ready for a WPF WriteableBitmap).</summary>
public sealed class VideoFrame(int width, int height, byte[] bgra, int rotation)
{
    public int Width { get; } = width;
    public int Height { get; } = height;
    public byte[] Bgra { get; } = bgra;
    public int Rotation { get; } = rotation;
}

/// <summary>
/// Media side of Telegram private calls, on NTgCalls. TDLib negotiates the call (createCall /
/// acceptCall / DH key exchange / servers) exactly as the official apps' tgcalls integration does;
/// this engine takes the resulting key, servers and protocol and runs the encrypted WebRTC media,
/// relaying tgcalls signalling through TDLib's sendCallSignalingData.
/// </summary>
public sealed unsafe class CallEngine : IDisposable
{
    private static readonly object LoadGate = new();
    private static bool? _available;
    private static string? _loadError;

    private readonly IntPtr _handle;
    // Delegates handed to native code must stay alive for the instance's lifetime.
    private readonly Ntg.SignalingCallback _onSignal;
    private readonly Ntg.ConnectionCallback _onConnection;
    private readonly Ntg.FramesCallback _onFrames;
    private readonly Ntg.RemoteSourceCallback _onRemote;
    private readonly Ntg.UpgradeCallback _onUpgrade;
    private readonly List<IntPtr> _allocations = [];
    private bool _disposed;

    public event Action<long, byte[]>? Signaling;
    public event Action<long, CallConnection>? ConnectionChanged;
    public event Action<long, VideoFrame>? RemoteVideo;
    public event Action<long, VideoFrame>? LocalVideo;
    /// <summary>(userId, remote muted, remote camera off)</summary>
    public event Action<long, bool, bool>? RemoteMediaChanged;

    /// <summary>True when ntgcalls.dll is present and loads.</summary>
    public static bool IsAvailable(out string? error)
    {
        lock (LoadGate)
        {
            if (_available == null)
            {
                try
                {
                    var version = Ntg.Str(Ntg.ntg_get_version());
                    Log.Info("calls", $"NTgCalls {version} loaded");
                    _available = true;
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
                {
                    _available = false;
                    _loadError = "The calls component (ntgcalls.dll) is missing from this installation.";
                    Log.Warn("calls", "NTgCalls unavailable", ex);
                }
            }
            error = _loadError;
            return _available.Value;
        }
    }

    /// <summary>The protocol this engine supports, in the form TDLib's createCall/acceptCall expect.</summary>
    public static TdApi.CallProtocol Protocol()
    {
        Ntg.Protocol p;
        Check(Ntg.ntg_get_protocol(&p), "get protocol");
        try
        {
            var versions = new string[(int)p.LibraryVersionsLen];
            for (var i = 0; i < versions.Length; i++) versions[i] = Ntg.Str(p.LibraryVersions[i]) ?? "";
            return new TdApi.CallProtocol
            {
                UdpP2p = p.UdpP2p != 0,
                UdpReflector = p.UdpReflector != 0,
                MinLayer = p.MinLayer,
                MaxLayer = p.MaxLayer,
                LibraryVersions = versions,
            };
        }
        finally
        {
            Ntg.ntg_protocol_free(&p);
        }
    }

    // ntg_get_media_devices aborts the process on some Windows setups (native fail-fast), so devices
    // are enumerated by the app (Core Audio / DirectShow) and passed in NTgCalls' own metadata format.

    /// <summary>NTgCalls metadata for the Windows default (index 0) or communications (index 1) audio device.</summary>
    public static string DefaultAudioDevice(bool microphone, bool communications = false) =>
        AudioDevice(microphone, communications ? 1 : 0, communications ? "communications" : "default");

    /// <summary>NTgCalls metadata for a specific Core Audio endpoint (index ≥ 2 selects by endpoint id).</summary>
    public static string AudioDevice(bool microphone, int index, string endpointId) =>
        System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["is_microphone"] = microphone, ["index"] = index, ["uid"] = endpointId, ["automatic_restart"] = true,
        });

    /// <summary>NTgCalls metadata for a camera (its DirectShow device path).</summary>
    public static string CameraDevice(string devicePath) =>
        System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object> { ["id"] = devicePath });

    public CallEngine()
    {
        if (!IsAvailable(out var error)) throw new InvalidOperationException(error);
        _handle = Ntg.ntg_instance_create();
        if (_handle == IntPtr.Zero) throw new InvalidOperationException("Couldn't start the calls engine: " + Ntg.LastError());
        _onSignal = (_, chat, data, len, _) =>
        {
            var bytes = new ReadOnlySpan<byte>(data, (int)len).ToArray();
            Safe(() => Signaling?.Invoke(chat, bytes));
        };
        _onConnection = (_, chat, info, _) => Safe(() => ConnectionChanged?.Invoke(chat, info.State switch
        {
            Ntg.ConnectionState.Connected => CallConnection.Connected,
            Ntg.ConnectionState.Failed or Ntg.ConnectionState.Timeout => CallConnection.Failed,
            Ntg.ConnectionState.Closed => CallConnection.Closed,
            _ => CallConnection.Connecting,
        }));
        _onFrames = (_, chat, mode, device, frames, count, _) =>
        {
            if (device != Ntg.StreamDevice.Camera || count == 0) return;
            var target = mode == Ntg.StreamMode.Playback ? RemoteVideo : LocalVideo;
            if (target == null) return;
            var f = frames[count - 1]; // newest frame only
            var frame = Convert(f);
            if (frame != null) Safe(() => target(chat, frame));
        };
        _onRemote = (_, chat, src, _) =>
        {
            if (src.Device == Ntg.StreamDevice.Camera)
                Safe(() => RemoteMediaChanged?.Invoke(chat, false, src.State != Ntg.StreamStatus.Active));
        };
        _onUpgrade = (_, chat, st, _) => Safe(() => RemoteMediaChanged?.Invoke(chat, st.Muted != 0, st.VideoStopped != 0 || st.VideoPaused != 0));
        Ntg.ntg_on_signaling_data_callback(_handle, _onSignal, IntPtr.Zero);
        Ntg.ntg_on_connection_change_callback(_handle, _onConnection, IntPtr.Zero);
        Ntg.ntg_on_frames_callback(_handle, _onFrames, IntPtr.Zero);
        Ntg.ntg_on_remote_source_change_callback(_handle, _onRemote, IntPtr.Zero);
        Ntg.ntg_on_upgrade_callback(_handle, _onUpgrade, IntPtr.Zero);
    }

    private static void Safe(Action a)
    {
        try { a(); } catch (Exception ex) { Log.Error("calls", "Call event handler failed", ex); }
    }

    private static void Check(int result, string what)
    {
        if (result != Ntg.Ok) throw new InvalidOperationException($"Call {what} failed ({result}): {Ntg.LastError()}");
    }

    /// <summary>Prepares media for a call that TDLib has created or accepted.</summary>
    /// <summary>True once any call media has run in this process (see App shutdown).</summary>
    public static bool MediaWasUsed { get; private set; }

    public void Prepare(long userId, CallMedia media)
    {
        MediaWasUsed = true;
        Check(Ntg.ntg_create_p2p_call(_handle, userId), "setup");
        SetMedia(userId, media);
    }

    /// <summary>(Re)selects microphone, speaker and camera; turning video on/off goes through here too.</summary>
    public void SetMedia(long userId, CallMedia media)
    {
        var mic = new Ntg.AudioDescription { MediaSource = Ntg.MediaSource.Device, SampleRate = 48000, ChannelCount = 1, Input = Utf8(media.Microphone ?? DefaultAudioDevice(true)) };
        var spk = new Ntg.AudioDescription { MediaSource = Ntg.MediaSource.Device, SampleRate = 48000, ChannelCount = 2, Input = Utf8(media.Speaker ?? DefaultAudioDevice(false)) };
        var camId = media.Video ? media.Camera : null;
        var cam = new Ntg.VideoDescription { MediaSource = Ntg.MediaSource.Device, Width = 1280, Height = 720, Fps = 30, Input = Utf8(camId ?? "") };

        var capture = new Ntg.MediaDescription { Microphone = &mic, Camera = camId != null ? &cam : null };
        Check(Ntg.ntg_set_stream_sources(_handle, userId, Ntg.StreamMode.Capture, capture), "capture devices");
        var playback = new Ntg.MediaDescription { Speaker = &spk };
        Check(Ntg.ntg_set_stream_sources(_handle, userId, Ntg.StreamMode.Playback, playback), "speaker");
    }

    /// <summary>Starts the encrypted media connection once TDLib reports callStateReady.</summary>
    public void Connect(long userId, TdApi.CallState.CallStateReady ready, bool isOutgoing)
    {
        var key = ready.EncryptionKey ?? [];
        fixed (byte* k = key)
            Check(Ntg.ntg_skip_exchange(_handle, userId, k, (nuint)key.Length, (byte)(isOutgoing ? 1 : 0)), "key");

        var servers = ready.Servers ?? [];
        var native = new Ntg.RtcServer[servers.Length];
        var tags = new List<GCHandle>();
        try
        {
            for (var i = 0; i < servers.Length; i++)
            {
                var s = servers[i];
                var n = new Ntg.RtcServer
                {
                    Id = (ulong)s.Id,
                    Ipv4 = Utf8(s.IpAddress ?? ""),
                    Ipv6 = Utf8(s.Ipv6Address ?? ""),
                    Port = (ushort)s.Port,
                    Username = Utf8(""),
                    Password = Utf8(""),
                };
                switch (s.Type)
                {
                    case TdApi.CallServerType.CallServerTypeTelegramReflector r:
                    {
                        n.Turn = 1;
                        n.Tcp = (byte)(r.IsTcp ? 1 : 0);
                        var tag = r.PeerTag ?? [];
                        var h = GCHandle.Alloc(tag, GCHandleType.Pinned);
                        tags.Add(h);
                        n.PeerTag = (byte*)h.AddrOfPinnedObject();
                        n.PeerTagLen = (nuint)tag.Length;
                        break;
                    }
                    case TdApi.CallServerType.CallServerTypeWebrtc w:
                        n.Username = Utf8(w.Username ?? "");
                        n.Password = Utf8(w.Password ?? "");
                        n.Turn = (byte)(w.SupportsTurn ? 1 : 0);
                        n.Stun = (byte)(w.SupportsStun ? 1 : 0);
                        break;
                }
                native[i] = n;
            }
            var versions = (ready.Protocol?.LibraryVersions ?? []).Select(Utf8).ToArray();
            fixed (Ntg.RtcServer* sp = native)
            fixed (IntPtr* vp = versions)
                Check(Ntg.ntg_connect_p2p(_handle, userId, sp, (nuint)native.Length, vp, (nuint)versions.Length,
                    (byte)(ready.AllowP2p ? 1 : 0), Utf8(ready.CustomParameters ?? "")), "connect");
        }
        finally
        {
            foreach (var h in tags) h.Free();
        }
    }

    public void Signal(long userId, byte[] data)
    {
        fixed (byte* d = data)
        {
            var r = Ntg.ntg_send_signaling_data(_handle, userId, d, (nuint)data.Length);
            if (r != Ntg.Ok) Log.Debug("calls", $"signaling not delivered ({r})");
        }
    }

    public void SetMuted(long userId, bool muted)
    {
        byte ok;
        var r = muted ? Ntg.ntg_mute(_handle, userId, &ok) : Ntg.ntg_unmute(_handle, userId, &ok);
        if (r != Ntg.Ok) Log.Debug("calls", $"mute toggle failed ({r})");
    }

    public void Stop(long userId)
    {
        var r = Ntg.ntg_stop(_handle, userId);
        if (r != Ntg.Ok && r != -201) Log.Debug("calls", $"stop returned {r}");
        FreeAllocations();
    }

    private IntPtr Utf8(string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s + "\0");
        var p = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, p, bytes.Length);
        lock (_allocations) _allocations.Add(p);
        return p;
    }

    private void FreeAllocations()
    {
        lock (_allocations)
        {
            foreach (var p in _allocations) Marshal.FreeHGlobal(p);
            _allocations.Clear();
        }
    }

    /// <summary>I420 (or packed RGBA/BGRA) → BGRA32.</summary>
    private static VideoFrame? Convert(Ntg.Frame f)
    {
        int w = f.FrameData.Width, h = f.FrameData.Height;
        if (w <= 0 || h <= 0 || f.Data == null) return null;
        var len = (long)f.DataLen;
        var outBuf = new byte[w * h * 4];
        if (len >= (long)w * h * 4)
        {
            new ReadOnlySpan<byte>(f.Data, w * h * 4).CopyTo(outBuf);
            return new VideoFrame(w, h, outBuf, f.FrameData.Rotation * 90);
        }
        var cw = (w + 1) / 2;
        var ch = (h + 1) / 2;
        if (len < (long)w * h + 2L * cw * ch) return null;
        byte* yP = f.Data, uP = f.Data + w * h, vP = uP + cw * ch;
        fixed (byte* o = outBuf)
        {
            for (var y = 0; y < h; y++)
            {
                var row = o + y * w * 4;
                var yRow = yP + y * w;
                var uRow = uP + (y >> 1) * cw;
                var vRow = vP + (y >> 1) * cw;
                for (var x = 0; x < w; x++)
                {
                    var Y = yRow[x] - 16;
                    var U = uRow[x >> 1] - 128;
                    var V = vRow[x >> 1] - 128;
                    var c = 298 * Y;
                    row[x * 4 + 0] = Clamp((c + 516 * U + 128) >> 8);
                    row[x * 4 + 1] = Clamp((c - 100 * U - 208 * V + 128) >> 8);
                    row[x * 4 + 2] = Clamp((c + 409 * V + 128) >> 8);
                    row[x * 4 + 3] = 255;
                }
            }
        }
        return new VideoFrame(w, h, outBuf, f.FrameData.Rotation * 90);
    }

    private static byte Clamp(int v) => (byte)(v < 0 ? 0 : v > 255 ? 255 : v);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Ntg.ntg_instance_destroy(_handle);
        FreeAllocations();
    }
}
