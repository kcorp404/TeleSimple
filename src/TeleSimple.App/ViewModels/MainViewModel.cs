using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TdLib;
using TeleSimple.Core.Storage;
using TeleSimple.Core.Telegram;
using TeleSimple.Services;

namespace TeleSimple.ViewModels;

public sealed partial class ToastItem : ObservableObject
{
    public required string Message { get; init; }
    public bool IsError { get; init; }
    public string? ActionLabel { get; init; }
    public Action? Action { get; init; }
    [RelayCommand] private void Invoke() { Action?.Invoke(); MainViewModel.Instance.Toasts.Remove(this); }
    [RelayCommand] private void Dismiss() => MainViewModel.Instance.Toasts.Remove(this);
}

public sealed partial class LoadingViewModel : ObservableObject
{
    [ObservableProperty] private string _message = "Starting TeleSimple…";
}

public sealed partial class FailureViewModel(string message, bool isWhatsApp = false, string platformName = "WhatsApp", bool setupOnly = false) : ObservableObject
{
    public string Message { get; } = message;
    public bool ShowCredentials { get; } = !isWhatsApp && !setupOnly;
    /// <summary>Components couldn't be downloaded: offer to try again instead of a data reset.</summary>
    public bool ShowRetry { get; } = setupOnly;
    public bool ShowReset { get; } = !setupOnly;

    [RelayCommand]
    private Task Retry() => AppHost.Current.RetryStartAsync();

    [RelayCommand]
    private async Task ChooseOther()
    {
        if (await AppHost.Current.DiscardUnusedSlotAsync()) MainViewModel.Instance.ShowAddAccount();
    }

    [RelayCommand]
    private async Task ResetLocalData()
    {
        var body = ShowCredentials
            ? "This deletes TeleSimple's local copy of this account (cached messages and media) on this PC. Your Telegram account and cloud chats are not affected; you will need to sign in again."
            : $"This unlinks TeleSimple on this PC and deletes its local {platformName} history and media. Chats on your phone are not affected; you will need to link this PC again.";
        if (!Dialogs.Confirm("Reset local data?", body, "Reset", danger: true)) return;
        await AppHost.Current.ResetLocalDataAsync();
    }

    [RelayCommand]
    private void EditCredentials() => MainViewModel.Instance.ShowSetup(allowCancel: true);
}

/// <summary>Root view-model: decides which top-level screen is shown and hosts app-wide toasts.</summary>
public sealed partial class MainViewModel : ObservableObject
{
    public static MainViewModel Instance { get; private set; } = null!;

    [ObservableProperty] private object? _content = new LoadingViewModel();
    [ObservableProperty] private string _connectionText = "";
    [ObservableProperty] private bool _isConnectionWarning;
    [ObservableProperty] private string _platformChip = "Unofficial · Beta";
    [ObservableProperty] private bool _isLocked = AppLock.IsLocked;
    [ObservableProperty] private string _unlockPasscode = "";
    [ObservableProperty] private string? _unlockError;

    [RelayCommand]
    private void Unlock()
    {
        if (AppLock.TryUnlock(UnlockPasscode)) { UnlockPasscode = ""; UnlockError = null; }
        else { UnlockPasscode = ""; UnlockError = "Wrong passcode."; }
    }
    [ObservableProperty] private string _platformChipTip = TelegramChipTip;

    private const string TelegramChipTip = "TeleSimple is an unofficial client built on Telegram's open TDLib. It is not made or endorsed by Telegram.";
    private const string WhatsAppChipTip = "WhatsApp account, linked to your phone as a companion device.";
    private const string SignalChipTip = "Signal account, linked to your phone as a companion device through signal-cli (unofficial).";
    public ObservableCollection<ToastItem> Toasts { get; } = [];

    private AuthViewModel? _auth;
    private ShellViewModel? _shell;
    private TdSession? _session;

    public MainViewModel()
    {
        Instance = this;
        var host = AppHost.Current;
        host.SessionChanged += OnSessionChanged;
        host.AuthChanged += OnAuthChanged;
        host.StartupProgress += line =>
        {
            if (Content is LoadingViewModel l) l.Message = line;
            else Content = new LoadingViewModel { Message = line };
        };
        host.StartFailed += message =>
        {
            UpdateChip(null);
            Content = new FailureViewModel(message, isWhatsApp: true, setupOnly: true);
        };
        AppLock.LockChanged += locked => host.Post(() => IsLocked = locked);
    }

    public ShellViewModel? Shell => _shell;

