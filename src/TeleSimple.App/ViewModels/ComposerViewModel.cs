using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TdLib;
using TeleSimple.Core;
using TeleSimple.Core.Diagnostics;
using TeleSimple.Core.Telegram;
using TeleSimple.Services;

namespace TeleSimple.ViewModels;

/// <summary>Message composer: text with Telegram markdown, reply/edit state, attachments, drafts.</summary>
public sealed partial class ComposerViewModel : ObservableObject, IDisposable
{
    private readonly TdSession _session;
    private readonly ChatViewModel _chat;
    private readonly DispatcherTimer _draftTimer;
    private DateTime _lastTypingSent = DateTime.MinValue;
    private bool _loadingDraft;
    private string _savedDraft = "";

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasText), nameof(ShowSendButton))] private string _text = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasContext), nameof(ContextTitle), nameof(ContextText))] private MessageViewModel? _replyTo;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasContext), nameof(ContextTitle), nameof(ContextText), nameof(ShowSendButton))] private MessageViewModel? _editing;
    [ObservableProperty] private bool _isSending;

    public ComposerViewModel(TdSession session, ChatViewModel chat)
    {
        _session = session;
        _chat = chat;
        _draftTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        _draftTimer.Tick += (_, _) => { _draftTimer.Stop(); _ = SaveDraftAsync(); };
        LoadDraft();
    }

    public bool HasText => Text.Trim().Length > 0;
    public bool ShowSendButton => HasText || Editing != null;
    public bool HasContext => ReplyTo != null || Editing != null;
    public string ContextTitle => Editing != null ? "Edit message" : ReplyTo != null ? $"Reply to {(ReplyTo.IsOutgoing ? "yourself" : ReplyTo.SenderName)}" : "";
    public string ContextText => MessagePreview.OneLine((Editing ?? ReplyTo)?.PlainText() ?? "");
    public bool SendWithEnter => AppHost.Current.Settings.Current.SendWithEnter;
    public bool SpellCheck => AppHost.Current.Settings.Current.SpellCheck;

    /// <summary>Raised to ask the view to focus the text box (after reply/edit).</summary>
    public event Action? FocusRequested;

    private void LoadDraft()
    {
        var chat = _session.Cache.GetChat(_chat.ChatId);
        if (chat?.DraftMessage?.Content is TdApi.DraftMessageContent.DraftMessageContentText d && d.Text != null)
        {
            _loadingDraft = true;
            Text = _session.ToMarkdown(d.Text);
            _savedDraft = Text;
            _loadingDraft = false;
        }
    }

    partial void OnTextChanged(string value)
    {
        if (_loadingDraft) return;
        if (Editing == null)
        {
            _draftTimer.Stop();
            _draftTimer.Start();
        }
        if (value.Length > 0 && DateTime.UtcNow - _lastTypingSent > TimeSpan.FromSeconds(5) && _chat.Kind != ChatKind.SavedMessages)
        {
            _lastTypingSent = DateTime.UtcNow;
            _session.SendChatAction(_chat.ChatId, new TdApi.ChatAction.ChatActionTyping());
        }
    }

    private async Task SaveDraftAsync()
    {
        if (Editing != null || Text == _savedDraft) return;
        var text = Text;
        try
        {
            var ft = string.IsNullOrWhiteSpace(text) ? null : _session.ParseMarkdown(text);
            await _session.SetDraftAsync(_chat.ChatId, ft, ReplyTo?.Id ?? 0);
            _savedDraft = text;
        }
        catch (TdRequestException ex)
        {
            Log.Debug("composer", $"draft save failed {ex.Code}");
        }
    }

    [RelayCommand]
    public Task Send() => SendCore(new SendOptions());

    [RelayCommand]
    private Task SendSilent() => SendCore(new SendOptions(Silent: true));

    [RelayCommand]
    private Task SendWhenOnline() => SendCore(new SendOptions(WhenOnline: true));

    [RelayCommand]
    private async Task Schedule()
    {
        var when = Dialogs.PickDateTime("Schedule message", DateTime.Now.AddHours(1));
        if (when == null) return;
        if (when.Value <= DateTime.Now.AddSeconds(30)) { MainViewModel.Notify("Choose a time in the future.", true); return; }
        await SendCore(new SendOptions(ScheduleAt: new DateTimeOffset(when.Value)));
        MainViewModel.Notify($"Scheduled for {when.Value:g}");
    }

    private async Task SendCore(SendOptions options)
    {
        if (IsSending) return;
        var raw = Text.TrimEnd();
        if (Editing != null)
        {
            await SaveEditAsync(raw);
            return;
        }
        if (raw.Trim().Length == 0) return;
        IsSending = true;
        try
        {
            var formatted = _session.ParseMarkdown(raw);
            // Telegram's limit is 4096 characters per message; split long text like official apps do.
            var chunks = TextTools.Split(formatted);
            var reply = ReplyTo?.Id ?? 0;
            Text = "";
            ReplyTo = null;
            _savedDraft = "";
            _draftTimer.Stop();
            foreach (var chunk in chunks)
            {
                await _session.SendTextAsync(_chat.ChatId, chunk, reply, options, disableLinkPreview: !AppHost.Current.Settings.Current.LinkPreviews);
                reply = 0;
            }
            if (options.ScheduleAt == null && !options.WhenOnline) await _chat.ScrollToBottom();
        }
        catch (TdRequestException ex)
        {
            // Restore what the user typed so nothing is lost.
            if (Text.Length == 0) Text = raw;
            MainViewModel.Notify(ex.Message, isError: true);
        }
        finally
        {
            IsSending = false;
        }
    }

    private async Task SaveEditAsync(string raw)
    {
        var target = Editing!;
        IsSending = true;
        try
        {
            var formatted = _session.ParseMarkdown(raw);
            if (target.Kind == MessageKind.Text)
            {
                if (raw.Trim().Length == 0) { MainViewModel.Notify("A text message can't be empty. Delete it instead.", true); return; }
                await _session.EditTextAsync(target.ChatId, target.Id, formatted);
            }
            else
            {
                await _session.EditCaptionAsync(target.ChatId, target.Id, formatted);
            }
            Editing = null;
            Text = _savedDraft;
        }
        catch (TdRequestException ex)
        {
            MainViewModel.Notify(ex.Message, isError: true);
        }
        finally
        {
            IsSending = false;
        }
    }

    public void StartReply(MessageViewModel vm)
    {
        Editing = null;
        ReplyTo = vm;
        FocusRequested?.Invoke();
        _draftTimer.Stop();
        _draftTimer.Start();
    }

    /// <summary>Ctrl+Up / Ctrl+Down: move the reply target to an older / newer message (Telegram Desktop behaviour).</summary>
    public void MoveReplyTarget(int direction)
    {
        var messages = _chat.Items.OfType<MessageViewModel>().Where(m => !m.IsService).ToList(); // newest first
        if (messages.Count == 0) return;
        var index = ReplyTo == null ? -1 : messages.IndexOf(ReplyTo);
        var next = index + (direction > 0 ? 1 : -1);
        if (next < 0) { ReplyTo = null; return; }
        if (next >= messages.Count) return;
        StartReply(messages[next]);
        ReplyTargetChanged?.Invoke(messages[next]);
    }

    public event Action<MessageViewModel>? ReplyTargetChanged;

    public void StartEdit(MessageViewModel vm)
    {
        if (Editing == null) _savedDraft = Text;
        ReplyTo = null;
        Editing = vm;
        _loadingDraft = true;
        Text = vm.Text != null ? _session.ToMarkdown(vm.Text) : "";
        _loadingDraft = false;
        FocusRequested?.Invoke();
    }

    /// <summary>Up arrow in an empty composer edits your last message (Telegram convention).</summary>
    public async Task<bool> EditLastAsync()
    {
        foreach (var vm in _chat.Items.OfType<MessageViewModel>().Take(30))
        {
            if (!vm.IsOutgoing || vm.IsService) continue;
            try
            {
                var p = await _session.GetMessagePropertiesAsync(vm.ChatId, vm.Id);
                if (!p.CanBeEdited) continue;
                StartEdit(vm);
                return true;
            }
            catch (TdRequestException) { }
        }
        return false;
    }

    [RelayCommand]
    public void CancelContext()
    {
        if (Editing != null)
        {
            Editing = null;
            _loadingDraft = true;
            Text = _savedDraft;
            _loadingDraft = false;
        }
        ReplyTo = null;
        _draftTimer.Stop();
        _draftTimer.Start();
    }

    [RelayCommand]
    private void InsertEmoji(string? emoji)
    {
        if (!string.IsNullOrEmpty(emoji)) EmojiInserted?.Invoke(emoji);
    }

    public event Action<string>? EmojiInserted;

    [RelayCommand]
    private async Task AttachMedia() => await PickAndSend("Photos and videos|*.jpg;*.jpeg;*.png;*.webp;*.gif;*.bmp;*.mp4;*.mov;*.m4v;*.webm;*.mkv|All files|*.*", asFiles: false);

    [RelayCommand]
    private async Task AttachFile() => await PickAndSend("All files|*.*", asFiles: true);

    private async Task PickAndSend(string filter, bool asFiles)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Filter = filter, Title = "Choose files to send" };
        if (dlg.ShowDialog() != true || dlg.FileNames.Length == 0) return;
        await SendFilesWithPreviewAsync(dlg.FileNames, asFiles);
    }

    /// <summary>Shows the attachment preview (caption, grouping, compression) and sends.</summary>
    public async Task SendFilesWithPreviewAsync(IReadOnlyList<string> paths, bool asFiles)
    {
        var files = paths.Where(File.Exists).ToList();
        if (files.Count == 0) return;
        var tooBig = files.Where(f => new FileInfo(f).Length > 2L * 1024 * 1024 * 1024).ToList();
        if (tooBig.Count > 0)
        {
            MainViewModel.Notify($"“{Path.GetFileName(tooBig[0])}” is larger than Telegram's 2 GB limit.", true);
            files = files.Except(tooBig).ToList();
            if (files.Count == 0) return;
        }
        var result = Dialogs.AttachmentPreview(files, asFiles, Text);
        if (result == null) return;
        var reply = ReplyTo?.Id ?? 0;
        var caption = string.IsNullOrWhiteSpace(result.Caption) ? null : _session.ParseMarkdown(result.Caption.Trim());
        var attachments = files.Select(f => new OutgoingAttachment(f, result.AsFiles ? AttachmentKind.Document : AttachmentKind.Auto)).ToList();
        if (result.UsedComposerText) Text = "";
        ReplyTo = null;
        await MainViewModel.Try(async () =>
        {
            await _session.SendFilesAsync(_chat.ChatId, attachments, caption, result.Group, reply);
            await _chat.ScrollToBottom();
        });
    }

    /// <summary>Pastes a clipboard image by saving it as PNG into the app temp folder.</summary>
    public async Task<bool> TryPasteImageAsync()
    {
        if (!Clipboard.ContainsImage() && !Clipboard.ContainsFileDropList()) return false;
        if (Clipboard.ContainsFileDropList())
        {
            var list = Clipboard.GetFileDropList().Cast<string>().ToList();
            await SendFilesWithPreviewAsync(list, asFiles: false);
            return true;
        }
        var image = Clipboard.GetImage();
        if (image == null) return false;
        var path = Path.Combine(AppHost.Current.Paths.TempDirectory, $"paste-{DateTime.Now:yyyyMMdd-HHmmss}.png");
        using (var fs = File.Create(path))
        {
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(image));
            enc.Save(fs);
        }
        await SendFilesWithPreviewAsync([path], asFiles: false);
        return true;
    }

    public async Task SendStickerAsync(TdApi.Sticker sticker)
    {
        var reply = ReplyTo?.Id ?? 0;
        ReplyTo = null;
        await MainViewModel.Try(() => _session.SendStickerAsync(_chat.ChatId, sticker, reply));
    }

    public async Task SendGifAsync(TdApi.Animation animation)
    {
        var reply = ReplyTo?.Id ?? 0;
        ReplyTo = null;
        await MainViewModel.Try(() => _session.SendAnimationAsync(_chat.ChatId, animation, reply));
    }

    public void Dispose()
    {
        _draftTimer.Stop();
        if (Editing == null && Text != _savedDraft) _ = SaveDraftAsync();
    }
}
