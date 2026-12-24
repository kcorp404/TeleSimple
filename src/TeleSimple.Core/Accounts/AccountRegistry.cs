using System.Text.Json;
using TeleSimple.Core.Diagnostics;
using TeleSimple.Core.Storage;

namespace TeleSimple.Core.Accounts;

/// <summary>The messaging network an account slot belongs to.</summary>
public enum Platform { Telegram, WhatsApp, Signal }

public sealed class AccountInfo
{
    public int Slot { get; set; }
    /// <summary>Older accounts.json files have no platform field and are Telegram.</summary>
    public Platform Platform { get; set; } = Platform.Telegram;
    public long UserId { get; set; }
    public string DisplayName { get; set; } = "";
    public bool IsAuthorized { get; set; }
}

/// <summary>
/// Tracks the numbered account slots (each one an independent TDLib database).
/// Display names are cached here only so the account switcher can render without
/// connecting every account.
/// </summary>
public sealed class AccountRegistry
{
    private const int MaxTelegramAccounts = 4;
    private readonly AppPaths _paths;
    private readonly List<AccountInfo> _accounts;

    public AccountRegistry(AppPaths paths)
    {
        _paths = paths;
        _accounts = Load();
        if (_accounts.Count == 0) _accounts.Add(new AccountInfo { Slot = 0 });
    }

    public IReadOnlyList<AccountInfo> Accounts => _accounts;

    public AccountInfo Get(int slot) => _accounts.FirstOrDefault(a => a.Slot == slot) ?? _accounts[0];

    private void CheckAccountLimit(Platform platform)
    {
        if (platform == Platform.Telegram && _accounts.Count(a => a.Platform == Platform.Telegram) >= MaxTelegramAccounts)
            throw new InvalidOperationException($"You can have up to {MaxTelegramAccounts} Telegram accounts in TeleSimple.");
    }

    public AccountInfo AddSlot(Platform platform = Platform.Telegram)
    {
        CheckAccountLimit(platform);
        var usedSlots = _accounts.Select(a => a.Slot).ToHashSet();
        var slot = 0;
        while (usedSlots.Contains(slot)) slot++;
        var info = new AccountInfo { Slot = slot, Platform = platform };
        _accounts.Add(info);
        Save();
        return info;
    }

    /// <summary>Sets the platform of a slot that has never been signed in (first-run choice).</summary>
    public void SetPlatform(int slot, Platform platform)
    {
        var a = Get(slot);
        if (a.Platform == platform) return;
        CheckAccountLimit(platform);
        a.Platform = platform;
        Save();
    }

    public void Update(int slot, long userId, string displayName, bool authorized)
    {
        var a = Get(slot);
        a.UserId = userId;
        a.DisplayName = displayName;
        a.IsAuthorized = authorized;
        Save();
    }

    /// <summary>Removes a slot and deletes its local data (used after logout).</summary>
    public void Remove(int slot)
    {
        var platform = Get(slot).Platform;
        _accounts.RemoveAll(a => a.Slot == slot);
        if (_accounts.Count == 0) _accounts.Add(new AccountInfo { Slot = 0, Platform = platform });
        Save();
        try
        {
            var dir = _paths.AccountDirectory(slot);
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch (IOException ex)
        {
            Log.Warn("accounts", $"Could not delete data for slot {slot}", ex);
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    private List<AccountInfo> Load()
    {
        try
        {
            if (File.Exists(_paths.AccountsFile))
                return JsonSerializer.Deserialize<List<AccountInfo>>(File.ReadAllText(_paths.AccountsFile), JsonOptions) ?? [];
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            Log.Warn("accounts", "accounts.json unreadable; rebuilding from account folders", ex);
        }
        // Recover from folders on disk.
        var list = new List<AccountInfo>();
        if (Directory.Exists(_paths.AccountsDirectory))
            foreach (var d in Directory.EnumerateDirectories(_paths.AccountsDirectory))
                if (int.TryParse(Path.GetFileName(d), out var slot))
                    list.Add(new AccountInfo
                    {
                        Slot = slot,
                        Platform = Directory.Exists(Path.Combine(d, "signal-data")) ? Platform.Signal
                            : File.Exists(Path.Combine(d, "whatsapp.db")) ? Platform.WhatsApp : Platform.Telegram,
                    });
        return list;
    }

    private void Save()
    {
        var tmp = _paths.AccountsFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_accounts, JsonOptions));
        File.Move(tmp, _paths.AccountsFile, overwrite: true);
    }
}
