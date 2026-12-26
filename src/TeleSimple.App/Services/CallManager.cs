using System.IO;
using System.Media;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TdLib;
using TeleSimple.Core;
using TeleSimple.Core.Calls;
using TeleSimple.Core.Diagnostics;
using TeleSimple.Core.Telegram;
using TeleSimple.ViewModels;
using TeleSimple.Views;

namespace TeleSimple.Services;

/// <summary>
/// Telegram private voice/video calls. TDLib drives the call state (createCall, acceptCall,
/// discardCall, key exchange, servers) just as official clients use it; <see cref="CallEngine"/>
/// (NTgCalls) carries the media. One call at a time, like the official apps.
/// </summary>
public sealed class CallManager : IDisposable
{
    public static CallManager? Current { get; private set; }

    private static CallEngine? _engine;
    private readonly TdSession _session;
    private CallViewModel? _call;
    private CallWindow? _window;

    public CallManager(TdSession session)
    {
        _session = session;
        Current = this;
        session.Cache.CallUpdated += OnCallUpdated;
        session.Cache.CallSignalingReceived += OnSignaling;
        _ = RefreshDevicesAsync();
    }

    public static bool IsAvailable => CallEngine.IsAvailable(out _);

    public bool InCall => _call != null;

    private static CallEngine Engine
    {
        get
        {
            if (_engine != null) return _engine;
            _engine = new CallEngine();
            _engine.Signaling += (userId, data) => Current?.OnEngineSignal(userId, data);
            _engine.ConnectionChanged += (userId, state) => AppHost.Current.Post(() => Current?.OnEngineConnection(userId, state));
            _engine.RemoteVideo += (userId, frame) => Current?._call?.PushRemote(userId, frame);
            _engine.LocalVideo += (userId, frame) => Current?._call?.PushLocal(userId, frame);
            _engine.RemoteMediaChanged += (userId, muted, videoOff) => AppHost.Current.Post(() => Current?._call?.SetRemoteMedia(userId, muted, videoOff));
            return _engine;
        }
    }

    /// <summary>Last enumerated devices (refreshed when a call starts and from Settings).</summary>
    public static CallDeviceList Devices { get; private set; } = CallDeviceList.Empty;

    public static async Task<CallDeviceList> RefreshDevicesAsync()
    {
        Devices = await CallDevices.EnumerateAsync();
        return Devices;
    }

    internal static CallMedia MediaFor(bool video)
    {
        var s = AppHost.Current.Settings.Current;
        string? Valid(string? id, IReadOnlyList<CallDevice> list) => id != null && list.Any(d => d.Id == id) ? id : null;
        var camera = Valid(s.CallCamera, Devices.Cameras) ?? Devices.Cameras.FirstOrDefault()?.Id;
        return new CallMedia(Valid(s.CallMicrophone, Devices.Microphones), Valid(s.CallSpeaker, Devices.Speakers), camera, video);
    }

    /// <summary>Places a call to a user (from a chat header or profile).</summary>
    public async Task StartAsync(long userId, bool video)
    {
        if (!CallEngine.IsAvailable(out var error)) { MainViewModel.Notify(error ?? "Calls aren't available.", true); return; }
        if (_call != null) { _window?.Activate(); return; }
        try
        {
            await RefreshDevicesAsync();
            var full = await _session.GetUserFullInfoAsync(userId);
            if (!full.CanBeCalled) { MainViewModel.Notify("This person's privacy settings don't allow calls.", true); return; }
            if (video && !full.SupportsVideoCalls) video = false;
            var user = _session.Cache.GetUser(userId);
            Show(new CallViewModel(this, _session, userId, user, isOutgoing: true, video));
            var id = await _session.CreateCallAsync(userId, video);
            _call?.Bind(id.Id);
        }
        catch (TdRequestException ex)
        {
            _call?.End(ex.Message);
            MainViewModel.Notify(ex.Message, true);
        }
        catch (InvalidOperationException ex)
        {
            _call?.End(ex.Message);
            MainViewModel.Notify(ex.Message, true);
        }
    }

