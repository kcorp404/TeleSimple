using System.Net.NetworkInformation;
using System.Text.Json;
using TdLib;
using TeleSimple.Core.Diagnostics;
using TeleSimple.Core.Storage;

namespace TeleSimple.Core.Telegram;

public sealed record ClientInfo(string ApplicationVersion, string DeviceModel, string SystemVersion, string LanguageCode)
{
    public static ClientInfo Default(string appVersion) => new(
        appVersion,
        "Windows PC",
        $"Windows {Environment.OSVersion.Version.Major}.{Environment.OSVersion.Version.Minor} (build {Environment.OSVersion.Version.Build})",
        System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName);
}

/// <summary>
/// One TDLib client bound to one account slot. Owns the authorization state machine and the
/// <see cref="TdCache"/>; feature APIs live in the partial files next to this one.
/// Other networks (WhatsApp) derive from this class and answer the same TDLib functions from
/// their own engine, so the UI works unchanged against either.
/// </summary>
public partial class TdSession : IAsyncDisposable
{
    private static readonly object GlobalInitGate = new();
    private static bool _globalInitDone;

    private readonly AppPaths _paths;
    private readonly ApiCredentials? _credentials;
    private readonly ClientInfo? _info;
    private readonly bool _useTestDc;
    private TdClient? _client;
    private int _parametersSent;
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _authGate = new();

    public int Slot { get; }
    public TdCache Cache { get; } = new();
    public AuthSnapshot Auth { get; private set; } = new(AuthStage.Initializing);
    public bool IsReady => Auth.Stage == AuthStage.Ready;
    public virtual bool IsRunning => _client != null && Auth.Stage is not (AuthStage.Closed or AuthStage.Failed);
    public virtual Accounts.Platform Platform => Accounts.Platform.Telegram;
    /// <summary>
    /// A companion device of a phone account (WhatsApp, Signal): the WhatsApp-style UI applies
    /// (no Telegram-only features, local history, "Message yourself", unlink instead of log out).
    /// </summary>
    public bool IsLinkedDevice => Platform is Accounts.Platform.WhatsApp or Accounts.Platform.Signal;
    public bool IsSignal => Platform == Accounts.Platform.Signal;
    /// <summary>"Telegram", "WhatsApp" or "Signal", for user-facing text.</summary>
    public string PlatformName => Platform switch
    {
        Accounts.Platform.WhatsApp => "WhatsApp",
        Accounts.Platform.Signal => "Signal",
        _ => "Telegram",
    };
    protected AppPaths Paths => _paths;

    /// <summary>Raised on the TDLib thread whenever the authorization stage changes.</summary>
    public event Action<AuthSnapshot>? AuthChanged;
    /// <summary>Raised for every update after the cache has applied it (diagnostics/extensions).</summary>
    public event Action<TdApi.Update>? UpdateApplied;

    public TdSession(AppPaths paths, int slot, ApiCredentials credentials, ClientInfo info, bool useTestDc = false)
    {
        _paths = paths;
        Slot = slot;
        _credentials = credentials;
        _info = info;
        _useTestDc = useTestDc;
    }

    /// <summary>Constructor for sessions backed by another engine (no TDLib client is created).</summary>
    protected TdSession(AppPaths paths, int slot)
    {
        _paths = paths;
        Slot = slot;
    }

    /// <summary>Publishes an authorization stage from a derived engine.</summary>
    protected void PublishAuth(AuthSnapshot snapshot)
    {
        if (snapshot == Auth) return;
        Auth = snapshot;
        Log.Info("auth", $"Authorization stage: {snapshot.Stage}");
        if (snapshot.Stage == AuthStage.Closed) _closed.TrySetResult();
        AuthChanged?.Invoke(snapshot);
    }

    /// <summary>Applies an update produced by a derived engine exactly like a TDLib update.</summary>
    protected void Publish(TdApi.Update update)
    {
        Cache.Handle(update);
        try { UpdateApplied?.Invoke(update); } catch (Exception ex) { Log.Error("td", "UpdateApplied handler failed", ex); }
    }

    private static TdClient? _executor;

