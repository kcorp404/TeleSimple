using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using TeleSimple.Core.Accounts;
using TeleSimple.Core.Diagnostics;
using TeleSimple.Core.Storage;
using TeleSimple.Core.Telegram;

namespace TeleSimple.Services;

/// <summary>
/// Composition root and session lifecycle owner. Exactly one <see cref="TdSession"/> (the active
/// account) runs at a time; switching accounts closes it cleanly before opening the next.
/// All events are raised on the UI thread.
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

    private bool _intentionalClose;
    private bool _sawLoggingOut;

    public event Action<TdSession?>? SessionChanged;
    public event Action<AuthSnapshot>? AuthChanged;

    public AppHost(AppPaths paths, SettingsStore settings, Dispatcher dispatcher)
    {
        Current = this;
        Paths = paths;
        Settings = settings;
        Dispatcher = dispatcher;
        Theme = new ThemeManager(settings);
        Accounts = new AccountRegistry(paths);
        Credentials = new ApiCredentialStore(paths);
        UseTestDc = Environment.GetEnvironmentVariable("TELESIMPLE_TEST_DC") == "1";
        Version = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] ?? "0.9.0";
    }

    public string ApplicationVersionString => $"TeleSimple {Version} (unofficial)";

    public void Post(Action action) => Dispatcher.BeginInvoke(action, DispatcherPriority.Background);

    public async Task StartAsync()
    {
        var creds = Credentials.Load();
        if (creds == null)
        {
            AuthChanged?.Invoke(new AuthSnapshot(AuthStage.Initializing) { FailureMessage = "credentials" });
            return;
        }
        var slot = Accounts.Get(Settings.Current.ActiveAccountSlot).Slot;
        await StartSessionAsync(slot, creds);
    }

    public bool HasCredentials => Credentials.Load() != null;

    public async Task SaveCredentialsAndStartAsync(ApiCredentials creds)
    {
        Credentials.Save(creds);
        await StopSessionAsync();
        await StartSessionAsync(Accounts.Get(Settings.Current.ActiveAccountSlot).Slot, creds);
    }

    private async Task StartSessionAsync(int slot, ApiCredentials creds)
    {
        var session = new TdSession(Paths, slot, creds, ClientInfo.Default(ApplicationVersionString), UseTestDc);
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
            var creds = Credentials.Load();
            if (creds != null) await StartSessionAsync(slot, creds);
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
        var creds = Credentials.Load();
        if (creds == null) return;
        await StopSessionAsync();
        await StartSessionAsync(slot, creds);
    }

    public async Task AddAccountAsync()
    {
        var info = Accounts.AddSlot();
        await SwitchAccountAsync(info.Slot);
    }

    /// <summary>Removes an unauthorized/abandoned account slot and returns to another account.</summary>
    public async Task RemoveAccountSlotAsync(int slot)
    {
        if (Session?.Slot == slot) await StopSessionAsync();
        Accounts.Remove(slot);
        var next = Accounts.Accounts[0].Slot;
        var creds = Credentials.Load();
        if (creds != null) await StartSessionAsync(next, creds);
    }

    public async Task LogOutAsync()
    {
        var s = Session;
        if (s == null) return;
        await s.LogOutAsync(); // TDLib → loggingOut → closed → OnAuthChanged restarts sign-in
    }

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
        var creds = Credentials.Load();
        if (creds != null) await StartSessionAsync(slot, creds);
    }
}