    private void Show(CallViewModel vm)
    {
        _call = vm;
        _window = new CallWindow { DataContext = vm };
        _window.Closed += (_, _) => { if (_call == vm && !vm.IsLive) Detach(vm); };
        _window.Show();
        _window.Activate();
    }

    internal void Detach(CallViewModel vm)
    {
        if (_call != vm) return;
        _call = null;
        var w = _window;
        _window = null;
        if (w is { IsLoaded: true }) w.Close();
    }

    private void OnCallUpdated(TdApi.Call call) => AppHost.Current.Post(() =>
    {
        if (_call != null && (_call.CallId == call.Id || (_call.CallId == 0 && call.IsOutgoing && call.UserId == _call.UserId)))
        {
            _call.Apply(call);
            return;
        }
        if (call.IsOutgoing || call.State is not TdApi.CallState.CallStatePending) return;
        if (_call != null)
        {
            // Busy: decline the second call, as official apps do.
            _ = _session.DiscardCallAsync(call.Id, false, 0, call.IsVideo);
            return;
        }
        if (!CallEngine.IsAvailable(out _))
        {
            MainViewModel.Notify("Incoming call — calls can't be answered in this installation.", true);
            return;
        }
        var vm = new CallViewModel(this, _session, call.UserId, _session.Cache.GetUser(call.UserId), isOutgoing: false, call.IsVideo);
        vm.Bind(call.Id);
        Show(vm);
        vm.Apply(call);
    });

    private void OnSignaling(int callId, byte[] data)
    {
        var c = _call;
        if (c == null || c.CallId != callId || _engine == null) return;
        _engine.Signal(c.UserId, data);
    }

    private void OnEngineSignal(long userId, byte[] data)
    {
        var c = _call;
        if (c == null || c.UserId != userId || c.CallId == 0) return;
        _session.SendCallSignaling(c.CallId, data);
    }

    private void OnEngineConnection(long userId, CallConnection state)
    {
        if (_call?.UserId == userId) _call.OnConnection(state);
    }

    internal void ConnectMedia(CallViewModel vm, TdApi.CallState.CallStateReady ready, bool isOutgoing)
    {
        try
        {
            Engine.Prepare(vm.UserId, MediaFor(vm.IsVideoOn));
            Engine.Connect(vm.UserId, ready, isOutgoing);
        }
        catch (InvalidOperationException ex)
        {
            Log.Error("calls", "Couldn't start call media", ex);
            vm.FailMedia(ex.Message);
        }
    }

    internal void SetVideo(CallViewModel vm, bool on)
    {
        try { _engine?.SetMedia(vm.UserId, MediaFor(on)); }
        catch (InvalidOperationException ex) { MainViewModel.Notify("Camera: " + ex.Message, true); }
    }

    internal void SetMuted(CallViewModel vm, bool muted) => _engine?.SetMuted(vm.UserId, muted);

    internal void StopMedia(CallViewModel vm) => _engine?.Stop(vm.UserId);

    public void Dispose()
    {
        _session.Cache.CallUpdated -= OnCallUpdated;
        _session.Cache.CallSignalingReceived -= OnSignaling;
        if (_call != null) _ = _call.HangUpCommand.ExecuteAsync(null);
        if (Current == this) Current = null;
    }
}

public sealed partial class CallViewModel : ObservableObject
{
    private readonly CallManager _manager;
    private readonly TdSession _session;
    private readonly DispatcherTimer _timer;
    private DateTimeOffset? _connectedAt;
    private bool _mediaStarted;
    private bool _ended;
    private SoundPlayer? _ring;
    private WriteableBitmap? _remoteBitmap, _localBitmap;
    private int _remotePending, _localPending;

    public long UserId { get; }
    public int CallId { get; private set; }
    public bool IsOutgoing { get; }
    public bool SupportsVideo => true;
    public AvatarModel Avatar { get; }
    public string Title { get; }

