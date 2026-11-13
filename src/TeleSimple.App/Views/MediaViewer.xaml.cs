using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TdLib;
using TeleSimple.Core;
using TeleSimple.Core.Telegram;
using TeleSimple.Services;
using TeleSimple.ViewModels;

namespace TeleSimple.Views;

/// <summary>
/// Full-window media viewer: photos (zoom, pan, copy) and videos (play/pause, seek, volume),
/// with left/right navigation through the chat's photos and videos (TDLib media search).
/// </summary>
public partial class MediaViewer : Window
{
    private readonly ChatViewModel _chat;
    private readonly TdSession _session;
    private List<TdApi.Message> _items = new();
    private int _index;
    private string? _currentPath;
    private string? _currentName;
    private FileTransfer? _transfer;
    private readonly DispatcherTimer _videoTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private bool _dragging;
    private Point _dragStart;
    private double _panStartX, _panStartY;
    private int _loadToken;

    private MediaViewer(ChatViewModel chat, TdApi.Message start)
    {
        InitializeComponent();
        _chat = chat;
        _session = chat.Session;
        _items.Add(start);
        Owner = Application.Current.MainWindow;
        _videoTimer.Tick += (_, _) => UpdateVideoTime();
        Closed += (_, _) => { _videoTimer.Stop(); Video.Stop(); Video.Close(); };
        Loaded += async (_, _) =>
        {
            await ShowCurrentAsync();
            await LoadNeighboursAsync(start.Id);
        };
    }

    public static void Open(ChatViewModel chat, MessageViewModel vm, MediaModel media)
    {
        var message = vm.Messages.FirstOrDefault(m => m.Id == media.MessageId) ?? vm.Message;
        VoicePlayer.Stop();
        new MediaViewer(chat, message).Show();
    }

    private async Task LoadNeighboursAsync(long aroundId)
    {
        try
        {
            var found = await _session.SendAsync(new TdApi.SearchChatMessages
            {
                ChatId = _chat.ChatId, Query = "", FromMessageId = aroundId, Offset = -20, Limit = 41,
                Filter = new TdApi.SearchMessagesFilter.SearchMessagesFilterPhotoAndVideo(),
            });
            var list = (found.Messages ?? []).OrderBy(m => m.Id).ToList();
            if (list.All(m => m.Id != aroundId)) return;
            _items = list;
            _index = list.FindIndex(m => m.Id == aroundId);
            UpdateNav();
        }
        catch (TdRequestException)
        {
            // Navigation simply stays limited to the opened item.
        }
    }

    private void UpdateNav()
    {
        PrevButton.Visibility = _index > 0 ? Visibility.Visible : Visibility.Collapsed;
        NextButton.Visibility = _index < _items.Count - 1 ? Visibility.Visible : Visibility.Collapsed;
        CounterText.Text = _items.Count > 1 ? $"{_index + 1} of {_items.Count}" : "";
    }

