using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Shell;
using Screen = System.Windows.Forms.Screen;
using Rectangle = System.Drawing.Rectangle;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TdLib;
using TeleSimple.Controls;
using TeleSimple.Core;
using TeleSimple.Core.Telegram;
using TeleSimple.Services;
using TeleSimple.ViewModels;

namespace TeleSimple.Views;

public partial class MediaViewer : Window
{
    private readonly ChatViewModel _chat;
    private readonly TdSession _session;
    private readonly List<PreviewItem> _items = [];
    private readonly HashSet<long> _searched = [];
    // A rare type can extend the strip beyond a partially loaded page of photos.
    private readonly HashSet<long> _pageEdges = [];
    private PreviewItem _current;
    private string? _path;
    private bool _canExport;
    private bool _closed;
    private int _version;
    private int _stripSize;
    private PdfViewer? Pdf => DocumentHost.Content as PdfViewer;
    private MediaElement? _player;
    private bool _playing, _tracking;
    private double _lastVolume = 0.8;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private Point? _dragOrigin;
    private Rectangle? _windowedBounds;
    private WindowChrome? _windowedChrome;
    private bool IsFullScreen => _windowedBounds.HasValue;

    private MediaViewer(ChatViewModel chat, TdApi.Message start)
    {
        InitializeComponent();
        _chat = chat;
        _session = chat.Session;
        _current = PreviewItem.From(start, true)!;
        _items.Add(_current);
        Owner = Application.Current.MainWindow;
        Width = Math.Min(Width, SystemParameters.WorkArea.Width * 0.93);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height * 0.93);
        _timer.Tick += (_, _) => UpdateTime();
        Closed += (_, _) =>
        {
            _closed = true;
            DetachGallery();
            ++_version;
            StopPlayer();
            _session.Cache.FileChanged -= OnFile;
            AppLock.LockChanged -= OnLock;
            AppHost.Current.SessionChanged -= OnSessionChanged;
        };
        AppLock.LockChanged += OnLock;
        AppHost.Current.SessionChanged += OnSessionChanged;
        _session.Cache.FileChanged += OnFile;
        Loaded += (_, _) =>
        {
            if (_gallery != null) { InitializeGallery(); return; }
            Merge(chat.Items.OfType<MessageViewModel>().SelectMany(vm => vm.Messages));
            SelectItem(_current);
        };
        Stage.SizeChanged += (_, _) => ClampPan();
        DpiChanged += (_, _) => RefreshFullScreen();
        StateChanged += (_, _) => RefreshFullScreen();
        SizeChanged += (_, _) =>
        {
            if (!IsLoaded) return;
            if (InGrid) { LayoutGallery(); return; }
            if (StripSize != _stripSize) UpdateNav();
        };
    }

    private void OnLock(bool locked)
    {
        if (locked) Dispatcher.InvokeAsync(() => { if (!_closed) Close(); });
    }

    private void OnSessionChanged(TdSession? session) => OnLock(session != _session);

    public static void Open(ChatViewModel chat, TdApi.Message message)
    {
        if (AppLock.IsLocked || PreviewItem.From(message, true) is not { } item) return;
        VoicePlayer.Stop();
        var viewer = Application.Current.Windows.OfType<MediaViewer>().FirstOrDefault();
        if (viewer != null && viewer._gallery == null && viewer._chat == chat && viewer._current.IsAudio == item.IsAudio)
        {
            viewer.Merge(chat.Items.OfType<MessageViewModel>().SelectMany(vm => vm.Messages));
            if (!viewer._items.Any(i => i.Id == item.Id))
            {
                viewer._items.Add(item);
                viewer._items.Sort((a, b) => a.Id.CompareTo(b.Id));
            }
            viewer.SelectItem(viewer._items.First(i => i.Id == item.Id));
            if (viewer.WindowState == WindowState.Minimized) viewer.WindowState = WindowState.Normal;
            viewer.Activate();
            return;
        }
        viewer?.Close();
        new MediaViewer(chat, message).Show();
    }

    // Keep the selected message by identity when older pages arrive out of order.
    private void Merge(IEnumerable<TdApi.Message> messages)
    {
        var known = _items.Select(i => i.Id).ToHashSet();
        foreach (var message in messages)
        {
            if (message.ChatId != _chat.ChatId || known.Contains(message.Id)) continue;
            if (PreviewItem.From(message) is not { } item || item.IsAudio != _current.IsAudio) continue;
            _items.Add(item);
            known.Add(item.Id);
        }
        _items.Sort((a,b) => a.Id.CompareTo(b.Id));
    }

    private async Task LoadNeighboursAsync(long anchor)
    {
        if (!_searched.Add(anchor)) return;
        TdApi.SearchMessagesFilter[] filters = _current.IsAudio
            ? [TdSession.ToTdFilter(MediaFilter.Music), TdSession.ToTdFilter(MediaFilter.Voice)]
            : [TdSession.ToTdFilter(MediaFilter.PhotosAndVideos), TdSession.ToTdFilter(MediaFilter.Files),
               TdSession.ToTdFilter(MediaFilter.Gifs), new TdApi.SearchMessagesFilter.SearchMessagesFilterVideoNote()];
        async Task<TdApi.Message[]> Search(TdApi.SearchMessagesFilter filter)
        {
            try
            {
                var result = await _session.SendAsync(new TdApi.SearchChatMessages
                {
                    ChatId = _chat.ChatId, Query = "", FromMessageId = anchor, Offset = -20, Limit = 41, Filter = filter
                });
                return result.Messages ?? [];
            }
            catch (TdRequestException) { _searched.Remove(anchor); return []; }
        }
        var groups = await Task.WhenAll(filters.Select(Search));
        if (_closed) return;
        var count = _items.Count;
        foreach (var group in groups)
        {
            if (group.Length == 0) continue;
            if (group.Length == 41) _pageEdges.Add(group.Min(m => m.Id));
            if (group.Count(m => m.Id > anchor) >= 20) _pageEdges.Add(group.Max(m => m.Id));
        }
        Merge(groups.SelectMany(group => group));
        if (_items.Count != count) UpdateNav();
    }

    private int StripSize => ActualWidth >= 790 ? 7 : ActualWidth >= 660 ? 5 : 3;

    private void UpdateNav()
    {
        var index = _items.IndexOf(_current);
        PrevButton.IsEnabled = index > 0;
        NextButton.IsEnabled = index + 1 < _items.Count;
        CounterText.Text = $"{index + 1} of {_items.Count}";
        _stripSize = StripSize;
        Strip.Children.Clear();
        var first = Math.Clamp(index - _stripSize / 2, 0, Math.Max(0, _items.Count - _stripSize));
        foreach (var item in _items.Skip(first).Take(_stripSize))
        {
            var tile = new Border { Width = 52, Height = 40, CornerRadius = new CornerRadius(5),
                Background = new SolidColorBrush(Color.FromRgb(47, 55, 67)) };
            var symbol = new TextBlock { Text = item.Icon, FontFamily = (FontFamily)FindResource("IconFont"),
                FontSize = 16, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center };
            tile.Child = symbol;
            if (item.IsPhoto || item.IsPdf)
                _ = SetThumbnailAsync(tile, item, _session.Cache.GetFile(item.File.Id) ?? item.File);
            else if (item.Mini != null && ImageCache.FromBytes(item.Mini.Data) is { } mini)
                tile.Background = new ImageBrush(mini) { Stretch = Stretch.UniformToFill, Opacity = 0.55 };
            if (item.Duration > 0)
            {
                symbol.FontSize = 14;
                var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                tile.Child = stack;
                stack.Children.Add(symbol);
                stack.Children.Add(new TextBlock { Text = item.Label, FontFamily = (FontFamily)FindResource("UiFont"),
                    FontSize = 11, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center });
            }
            var button = new Button
            {
                Style = (Style)FindResource("ViewerButton"), Content = tile, Width = 62, Height = 50,
                Margin = new Thickness(2,0,2,0), ToolTip = $"{item.Kind} · {DateTimeOffset.FromUnixTimeSeconds(item.Message.Date).LocalDateTime:g}",
                BorderThickness = new Thickness(2), BorderBrush = item == _current
                    ? new SolidColorBrush(Color.FromRgb(95, 220, 185)) : Brushes.Transparent
            };
            button.Click += (_, _) => SelectItem(item);
            Strip.Children.Add(button);
        }
    }

    private static async Task SetThumbnailAsync(Border tile, PreviewItem item, TdApi.File file)
    {
        // Never start a full attachment download just to populate the strip.
        ImageSource? image = ImageCache.FromBytes(item.Mini?.Data);
        if (TdSession.IsFileReady(file))
        {
            try
            {
                var path = file.Local.Path;
                if (item.IsPdf) path = await PdfPreview.RenderAsync(path, 0, 128, preview: true);
                image = await ImageCache.LoadAsync(path, 128) ?? image;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { /* A cache cleanup may have removed the local file. Keep the placeholder. */ }
        }
        if (image == null) return;
        tile.Background = new ImageBrush(image) { Stretch = Stretch.UniformToFill };
        tile.Child = null;
    }

    private void SelectItem(PreviewItem item)
    {
        if (_gallery != null) SetGridVisible(false);
        if (More.ContextMenu is { } menu) menu.IsOpen = false;
        More.ContextMenu = null;
        _current = item;
        var version = ++_version;
        StopPlayer();
        DocumentHost.Content = null;
        DocumentHost.Visibility = AudioCard.Visibility = Visibility.Collapsed;
        Photo.Source = null;
        _dragOrigin = null;
        Stage.ReleaseMouseCapture();
        _path = null;
        _canExport = false;
        SaveButton.IsEnabled = false;
        ZoomTools.Visibility = item.IsPhoto || item.IsPdf ? Visibility.Visible : Visibility.Collapsed;
        SetZoom(1);
        var message = item.Message;
        var sender = message.IsOutgoing ? "You" : ChatInfo.SenderName(message.SenderId, _session.Cache);
        var date = DateTimeOffset.FromUnixTimeSeconds(message.Date).LocalDateTime;
        Title = TitleText.Text = message.Content is TdApi.MessageContent.MessagePhoto
            or TdApi.MessageContent.MessageVoiceNote or TdApi.MessageContent.MessageVideoNote
            ? $"{item.Kind} · {sender}" : item.Name;
        Details.Text = $"{date:g}  ·  {Formatting.FileSize(item.File.Size > 0 ? item.File.Size : item.File.ExpectedSize)}";
        if (TitleText.Text == item.Name) Details.Text = $"{sender}  ·  {Details.Text}";
        CaptionText.Text = MessagePreview.Caption(message.Content) ?? "";
        CaptionArea.ScrollToTop();
        CaptionArea.Visibility = CaptionText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Loading.Visibility = Ring.Visibility = Visibility.Visible;
        Retry.Visibility = Visibility.Collapsed;
        LoadingText.Text = "Opening…";
        Ring.Value = 0.05;
        UpdateNav();
        _ = LoadAsync(item, version);
        if (_gallery != null) return;
        var index = _items.IndexOf(item);
        var nearPageEdge = _pageEdges.Any(edge =>
            edge >= _items[Math.Max(0, index - 3)].Id && edge <= _items[Math.Min(_items.Count - 1, index + 3)].Id);
        if (_searched.Count == 0 || index < 4 || index >= _items.Count - 4 || nearPageEdge)
            _ = LoadNeighboursAsync(item.Id);
    }

    private void OnFile(TdApi.File file)
    {
        if (file.Local?.IsDownloadingActive != true) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (_closed || file.Id != _current.File.Id || _path != null) return;
            var total = Math.Max(file.Size, file.ExpectedSize);
            if (total > 0) Ring.Value = (double)file.Local.DownloadedSize / total;
            LoadingText.Text = $"Downloading {Formatting.FileSize(file.Local.DownloadedSize)}";
        });
    }

    private async Task LoadAsync(PreviewItem item, int version)
    {
        try
        {
            var file = _session.Cache.GetFile(item.File.Id) ?? item.File;
            var wasReady = TdSession.IsFileReady(file);
            var path = await _session.DownloadAsync(file, DownloadPriority.UserRequested);
            if (version != _version) return;
            if (path == null) { Error("Download failed. Check your connection."); return; }
            _path = path;
            if (!wasReady && (item.IsPhoto || item.IsPdf)) UpdateNav();
            _ = CheckExportAsync(item, version);
            if (item.IsPhoto)
            {
                var image = await ImageCache.LoadAsync(path, 0);
                if (version != _version) return;
                if (image == null) { Error("This image could not be decoded."); return; }
                Loading.Visibility = Visibility.Collapsed;
                Photo.Source = image;
                if (image is BitmapSource bmp) Details.Text += $"  ·  {bmp.PixelWidth} × {bmp.PixelHeight}";
            }
            else if (item.IsPdf)
            {
                Loading.Visibility = Visibility.Collapsed;
                var pdf = new PdfViewer(path);
                pdf.ZoomChanged += UpdateZoom;
                DocumentHost.Content = pdf;
                DocumentHost.Visibility = Visibility.Visible;
                UpdateZoom();
            }
            else
            {
                if (item.IsAudio && FfmpegAudio.IsAvailable && FfmpegAudio.NeedsDecoding(path))
                {
                    Loading.Visibility = Visibility.Visible;
                    LoadingText.Text = "Preparing audio…";
                    path = await FfmpegAudio.ToWavAsync(path);
                    if (version != _version) return;
                    if (path == null) { Error("This recording could not be decoded."); return; }
                }
                StartPlayer(item, path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TdRequestException or InvalidOperationException)
        {
            if (version == _version) Error("This attachment could not be opened.");
        }
    }

    private async Task CheckExportAsync(PreviewItem item, int version)
    {
        if (_chat.IsProtected) return;
        try
        {
            var properties = await _session.GetMessagePropertiesAsync(_chat.ChatId, item.Id);
            if (version == _version) SaveButton.IsEnabled = _canExport = properties.CanBeSaved;
        }
        catch (TdRequestException) { /* Keep export disabled until permissions are known. */ }
    }

    private void Error(string reason)
    {
        StopPlayer();
        Loading.Visibility = Retry.Visibility = Visibility.Visible;
        Ring.Visibility = Visibility.Collapsed;
        LoadingText.Text = reason;
    }

    private void Retry_Click(object sender, RoutedEventArgs e) => SelectItem(_current);
    private void Prev_Click(object sender, RoutedEventArgs e) => Move(-1);
    private void Next_Click(object sender, RoutedEventArgs e) => Move(1);
    private void Move(int delta)
    {
        var index = _items.IndexOf(_current) + delta;
        if (index >= 0 && index < _items.Count) SelectItem(_items[index]);
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        if (InGrid && e.Key == Key.S && ctrl) { SaveAll_Click(this, e); e.Handled = true; return; }
        if (InGrid && e.Key is not (Key.Escape or Key.F11)) return;
        switch (e.Key)
        {
            case Key.Escape when _gallery != null && !InGrid: ShowGrid(); break;
            case Key.Escape when IsFullScreen: ToggleFullScreen(); break;
            case Key.Escape: Close(); break;
            case Key.F11: ToggleFullScreen(); break;
            case Key.Left: Move(-1); break;
            case Key.Right: Move(1); break;
            case Key.Home when Pdf != null: Pdf.GoTo(0); break;
            case Key.End when Pdf != null: Pdf.GoTo(int.MaxValue); break;
            case Key.PageUp when Pdf != null: Pdf.Step(-1); break;
            case Key.PageDown when Pdf != null: Pdf.Step(1); break;
            case Key.Space when _player != null: TogglePlayback(); break;
            case Key.M when _player != null: ToggleMute(); break;
            case Key.OemPlus or Key.Add: ZoomBy(1.25); break;
            case Key.OemMinus or Key.Subtract: ZoomBy(0.8); break;
            case Key.D0 or Key.NumPad0: SetZoom(1); break;
            case Key.S when ctrl: Save_Click(this, e); break;
            case Key.C when ctrl: CopyImage(); break;
            default: return;
        }
        e.Handled = true;
    }

    private void SetZoom(double value)
    {
        if (Pdf != null) { Pdf.SetZoom(value); return; }
        Zoom.ScaleX = Zoom.ScaleY = Math.Clamp(value, 1, 8);
        ClampPan();
        UpdateZoom();
    }

    private void UpdateZoom()
    {
        var value = Pdf?.Zoom ?? Zoom.ScaleX;
        ZoomText.Content = $"{value:P0}";
        ZoomInButton.IsEnabled = value < (Pdf == null ? 8 : 5);
        ZoomOutButton.IsEnabled = value > (Pdf == null ? 1 : 0.5);
    }

    private void ClampPan()
    {
        var x = Math.Max(0, (Photo.ActualWidth * Zoom.ScaleX - Stage.ActualWidth) / 2);
        var y = Math.Max(0, (Photo.ActualHeight * Zoom.ScaleY - Stage.ActualHeight) / 2);
        Pan.X = Math.Clamp(Pan.X, -x, x);
        Pan.Y = Math.Clamp(Pan.Y, -y, y);
    }

    private void ZoomBy(double factor) => SetZoom((Pdf?.Zoom ?? Zoom.ScaleX) * factor);
    private void ZoomIn_Click(object sender, RoutedEventArgs e) => ZoomBy(1.25);
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => ZoomBy(0.8);
    private void Fit_Click(object sender, RoutedEventArgs e) => SetZoom(1);

    private void Stage_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Photo.Source == null) return;
        ZoomBy(e.Delta > 0 ? 1.15 : 1 / 1.15);
    }

    private void Stage_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_player != null && e.ClickCount == 2) { ToggleFullScreen(); return; }
        if (Photo.Source == null) return;
        if (e.ClickCount == 2) { SetZoom(Zoom.ScaleX > 1 ? 1 : 2); return; }
        if (Zoom.ScaleX <= 1) return;
        _dragOrigin = e.GetPosition(Stage) - new Vector(Pan.X,Pan.Y);
        Stage.CaptureMouse();
    }

    private void Stage_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragOrigin is not { } origin || !Stage.IsMouseCaptured) return;
        var delta = e.GetPosition(Stage) - origin;
        Pan.X = delta.X;
        Pan.Y = delta.Y;
        ClampPan();
    }

    private void Stage_MouseUp(object sender, MouseButtonEventArgs e)
    {
        _dragOrigin = null;
        Stage.ReleaseMouseCapture();
    }

    private void StopPlayer()
    {
        _timer.Stop();
        var old = _player;
        _player = null;
        old?.Close();
        PlayerHost.Children.Clear();
        VideoBar.Visibility = AudioCard.Visibility = Visibility.Collapsed;
    }

    private void StartPlayer(PreviewItem item, string path)
    {
        var player = new MediaElement { LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Close,
            Stretch = Stretch.Uniform, Volume = Volume.Value, IsMuted = item.Loops };
        _player = player;
        PlayerHost.Children.Add(player);
        Loading.Visibility = Visibility.Visible;
        LoadingText.Text = "Opening…";
        player.MediaOpened += (_, _) =>
        {
            if (_player != player) return;
            Loading.Visibility = Visibility.Collapsed;
            if (item.IsAudio)
            {
                TrackIcon.Text = item.Icon;
                Track.Text = item.Type == PreviewType.Voice ? item.Kind : item.Name;
                AudioCard.Visibility = Visibility.Visible;
            }
            Seek.IsEnabled = player.NaturalDuration.HasTimeSpan;
            Seek.Maximum = Seek.IsEnabled ? player.NaturalDuration.TimeSpan.TotalSeconds : 1;
            VideoBar.Visibility = Visibility.Visible;
            UpdateTime();
            _timer.Start();
        };
        player.MediaEnded += (_, _) =>
        {
            if (_player != player) return;
            player.Position = TimeSpan.Zero;
            if (item.Loops) player.Play();
            else { player.Stop(); SetPlaying(false); UpdateTime(); }
        };
        player.MediaFailed += (_, _) =>
        {
            if (_player == player) Error("Playback failed. Try More → Open in default app.");
        };
        Mute.IsEnabled = Volume.IsEnabled = !item.Loops;
        Mute.Content = item.Loops || Volume.Value == 0 ? Glyph.Mute : Glyph.Volume;
        player.Source = new Uri(path);
        player.Play();
        SetPlaying(true);
    }

    private void SetPlaying(bool playing)
    {
        _playing = playing;
        PlayPause.Content = playing ? Glyph.Pause : Glyph.Play;
    }

    private void TogglePlayback()
    {
        if (_player == null) return;
        if (_playing) _player.Pause(); else _player.Play();
        SetPlaying(!_playing);
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e) => TogglePlayback();
    private void UpdateTime()
    {
        if (_player == null) return;
        _tracking = true;
        if (!Seek.IsMouseCaptureWithin) Seek.Value = _player.Position.TotalSeconds;
        _tracking = false;
        TimeText.Text = $"{Formatting.Duration((int)Seek.Value)} / {Formatting.Duration((int)Seek.Maximum)}";
    }

    private void SeekChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_tracking && _player != null) _player.Position = TimeSpan.FromSeconds(e.NewValue);
    }

    private void Mute_Click(object sender, RoutedEventArgs e) => ToggleMute();
    private void ToggleMute()
    {
        if (!Volume.IsEnabled) return;
        if (Volume.Value > 0) { _lastVolume = Volume.Value; Volume.Value = 0; }
        else Volume.Value = _lastVolume;
    }

    private void Volume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_player == null) return;
        _player.Volume = e.NewValue;
        Mute.Content = e.NewValue > 0 ? Glyph.Volume : Glyph.Mute;
    }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = More, Placement = PlacementMode.Bottom };
        if (_path != null && _canExport)
        {
            if (Photo.Source != null) menu.Items.Add(ShellView.Item("Copy image", Glyph.Copy, CopyImage, "Ctrl+C"));
            menu.Items.Add(ShellView.Item("Open in default app", Glyph.OpenWith, () => SafeFiles.Open(_path)));
            menu.Items.Add(ShellView.Item("Show in folder", Glyph.Folder, () => SafeFiles.ShowInFolder(_path)));
            menu.Items.Add(new Separator());
        }
        menu.Items.Add(ShellView.Item("Show in chat", Glyph.Chat, ShowInChat));
        menu.Items.Add(ShellView.Item(IsFullScreen ? "Exit full screen" : "Full screen", Glyph.FullScreen, ToggleFullScreen, "F11"));
        More.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_path == null || !_canExport) return;
        try { SafeFiles.SaveCopy(_path, _current.Name, ask: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { MainViewModel.Notify("Couldn't save: " + ex.Message, true); }
    }

    private void CopyImage()
    {
        if (!_canExport || Photo.Source is not BitmapSource image) return;
        try { Clipboard.SetImage(image); MainViewModel.Notify("Image copied"); }
        catch (System.Runtime.InteropServices.COMException) { MainViewModel.Notify("Clipboard is busy.", true); }
    }

    private async Task ShowInChat()
    {
        Close();
        await _chat.Shell.OpenChatAsync(_chat.ChatId, _current.Id);
    }

    private async void ShowInChat_Click(object sender, RoutedEventArgs e) => await ShowInChat();
    private void HeaderDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) ToggleFullScreen();
        else if (!IsFullScreen && e.LeftButton == MouseButtonState.Pressed && WindowState == WindowState.Normal) DragMove();
    }

    private void ToggleFullScreen()
    {
        // A maximized custom frame can extend behind the taskbar while WPF lays out
        // the footer against the larger window. Use exact monitor pixels instead.
        var hwnd = new WindowInteropHelper(this).Handle;
        var expand = !IsFullScreen;
        if (expand)
        {
            var monitor = Screen.FromHandle(hwnd).Bounds;
            if (!GetWindowRect(hwnd, out var rect)) return;
            _windowedBounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
            _windowedChrome = WindowChrome.GetWindowChrome(this);
            WindowChrome.SetWindowChrome(this, null);
            ResizeMode = ResizeMode.NoResize;
            SetBounds(hwnd, monitor);
            if (_current.IsPhoto && !InGrid) SetZoom(1);
        }
        else
        {
            var restore = _windowedBounds!.Value;
            _windowedBounds = null;
            ResizeMode = ResizeMode.CanResize;
            WindowChrome.SetWindowChrome(this, _windowedChrome);
            _windowedChrome = null;
            SetBounds(hwnd, restore);
        }
        FullScreen.Content = expand ? "\uE73F" : Glyph.FullScreen;
        FullScreen.ToolTip = expand ? "Exit full screen (F11)" : "Full screen (F11)";
    }

    private void RefreshFullScreen()
    {
        if (!IsFullScreen) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (_closed || !IsFullScreen || WindowState != WindowState.Normal) return;
            var hwnd = new WindowInteropHelper(this).Handle;
            SetBounds(hwnd, Screen.FromHandle(hwnd).Bounds);
        }, DispatcherPriority.Loaded);
    }

    private static void SetBounds(IntPtr hwnd, Rectangle bounds)
    {
        const uint noZOrder = 0x0004, noActivate = 0x0010, frameChanged = 0x0020;
        SetWindowPos(hwnd, IntPtr.Zero, bounds.X, bounds.Y, bounds.Width, bounds.Height,
            noZOrder | noActivate | frameChanged);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out WindowRect rect);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);

    private void FullScreen_Click(object sender, RoutedEventArgs e) => ToggleFullScreen();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
