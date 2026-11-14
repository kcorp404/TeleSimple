using System.Runtime.InteropServices;

namespace TeleSimple.Core.Calls;

/// <summary>
/// P/Invoke surface of NTgCalls 3.x (ntgcalls.h, C API). NTgCalls is the WebRTC-based media
/// engine that speaks Telegram's tgcalls protocol; TDLib does the call signalling and key
/// exchange, NTgCalls carries audio and video. Only the private-call subset is bound.
/// </summary>
internal static unsafe partial class Ntg
{
    private const string Lib = "ntgcalls";

    public const int Ok = 0;

    public enum MediaSource { Unknown, File, Shell, Ffmpeg, Device, Desktop, External }
    public enum StreamMode { Capture, Playback }
    public enum StreamDevice { Microphone, Speaker, Camera, Screen }
    public enum ConnectionState { Connecting, Connected, Failed, Timeout, Closed }
    public enum StreamStatus { Active, Paused, Idling }

    [StructLayout(LayoutKind.Sequential)]
    public struct AudioDescription
    {
        public MediaSource MediaSource;
        public uint SampleRate;
        public byte ChannelCount;
        public IntPtr Input;      // char*
        public byte KeepOpen;     // bool
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct VideoDescription
    {
        public MediaSource MediaSource;
        public short Width;
        public short Height;
        public byte Fps;
        public IntPtr Input;
        public byte KeepOpen;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MediaDescription
    {
        public AudioDescription* Microphone;
        public AudioDescription* Speaker;
        public VideoDescription* Camera;
        public VideoDescription* Screen;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DeviceInfo
    {
        public IntPtr Name;
        public IntPtr Metadata;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MediaDevices
    {
        public DeviceInfo* Microphone; public nuint MicrophoneLen;
        public DeviceInfo* Speaker; public nuint SpeakerLen;
        public DeviceInfo* Camera; public nuint CameraLen;
        public DeviceInfo* Screen; public nuint ScreenLen;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Protocol
    {
        public int MinLayer;
        public int MaxLayer;
        public byte UdpP2p;
        public byte UdpReflector;
        public IntPtr* LibraryVersions;
        public nuint LibraryVersionsLen;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RtcServer
    {
        public ulong Id;
        public IntPtr Ipv4;
        public IntPtr Ipv6;
        public ushort Port;
        public IntPtr Username;
        public IntPtr Password;
        public byte Turn;
        public byte Stun;
        public byte Tcp;
        public byte* PeerTag;
        public nuint PeerTagLen;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ConnectionInfo
    {
        public ConnectionState State;
        public int Kind;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RemoteSource
    {
        public uint Ssrc;
        public StreamStatus State;
        public StreamDevice Device;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MediaState
    {
        public byte Muted;
        public byte VideoPaused;
        public byte VideoStopped;
        public byte PresentationPaused;
        public byte PresentationStopped;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FrameData
    {
        public long AbsoluteCaptureTimestampMs;
        public int Rotation;
        public ushort Width;
        public ushort Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Frame
    {
        public long Ssrc;
        public byte* Data;
        public nuint DataLen;
        public FrameData FrameData;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void SignalingCallback(IntPtr handle, long chatId, byte* data, nuint len, IntPtr user);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void ConnectionCallback(IntPtr handle, long chatId, ConnectionInfo state, IntPtr user);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void FramesCallback(IntPtr handle, long chatId, StreamMode mode, StreamDevice device, Frame* frames, nuint count, IntPtr user);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void RemoteSourceCallback(IntPtr handle, long chatId, RemoteSource state, IntPtr user);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void UpgradeCallback(IntPtr handle, long chatId, MediaState state, IntPtr user);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr ntg_get_version();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr ntg_last_error();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr ntg_instance_create();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern void ntg_instance_destroy(IntPtr handle);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int ntg_get_protocol(Protocol* output);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern void ntg_protocol_free(Protocol* value);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int ntg_get_media_devices(MediaDevices* output);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern void ntg_media_devices_free(MediaDevices* value);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int ntg_create_p2p_call(IntPtr handle, long userId);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int ntg_skip_exchange(IntPtr handle, long userId, byte* key, nuint keyLen, byte isOutgoing);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int ntg_connect_p2p(IntPtr handle, long userId, RtcServer* servers, nuint serversLen, IntPtr* versions, nuint versionsLen, byte p2pAllowed, IntPtr customParameters);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int ntg_set_stream_sources(IntPtr handle, long chatId, StreamMode mode, MediaDescription media);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int ntg_send_signaling_data(IntPtr handle, long chatId, byte* data, nuint len);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int ntg_mute(IntPtr handle, long chatId, byte* output);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int ntg_unmute(IntPtr handle, long chatId, byte* output);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int ntg_stop(IntPtr handle, long chatId);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int ntg_on_signaling_data_callback(IntPtr handle, SignalingCallback cb, IntPtr user);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int ntg_on_connection_change_callback(IntPtr handle, ConnectionCallback cb, IntPtr user);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int ntg_on_frames_callback(IntPtr handle, FramesCallback cb, IntPtr user);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int ntg_on_remote_source_change_callback(IntPtr handle, RemoteSourceCallback cb, IntPtr user);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int ntg_on_upgrade_callback(IntPtr handle, UpgradeCallback cb, IntPtr user);

    public static string? Str(IntPtr p) => p == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(p);

    public static string LastError() => Str(ntg_last_error()) ?? "unknown error";
}
