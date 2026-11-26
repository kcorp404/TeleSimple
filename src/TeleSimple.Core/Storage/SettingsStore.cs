using System.Text.Json;
using System.Text.Json.Serialization;
using TeleSimple.Core.Diagnostics;

namespace TeleSimple.Core.Storage;

public enum ThemePreference { System, Light, Dark }
public enum ChatDensity { Comfortable, Compact }

/// <summary>Local, non-secret application preferences. Telegram-side settings live in TDLib.</summary>
public sealed class AppSettings
{
    // Appearance
    public ThemePreference Theme { get; set; } = ThemePreference.System;
    public string Accent { get; set; } = "Evergreen";
    public double MessageFontSize { get; set; } = 14;
    public ChatDensity Density { get; set; } = ChatDensity.Comfortable;
    public bool ShowAvatarsInGroups { get; set; } = true;
    public bool Use24HourClock { get; set; } = true;
    public bool AnimationsEnabled { get; set; } = true;

    // Composer
    public bool SendWithEnter { get; set; } = true;
    public bool SpellCheck { get; set; } = true;
    public bool LinkPreviews { get; set; } = true;
    public string TranslateTo { get; set; } = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;

    // Notifications (local presentation; mute rules come from Telegram)
    public bool NotificationsEnabled { get; set; } = true;
    public bool NotificationShowPreview { get; set; } = true;
    public bool NotificationShowSender { get; set; } = true;
    public bool NotificationSound { get; set; } = true;
    public bool FlashTaskbar { get; set; } = true;
    public bool TaskbarBadge { get; set; } = true;
    public bool BadgeCountMutedChats { get; set; }

    // Window & system
    public bool CloseToTray { get; set; } = true;
    public bool LaunchAtStartup { get; set; }
    public bool StartMinimized { get; set; }
    public double ChatListWidth { get; set; } = 340;
    public bool InfoPanelOpen { get; set; }
    public WindowPlacement? Window { get; set; }

    // Downloads
    public string DownloadDirectory { get; set; } = AppPaths.DefaultDownloadsDirectory;
    public bool AskWhereToSave { get; set; }
    public AutoDownloadRules AutoDownload { get; set; } = new();

    // Shortcuts: action id -> gesture text ("Ctrl+K"). Missing entries use defaults.
    public Dictionary<string, string> Shortcuts { get; set; } = new();

    public int ActiveAccountSlot { get; set; }

    // Emoji
    /// <summary>Most recently used emoji, newest first.</summary>
    public List<string> RecentEmoji { get; set; } = new();
    /// <summary>Default skin tone in the picker: 0 = none, 1 (light) … 5 (dark).</summary>
    public int EmojiSkinTone { get; set; }
    /// <summary>Custom quick reactions; empty uses each network's defaults.</summary>
    public List<string> QuickReactionsTelegram { get; set; } = new();
    public List<string> QuickReactionsWhatsApp { get; set; } = new();

    /// <summary>WhatsApp: one notification per chat, then quiet for 10 minutes until it's read.</summary>
    public bool WhatsAppQuietRepeats { get; set; }

    // Local passcode lock (PBKDF2-SHA256 hash + salt; the passcode itself is never stored)
    public string? PasscodeHash { get; set; }
    public string? PasscodeSalt { get; set; }
    public int AutoLockMinutes { get; set; } = 60;

    // Calls (device ids from the call engine; null = system default)
    public string? CallMicrophone { get; set; }
    public string? CallSpeaker { get; set; }
    public string? CallCamera { get; set; }

}

public sealed class WindowPlacement
{
    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool Maximized { get; set; }
}

public sealed class AutoDownloadRules
{
    public bool PhotosPrivate { get; set; } = true;
    public bool PhotosGroups { get; set; } = true;
    public bool PhotosChannels { get; set; } = true;
    public bool VideosPrivate { get; set; } = true;
    public bool VideosGroups { get; set; }
    public bool VideosChannels { get; set; }
    public long MaxVideoSizeMb { get; set; } = 15;
    public bool FilesPrivate { get; set; } = true;
    public bool FilesGroups { get; set; }
    public bool FilesChannels { get; set; }
    public long MaxFileSizeMb { get; set; } = 3;
    public bool VoiceNotes { get; set; } = true;
    public bool StickersAndGifs { get; set; } = true;
}

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        PropertyNameCaseInsensitive = true,
    };

    private readonly string _path;
    private readonly object _gate = new();
    public AppSettings Current { get; private set; }

    /// <summary>Raised after <see cref="Save"/> with the name of the changed area (may be null).</summary>
    public event Action<string?>? Changed;

    public SettingsStore(AppPaths paths) : this(paths.SettingsFile) { }

    public SettingsStore(string path)
    {
        _path = path;
        Current = Load();
    }

    private AppSettings Load()
    {
        if (!File.Exists(_path)) return new AppSettings();
        try
        {
            var json = File.ReadAllText(_path);
            return JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
        }
        catch (Exception ex) when (ex is JsonException or IOException or NotSupportedException)
        {
            // Corrupted settings must not prevent startup: keep a copy and fall back to defaults.
            Log.Warn("settings", "Settings file was unreadable; restored defaults and kept a .corrupt copy", ex);
            try { File.Copy(_path, _path + ".corrupt", overwrite: true); } catch { /* best effort */ }
            return new AppSettings();
        }
    }

    public void Save(string? area = null)
    {
        lock (_gate)
        {
            try
            {
                var tmp = _path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(Current, JsonOptions));
                File.Move(tmp, _path, overwrite: true);
            }
            catch (IOException ex)
            {
                Log.Error("settings", "Could not save settings", ex);
                throw;
            }
        }
        Changed?.Invoke(area);
    }

    public void Update(Action<AppSettings> change, string? area = null)
    {
        change(Current);
        Save(area);
    }

    public void ResetToDefaults()
    {
        var slot = Current.ActiveAccountSlot;
        Current = new AppSettings { ActiveAccountSlot = slot };
        Save();
    }
}
