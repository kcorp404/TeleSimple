using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TdLib;
using TeleSimple.Core;
using TeleSimple.Core.Telegram;
using TeleSimple.Services;

namespace TeleSimple.ViewModels;

public sealed class MemberItem
{
    public required TdApi.MessageSender Sender { get; init; }
    public required string Name { get; init; }
    public required string Status { get; init; }
    public string? Role { get; init; }
    public bool IsOnline { get; init; }
    public required AvatarModel Avatar { get; init; }
}

public sealed class SharedItem
{
    public required long MessageId { get; init; }
    public MediaModel? Media { get; init; }
    public DocumentModel? Document { get; init; }
    public string? Title { get; init; }
    public string? Subtitle { get; init; }
    public string? Url { get; init; }
    public string Stamp { get; init; } = "";
}

/// <summary>Right-hand profile panel: user/group/channel details, members and shared media.</summary>
public sealed partial class InfoViewModel : ObservableObject, IDisposable
{
    private readonly TdSession _session;
    private readonly ShellViewModel _shell;
    private long _nextFrom;
    private bool _loadingMedia;

    public long ChatId { get; }
    public AvatarModel Avatar { get; }
    public ObservableCollection<MemberItem> Members { get; } = [];
    public ObservableCollection<SharedItem> Shared { get; } = [];

    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _subtitle = "";
    [ObservableProperty] private string? _username;
    [ObservableProperty] private string? _phone;
    [ObservableProperty] private string? _about;
    [ObservableProperty] private string? _inviteLink;
    [ObservableProperty] private bool _isMuted;
    [ObservableProperty] private bool _isGroup;
    [ObservableProperty] private bool _isChannel;
    [ObservableProperty] private bool _isPrivate;
    [ObservableProperty] private bool _isBlocked;
    [ObservableProperty] private bool _isSecret;
    [ObservableProperty] private bool _canSeeMembers;
    [ObservableProperty] private bool _isTelegramPrivate;
    [ObservableProperty] private bool _canBlock;
    [ObservableProperty] private bool _isTelegramGroup;
    public bool IsLinkedDevice => _session.IsLinkedDevice;
    [ObservableProperty] private string _memberQuery = "";
    [ObservableProperty] private MediaFilter _sharedFilter = MediaFilter.PhotosAndVideos;
    [ObservableProperty] private string _sharedEmptyText = "";
    [ObservableProperty] private string? _encryptionNote;

    public InfoViewModel(TdSession session, ShellViewModel shell, long chatId)
    {
        _session = session;
        _shell = shell;
        ChatId = chatId;
        var chat = session.Cache.GetChat(chatId)!;
        Avatar = AvatarModel.ForChat(session, chat);
        session.Cache.FullInfoChanged += OnFullInfo;
        session.Cache.ChatChanged += OnChatChanged;
        session.Cache.UserStatusChanged += OnUser;
        session.Cache.UserChanged += OnUser;
        Refresh();
        _ = LoadAsync();
    }

    private void OnFullInfo(string kind, long id) => AppHost.Current.Post(Refresh);
    private void OnUser(long userId) => AppHost.Current.Post(Refresh);
    private void OnChatChanged(long id, ChatChange c) { if (id == ChatId) AppHost.Current.Post(Refresh); }