    [ObservableProperty] private string _status = "";
    [ObservableProperty] private string? _emojis;
    [ObservableProperty] private bool _isRinging;
    [ObservableProperty] private bool _isLive;
    [ObservableProperty] private bool _isMuted;
    [ObservableProperty] private bool _isVideoOn;
    [ObservableProperty] private bool _offeredVideo;
    [ObservableProperty] private bool _hasRemoteVideo;
    [ObservableProperty] private bool _hasLocalVideo;
    [ObservableProperty] private bool _remoteMuted;
    [ObservableProperty] private bool _needsRating;
    [ObservableProperty] private ImageSource? _remoteVideo;
    [ObservableProperty] private ImageSource? _localVideo;
    [ObservableProperty] private double _remoteRotation;

    public CallViewModel(CallManager manager, TdSession session, long userId, TdApi.User? user, bool isOutgoing, bool video)
    {
        _manager = manager;
        _session = session;
        UserId = userId;
        IsOutgoing = isOutgoing;
        IsVideoOn = video && isOutgoing;
        OfferedVideo = video;
        Avatar = AvatarModel.ForUser(session, user);
        Title = ChatInfo.UserName(user);
        Status = isOutgoing ? "Requesting…" : video ? "Incoming video call" : "Incoming call";
        IsRinging = !isOutgoing;
        IsLive = true;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => { if (_connectedAt is { } t) Status = Formatting.Duration((int)(DateTimeOffset.Now - t).TotalSeconds); };
        if (!isOutgoing) StartRinging();
    }

    public void Bind(int callId) => CallId = callId;

