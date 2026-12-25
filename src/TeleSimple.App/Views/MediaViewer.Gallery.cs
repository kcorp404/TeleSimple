using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TeleSimple.Core.Telegram;
using TeleSimple.Services;
using TeleSimple.ViewModels;

namespace TeleSimple.Views;

public partial class MediaViewer
{
    private MessageViewModel? _gallery;
    private bool _startInGrid, _saveOnOpen, _refreshPending;
    private bool InGrid => GalleryPanel.Visibility == Visibility.Visible;
    private readonly SemaphoreSlim _thumbnailSlots = new(4);
    private CancellationTokenSource? _saving;
    private ScrollViewer? _galleryScroll;
    private string? _retryFolder;
    private long[] _retryIds = [];

    public static void OpenGallery(ChatViewModel chat, MessageViewModel gallery, long photoId = 0, bool save = false)
    {
        if (AppLock.IsLocked || !gallery.IsGallery) return;
        VoicePlayer.Stop();
        var existing = Application.Current.Windows.OfType<MediaViewer>().FirstOrDefault();
        if (existing?._gallery == gallery)
        {
            existing.Activate();
            if (photoId != 0 && existing._items.Find(i => i.Id == photoId) is { } item) existing.SelectItem(item);
            else existing.ShowGrid();
            if (save && existing._saving == null) existing.SaveAll_Click(existing, new RoutedEventArgs());
            return;
        }
        existing?.Close();
        var start = gallery.Messages.FirstOrDefault(m => m.Id == photoId) ?? gallery.Messages[0];
        new MediaViewer(chat, start) { _gallery = gallery, _startInGrid = photoId == 0, _saveOnOpen = save }.Show();
    }

