using System.IO;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TdLib;
using TeleSimple.Core;
using TeleSimple.Core.Storage;
using TeleSimple.Core.Telegram;
using TeleSimple.Services;

namespace TeleSimple.ViewModels;

/// <summary>Live download/upload state of one TDLib file, updated from updateFile via <see cref="FileHub"/>.</summary>
public sealed partial class FileTransfer : ObservableObject
{
    private readonly TdSession _session;
    public int FileId { get; }
    public long ChatId { get; init; }
    public long MessageId { get; init; }
    public string? FileName { get; init; }

    [ObservableProperty] private long _size;
    [ObservableProperty] private long _downloaded;
    [ObservableProperty] private bool _isDownloading;
    [ObservableProperty] private bool _isDownloaded;
    [ObservableProperty] private bool _isUploading;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private string? _localPath;
    [ObservableProperty] private bool _canDownload = true;

    public event Action<FileTransfer>? Completed;

    public FileTransfer(TdSession session, TdApi.File file)
    {
        _session = session;
        FileId = file.Id;
        Update(file);
        FileHub.Current?.Watch(this);
    }

    public bool IsBusy => IsDownloading || IsUploading;
    public string SizeText => Formatting.FileSize(Size);
    public string StatusText =>
        IsUploading ? $"Uploading… {Progress:P0}" :
        IsDownloading ? $"{Formatting.FileSize(Downloaded)} of {Formatting.FileSize(Size)}" :
        SizeText;

    public void Update(TdApi.File file)
    {
        var wasDone = IsDownloaded;
        Size = file.Size > 0 ? file.Size : file.ExpectedSize;
        Downloaded = file.Local?.DownloadedSize ?? 0;
        IsDownloading = file.Local?.IsDownloadingActive == true;
        IsDownloaded = TdSession.IsFileReady(file);
        CanDownload = file.Local?.CanBeDownloaded != false;
        IsUploading = file.Remote is { IsUploadingActive: true };
        LocalPath = IsDownloaded ? file.Local!.Path : null;
        Progress = IsUploading && Size > 0 ? (double)(file.Remote?.UploadedSize ?? 0) / Size
            : Size > 0 ? Math.Clamp((double)Downloaded / Size, 0, 1) : 0;
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(SizeText));
        if (IsDownloaded && !wasDone) Completed?.Invoke(this);
    }

    [RelayCommand]
    public void Download()
    {
        if (IsDownloaded || !CanDownload) return;
        IsDownloading = true;
        _session.StartDownload(FileId, DownloadPriority.UserRequested);
        if (ChatId != 0) _session.AddToDownloads(FileId, ChatId, MessageId);
    }

    [RelayCommand]
    public void Cancel()
    {
        if (IsUploading) _session.CancelUpload(FileId);
        else _session.CancelDownload(FileId);
    }

    /// <summary>Primary action: download if needed, otherwise open with Windows.</summary>
    [RelayCommand]
    public void OpenOrDownload()
    {
        if (IsBusy) { Cancel(); return; }
        if (IsDownloaded && LocalPath != null) SafeFiles.Open(LocalPath);
        else
        {
            void Open(FileTransfer t) { t.Completed -= Open; if (t.LocalPath != null) SafeFiles.Open(t.LocalPath); }
            Completed += Open;
            Download();
        }
    }

    [RelayCommand]
    public void ShowInFolder()
    {
        if (LocalPath != null) SafeFiles.ShowInFolder(LocalPath);
    }

    [RelayCommand]
    public async Task SaveAs()
    {
        var path = LocalPath ?? await _session.DownloadAsync(await _session.GetFileAsync(FileId), DownloadPriority.UserRequested);
        if (path == null) { MainViewModel.Notify("The file couldn't be downloaded.", isError: true); return; }
        var settings = AppHost.Current.Settings.Current;
        try
        {
            var saved = SafeFiles.SaveCopy(path, FileName ?? Path.GetFileName(path), ask: true);
            if (saved != null) MainViewModel.Notify($"Saved to {Path.GetFileName(saved)}", actionLabel: "Show", action: () => SafeFiles.ShowInFolder(saved));
        }
        catch (IOException ex)
        {
            MainViewModel.Notify("Couldn't save the file: " + ex.Message, isError: true);
        }
        _ = settings;
    }
}

public enum MediaKind { Photo, Video, Animation, Sticker, VideoNote }