    private void StartRinging()
    {
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Media", "Ring01.wav");
            if (!File.Exists(path) || !AppHost.Current.Settings.Current.NotificationSound) return;
            _ring = new SoundPlayer(path);
            _ring.PlayLooping();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException) { _ring = null; }
    }

    private void StopRinging()
    {
        _ring?.Stop();
        _ring?.Dispose();
        _ring = null;
        IsRinging = false;
    }

    public void Apply(TdApi.Call call)
    {
        if (_ended && call.State is not TdApi.CallState.CallStateDiscarded) return;
        switch (call.State)
        {
            case TdApi.CallState.CallStatePending p:
                if (IsOutgoing) Status = p.IsReceived ? "Ringing…" : p.IsCreated ? "Waiting…" : "Requesting…";
                break;
            case TdApi.CallState.CallStateExchangingKeys:
                StopRinging();
                Status = "Connecting…";
                break;
            case TdApi.CallState.CallStateReady r:
                StopRinging();
                Emojis = r.Emojis is { Length: > 0 } e ? string.Join(" ", e) : null;
                if (!_mediaStarted)
                {
                    _mediaStarted = true;
                    Status = "Connecting…";
                    _manager.ConnectMedia(this, r, call.IsOutgoing);
                }
                break;
            case TdApi.CallState.CallStateHangingUp:
                Status = "Ending…";
                break;
            case TdApi.CallState.CallStateDiscarded d:
                End(d.Reason switch
                {
                    TdApi.CallDiscardReason.CallDiscardReasonMissed => IsOutgoing ? "No answer" : "Missed call",
                    TdApi.CallDiscardReason.CallDiscardReasonDeclined => IsOutgoing ? "Busy" : "Declined",
                    TdApi.CallDiscardReason.CallDiscardReasonDisconnected => "Connection lost",
                    _ => "Call ended",
                }, d.NeedRating);
                break;
            case TdApi.CallState.CallStateError err:
                End(string.IsNullOrEmpty(err.Error?.Message) ? "Call failed" : TdErrors.Describe(err.Error));
                break;
        }
    }

    public void OnConnection(CallConnection state)
    {
        switch (state)
        {
            case CallConnection.Connected when _connectedAt == null:
                _connectedAt = DateTimeOffset.Now;
                Status = "00:00";
                _timer.Start();
                break;
            case CallConnection.Failed:
                _ = DiscardAsync(disconnected: true);
                break;
        }
    }

    public void FailMedia(string message)
    {
        MainViewModel.Notify("Call audio couldn't start: " + message, true);
        _ = DiscardAsync(disconnected: true);
    }

    public void SetRemoteMedia(long userId, bool muted, bool videoOff)
    {
        if (userId != UserId) return;
        RemoteMuted = muted;
        if (videoOff) HasRemoteVideo = false;
    }

    public void End(string status, bool needRating = false)
    {
        if (_ended) return;
        _ended = true;
        StopRinging();
        _timer.Stop();
        _manager.StopMedia(this);
        Status = status;
        IsLive = false;
        NeedsRating = needRating && _connectedAt != null;
        var close = new DispatcherTimer { Interval = TimeSpan.FromSeconds(NeedsRating ? 12 : 2.5) };
        close.Tick += (_, _) => { close.Stop(); _manager.Detach(this); };
        close.Start();
    }

    private async Task DiscardAsync(bool disconnected)
    {
        if (CallId == 0 || _ended) { if (CallId == 0) End("Call cancelled"); return; }
        var duration = _connectedAt is { } t ? (int)(DateTimeOffset.Now - t).TotalSeconds : 0;
        try { await _session.DiscardCallAsync(CallId, disconnected, duration, IsVideoOn || OfferedVideo); }
        catch (TdRequestException ex) { End(ex.Message); }
    }

    [RelayCommand]
    private async Task Accept() => await AcceptCore(video: false);

    [RelayCommand]
    private async Task AcceptVideo() => await AcceptCore(video: true);

    private async Task AcceptCore(bool video)
    {
        if (CallId == 0 || !IsRinging) return;
        IsVideoOn = video;
        StopRinging();
        Status = "Connecting…";
        try { await _session.AcceptCallAsync(CallId); }
        catch (TdRequestException ex) { End(ex.Message); }
        catch (InvalidOperationException ex) { End(ex.Message); }
    }

    [RelayCommand]
    private Task Decline() => DiscardAsync(disconnected: false);

    [RelayCommand]
    private Task HangUp() => DiscardAsync(disconnected: false);

    [RelayCommand]
    private void ToggleMute()
    {
        IsMuted = !IsMuted;
        _manager.SetMuted(this, IsMuted);
    }

    [RelayCommand]
    private void ToggleVideo()
    {
        IsVideoOn = !IsVideoOn;
        if (!IsVideoOn) { HasLocalVideo = false; LocalVideo = null; _localBitmap = null; }
        if (_mediaStarted) _manager.SetVideo(this, IsVideoOn);
    }

    [RelayCommand]
    private async Task Rate(string? stars)
    {
        if (!int.TryParse(stars, out var rating) || CallId == 0) return;
        NeedsRating = false;
        await MainViewModel.Try(() => _session.RateCallAsync(CallId, rating), "Thanks for the feedback");
        _manager.Detach(this);
    }

    // ---- video (frames arrive on native threads; only the newest pending frame is drawn)

    public void PushRemote(long userId, VideoFrame frame)
    {
        if (userId != UserId || Interlocked.Exchange(ref _remotePending, 1) == 1) return;
        AppHost.Current.Dispatcher.BeginInvoke(() =>
        {
            _remotePending = 0;
            _remoteBitmap = Draw(_remoteBitmap, frame);
            RemoteVideo = _remoteBitmap;
            RemoteRotation = frame.Rotation;
            HasRemoteVideo = true;
        }, DispatcherPriority.Render);
    }

    public void PushLocal(long userId, VideoFrame frame)
    {
        if (userId != UserId || !IsVideoOn || Interlocked.Exchange(ref _localPending, 1) == 1) return;
        AppHost.Current.Dispatcher.BeginInvoke(() =>
        {
            _localPending = 0;
            if (!IsVideoOn) return;
            _localBitmap = Draw(_localBitmap, frame);
            LocalVideo = _localBitmap;
            HasLocalVideo = true;
        }, DispatcherPriority.Render);
    }

    private static WriteableBitmap Draw(WriteableBitmap? bmp, VideoFrame f)
    {
        if (bmp == null || bmp.PixelWidth != f.Width || bmp.PixelHeight != f.Height)
            bmp = new WriteableBitmap(f.Width, f.Height, 96, 96, PixelFormats.Bgra32, null);
        bmp.WritePixels(new Int32Rect(0, 0, f.Width, f.Height), f.Bgra, f.Width * 4, 0);
        return bmp;
    }
}
