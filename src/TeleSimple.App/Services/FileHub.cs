using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using TdLib;
using TeleSimple.Core.Diagnostics;
using TeleSimple.Core.Telegram;
using TeleSimple.ViewModels;

namespace TeleSimple.Services;

/// <summary>
/// Routes TDLib updateFile events to the view-models watching each file, coalescing bursts
/// (large downloads emit many updates per second) into at most one UI update per file per frame.
/// </summary>
public sealed class FileHub : IDisposable
{
    private readonly TdSession _session;
    private readonly Dictionary<int, List<WeakReference<FileTransfer>>> _watchers = new();
    private readonly Dictionary<int, TdApi.File> _pending = new();
    private readonly object _gate = new();
    private bool _scheduled;

    public FileHub(TdSession session)
    {
        _session = session;
        session.Cache.FileChanged += OnFile;
    }

    public static FileHub? Current { get; set; }

    public void Watch(FileTransfer t)
    {
        lock (_gate)
        {
            if (!_watchers.TryGetValue(t.FileId, out var list)) _watchers[t.FileId] = list = new();
            list.Add(new WeakReference<FileTransfer>(t));
        }
    }

    private void OnFile(TdApi.File file)
    {
        lock (_gate)
        {
            if (!_watchers.ContainsKey(file.Id)) return;
            _pending[file.Id] = file;
            if (_scheduled) return;
            _scheduled = true;
        }
        AppHost.Current.Dispatcher.BeginInvoke(Flush, DispatcherPriority.Background);
    }

    private void Flush()
    {
        List<(TdApi.File File, List<FileTransfer> Targets)> work = new();
        lock (_gate)
        {
            _scheduled = false;
            foreach (var (id, file) in _pending)
            {
                if (!_watchers.TryGetValue(id, out var refs)) continue;
                var alive = new List<FileTransfer>();
                refs.RemoveAll(r =>
                {
                    if (!r.TryGetTarget(out var t)) return true;
                    alive.Add(t);
                    return false;
                });
                if (refs.Count == 0) _watchers.Remove(id);
                work.Add((file, alive));
            }
            _pending.Clear();
        }
        foreach (var (file, targets) in work)
            foreach (var t in targets) t.Update(file);
    }

    public void Dispose() => _session.Cache.FileChanged -= OnFile;
}

public static class SafeFiles
{
    private static readonly HashSet<string> Dangerous = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".msix", ".appx", ".bat", ".cmd", ".com", ".scr", ".pif", ".ps1", ".psm1", ".vbs", ".vbe",
        ".js", ".jse", ".wsf", ".wsh", ".hta", ".jar", ".lnk", ".reg", ".cpl", ".msc", ".dll", ".sys", ".inf", ".iso", ".vhd", ".vhdx",
        ".application", ".appref-ms", ".gadget", ".url", ".chm", ".docm", ".xlsm", ".pptm",
    };

    public static bool IsDangerous(string path) => Dangerous.Contains(Path.GetExtension(path));

    /// <summary>Opens a downloaded file with its Windows handler, warning first for executable types.</summary>
    public static void Open(string path)
    {
        if (!File.Exists(path)) { MainViewModel.Notify("The file is no longer on disk. Download it again.", isError: true); return; }
        if (IsDangerous(path) && !Dialogs.Confirm("Open this file?",
                $"“{Path.GetFileName(path)}” can run code on your PC. Only open files from people you trust.", "Open", danger: true))
            return;
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log.Warn("files", "Could not open file", ex);
            MainViewModel.Notify("Windows has no app associated with this file type.", isError: true);
        }
    }

    public static void ShowInFolder(string path)
    {
        if (!File.Exists(path)) return;
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = false });
    }

    /// <summary>Copies a cached file to the user's download folder (or a chosen path), never overwriting.</summary>
    public static string? SaveCopy(string source, string? suggestedName, bool ask)
    {
        var name = string.IsNullOrWhiteSpace(suggestedName) ? Path.GetFileName(source) : SanitizeName(suggestedName);
        string target;
        if (ask)
        {
            var dlg = new Microsoft.Win32.SaveFileDialog { FileName = name, Filter = "All files|*.*", AddExtension = true };
            var ext = Path.GetExtension(name);
            if (!string.IsNullOrEmpty(ext)) dlg.Filter = $"{ext.TrimStart('.').ToUpperInvariant()} file|*{ext}|All files|*.*";
            if (dlg.ShowDialog() != true) return null;
            target = dlg.FileName;
        }
        else
        {
            var dir = AppHost.Current.Settings.Current.DownloadDirectory;
            Directory.CreateDirectory(dir);
            target = Unique(Path.Combine(dir, name));
        }
        File.Copy(source, target, overwrite: ask);
        return target;
    }

    public static void SaveGalleryPhoto(string source, string folder, long messageId)
    {
        var extension = Path.GetExtension(source).ToLowerInvariant();
        if (extension is not (".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp" or ".gif" or ".heic" or ".avif"))
            extension = ".jpg";
        var target = Path.Combine(folder, $"Photo_{messageId}{extension}");
        var partial = Path.Combine(folder, $".{Guid.NewGuid():N}.part");
        try
        {
            File.Copy(source, partial);
            File.Move(partial, Unique(target));
        }
        finally
        {
            if (File.Exists(partial)) File.Delete(partial);
        }
    }

    public static string SanitizeName(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        name = name.Trim().TrimEnd('.');
        return name.Length == 0 ? "file" : name.Length > 180 ? name[..180] : name;
    }

    private static string Unique(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 1; ; i++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
    }
}