    private void Refresh()
    {
        var cache = _session.Cache;
        var chat = cache.GetChat(ChatId);
        if (chat == null) return;
        var kind = ChatInfo.KindOf(chat, cache);
        Title = ChatInfo.Title(chat, cache);
        Subtitle = ChatInfo.Subtitle(chat, cache, DateTimeOffset.Now);
        IsMuted = ChatInfo.IsMuted(chat, cache);
        IsGroup = ChatInfo.IsGroup(kind);
        IsChannel = kind == ChatKind.Channel;
        IsPrivate = ChatInfo.IsPersonal(kind) && kind != ChatKind.SavedMessages;
        IsSecret = kind == ChatKind.Secret;
        IsBlocked = chat.BlockList is TdApi.BlockList.BlockListMain;
        // Secret chats, blocking and invite links are Telegram features TeleSimple exposes only there.
        IsTelegramPrivate = IsPrivate && !_session.IsLinkedDevice;
        CanBlock = IsPrivate;
        IsTelegramGroup = IsGroup && !_session.IsLinkedDevice;
        EncryptionNote = _session.IsLinkedDevice
            ? (kind == ChatKind.SavedMessages ? null
                : _session.IsSignal
                ? "End-to-end encrypted with the Signal protocol between your devices and theirs. The history shown here is stored only on this PC."
                : "End-to-end encrypted: WhatsApp secures messages with the Signal protocol between your devices and theirs. The history shown here is stored only on this PC.")
            : IsSecret
            ? "Secret chat: messages are end-to-end encrypted between this device and the other person's device, are not stored in the Telegram cloud, and are only available on this PC."
            : kind == ChatKind.SavedMessages ? null
            : "Cloud chat: messages are encrypted in transit (MTProto) and stored on Telegram's servers so they sync across your devices. They are not end-to-end encrypted.";

        switch (chat.Type)
        {
            case TdApi.ChatType.ChatTypePrivate or TdApi.ChatType.ChatTypeSecret:
            {
                var user = cache.GetUser(ChatInfo.PrivateUserId(chat));
                Username = ChatInfo.PrimaryUsername(user?.Usernames) is { } u ? "@" + u : null;
                Phone = string.IsNullOrEmpty(user?.PhoneNumber) ? null : "+" + user!.PhoneNumber;
                About = cache.GetUserFullInfo(user?.Id ?? 0) is { } full
                    ? (full.Bio?.Text is { Length: > 0 } bio ? bio : full.BotInfo?.ShortDescription)
                    : null;
                CanSeeMembers = false;
                break;
            }
            case TdApi.ChatType.ChatTypeSupergroup s:
            {
                var sg = cache.GetSupergroup(s.SupergroupId);
                Username = ChatInfo.PrimaryUsername(sg?.Usernames) is { } u ? "t.me/" + u : null;
                var full = cache.GetSupergroupFullInfo(s.SupergroupId);
                About = full?.Description is { Length: > 0 } d ? d : null;
                InviteLink = Username == null ? full?.InviteLink?.InviteLink : null;
                CanSeeMembers = !s.IsChannel && full?.CanGetMembers == true || ChatInfo.IsAdmin(chat, cache) && full?.CanGetMembers == true;
                break;
            }
            case TdApi.ChatType.ChatTypeBasicGroup b:
            {
                var full = cache.GetBasicGroupFullInfo(b.BasicGroupId);
                About = full?.Description is { Length: > 0 } d ? d : null;
                InviteLink = full?.InviteLink?.InviteLink;
                CanSeeMembers = true;
                break;
            }
        }
    }

    private async Task LoadAsync()
    {
        try
        {
            var chat = _session.Cache.GetChat(ChatId);
            switch (chat?.Type)
            {
                case TdApi.ChatType.ChatTypePrivate p: await _session.GetUserFullInfoAsync(p.UserId); break;
                case TdApi.ChatType.ChatTypeSecret sc: await _session.GetUserFullInfoAsync(sc.UserId); break;
                case TdApi.ChatType.ChatTypeSupergroup s: await _session.GetSupergroupFullInfoAsync(s.SupergroupId); break;
                case TdApi.ChatType.ChatTypeBasicGroup b: await _session.GetBasicGroupFullInfoAsync(b.BasicGroupId); break;
            }
            Refresh();
            if (CanSeeMembers) await LoadMembersAsync();
        }
        catch (TdRequestException ex)
        {
            Core.Diagnostics.Log.Debug("info", $"full info failed {ex.Code}");
        }
        await LoadSharedAsync(reset: true);
    }

    partial void OnMemberQueryChanged(string value) => _ = LoadMembersAsync();

