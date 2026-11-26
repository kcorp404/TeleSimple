using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TeleSimple.Core.Diagnostics;

namespace TeleSimple.Services;

/// <summary>Page sizes of an opened PDF, in points.</summary>
public sealed record PdfInfo(string Path, IReadOnlyList<(double Width, double Height)> Pages);

/// <summary>
/// Client for telesimple-pdf.exe, the PDF renderer built on Carmine (native/pdf-preview). One
/// helper process renders pages to PNG files, one request at a time; rendered pages are cached
/// on disk by file identity, page and width, so previews come back instantly the next time.
/// </summary>
public static class PdfPreview
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly ConcurrentDictionary<string, (long Doc, PdfInfo Info)> Open = new(StringComparer.OrdinalIgnoreCase);
    private static Process? _process;
    private static long _nextId;

    public static string? Executable
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("TELESIMPLE_PDF");
            if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;
            var local = Path.Combine(AppContext.BaseDirectory, "telesimple-pdf.exe");
            return File.Exists(local) ? local : null;
        }
    }

    public static bool IsAvailable => Executable != null;

    public static bool IsPdf(string? name) => name != null && name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);

    private static string CacheDirectory => Path.Combine(AppHost.Current.Paths.TempDirectory, "pdf");

    private static string FileKey(string path)
    {
        var info = new FileInfo(path);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}")))[..24];
    }

    /// <summary>Opens a PDF (or returns the already open one). Null when it can't be previewed.</summary>
    public static async Task<PdfInfo?> OpenAsync(string path)
    {
        if (!IsAvailable || !File.Exists(path)) return null;
        if (Open.TryGetValue(path, out var open)) return open.Info;
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Open.TryGetValue(path, out open)) return open.Info;
            var r = await CallAsync(new JsonObject { ["cmd"] = "open", ["path"] = path }).ConfigureAwait(false);
            if (r == null) return null;
            var doc = r["doc"]!.GetValue<long>();
            var pages = r["pages"]!.AsArray().Select(p => (p!["w"]!.GetValue<double>(), p["h"]!.GetValue<double>())).ToList();
            var info = new PdfInfo(path, pages);
            Open[path] = (doc, info);
            // Keep only a handful of documents open in the helper.
            if (Open.Count > 6)
                foreach (var stale in Open.Where(kv => kv.Key != path).Take(Open.Count - 6).ToList())
                    if (Open.TryRemove(stale.Key, out var s))
                        await CallAsync(new JsonObject { ["cmd"] = "close", ["doc"] = s.Doc }).ConfigureAwait(false);
            return info;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>Renders one page at a pixel width and returns the PNG path (cached), or null.</summary>
    public static async Task<string?> RenderAsync(string path, int page, int width, bool preview = false)
    {
        if (!IsAvailable || !File.Exists(path)) return null;
        width = Math.Clamp(width, 16, 4096);
        Directory.CreateDirectory(CacheDirectory);
        var output = Path.Combine(CacheDirectory, $"{FileKey(path)}-p{page}-w{width}{(preview ? "-s" : "")}.png");
        if (File.Exists(output)) return output;
        if (await OpenAsync(path).ConfigureAwait(false) == null) return null;
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (File.Exists(output)) return output;
            if (!Open.TryGetValue(path, out var open)) return null;
            var r = await CallAsync(new JsonObject
            {
                ["cmd"] = "render", ["doc"] = open.Doc, ["page"] = page, ["width"] = width, ["out"] = output, ["preview"] = preview,
            }).ConfigureAwait(false);
            return r != null && File.Exists(output) ? output : null;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>Sends one command and reads its reply (caller holds the gate).</summary>
    private static async Task<JsonNode?> CallAsync(JsonObject cmd)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var p = EnsureProcess();
            if (p == null) return null;
            cmd["id"] = Interlocked.Increment(ref _nextId);
            try
            {
                await p.StandardInput.WriteLineAsync(cmd.ToJsonString()).ConfigureAwait(false);
                await p.StandardInput.FlushAsync().ConfigureAwait(false);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                var line = await p.StandardOutput.ReadLineAsync(cts.Token).ConfigureAwait(false);
                if (line == null) throw new IOException("the PDF helper exited");
                var reply = JsonNode.Parse(line);
                if (reply?["ok"]?.GetValue<bool>() == true) return reply["data"];
                Log.Debug("pdf", $"PDF helper: {reply?["error"]}");
                return null;
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException or InvalidOperationException)
            {
                // A stuck or crashed helper is replaced; documents must be reopened.
                Log.Warn("pdf", $"PDF helper failed: {ex.GetType().Name}");
                Kill();
                if (cmd["cmd"]?.GetValue<string>() != "open") return null;
            }
        }
        return null;
    }

    private static Process? EnsureProcess()
    {
        if (_process is { HasExited: false }) return _process;
        Open.Clear();
        var exe = Executable;
        if (exe == null) return null;
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = false,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardInputEncoding = new UTF8Encoding(false),
            };
            _process = Process.Start(psi);
            return _process;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log.Warn("pdf", "PDF helper could not start", ex);
            return null;
        }
    }

    private static void Kill()
    {
        try { _process?.Kill(); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
        _process?.Dispose();
        _process = null;
        Open.Clear();
    }

    /// <summary>Stops the helper (app exit).</summary>
    public static void Shutdown()
    {
        try { _process?.StandardInput.Close(); } catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
        try { if (_process is { HasExited: false } p && !p.WaitForExit(1000)) p.Kill(); } catch (InvalidOperationException) { }
        _process = null;
    }
}
