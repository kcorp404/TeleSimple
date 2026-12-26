using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TdLib;
using TeleSimple.Core;
using TeleSimple.Core.Storage;
using TeleSimple.Core.Telegram;
using TeleSimple.Services;

namespace TeleSimple.ViewModels;

public sealed partial class PrivacyRow : ObservableObject
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public TdApi.UserPrivacySettingRules? Rules { get; set; }
    [ObservableProperty] private int _level = -1;   // index into PrivacyLevel
    public bool Loaded { get; set; }
}

public sealed class SessionRow
{
    public required TdApi.Session Session { get; init; }
    public string Title => $"{Session.ApplicationName} {Session.ApplicationVersion}".Trim();
    public string Device => string.Join(" · ", new[] { Session.DeviceModel, Session.Platform, Session.SystemVersion }.Where(s => !string.IsNullOrWhiteSpace(s)));
    public string Where => string.Join(" · ", new[] { Session.Location, Session.IpAddress, Session.IsCurrent ? "this device" : "last active " + Formatting.ChatListStamp(DateTimeOffset.FromUnixTimeSeconds(Session.LastActiveDate), DateTimeOffset.Now) }.Where(s => !string.IsNullOrWhiteSpace(s)));
    public bool IsCurrent => Session.IsCurrent;
    public bool IsUnofficial => !Session.IsOfficialApplication;
}

public sealed class BlockedRow
{
    public required TdApi.MessageSender Sender { get; init; }
    public required string Name { get; init; }
    public required AvatarModel Avatar { get; init; }
}

public sealed class ProxyRow
{
    public required TdApi.AddedProxy Proxy { get; init; }
    public string Title => $"{Proxy.Proxy.Server}:{Proxy.Proxy.Port}";
    public string Kind => Proxy.Proxy.Type switch
    {
        TdApi.ProxyType.ProxyTypeSocks5 => "SOCKS5",
        TdApi.ProxyType.ProxyTypeHttp => "HTTP",
        TdApi.ProxyType.ProxyTypeMtproto => "MTProto",
        _ => "Proxy",
    };
    public bool IsEnabled => Proxy.IsEnabled;
}

public sealed class DownloadRow
{
    public required FileTransfer File { get; init; }
    public required string Name { get; init; }
    public required string Chat { get; init; }
    public required long ChatId { get; init; }
    public required long MessageId { get; init; }
}

public sealed partial class ShortcutRow : ObservableObject
{
    public required string Id { get; init; }
    public required string Label { get; init; }
    [ObservableProperty] private string _gesture = "";
    [ObservableProperty] private string? _error;
}