    private async Task LoadMembersAsync()
    {
        try
        {
            var members = await _session.GetMembersAsync(ChatId, MemberQuery.Trim(), 200);
            var cache = _session.Cache;
            var now = DateTimeOffset.Now;
            Members.Clear();
            foreach (var m in members.OrderBy(m => m.Status is TdApi.ChatMemberStatus.ChatMemberStatusCreator ? 0 : m.Status is TdApi.ChatMemberStatus.ChatMemberStatusAdministrator ? 1 : 2))
            {
                var user = m.MemberId is TdApi.MessageSender.MessageSenderUser u ? cache.GetUser(u.UserId) : null;
                Members.Add(new MemberItem
                {
                    Sender = m.MemberId,
                    Name = ChatInfo.SenderName(m.MemberId, cache),
                    Status = user != null ? ChatInfo.UserStatusText(user, now) : "",
                    IsOnline = ChatInfo.IsOnline(user),
                    Role = m.Status switch
                    {
                        TdApi.ChatMemberStatus.ChatMemberStatusCreator => "owner",
                        TdApi.ChatMemberStatus.ChatMemberStatusAdministrator => string.IsNullOrEmpty(m.Tag) ? "admin" : m.Tag,
                        _ => string.IsNullOrEmpty(m.Tag) ? null : m.Tag,
                    },
                    Avatar = AvatarModel.ForSender(_session, m.MemberId),
                });
            }
        }
        catch (TdRequestException ex)
        {
            CanSeeMembers = false;
            Core.Diagnostics.Log.Debug("info", $"members unavailable {ex.Code}");
        }
    }

    [RelayCommand]
    private async Task SetSharedFilter(string? filter)
    {
        if (!Enum.TryParse<MediaFilter>(filter, out var f)) return;
        SharedFilter = f;
        await LoadSharedAsync(reset: true);
    }

    public async Task LoadSharedAsync(bool reset)
    {
        if (_loadingMedia) return;
        if (reset) { Shared.Clear(); _nextFrom = 0; }
        else if (_nextFrom == 0) return;
        _loadingMedia = true;
        try
        {
            var (msgs, next, total) = await _session.SearchChatAsync(ChatId, "", SharedFilter, _nextFrom, 60);
            _nextFrom = next;
            foreach (var m in msgs) Shared.Add(ToShared(m));
            SharedEmptyText = Shared.Count == 0 ? SharedFilter switch
            {
                MediaFilter.Files => "No files here yet",
                MediaFilter.Links => "No shared links here yet",
                MediaFilter.Music => "No music here yet",
                MediaFilter.Voice => "No voice messages here yet",
                _ => "No photos or videos here yet",
            } : "";
            _ = total;
        }
        catch (TdRequestException ex)
        {
            SharedEmptyText = ex.Message;
        }
        finally
        {
            _loadingMedia = false;
        }
    }

    private SharedItem ToShared(TdApi.Message m)
    {
        var stamp = Formatting.ChatListStamp(DateTimeOffset.FromUnixTimeSeconds(m.Date), DateTimeOffset.Now);
        switch (m.Content)
        {
            case TdApi.MessageContent.MessagePhoto:
                return new SharedItem { MessageId = m.Id, Media = Square(new MediaModel(_session, m.ChatId, m.Id, MediaKind.Photo, m.Content, true)), Stamp = stamp };
            case TdApi.MessageContent.MessageVideo:
                return new SharedItem { MessageId = m.Id, Media = Square(new MediaModel(_session, m.ChatId, m.Id, MediaKind.Video, m.Content, true)), Stamp = stamp };
            case TdApi.MessageContent.MessageDocument or TdApi.MessageContent.MessageAudio or TdApi.MessageContent.MessageVoiceNote:
                return new SharedItem { MessageId = m.Id, Document = new DocumentModel(_session, m.ChatId, m.Id, m.Content, false), Stamp = stamp };
            case TdApi.MessageContent.MessageText t:
            {
                var url = t.LinkPreview?.Url ?? FirstUrl(t.Text);
                return new SharedItem
                {
                    MessageId = m.Id, Url = url, Stamp = stamp,
                    Title = t.LinkPreview?.Title is { Length: > 0 } title ? title : url,
                    Subtitle = MessagePreview.OneLine(t.Text?.Text ?? ""),
                };
            }
            default:
                return new SharedItem { MessageId = m.Id, Title = MessagePreview.Summary(m.Content), Stamp = stamp };
        }
    }

