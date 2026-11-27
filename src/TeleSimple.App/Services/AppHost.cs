using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using TeleSimple.Core.Accounts;
using TeleSimple.Core.Diagnostics;
using TeleSimple.Core.Signal;
using TeleSimple.Core.Storage;
using TeleSimple.Core.Telegram;
using TeleSimple.Core.WhatsApp;

namespace TeleSimple.Services;

/// <summary>
/// Composition root and session lifecycle owner. Exactly one <see cref="TdSession"/> (the active
/// account: Telegram via TDLib, or WhatsApp via <see cref="WaSession"/>) runs at a time;
/// switching accounts closes it cleanly before opening the next. All events are raised on the UI thread.
/// </summary>
public sealed class AppHost
{
    public static AppHost Current { get; private set; } = null!;

    public AppPaths Paths { get; }
    public SettingsStore Settings { get; }
    public ThemeManager Theme { get; }
    public AccountRegistry Accounts { get; }
    public ApiCredentialStore Credentials { get; }
    public Dispatcher Dispatcher { get; }
    public string Version { get; }
    public TdSession? Session { get; private set; }
    public bool UseTestDc { get; }
    /// <summary>Java + signal-cli for Signal accounts, downloaded on first use.</summary>
    public SignalRuntime Signal { get; }

    private bool _intentionalClose;
    private bool _sawLoggingOut;

    public event Action<TdSession?>? SessionChanged;
    public event Action<AuthSnapshot>? AuthChanged;
    /// <summary>Status line while an account's components are being prepared (Signal's first-run download).</summary>
    public event Action<string>? StartupProgress;
    /// <summary>An account couldn't be prepared (no session was created); the UI offers to try again.</summary>
    public event Action<string>? StartFailed;