public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly TdSession _session;
    private readonly ShellViewModel _shell;
    private readonly SettingsStore _store;
    private bool _loading;

    public AppSettings S => _store.Current;
    public IReadOnlyList<AccentOption> Accents => ThemeManager.Accents;
    public string[] PrivacyLevels { get; } = ["Everybody", "My contacts", "Nobody"];
    public ObservableCollection<PrivacyRow> Privacy { get; } = [];
    public ObservableCollection<SessionRow> Sessions { get; } = [];
    public ObservableCollection<BlockedRow> Blocked { get; } = [];
    public ObservableCollection<ProxyRow> Proxies { get; } = [];
    public ObservableCollection<DownloadRow> Downloads { get; } = [];
    public ObservableCollection<ShortcutRow> Shortcuts { get; } = [];
    public AvatarModel? Avatar => _shell.MyAvatar;
    public string Version => AppHost.Current.ApplicationVersionString;

    // ---- local passcode
    public bool HasPasscode => AppLock.IsEnabled;
    public int[] AutoLockChoices { get; } = [0, 1, 5, 15, 60, 300];
    public int AutoLockMinutes { get => S.AutoLockMinutes; set { S.AutoLockMinutes = value; Save("lock"); } }

    [RelayCommand]
    private void SetPasscode()
    {
        var code = Dialogs.NewPasscode(HasPasscode);
        if (code == null) return;
        AppLock.SetPasscode(code);
        OnPropertyChanged(nameof(HasPasscode));
        MainViewModel.Notify("Passcode set. Press Ctrl+L to lock.");
    }

    [RelayCommand]
    private void RemovePasscode()
    {
        if (!HasPasscode) return;
        var current = Dialogs.Passcode("Turn off passcode", "Enter your current passcode.");
        if (current == null) return;
        if (!AppLock.Verify(current)) { MainViewModel.Notify("Wrong passcode.", true); return; }
        AppLock.SetPasscode(null);
        OnPropertyChanged(nameof(HasPasscode));
        MainViewModel.Notify("Passcode turned off.");
    }

    // ---- calls (Telegram)
    public ObservableCollection<Core.Calls.CallDevice> Microphones { get; } = [];
    public ObservableCollection<Core.Calls.CallDevice> Speakers { get; } = [];
    public ObservableCollection<Core.Calls.CallDevice> Cameras { get; } = [];
    public bool CallsAvailable => _session is Core.WhatsApp.WaSession { SupportsCalls: true } || IsTelegram && CallManager.IsAvailable;
    public string CallHint => IsWhatsApp
        ? "WhatsApp voice and video calls are experimental. Device changes apply to the next call."
        : "Calls are end-to-end encrypted by Telegram. Compare the four emoji with the other person to verify. Changes apply to the next call.";
    public string? CallMicrophone { get => S.CallMicrophone ?? Microphones.FirstOrDefault()?.Id; set { S.CallMicrophone = value; Save(); } }
    public string? CallSpeaker { get => S.CallSpeaker ?? Speakers.FirstOrDefault()?.Id; set { S.CallSpeaker = value; Save(); } }
    public string? CallCamera { get => S.CallCamera ?? Cameras.FirstOrDefault()?.Id; set { S.CallCamera = value; Save(); } }

    private async Task LoadCallDevicesAsync()
    {
        var d = await CallManager.RefreshDevicesAsync();
        Microphones.Clear(); foreach (var x in d.Microphones) Microphones.Add(x);
        Speakers.Clear(); foreach (var x in d.Speakers) Speakers.Add(x);
        Cameras.Clear(); foreach (var x in d.Cameras) Cameras.Add(x);
        OnPropertyChanged(nameof(CallMicrophone));
        OnPropertyChanged(nameof(CallSpeaker));
        OnPropertyChanged(nameof(CallCamera));
    }

    // ---- platform-specific wording (the settings page adapts to the open account)
    public bool IsLinkedDevice => _session.IsLinkedDevice;
    public bool IsTelegram => !_session.IsLinkedDevice;
    public bool IsWhatsApp => _session.Platform == Core.Accounts.Platform.WhatsApp;

    [RelayCommand]
    private async Task SyncWhatsAppSettingsAsync()
    {
        if (_session is not Core.WhatsApp.WaSession wa || !IsWhatsApp) return;
        try
        {
            await wa.ResyncChatStateAsync(forceSnapshot: true);
            MainViewModel.Notify("WhatsApp chat settings refreshed.");
        }
        catch (Exception ex) when (ex is Core.WhatsApp.WaBridgeException or System.IO.IOException or UnauthorizedAccessException)
        {
            MainViewModel.Notify(ex.Message, true);
        }
    }
    public string NamePlaceholder => IsLinkedDevice ? "Your name" : "First name";
    public string BioPlaceholder => IsLinkedDevice ? "About" : "Bio";
    public string LogOutTitle => IsLinkedDevice ? "Unlink this PC" : "Log out";
    public string LogOutHint => _session.IsSignal
        ? "Deletes this PC's Signal keys and local history. Then remove \"TeleSimple (Windows)\" under Signal → Settings → Linked devices on your phone. Your phone keeps all chats."
        : IsLinkedDevice
        ? "Removes TeleSimple from your WhatsApp linked devices and deletes its local history on this PC. Your phone keeps all chats."
        : "Sign out of this account on this PC. Other devices stay signed in.";
    public string ProfileHint => IsLinkedDevice
        ? "Your name is what people see when you message them; About is the short status on your profile."
        : "";
    public string DefaultsTitle => IsLinkedDevice ? "DEFAULTS FOR THIS ACCOUNT ON THIS PC" : "TELEGRAM DEFAULTS (SYNCED WITH YOUR ACCOUNT)";
    public string NotificationsHint => _session.IsSignal
        ? "Per-chat mute is set from a chat's menu and applies on this PC only."
        : IsLinkedDevice
        ? "Per-chat mute is set from a chat's menu and syncs with WhatsApp on your phone."
        : "Per-chat notifications are set from a chat's menu (Mute / Unmute). Secret chat notifications never include message text.";
    public string FormattingHelp => IsLinkedDevice
        ? "*bold* · _italic_ · ~strikethrough~ · `code` · ```monospace```  (Telegram-style **bold** also works and is converted)"
        : "**bold** · __italic__ · ~~strikethrough~~ · `code` · ```code block``` · ||spoiler|| · [text](https://link)";
    public string LanguageHint => IsLinkedDevice
        ? "This beta ships in English only. Dates, times and numbers follow your Windows region settings."
        : "This beta ships in English only. Dates, times and numbers follow your Windows region settings. Message translation uses Telegram's translation service (Chat settings).";
    public string AboutText => _session.IsSignal
        ? "This account connects as a linked device through signal-cli (AsamK/signal-cli, GPL-3.0), an unofficial command-line Signal client that TeleSimple downloads on first use and runs on a Java runtime (Eclipse Temurin). Signal is a trademark of the Signal Technology Foundation; TeleSimple is not affiliated with Signal."
        : IsLinkedDevice
        ? "This account connects as a linked device through whatsapp-rust, an open-source implementation of the WhatsApp Web multi-device protocol (MIT licence). WhatsApp is a trademark of WhatsApp LLC; TeleSimple is not affiliated with WhatsApp or Meta."
        : "TeleSimple is an independent, unofficial Telegram client for Windows. It uses TDLib (Telegram Database Library, Boost Software License 1.0) and Telegram's official API. Telegram is a trademark of Telegram FZ-LLC; TeleSimple is not affiliated with or endorsed by Telegram.";
    public string EmojiDisclaimer => EmojiFontDownloader.Disclaimer;
    public string EncryptionText => _session.IsSignal
        ? "Signal messages are end-to-end encrypted (Signal protocol). Your phone is the primary device; Signal doesn't share older history with linked devices, so only messages from after linking are here, kept on this PC in this account's data folder."
        : IsLinkedDevice
        ? "WhatsApp messages are end-to-end encrypted (Signal protocol). Your phone is the primary device; the history shown here is kept only on this PC, in this account's data folder."
        : "Cloud chats use Telegram's client-server encryption (MTProto) and are stored on Telegram's servers. Only Secret Chats are end-to-end encrypted.";

    public string DataFolder => AppHost.Current.Paths.Root;

    [ObservableProperty] private string _section = "account";
    [ObservableProperty] private string _firstName = "";
    [ObservableProperty] private string _lastName = "";
    [ObservableProperty] private string _bio = "";
    [ObservableProperty] private string _username = "";
    [ObservableProperty] private string _phone = "";
    [ObservableProperty] private string _storageSummary = "Calculating…";
    [ObservableProperty] private bool _clearingCache;
    [ObservableProperty] private bool _privateMuted;
    [ObservableProperty] private bool _groupsMuted;
    [ObservableProperty] private bool _channelsMuted;
    [ObservableProperty] private bool _privatePreview = true;
    [ObservableProperty] private bool _groupsPreview = true;
    [ObservableProperty] private bool _channelsPreview = true;
    [ObservableProperty] private string _proxyServer = "";
    [ObservableProperty] private string _proxyPort = "1080";
    [ObservableProperty] private int _proxyType;  // 0 socks5, 1 http, 2 mtproto
    [ObservableProperty] private string _proxyUser = "";
    [ObservableProperty] private string _proxyPassword = "";
    [ObservableProperty] private string _proxySecret = "";
    [ObservableProperty] private string _connectionState = "";

    // Appearance / behaviour wrappers persisting immediately.
    public int ThemeIndex { get => (int)S.Theme; set { S.Theme = (ThemePreference)value; Save("theme"); AppHost.Current.Theme.Apply(); } }
    public string Accent { get => S.Accent; set { S.Accent = value; Save("theme"); AppHost.Current.Theme.Apply(); } }
    public double FontSize { get => S.MessageFontSize; set { S.MessageFontSize = Math.Round(value); Save("theme"); AppHost.Current.Theme.Apply(); OnPropertyChanged(); } }
    public bool Compact { get => S.Density == ChatDensity.Compact; set { S.Density = value ? ChatDensity.Compact : ChatDensity.Comfortable; Save("theme"); AppHost.Current.Theme.Apply(); } }
    public bool Use24h { get => S.Use24HourClock; set { S.Use24HourClock = value; Save("theme"); AppHost.Current.Theme.Apply(); } }
    public bool ShowAvatars { get => S.ShowAvatarsInGroups; set { S.ShowAvatarsInGroups = value; Save(); } }
    public bool SendWithEnter { get => S.SendWithEnter; set { S.SendWithEnter = value; Save(); } }
    public bool SpellCheck { get => S.SpellCheck; set { S.SpellCheck = value; Save(); } }
    public bool LinkPreviews { get => S.LinkPreviews; set { S.LinkPreviews = value; Save(); } }
    public bool QuietRepeats
    {
        get => S.WhatsAppQuietRepeats;
        set
        {
            S.WhatsAppQuietRepeats = value;
            Save();
            if (_session is Core.WhatsApp.WaSession wa) wa.QuietRepeatNotifications = value;
        }
    }
    public string TranslateTo { get => S.TranslateTo; set { S.TranslateTo = value.Trim(); Save(); } }
    public bool NotificationsEnabled { get => S.NotificationsEnabled; set { S.NotificationsEnabled = value; Save(); } }
    public bool NotificationPreview { get => S.NotificationShowPreview; set { S.NotificationShowPreview = value; Save(); } }
    public bool NotificationSender { get => S.NotificationShowSender; set { S.NotificationShowSender = value; Save(); } }
    public bool NotificationSound { get => S.NotificationSound; set { S.NotificationSound = value; Save(); } }
    public bool FlashTaskbar { get => S.FlashTaskbar; set { S.FlashTaskbar = value; Save(); } }
    public bool TaskbarBadge { get => S.TaskbarBadge; set { S.TaskbarBadge = value; Save("badge"); } }
    public bool CountMuted { get => S.BadgeCountMutedChats; set { S.BadgeCountMutedChats = value; Save("badge"); } }
    public bool CloseToTray { get => S.CloseToTray; set { S.CloseToTray = value; Save(); } }
    public bool StartMinimized { get => S.StartMinimized; set { S.StartMinimized = value; Save(); } }
    public bool LaunchAtStartup { get => S.LaunchAtStartup; set { S.LaunchAtStartup = value; Save(); StartupLauncher.Apply(value); } }
    public bool AskWhereToSave { get => S.AskWhereToSave; set { S.AskWhereToSave = value; Save(); } }
    public string DownloadDirectory => S.DownloadDirectory;
    public AutoDownloadRules Auto => S.AutoDownload;
    public bool AutoPhotosPrivate { get => Auto.PhotosPrivate; set { Auto.PhotosPrivate = value; Save(); } }
    public bool AutoPhotosGroups { get => Auto.PhotosGroups; set { Auto.PhotosGroups = value; Save(); } }
    public bool AutoPhotosChannels { get => Auto.PhotosChannels; set { Auto.PhotosChannels = value; Save(); } }
    public bool AutoVideosPrivate { get => Auto.VideosPrivate; set { Auto.VideosPrivate = value; Save(); } }
    public bool AutoVideosGroups { get => Auto.VideosGroups; set { Auto.VideosGroups = value; Save(); } }
    public bool AutoVideosChannels { get => Auto.VideosChannels; set { Auto.VideosChannels = value; Save(); } }
    public bool AutoFilesPrivate { get => Auto.FilesPrivate; set { Auto.FilesPrivate = value; Save(); } }
    public bool AutoFilesGroups { get => Auto.FilesGroups; set { Auto.FilesGroups = value; Save(); } }
    public bool AutoFilesChannels { get => Auto.FilesChannels; set { Auto.FilesChannels = value; Save(); } }
    public bool AutoVoice { get => Auto.VoiceNotes; set { Auto.VoiceNotes = value; Save(); } }
    public bool AutoStickers { get => Auto.StickersAndGifs; set { Auto.StickersAndGifs = value; Save(); } }
    public double MaxVideoMb { get => Auto.MaxVideoSizeMb; set { Auto.MaxVideoSizeMb = (long)value; Save(); OnPropertyChanged(); } }
    public double MaxFileMb { get => Auto.MaxFileSizeMb; set { Auto.MaxFileSizeMb = (long)value; Save(); OnPropertyChanged(); } }

    public SettingsViewModel(TdSession session, ShellViewModel shell)
    {
        _session = session;
        _shell = shell;
        _store = AppHost.Current.Settings;
        LoadProfile();
        foreach (var (key, label) in new[] { ("phone", "Phone number"), ("status", "Last seen & online"), ("photo", "Profile photos"), ("forwards", "Forwarded messages"), ("calls", "Calls"), ("invites", "Invites to groups") })
        {
            var row = new PrivacyRow { Key = key, Label = label };
            row.PropertyChanged += async (_, e) => { if (e.PropertyName == nameof(PrivacyRow.Level) && row.Loaded && !_loading) await SavePrivacyAsync(row); };
            Privacy.Add(row);
        }
        foreach (var (id, label) in Services.Shortcuts.Actions)
            Shortcuts.Add(new ShortcutRow { Id = id, Label = label, Gesture = Services.Shortcuts.GestureText(id) });
        _session.Cache.ConnectionStateChanged += OnConnection;
        OnConnection(_session.Cache.ConnectionState);
        _ = LoadSectionAsync(Section);
    }

    private void OnConnection(TdApi.ConnectionState s) => AppHost.Current.Post(() => ConnectionState = s switch
    {
        TdApi.ConnectionState.ConnectionStateReady => "Connected",
        TdApi.ConnectionState.ConnectionStateUpdating => "Connected — updating",
        TdApi.ConnectionState.ConnectionStateWaitingForNetwork => "Waiting for network",
        TdApi.ConnectionState.ConnectionStateConnectingToProxy => "Connecting to proxy",
        _ => "Connecting",
    });

    private void Save(string? area = null) => _store.Save(area);

    private void LoadProfile()
    {
        var me = _session.Cache.GetUser(_session.Cache.MyUserId);
        if (me == null) return;
        FirstName = IsLinkedDevice ? $"{me.FirstName} {me.LastName}".Trim() : me.FirstName;
        LastName = IsLinkedDevice ? "" : me.LastName;
        Username = ChatInfo.PrimaryUsername(me.Usernames) ?? "";
        Phone = string.IsNullOrEmpty(me.PhoneNumber) ? "Hidden" : "+" + me.PhoneNumber;
        Bio = _session.Cache.GetUserFullInfo(me.Id)?.Bio?.Text ?? "";
    }

    partial void OnSectionChanged(string value) => _ = LoadSectionAsync(value);

    [RelayCommand] private void Show(string section) => Section = section;

    private async Task LoadSectionAsync(string section)
    {
        try
        {
            switch (section)
            {
                case "account":
                    var full = await _session.GetUserFullInfoAsync(_session.Cache.MyUserId);
                    Bio = full.Bio?.Text ?? "";
                    break;
                case "privacy":
                    await LoadPrivacyAsync();
                    break;
                case "sessions":
                    await LoadSessionsAsync();
                    break;
                case "notifications":
                    await LoadScopesAsync();
                    break;
                case "data":
                    await LoadStorageAsync();
                    await LoadDownloadsAsync();
                    break;
                case "calls":
                    await LoadCallDevicesAsync();
                    break;
                case "network":
                    await LoadProxiesAsync();
                    break;
            }
        }
        catch (TdRequestException ex)
        {
            MainViewModel.Notify(ex.Message, true);
        }
    }

    // ---- account
    [RelayCommand]
    private async Task SaveProfile()
    {
        if (string.IsNullOrWhiteSpace(FirstName)) { MainViewModel.Notify(IsLinkedDevice ? "Your name can't be empty." : "First name can't be empty.", true); return; }
        if (IsLinkedDevice)
        {
            await MainViewModel.Try(async () =>
            {
                await _session.SetNameAsync(FirstName, "");
                await _session.SetBioAsync(Bio);
            }, "Profile saved");
            return;
        }
        await MainViewModel.Try(async () =>
        {
            await _session.SetNameAsync(FirstName, LastName);
            await _session.SetBioAsync(Bio);
            var current = ChatInfo.PrimaryUsername(_session.Cache.GetUser(_session.Cache.MyUserId)?.Usernames) ?? "";
            if (!string.Equals(current, Username.TrimStart('@'), StringComparison.OrdinalIgnoreCase)) await _session.SetUsernameAsync(Username);
        }, "Profile saved");
    }

    [RelayCommand]
    private async Task ChangePhoto()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "Images|*.jpg;*.jpeg;*.png;*.webp;*.bmp" };
        if (dlg.ShowDialog() != true) return;
        var path = dlg.FileName;
        if (IsLinkedDevice)
        {
            // WhatsApp profile photos are square JPEGs (640 px, as the official apps upload).
            try { path = Services.ImageTools.SquareJpeg(dlg.FileName, 640, AppHost.Current.Paths.TempDirectory); }
            catch (Exception ex) when (ex is System.IO.IOException or NotSupportedException or InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                MainViewModel.Notify("That image couldn't be read.", true);
                return;
            }
        }
        await MainViewModel.Try(() => _session.SetProfilePhotoAsync(path), "Profile photo updated");
    }

    [RelayCommand]
    private async Task LogOut()
    {
        if (IsLinkedDevice)
        {
            var body = _session.IsSignal
                ? "TeleSimple's Signal keys and local history on this PC will be deleted. Afterwards, remove \"TeleSimple (Windows)\" under Signal → Settings → Linked devices on your phone. Your phone keeps all chats."
                : "TeleSimple will be removed from your WhatsApp linked devices and its local history on this PC will be deleted. Your phone keeps all chats.";
            if (!Dialogs.Confirm("Unlink this PC?", body, "Unlink", danger: true)) return;
        }
        else if (!Dialogs.Confirm("Log out?", "TeleSimple will sign out of this account on this PC and delete its local data. Secret chats on this device will be lost.", "Log out", danger: true)) return;
        await MainViewModel.Try(AppHost.Current.LogOutAsync);
    }

    // ---- privacy
    private async Task LoadPrivacyAsync()
    {
        _loading = true;
        try
        {
            foreach (var row in Privacy)
            {
                var (level, rules) = await _session.GetPrivacyAsync(row.Key);
                row.Rules = rules;
                row.Level = (int)level;
                row.Loaded = true;
            }
            var blocked = await _session.GetBlockedAsync();
            Blocked.Clear();
            foreach (var b in blocked)
                Blocked.Add(new BlockedRow { Sender = b, Name = ChatInfo.SenderName(b, _session.Cache), Avatar = AvatarModel.ForSender(_session, b) });
        }
        finally
        {
            _loading = false;
        }
    }

    private async Task SavePrivacyAsync(PrivacyRow row)
    {
        if (row.Rules == null || row.Level < 0) return;
        await MainViewModel.Try(() => _session.SetPrivacyAsync(row.Key, (PrivacyLevel)row.Level, row.Rules));
    }

    [RelayCommand]
    private async Task Unblock(BlockedRow? row)
    {
        if (row == null) return;
        if (await MainViewModel.Try(() => _session.SetBlockedAsync(row.Sender, false))) Blocked.Remove(row);
    }

    // ---- sessions
    private async Task LoadSessionsAsync()
    {
        var sessions = await _session.GetActiveSessionsAsync();
        Sessions.Clear();
        foreach (var s in sessions.OrderByDescending(s => s.IsCurrent).ThenByDescending(s => s.LastActiveDate)) Sessions.Add(new SessionRow { Session = s });
    }

    [RelayCommand]
    private async Task Terminate(SessionRow? row)
    {
        if (row == null || row.IsCurrent) return;
        if (!Dialogs.Confirm("Terminate session?", $"Sign out “{row.Title}” on {row.Device}?", "Terminate", danger: true)) return;
        if (await MainViewModel.Try(() => _session.TerminateSessionAsync(row.Session.Id))) Sessions.Remove(row);
    }

    [RelayCommand]
    private async Task TerminateOthers()
    {
        if (!Dialogs.Confirm("Terminate all other sessions?", "All other devices will be signed out of this account.", "Terminate all", danger: true)) return;
        if (await MainViewModel.Try(_session.TerminateAllOtherSessionsAsync)) await LoadSessionsAsync();
    }

    // ---- notifications (Telegram scope settings live on the server)
    private TdApi.ScopeNotificationSettings? _private, _groups, _channels;

    private async Task LoadScopesAsync()
    {
        _loading = true;
        try
        {
            _private = await _session.GetScopeNotificationsAsync(new TdApi.NotificationSettingsScope.NotificationSettingsScopePrivateChats());
            _groups = await _session.GetScopeNotificationsAsync(new TdApi.NotificationSettingsScope.NotificationSettingsScopeGroupChats());
            _channels = await _session.GetScopeNotificationsAsync(new TdApi.NotificationSettingsScope.NotificationSettingsScopeChannelChats());
            PrivateMuted = _private.MuteFor > 0; PrivatePreview = _private.ShowPreview;
            GroupsMuted = _groups.MuteFor > 0; GroupsPreview = _groups.ShowPreview;
            ChannelsMuted = _channels.MuteFor > 0; ChannelsPreview = _channels.ShowPreview;
        }
        finally
        {
            _loading = false;
        }
    }

    partial void OnPrivateMutedChanged(bool value) => SaveScope(0);
    partial void OnGroupsMutedChanged(bool value) => SaveScope(1);
    partial void OnChannelsMutedChanged(bool value) => SaveScope(2);
    partial void OnPrivatePreviewChanged(bool value) => SaveScope(0);
    partial void OnGroupsPreviewChanged(bool value) => SaveScope(1);
    partial void OnChannelsPreviewChanged(bool value) => SaveScope(2);

    private void SaveScope(int which)
    {
        if (_loading) return;
        var (scope, current, muted, preview) = which switch
        {
            0 => ((TdApi.NotificationSettingsScope)new TdApi.NotificationSettingsScope.NotificationSettingsScopePrivateChats(), _private, PrivateMuted, PrivatePreview),
            1 => (new TdApi.NotificationSettingsScope.NotificationSettingsScopeGroupChats(), _groups, GroupsMuted, GroupsPreview),
            _ => (new TdApi.NotificationSettingsScope.NotificationSettingsScopeChannelChats(), _channels, ChannelsMuted, ChannelsPreview),
        };
        if (current == null) return;
        _ = MainViewModel.Try(() => _session.SetScopeMutedAsync(scope, current, muted, preview));
    }

    // ---- data & storage
    private async Task LoadStorageAsync()
    {
        var stats = await _session.GetStorageStatsAsync();
        StorageSummary = $"Media cache {Formatting.FileSize(stats.FilesSize)} ({stats.FileCount:N0} files) · Database {Formatting.FileSize(stats.DatabaseSize)}";
    }

    private async Task LoadDownloadsAsync()
    {
        var found = await _session.SearchDownloadsAsync();
        Downloads.Clear();
        foreach (var d in found.Files ?? [])
        {
            var file = _session.Cache.GetFile(d.FileId) ?? await _session.GetFileAsync(d.FileId);
            var chat = _session.Cache.GetChat(d.Message.ChatId);
            var name = d.Message.Content switch
            {
                TdApi.MessageContent.MessageDocument doc => doc.Document.FileName,
                TdApi.MessageContent.MessageAudio a => a.Audio.FileName,
                TdApi.MessageContent.MessageVideo v => string.IsNullOrEmpty(v.Video.FileName) ? "Video" : v.Video.FileName,
                _ => MessagePreview.Summary(d.Message.Content),
            };
            Downloads.Add(new DownloadRow
            {
                File = new FileTransfer(_session, file) { FileName = name },
                Name = name,
                Chat = chat != null ? ChatInfo.Title(chat, _session.Cache) : "",
                ChatId = d.Message.ChatId, MessageId = d.Message.Id,
            });
        }
    }

    [RelayCommand]
    private void ChooseDownloadFolder()
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Choose download folder", InitialDirectory = S.DownloadDirectory };
        if (dlg.ShowDialog() != true) return;
        S.DownloadDirectory = dlg.FolderName;
        Save();
        OnPropertyChanged(nameof(DownloadDirectory));
    }

    [RelayCommand]
    private void OpenDownloadFolder()
    {
        System.IO.Directory.CreateDirectory(S.DownloadDirectory);
        Process.Start(new ProcessStartInfo(S.DownloadDirectory) { UseShellExecute = true });
    }

    [RelayCommand]
    private async Task ClearCache()
    {
        if (!Dialogs.Confirm("Clear media cache?", "Cached photos, videos and files will be removed from this PC. They stay in the Telegram cloud and will download again when you open them.", "Clear cache")) return;
        ClearingCache = true;
        try
        {
            var result = await _session.ClearCacheAsync();
            ImageCache.Clear();
            MainViewModel.Notify($"Freed {Formatting.FileSize(result.Size)}");
            await LoadStorageAsync();
        }
        catch (TdRequestException ex) { MainViewModel.Notify(ex.Message, true); }
        finally { ClearingCache = false; }
    }

    [RelayCommand]
    private async Task OpenDownload(DownloadRow? row)
    {
        if (row == null) return;
        await _shell.OpenChatAsync(row.ChatId, row.MessageId);
    }

    // ---- network
    private async Task LoadProxiesAsync()
    {
        var list = await _session.GetProxiesAsync();
        Proxies.Clear();
        foreach (var p in list) Proxies.Add(new ProxyRow { Proxy = p });
    }

    [RelayCommand]
    private async Task AddProxy()
    {
        if (string.IsNullOrWhiteSpace(ProxyServer) || !int.TryParse(ProxyPort, out var port) || port is <= 0 or > 65535)
        {
            MainViewModel.Notify("Enter a server and a port between 1 and 65535.", true);
            return;
        }
        TdApi.ProxyType type = ProxyType switch
        {
            1 => new TdApi.ProxyType.ProxyTypeHttp { Username = ProxyUser, Password = ProxyPassword, HttpOnly = false },
            2 => new TdApi.ProxyType.ProxyTypeMtproto { Secret = ProxySecret.Trim() },
            _ => new TdApi.ProxyType.ProxyTypeSocks5 { Username = ProxyUser, Password = ProxyPassword },
        };
        if (await MainViewModel.Try(() => _session.AddProxyAsync(ProxyServer.Trim(), port, type, enable: true), "Proxy added and enabled"))
        {
            ProxyServer = ""; ProxyUser = ""; ProxyPassword = ""; ProxySecret = "";
            await LoadProxiesAsync();
        }
    }

    [RelayCommand] private async Task EnableProxy(ProxyRow? p) { if (p != null && await MainViewModel.Try(() => _session.EnableProxyAsync(p.Proxy.Id))) await LoadProxiesAsync(); }
    [RelayCommand] private async Task DisableProxy() { if (await MainViewModel.Try(_session.DisableProxyAsync, "Proxy disabled")) await LoadProxiesAsync(); }
    [RelayCommand] private async Task RemoveProxy(ProxyRow? p) { if (p != null && await MainViewModel.Try(() => _session.RemoveProxyAsync(p.Proxy.Id))) await LoadProxiesAsync(); }

    // ---- shortcuts
    [RelayCommand]
    private void SaveShortcut(ShortcutRow? row)
    {
        if (row == null) return;
        row.Error = Services.Shortcuts.TrySet(row.Id, row.Gesture) ? null : "Not a valid key combination (e.g. Ctrl+K)";
        row.Gesture = Services.Shortcuts.GestureText(row.Id);
    }

    [RelayCommand]
    private void ResetShortcuts()
    {
        Services.Shortcuts.Reset();
        foreach (var r in Shortcuts) { r.Gesture = Services.Shortcuts.GestureText(r.Id); r.Error = null; }
    }

    // ---- advanced
    [RelayCommand] private void ChangeApiCredentials() => MainViewModel.Instance.ShowSetup(allowCancel: true);
    [RelayCommand] private void OpenLogs() => Process.Start(new ProcessStartInfo(AppHost.Current.Paths.LogsDirectory) { UseShellExecute = true });
    [RelayCommand] private void OpenDataFolder() => Process.Start(new ProcessStartInfo(AppHost.Current.Paths.Root) { UseShellExecute = true });
    [RelayCommand] private void Close() => _shell.CloseSettings();

    [RelayCommand]
    private void ResetAppSettings()
    {
        if (!Dialogs.Confirm("Reset TeleSimple settings?", "Appearance, notification, download and shortcut preferences return to defaults. Your Telegram data isn't affected.", "Reset")) return;
        _store.ResetToDefaults();
        AppHost.Current.Theme.Apply();
        OnPropertyChanged(string.Empty);
    }

    public void Dispose() => _session.Cache.ConnectionStateChanged -= OnConnection;
}
