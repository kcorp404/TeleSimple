using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using QRCoder;
using TdLib;
using TeleSimple.Core;
using TeleSimple.Core.Accounts;
using TeleSimple.Core.Storage;
using TeleSimple.Core.Telegram;
using TeleSimple.Core.WhatsApp;

namespace TeleSimple.Desktop;

/// <summary>Portable desktop shell sharing the Windows client's protocol and persistence core.</summary>
public sealed class MainWindow : Window
{
    private readonly AppPaths _paths = new();
    private readonly AccountRegistry _accounts;
    private TdSession? _session;
    private long _chatId;
    private bool _closing;
    private bool _closed;
    private bool _refreshQueued;
    private bool _switching;
    private bool _archive;
    private int _historyGeneration;
    private readonly Dictionary<long, TdApi.Message> _messages = new();
    private readonly Dictionary<long, string> _drafts = new();
    private readonly List<Bitmap> _bitmaps = new();
    private readonly ComboBox _accountPicker = new() { MinWidth = 180, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox _search = new() { Watermark = "Search chats" };
    private readonly ListBox _chatList = new() { Background = Brushes.Transparent };
    private readonly StackPanel _messageList = new() { Spacing = 12, Margin = new Thickness(24) };
    private readonly ScrollViewer _scroll = new();
    private readonly TextBlock _title = Label("Your conversations", 22);
    private readonly TextBlock _status = Label("Welcome to TeleSimple", 12);
    private readonly TextBlock _error = Label("", 13);
    private readonly TextBox _composer = new() { Watermark = "Write a message…", AcceptsReturn = true, MinHeight = 44, MaxHeight = 140, TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _authPanel = new() { Spacing = 14, MaxWidth = 420, Margin = new Thickness(36), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly Grid _conversation = new() { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
    private readonly Grid _body = new();
    private readonly Image _qr = new() { Width = 240, Height = 240, Stretch = Stretch.Uniform };
    private readonly TextBlock _authText = Label("", 15);
    private readonly TextBox _phone = new() { Watermark = "Phone number, including country code" };
    private readonly TextBox _code = new() { Watermark = "Login code" };
    private readonly TextBox _password = new() { Watermark = "Two-step verification password", PasswordChar = '•' };
    private readonly TextBox _apiId = new() { Watermark = "Telegram API ID" };
    private readonly TextBox _apiHash = new() { Watermark = "Telegram API hash", PasswordChar = '•' };
    private readonly Button _mute;
    private readonly Button _pin;
    private readonly Button _move;

    public MainWindow()
    {
        _accounts = new AccountRegistry(_paths);
        Title = "TeleSimple";
        Width = 1120; Height = 780; MinWidth = 860; MinHeight = 600;
        Background = Brush.Parse("#111923");
        _error.Foreground = Brush.Parse("#FFAE9C");
        _error.TextWrapping = TextWrapping.Wrap;
        _status.Foreground = Brush.Parse("#9AAEBF");

        var root = new Grid { ColumnDefinitions = new ColumnDefinitions("300,*"), RowDefinitions = new RowDefinitions("*,Auto") };
        var sidebar = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*"), Background = Brush.Parse("#16222E") };
        var brand = new StackPanel { Margin = new Thickness(20, 24, 20, 16), Spacing = 8 };
        brand.Children.Add(Label("TeleSimple", 27));
        brand.Children.Add(Label("A little quieter. A little closer.", 12));
        var accountRow = new StackPanel { Spacing = 8, Margin = new Thickness(14, 0, 14, 12) };
        accountRow.Children.Add(_accountPicker);
        var addRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        addRow.Children.Add(ActionButton("+ WhatsApp", () => AddAccountAsync(Platform.WhatsApp)));
        addRow.Children.Add(ActionButton("+ Telegram", () => AddAccountAsync(Platform.Telegram)));
        accountRow.Children.Add(addRow);
        var filters = new StackPanel { Margin = new Thickness(14, 0, 14, 12), Spacing = 8 };
        filters.Children.Add(_search);
        var filterButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        filterButtons.Children.Add(ActionButton("Chats", () => { _archive = false; RefreshChats(); return Task.CompletedTask; }));
        filterButtons.Children.Add(ActionButton("Archived", () => { _archive = true; RefreshChats(); return Task.CompletedTask; }));
        filterButtons.Children.Add(ActionButton("Sync", async () => { if (_session is WaSession wa) await wa.ResyncChatStateAsync(true); else if (_session != null) await _session.LoadChatsAsync("main"); }));
        filters.Children.Add(filterButtons);
        Put(sidebar, brand, 0); Put(sidebar, accountRow, 1); Put(sidebar, filters, 2); Put(sidebar, _chatList, 3);

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(24, 20) };
        var headings = new StackPanel { Spacing = 6 };
        headings.Children.Add(_title); headings.Children.Add(_status);
        header.Children.Add(headings);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        _mute = ActionButton("Mute", () => WithChat(s => s.SetMuteAsync(_chatId, IsMuted ? 0 : TdSession.MuteForever)));
        _pin = ActionButton("Pin", () => WithChat(s => s.SetPinnedAsync(_archive ? "archive" : "main", _chatId, !IsPinned)));
        _move = ActionButton("Archive", () => WithChat(s => s.SetArchivedAsync(_chatId, !_archive)));
        actions.Children.Add(_mute); actions.Children.Add(_pin); actions.Children.Add(_move);
        Grid.SetColumn(actions, 1); header.Children.Add(actions);
        _scroll.Content = _messageList;
        _scroll.HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled;
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(20), ColumnSpacing = 10 };
        footer.Children.Add(ActionButton("Attach", AttachAsync));
        Grid.SetColumn(_composer, 1); footer.Children.Add(_composer);
        var send = ActionButton("Send", SendAsync); Grid.SetColumn(send, 2); footer.Children.Add(send);
        Put(_conversation, header, 0); Put(_conversation, _scroll, 1); Put(_conversation, footer, 2);
        _body.Children.Add(_conversation); _body.Children.Add(_authPanel);
        root.Children.Add(sidebar); Grid.SetColumn(_body, 1); root.Children.Add(_body);
        var statusBar = new StackPanel { Margin = new Thickness(16, 6), Spacing = 3 };
        statusBar.Children.Add(_error);
        Grid.SetRow(statusBar, 1); Grid.SetColumnSpan(statusBar, 2); root.Children.Add(statusBar);
        Content = root;

        _chatList.ItemTemplate = new FuncDataTemplate<ChatRow>((row, _) =>
        {
            var panel = new StackPanel { Margin = new Thickness(8, 10), Spacing = 5 };
            panel.Children.Add(new TextBlock { Text = row!.Title, FontSize = 15, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            panel.Children.Add(new TextBlock { Text = row.Preview, FontSize = 12, Foreground = Brush.Parse("#9AAEBF"), TextTrimming = TextTrimming.CharacterEllipsis });
            return panel;
        });
        _search.TextChanged += (_, _) => RefreshChats();
        _chatList.SelectionChanged += async (_, _) => { if (_chatList.SelectedItem is ChatRow row && row.Id != _chatId) await Run(() => OpenChatAsync(row.Id)); };
        _accountPicker.SelectionChanged += async (_, _) =>
        {
            if (_accountPicker.SelectedItem is AccountRow row && row.Slot != _session?.Slot) await Run(() => StartAccountAsync(_accounts.Get(row.Slot)));
        };
        _composer.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift)) { e.Handled = true; await Run(SendAsync); }
        };
        Activated += (_, _) => _session?.SetOnline(true);
        Deactivated += (_, _) => _session?.SetOnline(false);
        Closing += OnClosing;
        Opened += async (_, _) =>
        {
            if (Program.SmokeTest)
            {
                ShowWelcome();
                DispatcherTimer.RunOnce(() => { _closed = true; Close(); }, TimeSpan.FromSeconds(2));
                return;
            }
            RefreshAccounts();
            var existing = _accounts.Accounts.FirstOrDefault(a => a.IsAuthorized || File.Exists(_paths.WhatsAppSessionFile(a.Slot)));
            if (existing != null) await Run(() => StartAccountAsync(existing)); else ShowWelcome();
        };
    }

    private static TextBlock Label(string text, double size) => new() { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap };
    private static void Put(Grid grid, Control control, int row) { Grid.SetRow(control, row); grid.Children.Add(control); }
    private Button ActionButton(string title, Func<Task> action)
    {
        var button = new Button { Content = title, Padding = new Thickness(12, 9) };
        button.Click += async (_, _) => { button.IsEnabled = false; try { await Run(action); } finally { button.IsEnabled = true; } };
        return button;
    }
    private async Task Run(Func<Task> action)
    {
        try { _error.Text = ""; await action(); }
        catch (Exception ex) { if (!_closing) _error.Text = ex.Message; }
    }
    private bool IsMuted => (_session?.Cache.GetChat(_chatId)?.NotificationSettings?.MuteFor ?? 0) > 0;
    private bool IsPinned => _session?.Cache.GetChat(_chatId)?.Positions?.Any(p => p.IsPinned) == true;
    private async Task WithChat(Func<TdSession, Task> action) { if (_session != null && _chatId != 0) { await action(_session); RefreshHeader(); } }

    private void ShowWelcome()
    {
        _conversation.IsVisible = false; _authPanel.IsVisible = true; _authPanel.Children.Clear();
        _authPanel.Children.Add(Label("Make room for conversation.", 30));
        _authPanel.Children.Add(Label("Your messages, in one calm place. Link WhatsApp or sign in to Telegram to get started.", 16));
        _authPanel.Children.Add(ActionButton("Link WhatsApp", () => AddAccountAsync(Platform.WhatsApp)));
        _authPanel.Children.Add(ActionButton("Sign in to Telegram", () => AddAccountAsync(Platform.Telegram)));
        _authPanel.Children.Add(Label("TeleSimple is an independent, unofficial client. WhatsApp may restrict accounts using third-party clients.", 12));
    }

    private async Task AddAccountAsync(Platform platform)
    {
        var blank = _accounts.Accounts.FirstOrDefault(a => !a.IsAuthorized && !Directory.Exists(_paths.AccountDirectory(a.Slot)));
        var account = blank ?? _accounts.AddSlot(platform);
        _accounts.SetPlatform(account.Slot, platform);
        await StartAccountAsync(account);
    }

    private async Task StartAccountAsync(AccountInfo account)
    {
        if (_switching || _closing) return;
        _switching = true;
        try { await StartAccountCoreAsync(account); }
        finally { _switching = false; }
    }

    private async Task StartAccountCoreAsync(AccountInfo account)
    {
        var old = _session; _session = null;
        if (old != null) await old.CloseAsync();
        _historyGeneration++; _chatId = 0; _messages.Clear(); _drafts.Clear(); _composer.Text = "";
        _chatList.ItemsSource = null; _messageList.Children.Clear();
        DisposeBitmaps();
        if (account.Platform == Platform.Signal) throw new InvalidOperationException("Signal accounts are available in the Windows app. Choose Telegram or WhatsApp here.");
        if (account.Platform == Platform.Telegram && new ApiCredentialStore(_paths).Load() == null)
        {
            _conversation.IsVisible = false; _authPanel.IsVisible = true; _authPanel.Children.Clear();
            _authPanel.Children.Add(Label("Your Telegram connection", 26));
            _authPanel.Children.Add(Label("Create your API credentials at my.telegram.org → API development tools.", 15));
            _authPanel.Children.Add(_apiId); _authPanel.Children.Add(_apiHash);
            _authPanel.Children.Add(ActionButton("Continue", async () =>
            {
                if (!ApiCredentials.TryCreate(_apiId.Text, _apiHash.Text, out var credentials, out var error)) throw new InvalidOperationException(error);
                new ApiCredentialStore(_paths).Save(credentials!); _apiHash.Text = "";
                await StartAccountAsync(account);
            }));
            return;
        }
        _session = account.Platform == Platform.WhatsApp ? new WaSession(_paths, account.Slot)
            : new TdSession(_paths, account.Slot, new ApiCredentialStore(_paths).Load()!, new ClientInfo("0.9.0-beta.9", OperatingSystem.IsMacOS() ? "Mac" : "Desktop", System.Runtime.InteropServices.RuntimeInformation.OSDescription, System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName));
        var current = _session;
        _session.AuthChanged += auth => Dispatcher.UIThread.Post(() => { if (_session == current) ShowAuth(auth); });
        _session.UpdateApplied += update => Dispatcher.UIThread.Post(() => { if (_session == current && !_closing) HandleUpdate(update); });
        if (_session is WaSession wa) wa.OlderHistoryArrived += id => Dispatcher.UIThread.Post(async () => { if (_session == current && _chatId == id) await Run(() => ReloadHistoryAsync()); });
        RefreshAccounts();
        ShowAuth(_session.Auth);
        await _session.StartAsync();
    }

    private void RefreshAccounts()
    {
        _accountPicker.ItemsSource = _accounts.Accounts.Select(a => new AccountRow(a.Slot, $"{a.Platform} · {(a.DisplayName.Length > 0 ? a.DisplayName : $"Account {a.Slot + 1}")}")).ToList();
        _accountPicker.SelectedItem = (_accountPicker.ItemsSource as List<AccountRow>)?.FirstOrDefault(a => a.Slot == _session?.Slot);
    }

    private void ShowAuth(AuthSnapshot auth)
    {
        if (_session == null) return;
        if (auth.Stage == AuthStage.Ready)
        {
            _authPanel.Children.Clear(); _authPanel.IsVisible = false; _conversation.IsVisible = true;
            var me = _session.Cache.GetUser(_session.Cache.MyUserId);
            _accounts.Update(_session.Slot, _session.Cache.MyUserId, me?.FirstName ?? _session.PlatformName, true);
            RefreshAccounts(); RefreshChats(); RefreshHeader();
            if (!_session.IsLinkedDevice) _ = Run(async () => { await _session.LoadChatsAsync("main"); await _session.LoadChatsAsync("archive"); });
            return;
        }
        _conversation.IsVisible = false; _authPanel.IsVisible = true; _authPanel.Children.Clear();
        _authPanel.Children.Add(Label($"Connect {_session.PlatformName}", 28));
        _authText.Text = auth.FailureMessage ?? (auth.Stage switch
        {
            AuthStage.WaitOtherDeviceConfirmation => _session.IsLinkedDevice ? "On your phone, open WhatsApp → Settings → Linked devices → Link a device, then scan this code." : "Scan with Telegram → Settings → Devices → Link Desktop Device.",
            AuthStage.WaitCode when auth.PairCode != null => $"On your phone choose Link with phone number and enter: {auth.PairCode}",
            AuthStage.WaitCode => auth.CodeDeliveryDescription ?? "Enter your login code.",
            AuthStage.WaitPassword => "Enter your two-step verification password.",
            AuthStage.Failed => "Connection failed. Check the message below and try again.",
            AuthStage.Closed => "This account has been disconnected.",
            _ => "Connecting securely…",
        });
        _authPanel.Children.Add(_authText);
        if (auth.QrLink is { Length: > 0 } link && auth.Stage == AuthStage.WaitOtherDeviceConfirmation)
        {
            (_qr.Source as Bitmap)?.Dispose();
            using var data = QRCodeGenerator.GenerateQrCode(link, QRCodeGenerator.ECCLevel.M);
            using var png = new PngByteQRCode(data);
            _qr.Source = new Bitmap(new MemoryStream(png.GetGraphic(8)));
            _authPanel.Children.Add(_qr);
        }
        if (auth.Stage is AuthStage.WaitPhoneNumber or AuthStage.WaitOtherDeviceConfirmation)
        {
            _authPanel.Children.Add(_phone);
            _authPanel.Children.Add(ActionButton("Link with phone number", async () => { if (_session != null) await _session.SubmitPhoneNumberAsync(_phone.Text ?? ""); }));
            if (!_session.IsLinkedDevice) _authPanel.Children.Add(ActionButton("Use QR code", async () => { if (_session != null) await _session.RequestQrCodeAsync(); }));
        }
        if (auth.Stage == AuthStage.WaitCode && auth.PairCode == null)
        {
            _authPanel.Children.Add(_code);
            _authPanel.Children.Add(ActionButton("Verify code", async () => { if (_session != null) await _session.SubmitCodeAsync(_code.Text ?? ""); _code.Text = ""; }));
        }
        if (auth.Stage == AuthStage.WaitPassword)
        {
            _authPanel.Children.Add(_password);
            _authPanel.Children.Add(ActionButton("Sign in", async () => { if (_session != null) await _session.SubmitPasswordAsync(_password.Text ?? ""); _password.Text = ""; }));
        }
        if (auth.Stage is AuthStage.WaitEmailAddress or AuthStage.WaitEmailCode)
        {
            _code.Watermark = auth.Stage == AuthStage.WaitEmailAddress ? "Email address" : "Email code";
            _authPanel.Children.Add(_code);
            _authPanel.Children.Add(ActionButton("Continue", async () => { if (_session == null) return; if (auth.Stage == AuthStage.WaitEmailAddress) await _session.SubmitEmailAddressAsync(_code.Text ?? ""); else await _session.SubmitEmailCodeAsync(_code.Text ?? ""); _code.Text = ""; }));
        }
        if (auth.Stage is AuthStage.Failed or AuthStage.Closed)
            _authPanel.Children.Add(ActionButton("Reconnect", () => StartAccountAsync(_accounts.Get(_session!.Slot))));
    }

    private void HandleUpdate(TdApi.Update update)
    {
        switch (update)
        {
            case TdApi.Update.UpdateNewMessage n when n.Message.ChatId == _chatId:
                _messages[n.Message.Id] = n.Message;
                RenderMessages(true);
                if (IsActive && !n.Message.IsOutgoing) _session?.ViewMessages(_chatId, [n.Message.Id], true);
                break;
            case TdApi.Update.UpdateMessageSendSucceeded s when s.Message.ChatId == _chatId: _messages.Remove(s.OldMessageId); _messages[s.Message.Id] = s.Message; RenderMessages(false); break;
            case TdApi.Update.UpdateMessageSendFailed f when f.Message.ChatId == _chatId: _messages.Remove(f.OldMessageId); _messages[f.Message.Id] = f.Message; RenderMessages(false); break;
            case TdApi.Update.UpdateMessageInteractionInfo i when i.ChatId == _chatId && _messages.TryGetValue(i.MessageId, out var m): m.InteractionInfo = i.InteractionInfo; RenderMessages(false); break;
            case TdApi.Update.UpdateMessageContent c when c.ChatId == _chatId && _messages.TryGetValue(c.MessageId, out var m): m.Content = c.NewContent; RenderMessages(false); break;
            case TdApi.Update.UpdateDeleteMessages d when d.ChatId == _chatId: foreach (var id in d.MessageIds) _messages.Remove(id); RenderMessages(false); break;
            case TdApi.Update.UpdateServiceNotification n: _error.Text = (n.Content as TdApi.MessageContent.MessageText)?.Text?.Text ?? "A service reported an error."; break;
            case TdApi.Update.UpdateConnectionState: RefreshHeader(); break;
        }
        if (_refreshQueued) return;
        _refreshQueued = true;
        DispatcherTimer.RunOnce(() => { _refreshQueued = false; if (!_closing) { RefreshChats(); RefreshHeader(); } }, TimeSpan.FromMilliseconds(150));
    }

    private void RefreshChats()
    {
        if (_session == null) return;
        var query = _search.Text?.Trim() ?? "";
        var rows = _session.Cache.AllChats.Where(c => c.Positions?.Any(p => p.Order > 0 && (p.List is TdApi.ChatList.ChatListArchive) == _archive) == true)
            .Where(c => c.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase))
            .OrderByDescending(c => c.Positions.Max(p => p.Order)).Select(c => new ChatRow(c.Id,
                $"{(c.NotificationSettings?.MuteFor > 0 ? "◌ " : "")}{c.Title}{(c.UnreadCount > 0 ? $"  · {c.UnreadCount}" : "")}",
                c.LastMessage == null ? "No messages yet" : MessagePreview.Summary(c.LastMessage.Content))).ToList();
        _chatList.ItemsSource = rows;
        _chatList.SelectedItem = rows.FirstOrDefault(r => r.Id == _chatId);
    }