    private async Task ShowCurrentAsync()
    {
        var token = ++_loadToken;
        var m = _items[_index];
        ResetZoom();
        Video.Stop();
        Video.Source = null;
        _videoTimer.Stop();
        Video.Visibility = Visibility.Collapsed;
        VideoBar.Visibility = Visibility.Collapsed;
        Photo.Source = null;
        _currentPath = null;
        UpdateNav();

        SenderText.Text = m.IsOutgoing ? "You" : ChatInfo.SenderName(m.SenderId, _session.Cache);
        DateText.Text = DateTimeOffset.FromUnixTimeSeconds(m.Date).LocalDateTime.ToString("f");
        CaptionText.Text = MessagePreview.Caption(m.Content) ?? "";
        CaptionText.Visibility = CaptionText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        switch (m.Content)
        {
            case TdApi.MessageContent.MessagePhoto p:
            {
                ZoomInButton.Visibility = ZoomOutButton.Visibility = CopyButton.Visibility = Visibility.Visible;
                var size = p.Photo.Sizes.OrderByDescending(s => s.Width * s.Height).First();
                _currentName = $"photo_{m.Id}.jpg";
                if (p.Photo.Minithumbnail != null) Photo.Source = ImageCache.FromBytes(p.Photo.Minithumbnail.Data);
                ShowLoading(size.Photo);
                var path = await _session.DownloadAsync(size.Photo, DownloadPriority.UserRequested);
                if (token != _loadToken) return;
                Loading.Visibility = Visibility.Collapsed;
                if (path == null) { LoadingText.Text = "Couldn't load the photo."; Loading.Visibility = Visibility.Visible; return; }
                _currentPath = path;
                var img = await ImageCache.LoadAsync(path, 0);
                if (token == _loadToken) Photo.Source = img;
                break;
            }
            case TdApi.MessageContent.MessageVideo v:
            {
                ZoomInButton.Visibility = ZoomOutButton.Visibility = CopyButton.Visibility = Visibility.Collapsed;
                _currentName = string.IsNullOrEmpty(v.Video.FileName) ? $"video_{m.Id}.mp4" : v.Video.FileName;
                if (v.Video.Minithumbnail != null) Photo.Source = ImageCache.FromBytes(v.Video.Minithumbnail.Data);
                if (v.Video.Thumbnail?.File is { } thumb)
                {
                    var tp = await _session.DownloadAsync(thumb, DownloadPriority.Visible);
                    if (tp != null && token == _loadToken) Photo.Source = await ImageCache.LoadAsync(tp, 0) ?? Photo.Source;
                }
                _transfer = new FileTransfer(_session, v.Video.Video_) { ChatId = m.ChatId, MessageId = m.Id, FileName = _currentName };
                if (!_transfer.IsDownloaded)
                {
                    ShowLoading(v.Video.Video_);
                    var tcs = new TaskCompletionSource();
                    void Done(FileTransfer f) { f.Completed -= Done; tcs.TrySetResult(); }
                    _transfer.Completed += Done;
                    _transfer.PropertyChanged += (_, e) =>
                    {
                        if (e.PropertyName == nameof(FileTransfer.Progress) && token == _loadToken)
                        {
                            Ring.Value = _transfer.Progress;
                            LoadingText.Text = _transfer.StatusText;
                        }
                    };
                    _transfer.Download();
                    await tcs.Task;
                    if (token != _loadToken) return;
                }
                Loading.Visibility = Visibility.Collapsed;
                _currentPath = _transfer.LocalPath;
                if (_currentPath == null) return;
                Video.Source = new Uri(_currentPath);
                Video.Volume = Volume.Value;
                Video.Visibility = Visibility.Visible;
                VideoBar.Visibility = Visibility.Visible;
                Video.Play();
                PlayPause.Content = Controls.Glyph.Pause;
                _videoTimer.Start();
                break;
            }
        }
    }

    private void ShowLoading(TdApi.File file)
    {
        Loading.Visibility = Visibility.Visible;
        Ring.Value = file.Size > 0 ? (double)(file.Local?.DownloadedSize ?? 0) / file.Size : 0.05;
        LoadingText.Text = Formatting.FileSize(file.Size > 0 ? file.Size : file.ExpectedSize);
    }

    // ---- navigation
    private async void Prev_Click(object sender, RoutedEventArgs e) => await Move(-1);
    private async void Next_Click(object sender, RoutedEventArgs e) => await Move(1);

    private async Task Move(int delta)
    {
        var next = _index + delta;
        if (next < 0 || next >= _items.Count) return;
        _index = next;
        await ShowCurrentAsync();
        if (_index <= 2 || _index >= _items.Count - 3) await LoadNeighboursAsync(_items[_index].Id);
    }

