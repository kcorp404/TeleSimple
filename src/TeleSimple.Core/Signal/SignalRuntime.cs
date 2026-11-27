using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using TeleSimple.Core.Diagnostics;
using TeleSimple.Core.Storage;

namespace TeleSimple.Core.Signal;

/// <summary>An installed Signal runtime: a Java runtime and a signal-cli release.</summary>
public sealed record SignalInstall(string JavaExe, string LibDirectory, string Version);

/// <summary>
/// Downloads and keeps current what Signal accounts need: Eclipse Temurin's Java runtime (the
/// version signal-cli requires) and the latest signal-cli release from its GitHub page. Nothing is
/// bundled with TeleSimple; both are fetched over HTTPS from their publishers on first use and
/// checked against the SHA-256 the publisher lists. Signal stops accepting clients older than
/// about three months, so a newer signal-cli is fetched in the background when one is released.
/// </summary>
public sealed class SignalRuntime
{
    /// <summary>Java feature release signal-cli 0.14 requires.</summary>
    public const int JavaVersion = 25;

    private const string SignalCliRelease = "https://api.github.com/repos/AsamK/signal-cli/releases/latest";
    private static readonly string TemurinAssets =
        $"https://api.adoptium.net/v3/assets/latest/{JavaVersion}/hotspot?architecture=x64&image_type=jre&os=windows&vendor=eclipse";

    private static readonly HttpClient Http = CreateHttp();
    private readonly string _root;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public SignalRuntime(AppPaths paths) => _root = paths.SignalRuntimeDirectory;

    private string StateFile => Path.Combine(_root, "runtime.json");

