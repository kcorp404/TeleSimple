using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TeleSimple.Core.Diagnostics;

namespace TeleSimple.Core.WhatsApp;

/// <summary>A failed bridge command.</summary>
public sealed class WaBridgeException(string message) : Exception(message);

/// <summary>
/// The engine's view of a messaging backend: the WhatsApp bridge process, or the Signal adapter
/// that speaks the same JSON-lines protocol on top of signal-cli.
/// </summary>
public interface IMessengerBridge : IAsyncDisposable
{
    event Action<JsonElement>? EventReceived;
    event Action<bool>? Exited;
    bool IsRunning { get; }
    void Start(string sessionPath, string? acceptLanguage = null);
    Task<JsonElement> CallAsync(string command, JsonObject? args = null, TimeSpan? timeout = null);
    void Post(string command, JsonObject? args = null);
    Task StopAsync(TimeSpan timeout);
}

/// <summary>
/// Runs telesimple-wa.exe (the whatsapp-rust bridge) and speaks its JSON-lines protocol:
/// commands with an id on stdin, events and {"t":"resp"} replies on stdout. The bridge's
/// stderr is diagnostics only and is logged at debug level without message content.
/// </summary>
public sealed class WaBridge : IMessengerBridge
{
    public static string ExecutableName => OperatingSystem.IsWindows() ? "telesimple-wa.exe" : "telesimple-wa";

    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private Process? _process;
    private long _nextId;
    private volatile bool _stopping;

    /// <summary>Raised on the bridge reader thread for every event (never for replies).</summary>
    public event Action<JsonElement>? EventReceived;
    /// <summary>Raised once when the process exits; the argument is true if the exit was requested.</summary>
    public event Action<bool>? Exited;

    public static string? FindExecutable()
    {
        var overridePath = Environment.GetEnvironmentVariable("TELESIMPLE_WA_BRIDGE");
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath)) return overridePath;
        var local = Path.Combine(AppContext.BaseDirectory, ExecutableName);
        return File.Exists(local) ? local : null;
    }

    public bool IsRunning => _process is { HasExited: false };

    public void Start(string sessionFile, string? acceptLanguage = null)
    {
        var exe = FindExecutable() ?? throw new FileNotFoundException($"The WhatsApp bridge ({ExecutableName}) is missing from the TeleSimple folder.");
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            StandardInputEncoding = new UTF8Encoding(false),
        };
        psi.ArgumentList.Add("--db");
        psi.ArgumentList.Add(sessionFile);
        if (!string.IsNullOrWhiteSpace(acceptLanguage))
        {
            psi.ArgumentList.Add("--lang");
            psi.ArgumentList.Add(acceptLanguage);
        }
        // whatsapp-rust logs through `log`; keep it quiet and content-free.
        psi.Environment["RUST_LOG"] = "warn";
        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        p.Exited += (_, _) =>
        {
            foreach (var (id, tcs) in _pending)
                if (_pending.TryRemove(id, out _)) tcs.TrySetException(new WaBridgeException("The WhatsApp bridge stopped."));
            try { Exited?.Invoke(_stopping); } catch (Exception ex) { Log.Error("wa", "Exit handler failed", ex); }
        };
        if (!p.Start()) throw new InvalidOperationException("Could not start the WhatsApp bridge.");
        _process = p;
        Log.Info("wa", $"Bridge started (pid {p.Id})");
        var reader = new Thread(() => ReadLoop(p)) { IsBackground = true, Name = "wa-bridge" };
        reader.Start();
        var errors = new Thread(() => ErrorLoop(p)) { IsBackground = true, Name = "wa-bridge-stderr" };
        errors.Start();
    }

    private void ReadLoop(Process p)
    {
        try
        {
            string? line;
            while ((line = p.StandardOutput.ReadLine()) != null)
            {
                if (line.Length == 0 || line[0] != '{') continue;
                JsonElement root;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    root = doc.RootElement.Clone();
                }
                catch (JsonException)
                {
                    Log.Warn("wa", "Bridge sent a malformed line");
                    continue;
                }
                var type = root.TryGetProperty("t", out var t) ? t.GetString() : null;
                if (type == "resp")
                {
                    if (root.TryGetProperty("id", out var idEl) && idEl.TryGetInt64(out var id) && _pending.TryRemove(id, out var tcs))
                    {
                        if (root.TryGetProperty("ok", out var ok) && ok.GetBoolean())
                            tcs.TrySetResult(root.TryGetProperty("data", out var data) ? data : default);
                        else
                            tcs.TrySetException(new WaBridgeException(root.TryGetProperty("error", out var err) ? err.GetString() ?? "Request failed" : "Request failed"));
                    }
                    continue;
                }
                try { EventReceived?.Invoke(root); }
                catch (Exception ex) { Log.Error("wa", $"Handling bridge event '{type}' failed", ex); }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            if (!_stopping) Log.Warn("wa", "Bridge output closed", ex);
        }
    }

    private static void ErrorLoop(Process p)
    {
        try
        {
            string? line;
            while ((line = p.StandardError.ReadLine()) != null)
            {
                // Only the level and module are logged; payloads can contain identifiers.
                var cut = line.Length > 160 ? line[..160] : line;
                Log.Debug("wa-bridge", cut);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
    }

    /// <summary>Sends a command and waits for its reply.</summary>
    public async Task<JsonElement> CallAsync(string command, JsonObject? args = null, TimeSpan? timeout = null)
    {
        var p = _process;
        if (p == null || p.HasExited) throw new WaBridgeException("WhatsApp isn't running.");
        var id = Interlocked.Increment(ref _nextId);
        var payload = args ?? new JsonObject();
        payload["id"] = id;
        payload["cmd"] = command;
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await p.StandardInput.WriteLineAsync(payload.ToJsonString()).ConfigureAwait(false);
            await p.StandardInput.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            _pending.TryRemove(id, out _);
            throw new WaBridgeException("WhatsApp isn't running.");
        }
        finally
        {
            _writeGate.Release();
        }
        var wait = timeout ?? TimeSpan.FromSeconds(60);
        var done = await Task.WhenAny(tcs.Task, Task.Delay(wait)).ConfigureAwait(false);
        if (done != tcs.Task)
        {
            _pending.TryRemove(id, out _);
            throw new WaBridgeException("WhatsApp didn't respond in time. Check your connection and try again.");
        }
        return await tcs.Task.ConfigureAwait(false);
    }

    /// <summary>Fire-and-forget command; failures are logged only.</summary>
    public void Post(string command, JsonObject? args = null) =>
        _ = CallAsync(command, args).ContinueWith(t => Log.Debug("wa", $"{command} failed: {t.Exception?.GetBaseException().Message}"),
            TaskContinuationOptions.OnlyOnFaulted);

    public async Task StopAsync(TimeSpan timeout)
    {
        var p = _process;
        if (p == null) return;
        _stopping = true;
        try
        {
            // Closing stdin makes the bridge exit cleanly.
            p.StandardInput.Close();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
        try
        {
            using var cts = new CancellationTokenSource(timeout);
            await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        p.Dispose();
        _process = null;
        Log.Info("wa", "Bridge stopped");
    }

    public async ValueTask DisposeAsync() => await StopAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
}