    private void RefreshHeader()
    {
        var chat = _session?.Cache.GetChat(_chatId);
        _title.Text = chat?.Title ?? "Your conversations";
        _status.Text = _session?.Cache.ConnectionState is TdApi.ConnectionState.ConnectionStateReady ? $"{_session.PlatformName} · Connected" : "Connecting… Your saved messages are available.";
        _mute.Content = IsMuted ? "Unmute" : "Mute"; _pin.Content = IsPinned ? "Unpin" : "Pin"; _move.Content = _archive ? "Unarchive" : "Archive";
        _mute.IsEnabled = _pin.IsEnabled = _move.IsEnabled = chat != null;
    }

    private async Task OpenChatAsync(long id)
    {
        if (_session == null) return;
        if (_chatId != 0) { _drafts[_chatId] = _composer.Text ?? ""; _session.CloseChat(_chatId); }
        _chatId = id; _composer.Text = _drafts.GetValueOrDefault(id, ""); _messages.Clear();
        _session.OpenChat(id); RefreshHeader();
        await ReloadHistoryAsync();
    }

    private async Task ReloadHistoryAsync(bool older = false)
    {
        var session = _session; var id = _chatId; var generation = ++_historyGeneration;
        if (session == null || id == 0) return;
        var history = await session.GetHistoryAsync(id, older && _messages.Count > 0 ? _messages.Keys.Min() : 0, 0, 60);
        if (_session != session || _chatId != id || generation != _historyGeneration) return;
        foreach (var m in history) _messages[m.Id] = m;
        RenderMessages(!older);
        if (IsActive && !older) session.ViewMessages(id, history.Select(m => m.Id).ToArray(), true);
    }

