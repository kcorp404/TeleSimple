namespace TeleSimple.Core.Storage;

/// <summary>
/// Resolves every on-disk location used by TeleSimple. All per-user data lives under
/// %LOCALAPPDATA%\TeleSimple unless TELESIMPLE_HOME overrides it (used by tests and
/// portable installs).
/// </summary>
public sealed class AppPaths
{
    public string Root { get; }
    public string LogsDirectory => Path.Combine(Root, "logs");
    public string AccountsDirectory => Path.Combine(Root, "accounts");
    public string SettingsFile => Path.Combine(Root, "settings.json");
    public string AccountsFile => Path.Combine(Root, "accounts.json");
    public string ApiCredentialsFile => Path.Combine(Root, "api.bin");
    public string TempDirectory => Path.Combine(Root, "temp");
    /// <summary>Optional colour emoji font for this PC; TeleSimple uses the Windows font without it.</summary>
    public string EmojiFontFile =>
        Environment.GetEnvironmentVariable("TELESIMPLE_EMOJI_FONT") is { Length: > 0 } custom
            ? custom : Path.Combine(Root, "fonts", "AppleColorEmoji-Windows.ttf");

    public AppPaths(string? root = null)
    {
        root ??= Environment.GetEnvironmentVariable("TELESIMPLE_HOME");
        if (string.IsNullOrWhiteSpace(root))
        {
            // Portable mode: a "portable.txt" marker next to the executable keeps data beside it.
            var exeDir = AppContext.BaseDirectory;
            root = File.Exists(Path.Combine(exeDir, "portable.txt"))
                ? Path.Combine(exeDir, "UserData")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TeleSimple");
        }
        Root = Path.GetFullPath(root);
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(AccountsDirectory);
        Directory.CreateDirectory(TempDirectory);
    }

    public string AccountDirectory(int slot) => Path.Combine(AccountsDirectory, slot.ToString(System.Globalization.CultureInfo.InvariantCulture));
    public string AccountDatabaseDirectory(int slot) => Path.Combine(AccountDirectory(slot), "db");
    public string AccountFilesDirectory(int slot) => Path.Combine(AccountDirectory(slot), "files");
    public string AccountKeyFile(int slot) => Path.Combine(AccountDirectory(slot), "dbkey.bin");
    /// <summary>whatsapp-rust's Signal/session store for a WhatsApp slot.</summary>
    public string WhatsAppSessionFile(int slot) => Path.Combine(AccountDirectory(slot), "whatsapp.db");
    /// <summary>TeleSimple's own local message history for a WhatsApp slot (WhatsApp keeps no server history).</summary>
    public string WhatsAppDataDirectory(int slot) => Path.Combine(AccountDirectory(slot), "wa");
    /// <summary>signal-cli's data directory (keys, contacts, attachments) for a Signal slot.</summary>
    public string SignalDataDirectory(int slot) => Path.Combine(AccountDirectory(slot), "signal-data");
    /// <summary>Downloaded Signal runtime (Java + signal-cli), shared by all Signal accounts.</summary>
    public string SignalRuntimeDirectory => Path.Combine(Root, "signal-runtime");

    public static string DefaultDownloadsDirectory
    {
        get
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(profile, "Downloads", "TeleSimple");
        }
    }
}