/// <summary>Visual media (photo/video/GIF/sticker/round video) with progressive thumbnail loading.</summary>
public sealed partial class MediaModel : ObservableObject
{
    private readonly TdSession _session;
    private readonly TdApi.File? _displayFile;    // what we render in the bubble
    private readonly TdApi.File? _thumbFile;      // video/animation thumbnail
    private readonly bool _autoDownload;
    private bool _realized;

    public MediaKind Kind { get; }
    public long ChatId { get; }
    public long MessageId { get; }
    public double AspectWidth { get; }
    public double AspectHeight { get; }
    public FileTransfer? Main { get; }      // full file (video/animation/full photo)
    public string? DurationText { get; }
    public bool IsGif => Kind == MediaKind.Animation;
    public bool IsVideo => Kind == MediaKind.Video;
    public bool HasSpoiler { get; }
    public string? StickerEmoji { get; }
    public TdApi.Photo? Photo { get; }

    [ObservableProperty] private ImageSource? _image;
    [ObservableProperty] private bool _isBlurred = true;
    [ObservableProperty] private double _displayWidth = 320;
    [ObservableProperty] private double _displayHeight = 240;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private bool _spoilerRevealed;
    [ObservableProperty] private bool _imageFailed;
    [ObservableProperty] private string? _lottiePath;
    public bool IsLottie { get; private set; }

    public MediaModel(TdSession session, long chatId, long messageId, MediaKind kind, TdApi.MessageContent content, bool autoDownload)
    {
        _session = session;
        ChatId = chatId;
        MessageId = messageId;
        Kind = kind;
        _autoDownload = autoDownload;
        TdApi.Minithumbnail? mini = null;
        switch (content)
        {
            case TdApi.MessageContent.MessagePhoto p:
            {
                Photo = p.Photo;
                HasSpoiler = p.HasSpoiler;
                var sizes = p.Photo?.Sizes ?? [];
                var display = PickSize(sizes, 900);
                var largest = sizes.OrderByDescending(s => s.Width * s.Height).FirstOrDefault();
                _displayFile = display?.Photo;
                AspectWidth = largest?.Width ?? 4; AspectHeight = largest?.Height ?? 3;
                if (largest != null) Main = new FileTransfer(session, largest.Photo) { ChatId = chatId, MessageId = messageId };
                mini = p.Photo?.Minithumbnail;
                break;
            }
            case TdApi.MessageContent.MessageVideo v:
                HasSpoiler = v.HasSpoiler;
                _thumbFile = v.Video?.Thumbnail?.File;
                AspectWidth = Math.Max(1, v.Video?.Width ?? 16); AspectHeight = Math.Max(1, v.Video?.Height ?? 9);
                if (v.Video?.Video_ != null) Main = new FileTransfer(session, v.Video.Video_) { ChatId = chatId, MessageId = messageId, FileName = v.Video.FileName };
                DurationText = Formatting.Duration(v.Video?.Duration ?? 0);
                mini = v.Video?.Minithumbnail;
                break;
            case TdApi.MessageContent.MessageAnimation a:
                HasSpoiler = a.HasSpoiler;
                _thumbFile = a.Animation?.Thumbnail?.File;
                AspectWidth = Math.Max(1, a.Animation?.Width ?? 4); AspectHeight = Math.Max(1, a.Animation?.Height ?? 3);
                if (a.Animation?.Animation_ != null) Main = new FileTransfer(session, a.Animation.Animation_) { ChatId = chatId, MessageId = messageId, FileName = a.Animation.FileName };
                mini = a.Animation?.Minithumbnail;
                break;
            case TdApi.MessageContent.MessageSticker s:
            {
                var st = s.Sticker;
                StickerEmoji = st?.Emoji;
                AspectWidth = Math.Max(1, st?.Width ?? 512); AspectHeight = Math.Max(1, st?.Height ?? 512);
                // WebP renders directly; TGS (Lottie) animates via LottieView once downloaded;
                // WebM video stickers show their static thumbnail.
                _displayFile = st?.Format is TdApi.StickerFormat.StickerFormatWebp ? st.Sticker_ : st?.Thumbnail?.File;
                IsBlurred = false;
                if (st?.Format is TdApi.StickerFormat.StickerFormatTgs && st.Sticker_ != null)
                {
                    IsLottie = true;
                    Main = new FileTransfer(session, st.Sticker_) { ChatId = chatId, MessageId = messageId };
                    if (Main.IsDownloaded) LottiePath = Main.LocalPath;
                    Main.Completed += t => AppHost.Current.Post(() => LottiePath = t.LocalPath);
                }
                break;
            }
            case TdApi.MessageContent.MessageVideoNote vn:
                _thumbFile = vn.VideoNote?.Thumbnail?.File;
                AspectWidth = AspectHeight = 1;
                if (vn.VideoNote?.Video != null) Main = new FileTransfer(session, vn.VideoNote.Video) { ChatId = chatId, MessageId = messageId };
                DurationText = Formatting.Duration(vn.VideoNote?.Duration ?? 0);
                mini = vn.VideoNote?.Minithumbnail;
                break;
        }
        if (mini != null) Image = ImageCache.FromBytes(mini.Data);
        Fit(kind == MediaKind.Sticker ? 200 : kind == MediaKind.VideoNote ? 220 : 400, kind == MediaKind.Sticker ? 200 : kind == MediaKind.VideoNote ? 220 : 420);
    }