    private void RenderMessages(bool toBottom)
    {
        _messageList.Children.Clear(); DisposeBitmaps();
        if (_messages.Count == 0) { _messageList.Children.Add(Label("Choose a conversation to start reading.", 16)); return; }
        _messageList.Children.Add(ActionButton("Load older messages", () => ReloadHistoryAsync(true)));
        foreach (var m in _messages.Values.OrderBy(m => m.Id))
        {
            var contents = new StackPanel { Spacing = 8 };
            contents.Children.Add(Label(m.IsOutgoing ? "You" : SenderName(m), 11));
            var text = MessagePreview.Summary(m.Content);
            if (m.Content is TdApi.MessageContent.MessageText t) text = t.Text.Text;
            contents.Children.Add(new TextBlock { Text = text, FontSize = 15, TextWrapping = TextWrapping.Wrap, MaxWidth = 530 });
            if (FileOf(m) is { } file)
            {
                if (m.Content is TdApi.MessageContent.MessagePhoto && TdSession.IsFileReady(file))
                {
                    try { var bitmap = new Bitmap(file.Local.Path); _bitmaps.Add(bitmap); contents.Children.Add(new Image { Source = bitmap, MaxWidth = 380, MaxHeight = 320, Stretch = Stretch.Uniform }); } catch (Exception ex) when (ex is IOException or ArgumentException) { }
                }
                contents.Children.Add(ActionButton(TdSession.IsFileReady(file) ? "Open attachment" : "Download attachment", async () =>
                {
                    if (_session == null) return;
                    var path = await _session.DownloadAsync(file, DownloadPriority.UserRequested);
                    if (path == null) throw new IOException("The attachment could not be downloaded. Try again when your phone is online.");
                    file.Local.Path = path; file.Local.IsDownloadingCompleted = true;
                    RenderMessages(false);
                    Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                }));
            }
            var reactionText = string.Join("  ", m.InteractionInfo?.Reactions?.Reactions?.Select(r => r.Type is TdApi.ReactionType.ReactionTypeEmoji e ? $"{e.Emoji} {r.TotalCount}" : "") ?? []);
            if (reactionText.Length > 0) contents.Children.Add(Label(reactionText, 15));
            var time = DateTimeOffset.FromUnixTimeSeconds(m.Date).LocalDateTime.ToString("MMM d · HH:mm");
            contents.Children.Add(new TextBlock { Text = $"{time}{(m.SendingState is TdApi.MessageSendingState.MessageSendingStatePending ? " · Sending…" : m.SendingState is TdApi.MessageSendingState.MessageSendingStateFailed ? " · Send failed" : "")}", FontSize = 11, Foreground = Brush.Parse("#9AAEBF") });
            var bubble = new Border { Child = contents, CornerRadius = new CornerRadius(14), Padding = new Thickness(16, 12), MaxWidth = 580, HorizontalAlignment = m.IsOutgoing ? HorizontalAlignment.Right : HorizontalAlignment.Left, Background = Brush.Parse(m.IsOutgoing ? "#214B59" : "#1D2C39") };
            var menu = new ContextMenu();
            foreach (var emoji in WaSession.QuickReactions)
            {
                var item = new MenuItem { Header = emoji };
                item.Click += async (_, _) => await Run(async () => { if (_session != null) await _session.AddReactionAsync(m.ChatId, m.Id, emoji); });
                menu.Items.Add(item);
            }
            var remove = new MenuItem { Header = "Remove my reaction" };
            remove.Click += async (_, _) => await Run(async () => { if (_session != null && m.InteractionInfo?.Reactions?.Reactions?.FirstOrDefault(r => r.IsChosen) is { } mine) await _session.RemoveReactionAsync(m.ChatId, m.Id, mine.Type); });
            menu.Items.Add(remove);
            if (m.SendingState is TdApi.MessageSendingState.MessageSendingStateFailed)
            {
                var retry = new MenuItem { Header = "Retry sending" };
                retry.Click += async (_, _) => await Run(async () => { if (_session != null) await _session.SendAsync(new TdApi.ResendMessages { ChatId = m.ChatId, MessageIds = [m.Id] }); });
                menu.Items.Add(retry);
            }
            bubble.ContextMenu = menu; _messageList.Children.Add(bubble);
        }
        if (toBottom) Dispatcher.UIThread.Post(() => _scroll.ScrollToEnd(), DispatcherPriority.Loaded);
    }

