using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows.Threading;
using TeleSimple.Core.Diagnostics;

namespace TeleSimple.Services;

/// <summary>
/// Local passcode lock (like Telegram Desktop's): hides the app behind a passcode on start,
/// on Ctrl+L and after a period without input. The passcode is stored only as a salted
/// PBKDF2-SHA256 hash; while locked, notifications never show names or message text.
/// </summary>
public static class AppLock
{
    private const int Iterations = 210_000;
    private static DispatcherTimer? _idleTimer;

    public static bool IsLocked { get; private set; }
    public static bool IsEnabled => !string.IsNullOrEmpty(AppHost.Current.Settings.Current.PasscodeHash);
    public static event Action<bool>? LockChanged;

    public static void Initialize()
    {
        if (IsEnabled) Lock();
        _idleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _idleTimer.Tick += (_, _) => CheckIdle();
        _idleTimer.Start();
    }

    public static void Lock()
    {
        if (!IsEnabled || IsLocked) return;
        IsLocked = true;
        Log.Info("lock", "Locked");
        LockChanged?.Invoke(true);
    }

    public static bool TryUnlock(string passcode)
    {
        if (!IsLocked) return true;
        if (!Verify(passcode)) return false;
        IsLocked = false;
        Log.Info("lock", "Unlocked");
        LockChanged?.Invoke(false);
        return true;
    }

    public static void SetPasscode(string? passcode)
    {
        var s = AppHost.Current.Settings;
        if (string.IsNullOrEmpty(passcode))
        {
            s.Current.PasscodeHash = null;
            s.Current.PasscodeSalt = null;
        }
        else
        {
            var salt = RandomNumberGenerator.GetBytes(16);
            s.Current.PasscodeSalt = Convert.ToBase64String(salt);
            s.Current.PasscodeHash = Convert.ToBase64String(Hash(passcode, salt));
        }
        s.Save("lock");
    }

    public static bool Verify(string passcode)
    {
        var s = AppHost.Current.Settings.Current;
        if (string.IsNullOrEmpty(s.PasscodeHash) || string.IsNullOrEmpty(s.PasscodeSalt)) return true;
        try
        {
            var expected = Convert.FromBase64String(s.PasscodeHash);
            return CryptographicOperations.FixedTimeEquals(expected, Hash(passcode, Convert.FromBase64String(s.PasscodeSalt)));
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static byte[] Hash(string passcode, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(passcode, salt, Iterations, HashAlgorithmName.SHA256, 32);

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }

    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LASTINPUTINFO info);

    private static void CheckIdle()
    {
        var minutes = AppHost.Current.Settings.Current.AutoLockMinutes;
        if (!IsEnabled || IsLocked || minutes <= 0) return;
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info)) return;
        var idleMs = unchecked((uint)Environment.TickCount - info.dwTime);
        if (idleMs >= minutes * 60_000L) Lock();
    }
}