    public bool NeedsSpoilerCover => HasSpoiler && !SpoilerRevealed;
    partial void OnSpoilerRevealedChanged(bool value) => OnPropertyChanged(nameof(NeedsSpoilerCover));

    public void Fit(double maxW, double maxH)
    {
        var scale = Math.Min(maxW / AspectWidth, maxH / AspectHeight);
        DisplayWidth = Math.Max(Kind == MediaKind.Sticker ? 80 : 140, Math.Round(AspectWidth * scale));
        DisplayHeight = Math.Max(80, Math.Round(AspectHeight * scale));
    }

    private static TdApi.PhotoSize? PickSize(TdApi.PhotoSize[] sizes, int target) =>
        sizes.Where(s => s.Width <= target * 1.4).OrderByDescending(s => s.Width).FirstOrDefault()
        ?? sizes.OrderBy(s => s.Width).FirstOrDefault();

    /// <summary>Called when the bubble scrolls into view: fetch the display image per auto-download rules.</summary>
    public async void Realize()
    {
        if (IsLottie && Main is { IsDownloaded: false } lottie && _autoDownload) lottie.Download();
        if (_realized) return;
        _realized = true;
        var file = _displayFile ?? _thumbFile;
        if (file == null) return;
        var small = file == _thumbFile; // thumbnails are tiny: always fetch
        if (!small && !_autoDownload && !TdSession.IsFileReady(file)) return;
        await LoadImageAsync(file);
        if (Kind == MediaKind.Animation && _autoDownload && Main != null && !Main.IsDownloaded) Main.Download();
    }

    private async Task LoadImageAsync(TdApi.File file)
    {
        var decodeWidth = (int)Math.Min(1200, DisplayWidth * 2);
        var path = await _session.DownloadAsync(file, DownloadPriority.Visible);
        if (path == null) { AppHost.Current.Post(() => ImageFailed = Image == null); return; }
        var img = await ImageCache.LoadAsync(path, decodeWidth);
        AppHost.Current.Post(() =>
        {
            if (img != null) { Image = img; IsBlurred = false; }
            else ImageFailed = Image == null;
        });
    }

    /// <summary>Manual download for media skipped by the auto-download rules.</summary>
    [RelayCommand]
    public async Task LoadNow()
    {
        var file = _displayFile ?? _thumbFile;
        if (file != null) await LoadImageAsync(file);
        if (Kind is MediaKind.Video or MediaKind.Animation) Main?.Download();
    }

    [RelayCommand] private void RevealSpoiler() => SpoilerRevealed = true;
}

/// <summary>Document / audio / voice message attachment.</summary>
public sealed partial class DocumentModel : ObservableObject
{
    public FileTransfer File { get; }
    public string Name { get; }
    public string Extension { get; }
    public string? Subtitle { get; }
    public bool IsAudio { get; }
    public bool IsVoice { get; }
    public int Duration { get; }
    public byte[]? Waveform { get; }
    public ImageSource? Thumbnail { get; private set; }
    /// <summary>A PDF document: shows page 1 inline (Carmine renderer) and opens in the PDF viewer.</summary>
    public bool IsPdf { get; }

    [ObservableProperty] private ImageSource? _pdfThumb;
    [ObservableProperty] private string? _pdfPages;
    [ObservableProperty] private double _pdfPreviewHeight = 180;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private double _playProgress;
    [ObservableProperty] private string _durationText = "";

