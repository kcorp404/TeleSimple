using System.Text.Json;
using TeleSimple.Core.Diagnostics;
using TeleSimple.Core.Storage;

namespace TeleSimple.Core.Accounts;

public sealed class AccountInfo
{
    public int Slot { get; set; }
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
    public const int MaxAccounts = 4; // matches Telegram's own multi-account limit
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

    public AccountInfo AddSlot()
    {
        if (_accounts.Count >= MaxAccounts)
            throw new InvalidOperationException($"TeleSimple supports up to {MaxAccounts} accounts.");
        var slot = Enumerable.Range(0, 64).First(i => _accounts.All(a => a.Slot != i));
        var info = new AccountInfo { Slot = slot };
        _accounts.Add(info);
        Save();
        return info;
    }

    public void Update(int slot, long userId, string displayName, bool authorized)
    {
        var a = Get(slot);
        a.UserId = userId;
        a.DisplayName = displayName;
        a.IsAuthorized = authorized;
        Save();
    }

    /// <summary>Removes a slot and deletes its local TDLib data (used after logout).</summary>
    public void Remove(int slot)
    {
        _accounts.RemoveAll(a => a.Slot == slot);
        if (_accounts.Count == 0) _accounts.Add(new AccountInfo { Slot = 0 });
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

    private List<AccountInfo> Load()
    {
        try
        {
            if (File.Exists(_paths.AccountsFile))
                return JsonSerializer.Deserialize<List<AccountInfo>>(File.ReadAllText(_paths.AccountsFile)) ?? [];
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            Log.Warn("accounts", "accounts.json unreadable; rebuilding from account folders", ex);
        }
        // Recover from folders on disk.
        var list = new List<AccountInfo>();
        if (Directory.Exists(_paths.AccountsDirectory))
            foreach (var d in Directory.EnumerateDirectories(_paths.AccountsDirectory))
                if (int.TryParse(Path.GetFileName(d), out var slot)) list.Add(new AccountInfo { Slot = slot });
        return list;
    }

    private void Save()
    {
        var tmp = _paths.AccountsFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_accounts, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, _paths.AccountsFile, overwrite: true);
    }
}
