using System.Security.Cryptography;
using System.Text;

namespace TeleSimple.Core.Storage;

/// <summary>
/// Protects small secrets at rest. On Windows: DPAPI (current-user scope), with an extra
/// application-specific entropy so other apps using DPAPI can't trivially unprotect them.
/// Elsewhere (the cross-platform core on macOS/Linux, e.g. in CI): AES-256-GCM with a per-user
/// master key kept in a file only the user can read. That is only as strong as the file
/// permissions; a native macOS front end should keep the master key in the Keychain instead.
/// </summary>
public static class SecretStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("TeleSimple/secret-store/v1");
    private static readonly byte[] Magic = "TSK1"u8.ToArray();
    private static readonly object MasterGate = new();
    private static byte[]? _master;

    public static void WriteBytes(string path, byte[] secret)
    {
        var protectedBytes = Protect(secret);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, protectedBytes);
        RestrictToOwner(tmp);
        File.Move(tmp, path, overwrite: true);
    }

    public static byte[]? ReadBytes(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            return Unprotect(File.ReadAllBytes(path));
        }
        catch (CryptographicException)
        {
            // Copied from another user/machine or corrupted: treat as absent.
            return null;
        }
    }

    public static void WriteString(string path, string secret) => WriteBytes(path, Encoding.UTF8.GetBytes(secret));

    public static string? ReadString(string path)
    {
        var bytes = ReadBytes(path);
        return bytes == null ? null : Encoding.UTF8.GetString(bytes);
    }

    /// <summary>Returns the stored key, creating a new random one when absent.</summary>
    public static byte[] GetOrCreateKey(string path, int length = 32)
    {
        var existing = ReadBytes(path);
        if (existing is { Length: > 0 }) return existing;
        var key = RandomNumberGenerator.GetBytes(length);
        WriteBytes(path, key);
        return key;
    }

    // ---------------------------------------------------------------- platform protection

    private static byte[] Protect(byte[] secret)
    {
        if (OperatingSystem.IsWindows()) return ProtectedData.Protect(secret, Entropy, DataProtectionScope.CurrentUser);
        var blob = new byte[Magic.Length + 12 + 16 + secret.Length];
        Magic.CopyTo(blob, 0);
        var nonce = blob.AsSpan(Magic.Length, 12);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(MasterKey(), 16);
        aes.Encrypt(nonce, secret, blob.AsSpan(Magic.Length + 28), blob.AsSpan(Magic.Length + 12, 16), Entropy);
        return blob;
    }

    private static byte[] Unprotect(byte[] data)
    {
        if (OperatingSystem.IsWindows()) return ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser);
        if (data.Length < Magic.Length + 28 || !data.AsSpan(0, Magic.Length).SequenceEqual(Magic))
            throw new CryptographicException("not a TeleSimple secret");
        var plain = new byte[data.Length - Magic.Length - 28];
        using var aes = new AesGcm(MasterKey(), 16);
        aes.Decrypt(data.AsSpan(Magic.Length, 12), data.AsSpan(Magic.Length + 28), data.AsSpan(Magic.Length + 12, 16), plain, Entropy);
        return plain;
    }

    /// <summary>Per-user master key for non-Windows platforms (owner-only file).</summary>
    private static byte[] MasterKey()
    {
        lock (MasterGate)
        {
            if (_master != null) return _master;
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create), "TeleSimple");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "master.key");
            if (File.Exists(file) && File.ReadAllBytes(file) is { Length: 32 } existing) return _master = existing;
            var key = RandomNumberGenerator.GetBytes(32);
            var tmp = file + ".tmp";
            File.WriteAllBytes(tmp, key);
            RestrictToOwner(tmp);
            File.Move(tmp, file, overwrite: true);
            return _master = key;
        }
    }

    private static void RestrictToOwner(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { }
    }
}