    private sealed class State
    {
        public string? Java { get; set; }
        public string? Lib { get; set; }
        public string? Version { get; set; }
        public DateTimeOffset CheckedAt { get; set; }
    }

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = true, AutomaticDecompression = System.Net.DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromMinutes(20),
        };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("TeleSimple", "1.0"));
        return http;
    }

    private State? Load()
    {
        try
        {
            return File.Exists(StateFile) ? JsonSerializer.Deserialize<State>(File.ReadAllText(StateFile)) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return null;
        }
    }

    private void Save(State s)
    {
        Directory.CreateDirectory(_root);
        var tmp = StateFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(s));
        File.Move(tmp, StateFile, overwrite: true);
    }

    /// <summary>The installed runtime, or null when Signal hasn't been set up on this PC yet.</summary>
    public SignalInstall? Installed()
    {
        var s = Load();
        if (s?.Java == null || s.Lib == null || s.Version == null) return null;
        return File.Exists(s.Java) && Directory.Exists(s.Lib) ? new SignalInstall(s.Java, s.Lib, s.Version) : null;
    }

    /// <summary>
    /// Returns the runtime, downloading it first if needed (about 185 MB the first time).
    /// <paramref name="progress"/> receives short status lines for the UI.
    /// </summary>
    public async Task<SignalInstall> EnsureAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (Installed() is { } ready)
        {
            _ = CheckForUpdateAsync();
            return ready;
        }
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Installed() is { } again) return again;
            return await InstallAsync(progress, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Downloads a newer signal-cli (at most once a day); used from the next start.</summary>
    private async Task CheckForUpdateAsync()
    {
        var s = Load();
        if (s == null || DateTimeOffset.UtcNow - s.CheckedAt < TimeSpan.FromDays(1)) return;
        if (!await _gate.WaitAsync(0).ConfigureAwait(false)) return;
        try
        {
            var (version, _, _) = await LatestSignalCliAsync(CancellationToken.None).ConfigureAwait(false);
            if (version == s.Version)
            {
                s.CheckedAt = DateTimeOffset.UtcNow;
                Save(s);
                return;
            }
            Log.Info("signal", $"signal-cli {version} is available; downloading it for the next start");
            await InstallAsync(null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or JsonException or TaskCanceledException or InvalidOperationException)
        {
            Log.Warn("signal", $"Signal update check failed: {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<SignalInstall> InstallAsync(IProgress<string>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(_root);
        var previous = Load();

        // Java runtime (reused across signal-cli updates).
        string javaExe;
        if (previous?.Java != null && File.Exists(previous.Java))
        {
            javaExe = previous.Java;
        }
        else
        {
            progress?.Report("Looking up the Java runtime…");
            var (name, link, sha) = await LatestTemurinAsync(ct).ConfigureAwait(false);
            var zip = await DownloadAsync(link, name, sha, "Java runtime", progress, ct).ConfigureAwait(false);
            progress?.Report("Unpacking the Java runtime…");
            var dir = Path.Combine(_root, "jre-" + Path.GetFileNameWithoutExtension(name));
            ExtractFresh(dir, target => ZipFile.ExtractToDirectory(zip, target));
            File.Delete(zip);
            javaExe = Directory.EnumerateFiles(dir, "java.exe", SearchOption.AllDirectories).FirstOrDefault(f => f.EndsWith(Path.Combine("bin", "java.exe"), StringComparison.OrdinalIgnoreCase))
                      ?? throw new InvalidDataException("The Java runtime download didn't contain java.exe.");
        }

        // signal-cli
        progress?.Report("Looking up signal-cli…");
        var (version, url, digest) = await LatestSignalCliAsync(ct).ConfigureAwait(false);
        var tgz = await DownloadAsync(url, $"signal-cli-{version}.tar.gz", digest, "signal-cli", progress, ct).ConfigureAwait(false);
        progress?.Report("Unpacking signal-cli…");
        var cliDir = Path.Combine(_root, "signal-cli-" + version);
        ExtractFresh(cliDir, target =>
        {
            using var file = File.OpenRead(tgz);
            using var gz = new GZipStream(file, CompressionMode.Decompress);
            TarFile.ExtractToDirectory(gz, target, overwriteFiles: true);
        });
        File.Delete(tgz);
        var lib = Directory.EnumerateDirectories(cliDir, "lib", SearchOption.AllDirectories).FirstOrDefault()
                  ?? throw new InvalidDataException("The signal-cli download didn't contain its libraries.");

        Save(new State { Java = javaExe, Lib = lib, Version = version, CheckedAt = DateTimeOffset.UtcNow });
        // Remove superseded signal-cli versions (a running process keeps its files open: skip those).
        foreach (var old in Directory.EnumerateDirectories(_root, "signal-cli-*").Where(d => !string.Equals(d, cliDir, StringComparison.OrdinalIgnoreCase)))
        {
            try { Directory.Delete(old, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        Log.Info("signal", $"Signal runtime ready: signal-cli {version}");
        return new SignalInstall(javaExe, lib, version);
    }

    private static void ExtractFresh(string dir, Action<string> extract)
    {
        var tmp = dir + ".part";
        if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        Directory.CreateDirectory(tmp);
        extract(tmp);
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        Directory.Move(tmp, dir);
    }

    private static async Task<(string Version, string Url, string Sha256)> LatestSignalCliAsync(CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await Http.GetStringAsync(SignalCliRelease, ct).ConfigureAwait(false));
        var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? throw new InvalidDataException("No signal-cli release tag.");
        var version = tag.TrimStart('v');
        foreach (var a in doc.RootElement.GetProperty("assets").EnumerateArray())
        {
            if (a.GetProperty("name").GetString() != $"signal-cli-{version}.tar.gz") continue;
            var digest = a.TryGetProperty("digest", out var d) ? d.GetString() : null;
            if (digest == null || !digest.StartsWith("sha256:", StringComparison.Ordinal))
                throw new InvalidDataException("GitHub didn't list a checksum for the signal-cli download.");
            return (version, a.GetProperty("browser_download_url").GetString()!, digest[7..]);
        }
        throw new InvalidDataException($"signal-cli {version} has no Java build to download.");
    }

    private static async Task<(string Name, string Link, string Sha256)> LatestTemurinAsync(CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await Http.GetStringAsync(TemurinAssets, ct).ConfigureAwait(false));
        foreach (var r in doc.RootElement.EnumerateArray())
        {
            var p = r.GetProperty("binary").GetProperty("package");
            var name = p.GetProperty("name").GetString() ?? "";
            if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
            return (name, p.GetProperty("link").GetString()!, p.GetProperty("checksum").GetString()!);
        }
        throw new InvalidDataException($"No Java {JavaVersion} runtime for Windows was found.");
    }

    private async Task<string> DownloadAsync(string url, string fileName, string sha256, string label, IProgress<string>? progress, CancellationToken ct)
    {
        var target = Path.Combine(_root, fileName);
        var part = target + ".part";
        using (var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
        {
            resp.EnsureSuccessStatusCode();
            var total = resp.Content.Headers.ContentLength ?? 0;
            await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var dst = File.Create(part);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[128 * 1024];
            long done = 0, lastReport = -1;
            int n;
            while ((n = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                hash.AppendData(buffer, 0, n);
                done += n;
                var mb = done / (1024 * 1024);
                if (mb != lastReport)
                {
                    lastReport = mb;
                    progress?.Report(total > 0 ? $"Downloading {label}… {mb} of {total / (1024 * 1024)} MB" : $"Downloading {label}… {mb} MB");
                }
            }
            var actual = Convert.ToHexString(hash.GetHashAndReset());
            if (!actual.Equals(sha256, StringComparison.OrdinalIgnoreCase))
            {
                dst.Close();
                File.Delete(part);
                throw new InvalidDataException($"The {label} download didn't match its published checksum, so it wasn't used.");
            }
        }
        File.Move(part, target, overwrite: true);
        return target;
    }
}
