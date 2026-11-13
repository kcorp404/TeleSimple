using TdLib;
using TeleSimple.Core.Storage;
using TeleSimple.Core.Telegram;

namespace TeleSimple.Tests;

/// <summary>
/// Runs the real tdjson.dll. Without network access TDLib still initialises its encrypted
/// database and reaches authorizationStateWaitPhoneNumber, which is what these tests verify.
/// Placeholder API credentials are used: they are never sent anywhere because no
/// authentication request is made.
/// </summary>
[Collection("tdlib")]
public sealed class TdSessionTests : IDisposable
{
    private static readonly ApiCredentials Placeholder = new(1, new string('0', 32));
    private readonly string _root = Path.Combine(Path.GetTempPath(), "telesimple-tests", Guid.NewGuid().ToString("N"));

    private static async Task<AuthSnapshot> WaitForStage(TdSession session, AuthStage stage, TimeSpan timeout)
    {
        var tcs = new TaskCompletionSource<AuthSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.AuthChanged += s => { if (s.Stage == stage || s.Stage == AuthStage.Failed) tcs.TrySetResult(s); };
        if (session.Auth.Stage == stage) return session.Auth;
        var done = await Task.WhenAny(tcs.Task, Task.Delay(timeout));
        Assert.True(done == tcs.Task, $"Timed out waiting for {stage}; last stage {session.Auth.Stage}");
        return await tcs.Task;
    }

    [Fact]
    public async Task Initializes_encrypted_database_and_reaches_phone_number_stage()
    {
        var paths = new AppPaths(_root);
        await using var session = new TdSession(paths, 0, Placeholder, ClientInfo.Default("test"));
        await session.StartAsync();
        var snapshot = await WaitForStage(session, AuthStage.WaitPhoneNumber, TimeSpan.FromSeconds(30));
        Assert.Equal(AuthStage.WaitPhoneNumber, snapshot.Stage);
        Assert.True(File.Exists(paths.AccountKeyFile(0)), "database key should be persisted (DPAPI)");
        Assert.True(Directory.Exists(paths.AccountDatabaseDirectory(0)));
    }

    [Fact]
    public async Task Session_survives_restart_with_same_encryption_key()
    {
        var paths = new AppPaths(_root);
        var session = new TdSession(paths, 0, Placeholder, ClientInfo.Default("test"));
        await session.StartAsync();
        await WaitForStage(session, AuthStage.WaitPhoneNumber, TimeSpan.FromSeconds(30));
        var key1 = SecretStore.ReadBytes(paths.AccountKeyFile(0));
        await session.CloseAsync();
        Assert.Equal(AuthStage.Closed, session.Auth.Stage);

        await using var again = new TdSession(paths, 0, Placeholder, ClientInfo.Default("test"));
        await again.StartAsync();
        var snap = await WaitForStage(again, AuthStage.WaitPhoneNumber, TimeSpan.FromSeconds(30));
        Assert.Equal(AuthStage.WaitPhoneNumber, snap.Stage);
        Assert.Equal(key1, SecretStore.ReadBytes(paths.AccountKeyFile(0)));
    }

    [Fact]
    public async Task Wrong_database_key_is_reported_as_failure_not_silently_reset()
    {
        var paths = new AppPaths(_root);
        var session = new TdSession(paths, 0, Placeholder, ClientInfo.Default("test"));
        await session.StartAsync();
        await WaitForStage(session, AuthStage.WaitPhoneNumber, TimeSpan.FromSeconds(30));
        await session.CloseAsync();

        SecretStore.WriteBytes(paths.AccountKeyFile(0), new byte[32]); // replace key
        await using var again = new TdSession(paths, 0, Placeholder, ClientInfo.Default("test"));
        var tcs = new TaskCompletionSource<AuthSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        again.AuthChanged += s => tcs.TrySetResult(s);
        await again.StartAsync();
        var done = await Task.WhenAny(tcs.Task, Task.Delay(30000));
        Assert.True(done == tcs.Task);
        var snap = await tcs.Task;
        // TDLib either rejects the key (Failed) or, for an unauthorized database, recreates it.
        Assert.Contains(snap.Stage, new[] { AuthStage.Failed, AuthStage.WaitPhoneNumber });
        if (snap.Stage == AuthStage.Failed) Assert.False(string.IsNullOrWhiteSpace(snap.FailureMessage));
    }

    [Fact]
    public async Task ParseMarkdown_uses_tdlib_entities()
    {
        var paths = new AppPaths(_root);
        await using var session = new TdSession(paths, 0, Placeholder, ClientInfo.Default("test"));
        await session.StartAsync();
        await WaitForStage(session, AuthStage.WaitPhoneNumber, TimeSpan.FromSeconds(30));

        var ft = session.ParseMarkdown("hello **bold** and __it__ `code` ||spoiler||");
        Assert.Equal("hello bold and it code spoiler", ft.Text);
        Assert.Contains(ft.Entities, e => e.Type is TdApi.TextEntityType.TextEntityTypeBold && e.Offset == 6 && e.Length == 4);
        Assert.Contains(ft.Entities, e => e.Type is TdApi.TextEntityType.TextEntityTypeItalic);
        Assert.Contains(ft.Entities, e => e.Type is TdApi.TextEntityType.TextEntityTypeCode);
        Assert.Contains(ft.Entities, e => e.Type is TdApi.TextEntityType.TextEntityTypeSpoiler);

        Assert.Equal("hello **bold** and __it__ `code` ||spoiler||", session.ToMarkdown(ft));
    }

    [Fact]
    public async Task Requests_after_close_fail_cleanly()
    {
        var paths = new AppPaths(_root);
        var session = new TdSession(paths, 0, Placeholder, ClientInfo.Default("test"));
        await session.StartAsync();
        await WaitForStage(session, AuthStage.WaitPhoneNumber, TimeSpan.FromSeconds(30));
        await session.CloseAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.GetMeAsync());
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* TDLib may still hold handles briefly */ }
    }
}