    private static MediaModel Square(MediaModel m)
    {
        m.DisplayWidth = 92;
        m.DisplayHeight = 92;
        return m;
    }

    private static string? FirstUrl(TdApi.FormattedText? text)
    {
        if (text?.Entities == null) return null;
        foreach (var e in text.Entities)
        {
            if (e.Type is TdApi.TextEntityType.TextEntityTypeTextUrl tu) return tu.Url;
            if (e.Type is TdApi.TextEntityType.TextEntityTypeUrl) return text.Text.Substring(e.Offset, e.Length);
        }
        return null;
    }

    [RelayCommand]
    private async Task OpenShared(SharedItem? item)
    {
        if (item == null) return;
        if (_shell.ActiveChat is { } chat && chat.ChatId == ChatId && (item.Media != null || item.Document != null))
        {
            var message = await _session.TryGetMessageAsync(ChatId, item.MessageId);
            if (message != null && Views.PreviewItem.From(message) != null)
            {
                Views.MediaViewer.Open(chat, message);
                return;
            }
        }
        if (item.Document != null) item.Document.File.OpenOrDownload();
        else await _shell.OpenChatAsync(ChatId, item.MessageId);
    }

    [RelayCommand]
    private async Task OpenMember(MemberItem? m)
    {
        if (m?.Sender is TdApi.MessageSender.MessageSenderUser u && u.UserId != _session.Cache.MyUserId) await _shell.OpenUserAsync(u.UserId);
    }

    [RelayCommand] private void Copy(string? text) { if (!string.IsNullOrEmpty(text)) { Clipboard.SetText(text); MainViewModel.Notify("Copied to clipboard"); } }

    [RelayCommand]
    private async Task ToggleMute() => await _shell.MuteAsync(ChatId, IsMuted ? 0 : TdSession.MuteForever);

    [RelayCommand] private async Task Leave() => await _shell.DeleteChatAsync(ChatId);
    [RelayCommand] private async Task ToggleBlock() => await _shell.SetBlockedAsync(ChatId, !IsBlocked);
    [RelayCommand] private async Task ClearHistory() => await _shell.ClearHistoryAsync(ChatId);

    [RelayCommand]
    private async Task StartSecretChat()
    {
        var chat = _session.Cache.GetChat(ChatId);
        var userId = chat == null ? 0 : ChatInfo.PrivateUserId(chat);
        if (userId == 0) return;
        if (!Dialogs.Confirm("Start a secret chat?", "Secret chats use end-to-end encryption and exist only on this device and the other person's device. They don't sync to your other devices.", "Start")) return;
        await MainViewModel.Try(async () =>
        {
            var secret = await _session.CreateSecretChatAsync(userId);
            await _shell.OpenChatAsync(secret.Id);
        });
    }

    [RelayCommand]
    private async Task CreateInviteLink()
    {
        await MainViewModel.Try(async () =>
        {
            var link = await _session.GetPrimaryInviteLinkAsync(ChatId);
            InviteLink = link.InviteLink;
            Clipboard.SetText(link.InviteLink);
            MainViewModel.Notify("Invite link copied");
        });
    }

    [RelayCommand] private void Close() => _shell.IsInfoOpen = false;

    public void Dispose()
    {
        _session.Cache.FullInfoChanged -= OnFullInfo;
        _session.Cache.ChatChanged -= OnChatChanged;
        _session.Cache.UserStatusChanged -= OnUser;
        _session.Cache.UserChanged -= OnUser;
    }
}