    /// <summary>
    /// A TDLib client used only for its synchronous, offline functions (markdown parsing), for
    /// sessions that don't run TDLib themselves. It never receives parameters or connects.
    /// </summary>
    protected static TdClient? Executor
    {
        get
        {
            lock (GlobalInitGate)
            {
                if (_executor != null) return _executor;
                try { _executor = new TdClient(); }
                catch (Exception ex) { Log.Warn("td", "Offline TDLib executor unavailable", ex); }
                return _executor;
            }
        }
    }

    /// <summary>Configures TDLib's own logging once per process: errors only, to a size-capped file.</summary>
    public static void ConfigureNativeLogging(AppPaths paths, int verbosity = 1)
    {
        lock (GlobalInitGate)
        {
            if (_globalInitDone) return;
            var path = Path.Combine(paths.LogsDirectory, "tdlib.log");
            TdJsonClient.GlobalExecute(JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["@type"] = "setLogStream",
                ["log_stream"] = new Dictionary<string, object>
                {
                    ["@type"] = "logStreamFile", ["path"] = path, ["max_file_size"] = 4L * 1024 * 1024, ["redirect_stderr"] = false,
                },
            }));
            TdJsonClient.GlobalExecute($"{{\"@type\":\"setLogVerbosityLevel\",\"new_verbosity_level\":{verbosity}}}");
            _globalInitDone = true;
        }
    }

    public virtual Task StartAsync()
    {
        if (_client != null) throw new InvalidOperationException("Session already started.");
        ConfigureNativeLogging(_paths);
        Directory.CreateDirectory(_paths.AccountDirectory(Slot));
        _client = new TdClient();
        _client.UpdateReceived += OnUpdate;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        Log.Info("td", $"Session started for slot {Slot}");

        // The first authorization update may have been emitted before we subscribed; ask explicitly.
        _ = Task.Run(async () =>
        {
            try
            {
                var state = await SendAsync(new TdApi.GetAuthorizationState()).ConfigureAwait(false);
                HandleAuthorizationState(state);
            }
            catch (Exception ex)
            {
                Log.Warn("td", "GetAuthorizationState failed", ex);
            }
        });
        return Task.CompletedTask;
    }

    /// <summary>Executes a TDLib function; failures surface as <see cref="TdRequestException"/>.</summary>
    public virtual async Task<T> SendAsync<T>(TdApi.Function<T> function) where T : TdApi.Object
    {
        var client = _client ?? throw new InvalidOperationException("The Telegram session is not running.");
        try
        {
            return await client.ExecuteAsync(function).ConfigureAwait(false);
        }
        catch (TdException ex)
        {
            var wrapped = TdErrors.Wrap(ex.Error);
            Log.Warn("td", $"{function.GetType().Name} failed: {ex.Error.Code} {ex.Error.Message}");
            throw wrapped;
        }
    }

    /// <summary>Fire-and-forget request whose failure is only logged (view tracking, actions…).</summary>
    public void Post<T>(TdApi.Function<T> function) where T : TdApi.Object
    {
        _ = SendAsync(function).ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
    }

    private void OnUpdate(object? sender, TdApi.Update update)
    {
        if (update is TdApi.Update.UpdateAuthorizationState auth)
        {
            HandleAuthorizationState(auth.AuthorizationState);
            return;
        }
        Cache.Handle(update);
        try { UpdateApplied?.Invoke(update); } catch (Exception ex) { Log.Error("td", "UpdateApplied handler failed", ex); }
    }

    private void HandleAuthorizationState(TdApi.AuthorizationState state)
    {
        lock (_authGate)
        {
            // TdClient dispatches updates on worker threads. Closed is terminal; an older
            // authorization callback must not restore a phone/code screen after shutdown.
            if (_closed.Task.IsCompleted) return;
            ApplyAuthorizationState(state);
        }
    }

    private void ApplyAuthorizationState(TdApi.AuthorizationState state)
    {
        if (state is TdApi.AuthorizationState.AuthorizationStateWaitTdlibParameters)
        {
            if (Interlocked.Exchange(ref _parametersSent, 1) == 0) _ = SendParametersAsync();
            return;
        }

        var snapshot = AuthSnapshot.From(state);
        if (snapshot == Auth) return;
        Auth = snapshot;
        Log.Info("auth", $"Authorization stage: {snapshot.Stage}" + (snapshot.CodeLength > 0 ? $" (code length {snapshot.CodeLength})" : ""));
        if (snapshot.Stage == AuthStage.Ready) _ = ApplyRuntimeOptionsAsync();
        if (snapshot.Stage == AuthStage.Closed) _closed.TrySetResult();
        AuthChanged?.Invoke(snapshot);
    }

    private async Task SendParametersAsync()
    {
        try
        {
            var key = SecretStore.GetOrCreateKey(_paths.AccountKeyFile(Slot));
            var info = _info!;
            var credentials = _credentials!;
            await SendAsync(new TdApi.SetTdlibParameters
            {
                UseTestDc = _useTestDc,
                DatabaseDirectory = _paths.AccountDatabaseDirectory(Slot),
                FilesDirectory = _paths.AccountFilesDirectory(Slot),
                DatabaseEncryptionKey = key,
                UseFileDatabase = true,
                UseChatInfoDatabase = true,
                UseMessageDatabase = true,
                UseSecretChats = true,
                ApiId = credentials.ApiId,
                ApiHash = credentials.ApiHash,
                SystemLanguageCode = info.LanguageCode,
                DeviceModel = info.DeviceModel,
                SystemVersion = info.SystemVersion,
                ApplicationVersion = info.ApplicationVersion,
            }).ConfigureAwait(false);
        }
        catch (TdRequestException ex)
        {
            Log.Error("auth", $"setTdlibParameters rejected: {ex.Code}");
            Auth = new AuthSnapshot(AuthStage.Failed)
            {
                FailureMessage = ex.RawMessage.Contains("encryption key", StringComparison.OrdinalIgnoreCase)
                    ? "The local Telegram database for this account could not be unlocked. You can reset local data and sign in again."
                    : ex.Message,
            };
            AuthChanged?.Invoke(Auth);
        }
    }

    private async Task ApplyRuntimeOptionsAsync()
    {
        try
        {
            // Let TDLib's notification manager decide what to show (mute rules, mentions, previews).
            await SendAsync(new TdApi.SetOption { Name = "notification_group_count_max", Value = new TdApi.OptionValue.OptionValueInteger { Value = 10 } }).ConfigureAwait(false);
            await SendAsync(new TdApi.SetOption { Name = "notification_group_size_max", Value = new TdApi.OptionValue.OptionValueInteger { Value = 3 } }).ConfigureAwait(false);
            await SendAsync(new TdApi.SetOption { Name = "use_storage_optimizer", Value = new TdApi.OptionValue.OptionValueBoolean { Value = true } }).ConfigureAwait(false);
            OnNetworkAvailabilityChanged(null, null);
        }
        catch (TdRequestException ex)
        {
            Log.Warn("td", "Could not apply runtime options", ex);
        }
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs? e)
    {
        if (_client == null) return;
        var available = e?.IsAvailable ?? NetworkInterface.GetIsNetworkAvailable();
        Log.Info("net", $"Network available: {available}");
        Post(new TdApi.SetNetworkType { Type = available ? new TdApi.NetworkType.NetworkTypeOther() : new TdApi.NetworkType.NetworkTypeNone() });
    }

    /// <summary>Marks the account online/offline (driven by window activation).</summary>
    public virtual void SetOnline(bool online)
    {
        if (!IsReady) return;
        Post(new TdApi.SetOption { Name = "online", Value = new TdApi.OptionValue.OptionValueBoolean { Value = online } });
    }

    public virtual async Task CloseAsync(TimeSpan? timeout = null)
    {
        var client = _client;
        if (client == null) return;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        if (Auth.Stage != AuthStage.Closed)
        {
            try
            {
                await SendAsync(new TdApi.Close()).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warn("td", "close request failed", ex);
            }
            await Task.WhenAny(_closed.Task, Task.Delay(timeout ?? TimeSpan.FromSeconds(5))).ConfigureAwait(false);
        }
        client.UpdateReceived -= OnUpdate;
        _client = null;
        try { client.Dispose(); } catch (Exception ex) { Log.Warn("td", "Client dispose failed", ex); }
        Log.Info("td", $"Session closed for slot {Slot}");
    }

    public async ValueTask DisposeAsync() => await CloseAsync().ConfigureAwait(false);
}