    private void InitializeGallery()
    {
        _gallery!.GalleryChanged += GalleryChanged;
        GalleryRows.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, e) =>
        {
            if (e.OriginalSource is ScrollViewer scroller) _galleryScroll = scroller;
        }));
        Merge(_gallery.Messages);
        if (_startInGrid) ShowGrid();
        else SelectItem(_current);
        if (_saveOnOpen) Dispatcher.InvokeAsync(() => SaveAll_Click(this, new RoutedEventArgs()), DispatcherPriority.Loaded);
    }

    private void DetachGallery()
    {
        if (_gallery != null) _gallery.GalleryChanged -= GalleryChanged;
        _saving?.Cancel();
    }

    private void GalleryChanged()
    {
        if (_refreshPending) return;
        _refreshPending = true;
        Dispatcher.InvokeAsync(() =>
        {
            _refreshPending = false;
            if (_closed || _gallery == null) return;
            var previous = _current;
            _items.Clear();
            Merge(_gallery.Messages);
            if (_items.Count == 0) { Close(); return; }
            _current = _items.Find(i => i.Id == previous.Id) ?? _items[0];
            var offset = _galleryScroll?.VerticalOffset ?? 0;
            GalleryRows.ItemsSource = null;
            if (InGrid) ShowGrid(offset);
            else if (previous.Id != _current.Id || previous.File.Id != _current.File.Id) SelectItem(_current);
            else
            {
                CaptionText.Text = Core.MessagePreview.Caption(_current.Message.Content) ?? "";
                CaptionArea.Visibility = CaptionText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                UpdateNav();
            }
        }, DispatcherPriority.Background);
    }

    private void SetGridVisible(bool grid)
    {
        var detail = grid ? Visibility.Collapsed : Visibility.Visible;
        SinglePanel.Visibility = Footer.Visibility = PrevButton.Visibility = NextButton.Visibility = detail;
        SaveButton.Visibility = More.Visibility = GridButton.Visibility = detail;
        GalleryPanel.Visibility = grid ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowGrid(double? restoreOffset = null)
    {
        ++_version;
        _path = null;
        _canExport = false;
        Photo.Source = null;
        ZoomTools.Visibility = CaptionArea.Visibility = Visibility.Collapsed;
        SetGridVisible(true);
        Title = TitleText.Text = PhotoCount(_items.Count);
        var sender = _gallery!.IsOutgoing ? "You" : _gallery.SenderName;
        Details.Text = $"{sender}  ·  {_gallery.LocalDate:D}";
        SaveAll.Visibility = _chat.IsProtected ? Visibility.Collapsed : Visibility.Visible;
        if (_saving == null && _retryIds.Length == 0 && GalleryStatus.ToolTip == null)
        {
            var size = _items.Sum(i => (long)Math.Max(i.File.Size, i.File.ExpectedSize));
            GalleryStatus.Text = size > 0 ? Core.Formatting.FileSize(size) : "";
        }
        LayoutGallery();
        if (restoreOffset.HasValue)
        {
            // Let the virtualizing panel measure the new extent before restoring the viewport.
            var version = _version;
            Dispatcher.InvokeAsync(() =>
            {
                if (!_closed && version == _version) _galleryScroll?.ScrollToVerticalOffset(restoreOffset.Value);
            }, DispatcherPriority.ContextIdle);
            return;
        }
        GalleryRows.Focus();
        var index = _items.IndexOf(_current);
        if (index >= 0) GalleryRows.ScrollIntoView(GalleryRows.Items[index / (int)GalleryRows.Tag]);
    }

    private void LayoutGallery()
    {
        int columns = Math.Clamp((int)(ActualWidth / 165), 3, 10);
        if (GalleryRows.ItemsSource != null && Equals(GalleryRows.Tag, columns)) return;
        GalleryRows.Tag = columns;
        GalleryRows.ItemsSource = _items.Chunk(columns).ToArray();
    }

    private void Grid_Click(object sender, RoutedEventArgs e) => ShowGrid();

    private void GalleryTile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: PreviewItem item } && _items.Contains(item)) SelectItem(item);
    }

    private async void GalleryTile_Menu(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Button { DataContext: PreviewItem item } tile) return;
        e.Handled = true;
        var single = new MessageViewModel(_session, _chat, item.Message);
        var menu = await MessageMenu.BuildAsync(_chat, single, null, fromGallery: true);
        if (menu == null || _closed || !ReferenceEquals(tile.DataContext, item)) return;
        menu.PlacementTarget = tile;
        menu.IsOpen = true;
    }

    private void Thumbnail_Changed(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is Border { IsLoaded: true } tile) LoadThumbnail(tile);
    }

    private void Thumbnail_Loaded(object sender, RoutedEventArgs e) => LoadThumbnail((Border)sender);

    private void Thumbnail_Unloaded(object sender, RoutedEventArgs e)
    {
        var tile = (Border)sender;
        tile.Background = null;
        tile.Tag = null;
    }

    private async void LoadThumbnail(Border tile)
    {
        if (tile.DataContext is not PreviewItem item || ReferenceEquals(tile.Tag, item)) return;
        tile.Tag = item;
        tile.Background = ImageCache.FromBytes(item.Mini?.Data) is { } mini
            ? new ImageBrush(mini) { Stretch = Stretch.UniformToFill } : null;
        await Dispatcher.Yield(DispatcherPriority.Background);
        await _thumbnailSlots.WaitAsync();
        try
        {
            if (_closed || !ReferenceEquals(tile.Tag, item)) return;
            var file = _session.Cache.GetFile(item.File.Id) ?? item.File;
            if (!TdSession.IsFileReady(file) && !_gallery!.AutoLoadPhotos) return;
            var path = await _session.DownloadAsync(file, DownloadPriority.Visible);
            if (path == null || _closed || !ReferenceEquals(tile.Tag, item)) return;
            var image = await ImageCache.LoadAsync(path, 360);
            if (image != null && !_closed && ReferenceEquals(tile.Tag, item))
                tile.Background = new ImageBrush(image) { Stretch = Stretch.UniformToFill };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or TdRequestException)
        { /* Leave the thumbnail in place. Opening the photo offers a retry. */ }
        finally { _thumbnailSlots.Release(); }
    }

    private async void SaveAll_Click(object sender, RoutedEventArgs e)
    {
        if (_closed || _chat.IsProtected || AppLock.IsLocked) return;
        if (_saving != null) { _saving.Cancel(); return; }
        var folder = _retryFolder;
        if (folder == null)
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Save all images to" };
            if (dialog.ShowDialog(this) != true || _closed) return;
            folder = dialog.FolderName;
        }
        await SaveGalleryAsync(folder);
    }

    private static string PhotoCount(int count) => count == 1 ? "1 photo" : $"{count} photos";

    private async Task SaveGalleryAsync(string folder)
    {
        using var cancel = new CancellationTokenSource();
        _saving = cancel;
        var retry = _retryIds.ToHashSet();
        var photos = _items.Where(i => retry.Count == 0 || retry.Contains(i.Id)).ToArray();
        var remaining = photos.Select(i => i.Id).ToHashSet();
        SaveAll.Content = "Cancel";
        SaveAll.ToolTip = "Stop saving";
        SaveProgress.Visibility = Visibility.Visible;
        SaveProgress.Maximum = photos.Length;
        SaveProgress.Value = 0;
        GalleryStatus.Text = $"Saving 0 of {PhotoCount(photos.Length)}";
        try
        {
            foreach (var item in photos)
            {
                if (cancel.IsCancellationRequested || _chat.IsProtected || AppLock.IsLocked) break;
                try
                {
                    var props = await _session.GetMessagePropertiesAsync(_chat.ChatId, item.Id);
                    if (props.CanBeSaved && _gallery!.Contains(item.Id))
                    {
                        var file = _session.Cache.GetFile(item.File.Id) ?? item.File;
                        var path = await _session.DownloadAsync(file, DownloadPriority.Visible).WaitAsync(cancel.Token);
                        if (path != null && !_chat.IsProtected && !AppLock.IsLocked && _gallery.Contains(item.Id))
                        {
                            await Task.Run(() => SafeFiles.SaveGalleryPhoto(path, folder, item.Id), cancel.Token);
                            remaining.Remove(item.Id);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TdRequestException or InvalidOperationException)
                { /* Continue with the other images and offer a retry at the end. */ }
                SaveProgress.Value++;
                GalleryStatus.Text = $"Saving {SaveProgress.Value} of {PhotoCount(photos.Length)}";
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        finally
        {
            _saving = null;
            SaveProgress.Visibility = Visibility.Collapsed;
            _retryIds = remaining.ToArray();
            _retryFolder = remaining.Count > 0 ? folder : null;
            var saved = photos.Length - remaining.Count;
            GalleryStatus.Text = remaining.Count == 0 ? $"Saved {PhotoCount(saved)} to {folder}" :
                $"Saved {saved} of {photos.Length} · {remaining.Count} remaining";
            GalleryStatus.ToolTip = folder;
            SaveAll.Content = remaining.Count == 0 ? "Save all images" : cancel.IsCancellationRequested ? "Resume" : "Retry remaining";
            SaveAll.ToolTip = remaining.Count == 0 ? "Choose a folder for all photos (Ctrl+S)" : folder;
        }
    }
}
