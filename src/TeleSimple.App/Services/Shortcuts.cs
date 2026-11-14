using System.Windows.Input;
using Microsoft.Win32;
using TeleSimple.Core.Diagnostics;

namespace TeleSimple.Services;

/// <summary>
/// Application keyboard shortcuts. Defaults follow Telegram Desktop's own table (observed in the
/// shipped client: Ctrl+0 Saved Messages, Ctrl+1..9 folders, Ctrl+PgUp/PgDown and Alt+Up/Down to
/// switch chats, Ctrl+F search, Ctrl+W/F4 close, Ctrl+M minimise, Ctrl+Q quit). Users can rebind.
/// </summary>
public static class Shortcuts
{
    public static readonly (string Id, string Label)[] Actions =
    [
        ("search_global", "Search chats and messages"),
        ("search_chat", "Search in current chat"),
        ("next_chat", "Next chat"),
        ("prev_chat", "Previous chat"),
        ("next_chat_alt", "Next chat (alternative)"),
        ("prev_chat_alt", "Previous chat (alternative)"),
        ("saved", "Open Saved Messages"),
        ("settings", "Open Settings"),
        ("close_chat", "Close current chat"),
        ("info", "Toggle profile panel"),
        ("minimize", "Minimise window"),
        ("quit", "Quit TeleSimple"),
        ("archive", "Open archived chats"),
        ("contacts", "Open contacts"),
        ("lock", "Lock TeleSimple (needs a local passcode)"),
    ];

    private static readonly Dictionary<string, string> Defaults = new()
    {
        ["search_global"] = "Ctrl+K",
        ["search_chat"] = "Ctrl+F",
        ["next_chat"] = "Ctrl+PageDown",
        ["prev_chat"] = "Ctrl+PageUp",
        ["next_chat_alt"] = "Alt+Down",
        ["prev_chat_alt"] = "Alt+Up",
        ["saved"] = "Ctrl+D0",
        ["settings"] = "Ctrl+OemComma",
        ["close_chat"] = "Ctrl+W",
        ["info"] = "Ctrl+Shift+I",
        ["minimize"] = "Ctrl+M",
        ["quit"] = "Ctrl+Q",
        ["archive"] = "Ctrl+Shift+A",
        ["contacts"] = "Ctrl+Shift+C",
        ["lock"] = "Ctrl+L",
    };

    private static readonly KeyGestureConverter Converter = new();

    public static string GestureText(string id)
    {
        var raw = AppHost.Current.Settings.Current.Shortcuts.GetValueOrDefault(id) ?? Defaults[id];
        return raw.Replace("D0", "0").Replace("OemComma", ",").Replace("PageDown", "PgDn").Replace("PageUp", "PgUp");
    }

    private static string Normalize(string text) => text.Trim()
        .Replace("PgDn", "PageDown", StringComparison.OrdinalIgnoreCase)
        .Replace("PgUp", "PageUp", StringComparison.OrdinalIgnoreCase)
        .Replace("+,", "+OemComma")
        .Replace("+0", "+D0");

    public static KeyGesture? Get(string id)
    {
        var raw = AppHost.Current.Settings.Current.Shortcuts.GetValueOrDefault(id) ?? Defaults[id];
        try { return Converter.ConvertFromInvariantString(Normalize(raw)) as KeyGesture; }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException) { return null; }
    }

    public static bool TrySet(string id, string text)
    {
        try
        {
            if (Converter.ConvertFromInvariantString(Normalize(text)) is not KeyGesture) return false;
            AppHost.Current.Settings.Update(s => s.Shortcuts[id] = Normalize(text));
            return true;
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException)
        {
            return false;
        }
    }

    public static void Reset() => AppHost.Current.Settings.Update(s => s.Shortcuts.Clear());

    public static string? Match(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        foreach (var (id, _) in Actions)
        {
            var g = Get(id);
            if (g != null && g.Key == key && g.Modifiers == Keyboard.Modifiers) return id;
        }
        return null;
    }
}

public static class StartupLauncher
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static void Apply(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true) ?? Registry.CurrentUser.CreateSubKey(RunKey);
            if (enabled) key.SetValue("TeleSimple", $"\"{Environment.ProcessPath}\" --autostart");
            else key.DeleteValue("TeleSimple", throwOnMissingValue: false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException)
        {
            Log.Warn("startup", "Could not update the Run key", ex);
            ViewModels.MainViewModel.Notify("Windows didn't allow TeleSimple to change the startup setting.", true);
        }
    }
}
