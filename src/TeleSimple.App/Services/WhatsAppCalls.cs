using System.IO;
using System.Media;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TeleSimple.Core;
using TeleSimple.Core.Telegram;
using TeleSimple.Core.WhatsApp;
using TeleSimple.ViewModels;
using TeleSimple.Views;

namespace TeleSimple.Services;

internal sealed class WhatsAppCalls : IDisposable
{
    private readonly WaSession _session;
    private WhatsAppCall? _active;
    private CallWindow? _window;
    private bool _disposed;

    public WhatsAppCalls(WaSession session)
    {
        _session = session;
        session.CallChanged += OnCall;
        AppLock.LockChanged += OnLock;
    }

    public Task Dial(long chatId, bool video)
    {
        if (AppLock.IsLocked || _disposed) return Task.CompletedTask;
        if (_active is { IsLive: true }) { _window?.Activate(); return Task.CompletedTask; }
        var call = Show(chatId, "", video);
        return call.StartAsync(video);
    }

    private WhatsAppCall Show(long chatId, string offer, bool video)
    {
        _window?.Close();
        var call = _active = new WhatsAppCall(_session, chatId, offer, video);
        var window = _window = new CallWindow { DataContext = call };
        window.Closed += (_, _) =>
        {
            if (_active == call) { _window = null; _active = null; }
        };
        call.Finished += async () =>
        {
            await Task.Delay(2500);
            if (window.IsLoaded) window.Close();
        };
        window.Show();
        window.Activate();
        return call;
    }

    private void OnCall(WaCallEvent change) => AppHost.Current.Post(() =>
    {
        if (_disposed || AppLock.IsLocked) return;
        if (change.State == "offer")
        {
            if (_active is not { IsLive: true }) Show(change.ChatId, change.Id, change.Video);
            return;
        }
        _active?.Update(change);
    });

    private void OnLock(bool locked)
    {
        if (!locked) return;
        _active?.End("Locked");
        _window?.Close();
    }

    public void Dispose()
    {
        _disposed = true;
        _session.CallChanged -= OnCall;
        AppLock.LockChanged -= OnLock;
        _active?.End("Account closed");
        _window?.Close();
    }
}

