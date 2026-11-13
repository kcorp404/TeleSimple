using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TeleSimple.Core.Diagnostics;

public enum LogLevel { Debug, Info, Warning, Error }

/// <summary>
/// Small structured, privacy-preserving logger. Writes one line per event to a daily file.
/// Never pass message text, phone numbers, codes, passwords or API hashes; call sites pass
/// identifiers and error codes only, and <see cref="Redact"/> scrubs anything that looks
/// like a phone number or long digit run as a second line of defence.
/// </summary>
public static partial class Log
{
    private static readonly BlockingCollection<string> Queue = new(new ConcurrentQueue<string>(), 4096);
    private static string? _directory;
    private static Thread? _writer;
    public static LogLevel MinimumLevel { get; set; } = LogLevel.Info;

    /// <summary>Raised for every accepted entry (used by tests and the diagnostics view).</summary>
    public static event Action<LogLevel, string>? Written;

    public static void Initialize(string directory)
    {
        _directory = directory;
        Directory.CreateDirectory(directory);
        PruneOldLogs(directory);
        if (_writer != null) return;
        _writer = new Thread(WriterLoop) { IsBackground = true, Name = "TeleSimple log writer", Priority = ThreadPriority.BelowNormal };
        _writer.Start();
    }

    public static void Debug(string area, string message) => Write(LogLevel.Debug, area, message, null);
    public static void Info(string area, string message) => Write(LogLevel.Info, area, message, null);
    public static void Warn(string area, string message, Exception? ex = null) => Write(LogLevel.Warning, area, message, ex);
    public static void Error(string area, string message, Exception? ex = null) => Write(LogLevel.Error, area, message, ex);

    public static void Write(LogLevel level, string area, string message, Exception? ex)
    {
        if (level < MinimumLevel) return;
        var sb = new StringBuilder(160);
        sb.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))
          .Append(' ').Append(level switch { LogLevel.Debug => "DBG", LogLevel.Info => "INF", LogLevel.Warning => "WRN", _ => "ERR" })
          .Append(" [").Append(area).Append("] ").Append(Redact(message));
        if (ex != null)
            sb.Append(" | ").Append(ex.GetType().Name).Append(": ").Append(Redact(ex.Message))
              .Append(Environment.NewLine).Append(Redact(ex.StackTrace ?? string.Empty));
        var line = sb.ToString();
        Written?.Invoke(level, line);
        if (_directory != null) Queue.TryAdd(line);
        System.Diagnostics.Debug.WriteLine(line);
    }

    /// <summary>Removes anything resembling a phone number / long numeric secret.</summary>
    public static string Redact(string input)
    {
        if (string.IsNullOrEmpty(input)) return input;
        return PhoneLike().Replace(input, "[redacted]");
    }

    [GeneratedRegex(@"\+?\d[\d\s\-]{7,}\d")]
    private static partial Regex PhoneLike();

    public static void Flush()
    {
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (Queue.Count > 0 && DateTime.UtcNow < deadline) Thread.Sleep(10);
    }

    private static void WriterLoop()
    {
        foreach (var line in Queue.GetConsumingEnumerable())
        {
            try
            {
                var file = Path.Combine(_directory!, $"telesimple-{DateTime.Now:yyyyMMdd}.log");
                File.AppendAllText(file, line + Environment.NewLine);
            }
            catch
            {
                // Logging must never take the app down.
            }
        }
    }

    private static void PruneOldLogs(string directory)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(directory, "telesimple-*.log"))
                if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-14)) File.Delete(f);
        }
        catch { /* best effort */ }
    }
}