    public DocumentModel(TdSession session, long chatId, long messageId, TdApi.MessageContent content, bool autoDownload)
    {
        switch (content)
        {
            case TdApi.MessageContent.MessageAudio a:
                File = new FileTransfer(session, a.Audio.Audio_) { ChatId = chatId, MessageId = messageId, FileName = a.Audio.FileName };
                Name = MessagePreview.AudioTitle(a.Audio);
                IsAudio = true;
                Duration = a.Audio.Duration;
                Subtitle = Formatting.Duration(a.Audio.Duration);
                break;
            case TdApi.MessageContent.MessageVoiceNote v:
                File = new FileTransfer(session, v.VoiceNote.Voice) { ChatId = chatId, MessageId = messageId, FileName = "voice.ogg" };
                Name = "Voice message";
                IsVoice = true;
                Duration = v.VoiceNote.Duration;
                Waveform = v.VoiceNote.Waveform;
                break;
            case TdApi.MessageContent.MessageDocument d:
                File = new FileTransfer(session, d.Document.Document_) { ChatId = chatId, MessageId = messageId, FileName = d.Document.FileName };
                Name = string.IsNullOrWhiteSpace(d.Document.FileName) ? "File" : d.Document.FileName;
                if (d.Document.Minithumbnail != null) Thumbnail = ImageCache.FromBytes(d.Document.Minithumbnail.Data);
                break;
            default:
                throw new ArgumentException("Not a document message", nameof(content));
        }
        Extension = IsVoice ? "" : (Path.GetExtension(Name).TrimStart('.').ToUpperInvariant() is { Length: > 0 and <= 4 } e ? e : "FILE");
        DurationText = Formatting.Duration(Duration);
        IsPdf = !IsVoice && !IsAudio && (PdfPreview.IsPdf(Name) || (content is TdApi.MessageContent.MessageDocument { Document.MimeType: "application/pdf" }));
        if (IsPdf && PdfPreview.IsAvailable)
        {
            if (File.IsDownloaded) _ = LoadPdfPreviewAsync();
            else File.Completed += done => AppHost.Current.Post(() => _ = LoadPdfPreviewAsync());
        }
        var rules = AppHost.Current.Settings.Current.AutoDownload;
        if (IsVoice && rules.VoiceNotes) File.Download();
        else if (autoDownload && !IsVoice && File.Size <= rules.MaxFileSizeMb * 1024 * 1024 && !SafeFiles.IsDangerous(Name)) File.Download();
    }

    public const int PdfPreviewWidth = 280;

    private async Task LoadPdfPreviewAsync()
    {
        var path = File.LocalPath;
        if (path == null || PdfThumb != null) return;
        var info = await PdfPreview.OpenAsync(path);
        if (info == null || info.Pages.Count == 0) return;
        var (w, h) = info.Pages[0];
        var png = await PdfPreview.RenderAsync(path, 0, PdfPreviewWidth * 2, preview: true);
        if (png == null) return;
        var image = await ImageCache.LoadAsync(png, PdfPreviewWidth * 2);
        if (image == null) return;
        PdfPreviewHeight = Math.Min(PdfPreviewWidth * 1.6, PdfPreviewWidth * h / Math.Max(1, w));
        PdfPages = info.Pages.Count == 1 ? "1 page" : $"{info.Pages.Count} pages";
        PdfThumb = image;
    }

    /// <summary>Normalised waveform bars (0..1) decoded from Telegram's 5-bit packed format.</summary>
    public IReadOnlyList<double> Bars => TextTools.DecodeWaveform(Waveform, 48);

}

public sealed partial class ReactionItem : ObservableObject
{
    public required TdApi.ReactionType Type { get; init; }
    public string Emoji => Type is TdApi.ReactionType.ReactionTypeEmoji e ? e.Emoji : Type is TdApi.ReactionType.ReactionTypePaid ? "⭐" : "✨";
    [ObservableProperty] private int _count;
    [ObservableProperty] private bool _isChosen;
}

public sealed class PollOptionModel
{
    public required int Index { get; init; }
    public required string Text { get; init; }
    public int Percent { get; init; }
    public int Voters { get; init; }
    public bool IsChosen { get; init; }
    public bool IsCorrect { get; init; }
    public bool ShowResults { get; init; }
    public double Fraction => Percent / 100.0;
}