internal sealed partial class WhatsAppCall : ObservableObject
{
    private readonly WaSession _session;
    private readonly long _chatId;
    private readonly string _offer;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly long _started = Environment.TickCount64;
    private long? _connected;
    private SoundPlayer? _ring;
    private WhatsAppMedia? _media;
    private bool _upgrade;
    public event Action? Finished;
    public string Title { get; }
    public AvatarModel Avatar { get; }
    public bool OfferedVideo { get; }
    public bool NeedsRating => false;
    public bool SupportsVideo => _chatId > 0;
    public string? Emojis => null;
    public bool HasRemoteVideo => RemoteVideo != null;
    public bool HasLocalVideo => LocalVideo != null;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _isLive = true;
    [ObservableProperty] private bool _isRinging;
    [ObservableProperty] private bool _isMuted;
    [ObservableProperty] private bool _remoteMuted;
    [ObservableProperty] private bool _isVideoOn;
    [ObservableProperty] private double _remoteRotation;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasRemoteVideo))] private ImageSource? _remoteVideo;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasLocalVideo))] private ImageSource? _localVideo;

    public WhatsAppCall(WaSession session, long chatId, string offer, bool video)
    {
        _session = session;
        _chatId = chatId;
        _offer = offer;
        OfferedVideo = video;
        var chat = session.Cache.GetChat(chatId);
        Title = chat?.Title ?? ChatInfo.UserName(session.Cache.GetUser(chatId));
        Avatar = chat == null ? AvatarModel.ForUser(session, session.Cache.GetUser(chatId)) : AvatarModel.ForChat(session, chat);
        IsRinging = offer.Length > 0;
        Status = IsRinging ? video ? "Incoming WhatsApp video call" : "Incoming WhatsApp call" : "Starting WhatsApp call…";
        if (IsRinging && AppHost.Current.Settings.Current.NotificationSound)
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Media", "Ring01.wav");
            if (File.Exists(path))
            {
                try { _ring = new SoundPlayer(path); _ring.PlayLooping(); }
                catch (Exception ex) when (ex is IOException or InvalidOperationException) { _ring?.Dispose(); _ring = null; }
            }
        }
        _timer.Tick += (_, _) =>
        {
            if (_connected is long time)
                Status = _upgrade ? "Video requested · Click camera to join" : Formatting.Duration((int)((Environment.TickCount64 - time) / 1000));
            else if (Environment.TickCount64 - _started > 75000) End("No answer");
        };
        _timer.Start();
    }

    private void StopRinging()
    {
        IsRinging = false;
        _ring?.Stop();
        _ring?.Dispose();
        _ring = null;
    }

    [RelayCommand] private Task Accept() => StartAsync(false);
    [RelayCommand] private Task AcceptVideo() => StartAsync(true);

    public async Task StartAsync(bool video)
    {
        if (!IsLive || _media != null) return;
        StopRinging();
        VoicePlayer.Stop();
        Status = "Connecting…";
        var failure = "Check your microphone and speaker settings.";
        try
        {
            var media = _media = new WhatsAppMedia();
            media.Failed += reason => AppHost.Current.Post(() => End(reason));
            media.Image += (image, local, angle) => AppHost.Current.Post(() =>
            {
                if (!IsLive) return;
                if (local) { if (IsVideoOn) LocalVideo = image; }
                else { RemoteRotation = angle; RemoteVideo = image; }
            });
            await media.PrepareAsync();
            if (!IsLive) return;
            if (video)
            {
                failure = "Camera unavailable. Check camera permissions.";
                await media.StartCameraAsync();
                if (!IsLive) return;
                IsVideoOn = true;
            }
            failure = "WhatsApp couldn’t connect the call.";
            // The two servers already exist. A client may open a Windows pipe before
            // WaitForConnectionAsync, which then completes as soon as we observe it.
            await _session.StartCallAsync(_chatId, media.Token, _offer, video);
            if (IsLive) await media.ConnectAsync();
        }
        catch (Exception) { End(failure); }
    }

    public void Update(WaCallEvent e)
    {
        if (!IsLive) return;
        if (e.State == "disconnected") { End("Connection lost"); return; }
        if (e.Token.Length == 0)
        {
            if (_offer.Length == 0 || e.Id != _offer) return;
            if (_chatId < 0 && !IsRinging) return;
            if (e.State == "elsewhere" || (IsRinging && e.State == "accept")) End("Answered elsewhere");
            else if (e.State is "missed" or "terminate" || (IsRinging && e.State == "reject")) End("Call ended");
            return;
        }
        if (e.Token != _media?.Token) return;
        switch (e.State)
        {
            case "calling": Status = _offer.Length == 0 ? "Calling…" : "Connecting…"; break;
            case "connected":
                _connected = Environment.TickCount64;
                Status = "0:00";
                OnPropertyChanged(nameof(Connected));
                ToggleMuteCommand.NotifyCanExecuteChanged();
                ToggleVideoCommand.NotifyCanExecuteChanged();
                break;
            case "muted": RemoteMuted = true; break;
            case "unmuted": RemoteMuted = false; break;
            case "upgrade": _upgrade = true; break;
            case "cancel_upgrade": _upgrade = false; break;
            case "camera_off": StopVideo(); break;
            case "hidden": RemoteVideo = null; break;
            case "timeout": End("No answer"); break;
            case "failed": End("WhatsApp couldn’t connect the call."); break;
            case "ended": End("Call ended"); break;
        }
    }

    public void SetVolume(double volume) => _media?.SetVolume(volume);
    public bool Connected => IsLive && _connected != null;
    [RelayCommand(CanExecute = nameof(Connected))]
    private void ToggleMute()
    {
        IsMuted = !IsMuted;
        _media?.Mute(IsMuted);
    }

    private void StopVideo()
    {
        _upgrade = false;
        IsVideoOn = false;
        LocalVideo = null;
        _media?.StopCamera();
    }

    [RelayCommand(CanExecute = nameof(Connected))]
    private async Task ToggleVideo()
    {
        if (_media == null || !Connected || !SupportsVideo) return;
        if (IsVideoOn) { StopVideo(); _media.Control(4); return; }
        try
        {
            await _media.StartCameraAsync();
            if (!IsLive) return;
            _upgrade = false;
            IsVideoOn = true;
            _media.Control(3);
        }
        catch (Exception)
        {
            StopVideo();
            if (IsLive) MainViewModel.Notify("Camera unavailable. Check your camera settings.", true);
        }
    }

    [RelayCommand] private void HangUp() => End("Call ended");
    [RelayCommand]
    private async Task Decline()
    {
        if (!IsRinging) return;
        End("Declined");
        try { await _session.DeclineCallAsync(_offer); }
        catch (Exception) { MainViewModel.Notify("Couldn’t send the decline to WhatsApp.", true); }
    }

    public void End(string status)
    {
        if (!IsLive) return;
        IsLive = false;
        OnPropertyChanged(nameof(Connected));
        StopRinging();
        _timer.Stop();
        _media?.Dispose();
        RemoteVideo = LocalVideo = null;
        Status = status;
        Finished?.Invoke();
    }
}
