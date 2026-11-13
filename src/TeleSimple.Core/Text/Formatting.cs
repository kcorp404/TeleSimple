using System.Globalization;

namespace TeleSimple.Core;

/// <summary>Locale-aware, deterministic formatting helpers (all take "now" for testability).</summary>
public static class Formatting
{
    public static bool Use24Hour { get; set; } = true;

    public static string Time(DateTimeOffset local) =>
        local.ToString(Use24Hour ? "HH:mm" : "h:mm tt", CultureInfo.CurrentCulture);

    /// <summary>Chat-list timestamp: time today, weekday this week, date otherwise.</summary>
    public static string ChatListStamp(DateTimeOffset when, DateTimeOffset now)
    {
        var local = when.ToLocalTime();
        var today = now.ToLocalTime().Date;
        if (local.Date == today) return Time(local);
        if (local.Date > today.AddDays(-6)) return local.ToString("ddd", CultureInfo.CurrentCulture);
        if (local.Year == today.Year) return local.ToString("d MMM", CultureInfo.CurrentCulture);
        return local.ToString("d MMM yyyy", CultureInfo.CurrentCulture);
    }

    /// <summary>Date separator text in the history ("Today", "Yesterday", "Monday, 3 March").</summary>
    public static string DayHeader(DateTime localDate, DateTimeOffset now)
    {
        var today = now.ToLocalTime().Date;
        if (localDate == today) return "Today";
        if (localDate == today.AddDays(-1)) return "Yesterday";
        if (localDate.Year == today.Year) return localDate.ToString("dddd, d MMMM", CultureInfo.CurrentCulture);
        return localDate.ToString("d MMMM yyyy", CultureInfo.CurrentCulture);
    }

    public static string LastSeen(DateTimeOffset when, DateTimeOffset now)
    {
        var delta = now - when;
        if (delta < TimeSpan.FromMinutes(1)) return "just now";
        if (delta < TimeSpan.FromHours(1))
        {
            var m = (int)delta.TotalMinutes;
            return m == 1 ? "1 minute ago" : $"{m} minutes ago";
        }
        var local = when.ToLocalTime();
        var today = now.ToLocalTime().Date;
        if (local.Date == today) return "today at " + Time(local);
        if (local.Date == today.AddDays(-1)) return "yesterday at " + Time(local);
        return local.ToString("d MMM", CultureInfo.CurrentCulture) + " at " + Time(local);
    }

    public static string Duration(int seconds)
    {
        if (seconds < 0) seconds = 0;
        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture) : t.ToString(@"m\:ss", CultureInfo.InvariantCulture);
    }

    public static string FileSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double size = bytes;
        var u = 0;
        while (size >= 1024 && u < units.Length - 1) { size /= 1024; u++; }
        return u == 0 ? $"{bytes} B" : size.ToString(size < 10 ? "0.0" : "0", CultureInfo.CurrentCulture) + " " + units[u];
    }

    public static string Count(long n) => n switch
    {
        >= 1_000_000 => (n / 1_000_000d).ToString("0.#", CultureInfo.CurrentCulture) + "M",
        >= 10_000 => (n / 1000d).ToString("0.#", CultureInfo.CurrentCulture) + "K",
        _ => n.ToString("N0", CultureInfo.CurrentCulture),
    };

    public static string UnreadBadge(int n) => n > 999 ? Count(n) : n.ToString(CultureInfo.CurrentCulture);

    /// <summary>Initials for avatar placeholders (max 2 letters, emoji-safe).</summary>
    public static string Initials(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return "?";
        var words = title.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => char.IsLetterOrDigit(w, 0)).ToArray();
        if (words.Length == 0) return StringInfoFirst(title.Trim());
        var first = StringInfoFirst(words[0]);
        return words.Length > 1 ? first + StringInfoFirst(words[^1]) : first;
    }

    private static string StringInfoFirst(string s)
    {
        var e = StringInfo.GetTextElementEnumerator(s);
        return e.MoveNext() ? ((string)e.Current).ToUpper(CultureInfo.CurrentCulture) : "";
    }
}