    private string SenderName(TdApi.Message m) => m.SenderId is TdApi.MessageSender.MessageSenderUser u ? _session?.Cache.GetUser(u.UserId)?.FirstName ?? "Contact" : "Contact";
    private static TdApi.File? FileOf(TdApi.Message m) => m.Content switch
    {
        TdApi.MessageContent.MessagePhoto p => p.Photo.Sizes?.LastOrDefault()?.Photo,
        TdApi.MessageContent.MessageVideo v => v.Video.Video_,
        TdApi.MessageContent.MessageDocument d => d.Document.Document_,
        TdApi.MessageContent.MessageAudio a => a.Audio.Audio_,
        TdApi.MessageContent.MessageVoiceNote v => v.VoiceNote.Voice,
        TdApi.MessageContent.MessageSticker s => s.Sticker.Sticker_,
        TdApi.MessageContent.MessageAnimation a => a.Animation.Animation_,
        _ => null,
    };

    private async Task SendAsync()
    {
        var session = _session; var chat = _chatId; var text = _composer.Text ?? "";
        if (session == null || chat == 0 || string.IsNullOrWhiteSpace(text)) return;
        _composer.Text = "";
        try { await session.SendTextAsync(chat, new TdApi.FormattedText { Text = text, Entities = [] }, disableLinkPreview: true); }
        catch { if (_session == session && _chatId == chat && string.IsNullOrEmpty(_composer.Text)) _composer.Text = text; throw; }
    }

    private async Task AttachAsync()
    {
        var session = _session; var chat = _chatId;
        if (session == null || chat == 0) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Send attachments", AllowMultiple = true });
        var attachments = files.Select(f => f.TryGetLocalPath()).Where(p => p != null).Select(p => new OutgoingAttachment(p!)).ToArray();
        await session.SendFilesAsync(chat, attachments, null, false);
    }

    private void DisposeBitmaps() { foreach (var bitmap in _bitmaps) bitmap.Dispose(); _bitmaps.Clear(); }
    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closed) return;
        e.Cancel = true;
        if (_closing) return;
        _closing = true; IsEnabled = false;
        try { if (_session != null) await _session.CloseAsync(); }
        finally { DisposeBitmaps(); (_qr.Source as Bitmap)?.Dispose(); _closed = true; Close(); }
    }

    private sealed record ChatRow(long Id, string Title, string Preview);
    private sealed record AccountRow(int Slot, string Name) { public override string ToString() => Name; }
}
