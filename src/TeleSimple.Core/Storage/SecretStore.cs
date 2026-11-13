using System.Security.Cryptography;
using System.Text;

namespace TeleSimple.Core.Storage;

/// <summary>
/// Protects small secrets at rest with Windows DPAPI (current-user scope), with an extra
/// application-specific entropy so other apps using DPAPI can't trivially unprotect them.
/// </summary>
public static class SecretStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("TeleSimple/secret-store/v1");

    public static void WriteBytes(string path, byte[] secret)
    {
        var protectedBytes = ProtectedData.Protect(secret, Entropy, DataProtectionScope.CurrentUser);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, protectedBytes);
        File.Move(tmp, path, overwrite: true);
    }

    public static byte[]? ReadBytes(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            return ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser);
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
}