    private async void OnKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape: Close(); break;
            case Key.Left: await Move(-1); break;
            case Key.Right: await Move(1); break;
            case Key.Space: PlayPause_Click(this, new RoutedEventArgs()); break;
            case Key.OemPlus or Key.Add: ZoomBy(1.25); break;
            case Key.OemMinus or Key.Subtract: ZoomBy(0.8); break;
            case Key.S when Keyboard.Modifiers == ModifierKeys.Control: Save_Click(this, new RoutedEventArgs()); break;
            default: return;
        }
        e.Handled = true;
    }

    // ---- zoom & pan
    private void ResetZoom()
    {
        Zoom.ScaleX = Zoom.ScaleY = 1;
        Pan.X = Pan.Y = 0;
    }

    private void ZoomBy(double factor)
    {
        var s = Math.Clamp(Zoom.ScaleX * factor, 1, 8);
        Zoom.ScaleX = Zoom.ScaleY = s;
        if (s == 1) Pan.X = Pan.Y = 0;
    }

    private void Stage_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Photo.Source == null || Video.Visibility == Visibility.Visible) return;
        ZoomBy(e.Delta > 0 ? 1.15 : 1 / 1.15);
    }

    private void Stage_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) { if (Zoom.ScaleX > 1) ResetZoom(); else ZoomBy(2); return; }
        if (Zoom.ScaleX <= 1) { if (e.OriginalSource == Stage) Close(); return; }
        _dragging = true;
        _dragStart = e.GetPosition(Stage);
        _panStartX = Pan.X;
        _panStartY = Pan.Y;
        Stage.CaptureMouse();
    }

    private void Stage_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        var p = e.GetPosition(Stage);
        Pan.X = _panStartX + (p.X - _dragStart.X);
        Pan.Y = _panStartY + (p.Y - _dragStart.Y);
    }

    private void Stage_MouseUp(object sender, MouseButtonEventArgs e)
    {
        _dragging = false;
        Stage.ReleaseMouseCapture();
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => ZoomBy(1.25);
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => ZoomBy(0.8);

    // ---- video
    private void Video_MediaOpened(object sender, RoutedEventArgs e)
    {
        if (Video.NaturalDuration.HasTimeSpan) Seek.Maximum = Video.NaturalDuration.TimeSpan.TotalSeconds;
        Photo.Source = null;
    }

    private void Video_MediaEnded(object sender, RoutedEventArgs e)
    {
        Video.Stop();
        PlayPause.Content = Controls.Glyph.Play;
    }

    private void Video_MediaFailed(object sender, ExceptionRoutedEventArgs e)
    {
        Video.Visibility = Visibility.Collapsed;
        VideoBar.Visibility = Visibility.Collapsed;
        LoadingText.Text = "This video format can't be played in TeleSimple. Use “Open with default app”.";
        Loading.Visibility = Visibility.Visible;
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (Video.Visibility != Visibility.Visible) return;
        if ((string)PlayPause.Content == Controls.Glyph.Pause) { Video.Pause(); PlayPause.Content = Controls.Glyph.Play; }
        else { Video.Play(); PlayPause.Content = Controls.Glyph.Pause; }
    }

    private void UpdateVideoTime()
    {
        if (!Video.NaturalDuration.HasTimeSpan) return;
        if (!Seek.IsMouseCaptureWithin) Seek.Value = Video.Position.TotalSeconds;
        TimeText.Text = $"{Formatting.Duration((int)Video.Position.TotalSeconds)} / {Formatting.Duration((int)Video.NaturalDuration.TimeSpan.TotalSeconds)}";
    }

    private void Seek_MouseUp(object sender, MouseButtonEventArgs e) => Video.Position = TimeSpan.FromSeconds(Seek.Value);
    private void Volume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) { if (Video != null) Video.Volume = e.NewValue; }

    // ---- actions
    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPath == null) return;
        try
        {
            var saved = SafeFiles.SaveCopy(_currentPath, _currentName, ask: true);
            if (saved != null) MainViewModel.Notify("Saved", actionLabel: "Show", action: () => SafeFiles.ShowInFolder(saved));
        }
        catch (IOException ex) { MainViewModel.Notify("Couldn't save: " + ex.Message, true); }
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (Photo.Source is BitmapSource b && _currentPath != null) { Clipboard.SetImage(b); MainViewModel.Notify("Image copied"); }
    }

    private void OpenExternal_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPath != null) SafeFiles.Open(_currentPath);
    }

    private async void ShowInChat_Click(object sender, RoutedEventArgs e)
    {
        var id = _items[_index].Id;
        Close();
        await _chat.JumpToAsync(id);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