    public AppHost(AppPaths paths, SettingsStore settings, Dispatcher dispatcher)
    {
        Current = this;
        Paths = paths;
        Settings = settings;
        Dispatcher = dispatcher;
        Theme = new ThemeManager(settings);
        Accounts = new AccountRegistry(paths);
        Credentials = new ApiCredentialStore(paths);
        Signal = new SignalRuntime(paths);
        UseTestDc = Environment.GetEnvironmentVariable("TELESIMPLE_TEST_DC") == "1";
        Version = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] ?? "0.9.0";
    }

    public string ApplicationVersionString => $"TeleSimple {Version} (unofficial)";

    public void Post(Action action) => Dispatcher.BeginInvoke(action, DispatcherPriority.Background);

    /// <summary>Snapshot marker: no API credentials yet (show the Telegram setup screen).</summary>
    public const string NeedsCredentials = "credentials";
    /// <summary>Snapshot marker: first run, the user hasn't picked Telegram or WhatsApp yet.</summary>
    public const string NeedsPlatform = "platform";

    public async Task StartAsync()
    {
        var account = Accounts.Get(Settings.Current.ActiveAccountSlot);
        if (NeedsPlatformChoice(account))
        {
            AuthChanged?.Invoke(new AuthSnapshot(AuthStage.Initializing) { FailureMessage = NeedsPlatform });
            return;
        }
        await StartSessionAsync(account.Slot);
    }

    /// <summary>A slot that has never been used: nothing signed in and no local data yet.</summary>
    private bool NeedsPlatformChoice(AccountInfo account) =>
        !account.IsAuthorized && !System.IO.Directory.Exists(Paths.AccountDirectory(account.Slot));

    public bool HasCredentials => Credentials.Load() != null;

    public static bool WhatsAppAvailable => WaBridge.FindExecutable() != null;

    public async Task SaveCredentialsAndStartAsync(ApiCredentials creds)
    {
        Credentials.Save(creds);
        await StopSessionAsync();
        await StartSessionAsync(Accounts.Get(Settings.Current.ActiveAccountSlot).Slot);
    }

    /// <summary>First-run choice for the current (unused) slot.</summary>
    public async Task ChoosePlatformAsync(Platform platform)
    {
        var slot = Accounts.Get(Settings.Current.ActiveAccountSlot).Slot;
        Accounts.SetPlatform(slot, platform);
        System.IO.Directory.CreateDirectory(Paths.AccountDirectory(slot));
        await StopSessionAsync();
        await StartSessionAsync(slot);
    }

    /// <summary>
    /// "Choose a different account type" on a sign-in screen: discards the unused slot and goes
    /// back to the choice (first run) or to the previous account (add-account wizard).
    /// Returns true when the caller should reopen the add-account wizard.
    /// </summary>
    public async Task<bool> DiscardUnusedSlotAsync()
    {
        var slot = Session?.Slot ?? Settings.Current.ActiveAccountSlot;
        var info = Accounts.Get(slot);
        if (info.IsAuthorized) return false;
        await StopSessionAsync();
        DeleteSlotData(slot);
        if (Accounts.Accounts.Count > 1)
        {
            Accounts.Remove(slot);
            await StartSessionAsync(Accounts.Accounts[0].Slot);
            return true;
        }
        AuthChanged?.Invoke(new AuthSnapshot(AuthStage.Initializing) { FailureMessage = NeedsPlatform });
        return false;
    }

    private void DeleteSlotData(int slot)
    {
        try
        {
            var dir = Paths.AccountDirectory(slot);
            if (System.IO.Directory.Exists(dir)) System.IO.Directory.Delete(dir, true);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            Log.Warn("host", "Could not clear the unused account slot", ex);
        }
    }

    private async Task StartSessionAsync(int slot)
    {
        var account = Accounts.Get(slot);
        TdSession session;
        if (account.Platform == Platform.Signal)
        {
            Settings.Current.ActiveAccountSlot = slot;
            Settings.Save("account");
            AuthChanged?.Invoke(new AuthSnapshot(AuthStage.Initializing));
            SignalInstall runtime;
            try
            {
                runtime = await Signal.EnsureAsync(new Progress<string>(line => Post(() => StartupProgress?.Invoke(line))));
            }
            catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or System.IO.IOException or System.IO.InvalidDataException
                                           or System.Text.Json.JsonException or TaskCanceledException or InvalidOperationException or UnauthorizedAccessException
                                           or KeyNotFoundException)
            {
                Log.Warn("host", "Signal setup failed", ex);
                StartFailed?.Invoke($"TeleSimple couldn't download what Signal needs ({ex.Message}). Check your internet connection and try again.");
                return;
            }
            WaSession.ImageProbe ??= ImageTools.Probe;
            WaSession.ThumbnailFromBytes ??= ImageTools.ThumbnailFromBytes;
            session = new WaSession(Paths, slot, Platform.Signal, new SignalBridge(runtime)) { QuietRepeatNotifications = Settings.Current.WhatsAppQuietRepeats };
        }
        else if (account.Platform == Platform.WhatsApp)
        {
            WaSession.ImageProbe ??= ImageTools.Probe;
            WaSession.ThumbnailFromBytes ??= ImageTools.ThumbnailFromBytes;
            session = new WaSession(Paths, slot) { QuietRepeatNotifications = Settings.Current.WhatsAppQuietRepeats };
        }
        else
        {
            var creds = Credentials.Load();
            if (creds == null)
            {
                Settings.Current.ActiveAccountSlot = slot;
                Settings.Save("account");
                AuthChanged?.Invoke(new AuthSnapshot(AuthStage.Initializing) { FailureMessage = NeedsCredentials });
                return;
            }
            session = new TdSession(Paths, slot, creds, ClientInfo.Default(ApplicationVersionString), UseTestDc);
        }
        session.AuthChanged += snapshot => Post(() => OnAuthChanged(session, snapshot));
        Session = session;
        _intentionalClose = false;
        _sawLoggingOut = false;
        Settings.Current.ActiveAccountSlot = slot;
        Settings.Save("account");
        SessionChanged?.Invoke(session);
        AuthChanged?.Invoke(session.Auth);
        await session.StartAsync();
    }

    private async void OnAuthChanged(TdSession session, AuthSnapshot snapshot)
    {
        if (session != Session) return;
        if (snapshot.Stage == AuthStage.LoggingOut) _sawLoggingOut = true;

        if (snapshot.Stage == AuthStage.Ready)
        {
            try
            {
                var me = await session.GetMeAsync();
                Accounts.Update(session.Slot, me.Id, Core.Telegram.ChatInfo.UserName(me), true);
            }
            catch (TdRequestException ex)
            {
                Log.Warn("host", "getMe failed after login", ex);
            }
        }

        if (snapshot.Stage == AuthStage.Closed && !_intentionalClose)
        {
            // Logged out (by the user or remotely) or TDLib closed unexpectedly: start a fresh
            // client for this slot so the user lands on the sign-in screen instead of a dead UI.
            var slot = session.Slot;
            var loggedOut = _sawLoggingOut;
            Log.Info("host", loggedOut ? "Account logged out; restarting sign-in" : "TDLib closed unexpectedly; restarting session");
            await session.CloseAsync();
            if (loggedOut) Accounts.Update(slot, 0, "", false);
            await StartSessionAsync(slot);
            return;
        }
        AuthChanged?.Invoke(snapshot);
    }

    public async Task StopSessionAsync()
    {
        var s = Session;
        if (s == null) return;
        _intentionalClose = true;
        Session = null;
        SessionChanged?.Invoke(null);
        await s.CloseAsync();
    }

    public async Task SwitchAccountAsync(int slot)
    {
        if (Session?.Slot == slot) return;
        await StopSessionAsync();
        await StartSessionAsync(slot);
    }

    /// <summary>Add-account wizard: creates a slot for the chosen network and opens its sign-in.</summary>
    public async Task AddAccountAsync(Platform platform)
    {
        var info = Accounts.AddSlot(platform);
        // Mark the slot as used so it isn't mistaken for a first run if the app closes mid-sign-in.
        System.IO.Directory.CreateDirectory(Paths.AccountDirectory(info.Slot));
        await SwitchAccountAsync(info.Slot);
    }

    /// <summary>Removes an unauthorized/abandoned account slot and returns to another account.</summary>
    public async Task RemoveAccountSlotAsync(int slot)
    {
        if (Session?.Slot == slot) await StopSessionAsync();
        Accounts.Remove(slot);
        var next = Accounts.Accounts[0].Slot;
        await StartSessionAsync(next);
    }

    public async Task LogOutAsync()
    {
        var s = Session;
        if (s == null) return;
        await s.LogOutAsync(); // TDLib → loggingOut → closed → OnAuthChanged restarts sign-in
    }

    /// <summary>Retries opening the active slot after <see cref="StartFailed"/>.</summary>
    public Task RetryStartAsync() => StartSessionAsync(Settings.Current.ActiveAccountSlot);

    /// <summary>Deletes the local TDLib database of the active slot (used when it can't be decrypted).</summary>
    public async Task ResetLocalDataAsync()
    {
        var s = Session;
        if (s == null) return;
        var slot = s.Slot;
        await StopSessionAsync();
        try
        {
            var dir = Paths.AccountDirectory(slot);
            if (System.IO.Directory.Exists(dir)) System.IO.Directory.Delete(dir, true);
        }
        catch (Exception ex)
        {
            Log.Error("host", "Could not delete local account data", ex);
            MessageBox.Show("TeleSimple could not delete the local data folder. Close other programs that may be using it and try again.", "TeleSimple", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        await StartSessionAsync(slot);
    }

    /// <summary>Leaves the Telegram API-credentials screen without saving.</summary>
    public async Task CancelSetupAsync()
    {
        var s = Session;
        if (s != null && s.IsRunning)
        {
            AuthChanged?.Invoke(s.Auth); // back to wherever the running session was
            return;
        }
        var slot = Settings.Current.ActiveAccountSlot;
        var info = Accounts.Get(slot);
        if (!info.IsAuthorized && Accounts.Accounts.Count > 1)
        {
            DeleteSlotData(slot);
            await RemoveAccountSlotAsync(slot);
            return;
        }
        if (!info.IsAuthorized)
        {
            DeleteSlotData(slot);
            AuthChanged?.Invoke(new AuthSnapshot(AuthStage.Initializing) { FailureMessage = NeedsPlatform });
        }
    }
}