    public static void Notify(string message, bool isError = false, string? actionLabel = null, Action? action = null)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        var host = AppHost.Current;
        host.Post(() =>
        {
            var item = new ToastItem { Message = message, IsError = isError, ActionLabel = actionLabel, Action = action };
            Instance.Toasts.Add(item);
            while (Instance.Toasts.Count > 3) Instance.Toasts.RemoveAt(0);
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(isError ? 7 : 4) };
            timer.Tick += (_, _) => { timer.Stop(); Instance.Toasts.Remove(item); };
            timer.Start();
        });
    }

    /// <summary>Runs a TDLib-backed action and surfaces failures as a toast (never silently).</summary>
    public static async Task<bool> Try(Func<Task> action, string? successMessage = null)
    {
        try
        {
            await action();
            if (successMessage != null) Notify(successMessage);
            return true;
        }
        catch (TdRequestException ex)
        {
            Notify(ex.Message, isError: true);
            return false;
        }
        catch (InvalidOperationException ex)
        {
            Notify(ex.Message, isError: true);
            return false;
        }
    }

    public void ShowSetup(bool allowCancel = false) => Content = new SetupViewModel(allowCancel);

    /// <summary>Opens the add-account wizard (account type first) over the current account.</summary>
    public void ShowAddAccount() => Content = new PlatformChoiceViewModel(isAdditional: true);

    /// <summary>Returns from a wizard page to whatever the running session should show.</summary>
    public void RestoreSession()
    {
        var session = AppHost.Current.Session;
        if (session == null) { Content = new PlatformChoiceViewModel(isAdditional: false); return; }
        if (session.Auth.Stage == AuthStage.Ready && _shell != null) { Content = _shell; return; }
        OnAuthChanged(session.Auth);
    }

    private void UpdateChip(TdSession? session)
    {
        var wa = session?.IsLinkedDevice == true;
        PlatformChip = wa ? session!.PlatformName : "Unofficial · Beta";
        PlatformChipTip = !wa ? TelegramChipTip : session!.IsSignal ? SignalChipTip : WhatsAppChipTip;
    }

    private void OnSessionChanged(TdSession? session)
    {
        if (_session != null)
        {
            _session.Cache.ConnectionStateChanged -= OnConnectionState;
            _session.Cache.ServiceNotification -= OnServiceNotification;
            if (_session is Core.WhatsApp.WaSession oldWa) oldWa.BannerChanged -= OnBanner;
        }
        _banner = null;
        _shell?.Dispose();
        _shell = null;
        _auth = null;
        _session = session;
        UpdateChip(session);
        if (session != null)
        {
            session.Cache.ConnectionStateChanged += OnConnectionState;
            session.Cache.ServiceNotification += OnServiceNotification;
            if (session is Core.WhatsApp.WaSession wa) wa.BannerChanged += OnBanner;
            Content = new LoadingViewModel();
        }
    }

    /// <summary>TDLib asks clients to show service notifications to the user; WhatsApp notices use the same path.</summary>
    private void OnServiceNotification(TdApi.Update.UpdateServiceNotification u)
    {
        var text = (u.Content as TdApi.MessageContent.MessageText)?.Text?.Text;
        if (string.IsNullOrWhiteSpace(text)) return;
        Notify(text.Length > 300 ? Core.TextTools.TruncateSafe(text, 300) + "…" : text, isError: u.Type?.StartsWith("AUTH_KEY_DROP", StringComparison.Ordinal) == true);
    }

    private string? _banner;

    /// <summary>WhatsApp connection problems that need the user (another client took over, restrictions).</summary>
    private void OnBanner(Core.WhatsApp.WaSession wa) => AppHost.Current.Post(() =>
    {
        if (wa != _session) return;
        _banner = wa.Banner;
        if (_banner != null)
        {
            (ConnectionText, IsConnectionWarning) = (_banner, true);
            if (wa.BannerCanReconnect) Notify(_banner, isError: true, actionLabel: "Use here", action: wa.Reconnect);
            else Notify(_banner, isError: true);
        }
        else OnConnectionState(wa.Cache.ConnectionState);
    });

    private void OnConnectionState(TdApi.ConnectionState state) => AppHost.Current.Post(() =>
    {
        if (_banner != null) return; // a persistent problem stays visible until it's resolved
        (ConnectionText, IsConnectionWarning) = state switch
        {
            TdApi.ConnectionState.ConnectionStateWaitingForNetwork => ("Waiting for network…", true),
            TdApi.ConnectionState.ConnectionStateConnectingToProxy => ("Connecting to proxy…", true),
            TdApi.ConnectionState.ConnectionStateConnecting => ("Connecting…", true),
            TdApi.ConnectionState.ConnectionStateUpdating => ("Updating…", false),
            _ => ("", false),
        };
    });

    private void OnAuthChanged(AuthSnapshot snapshot)
    {
        var session = AppHost.Current.Session;
        if (snapshot.Stage == AuthStage.Initializing && snapshot.FailureMessage == AppHost.NeedsCredentials)
        {
            ShowSetup(allowCancel: true);
            return;
        }
        if (snapshot.Stage == AuthStage.Initializing && snapshot.FailureMessage == AppHost.NeedsPlatform)
        {
            UpdateChip(null);
            Content = new PlatformChoiceViewModel(isAdditional: false);
            return;
        }
        switch (snapshot.Stage)
        {
            case AuthStage.Initializing:
                if (Content is not LoadingViewModel) Content = new LoadingViewModel();
                break;
            case AuthStage.Ready:
                if (session == null) return;
                _auth = null;
                _shell ??= new ShellViewModel(session);
                Content = _shell;
                break;
            case AuthStage.Failed:
                Content = new FailureViewModel(snapshot.FailureMessage ?? (session?.IsLinkedDevice == true ? $"TeleSimple could not start {session.PlatformName}." : "TeleSimple could not start the Telegram engine."),
                    session?.IsLinkedDevice == true, session?.PlatformName ?? "WhatsApp");
                break;
            case AuthStage.LoggingOut:
            case AuthStage.Closing:
            case AuthStage.Closed:
                Content = new LoadingViewModel { Message = snapshot.Stage == AuthStage.LoggingOut ? "Signing out…" : "Closing…" };
                break;
            default:
                if (session == null) return;
                _shell?.Dispose();
                _shell = null;
                _auth ??= new AuthViewModel(session);
                _auth.Apply(snapshot);
                Content = _auth;
                break;
        }
    }
}
