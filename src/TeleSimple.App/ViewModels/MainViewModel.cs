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

public sealed partial class FailureViewModel(string message) : ObservableObject
{
    public string Message { get; } = message;

    [RelayCommand]
    private async Task ResetLocalData()
    {
        if (!Dialogs.Confirm("Reset local data?",
                "This deletes TeleSimple's local copy of this account (cached messages and media) on this PC. Your Telegram account and cloud chats are not affected; you will need to sign in again.",
                "Reset", danger: true)) return;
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

    private void OnSessionChanged(TdSession? session)
    {
        if (_session != null) _session.Cache.ConnectionStateChanged -= OnConnectionState;
        _shell?.Dispose();
        _shell = null;
        _auth = null;
        _session = session;
        if (session != null)
        {
            session.Cache.ConnectionStateChanged += OnConnectionState;
            Content = new LoadingViewModel();
        }
    }

    private void OnConnectionState(TdApi.ConnectionState state) => AppHost.Current.Post(() =>
    {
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
        if (snapshot.Stage == AuthStage.Initializing && snapshot.FailureMessage == "credentials")
        {
            ShowSetup();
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
                Content = new FailureViewModel(snapshot.FailureMessage ?? "TeleSimple could not start the Telegram engine.");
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
