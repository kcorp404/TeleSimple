using System.Globalization;
using System.Text.RegularExpressions;

namespace TeleSimple.Core.Storage;

/// <summary>
/// Telegram API application credentials (from https://my.telegram.org). TeleSimple ships with
/// none: the user provides their own on first launch, or via TELESIMPLE_API_ID /
/// TELESIMPLE_API_HASH. Stored DPAPI-protected, never logged.
/// </summary>
public sealed partial record ApiCredentials(int ApiId, string ApiHash)
{
    public static bool TryCreate(string? apiId, string? apiHash, out ApiCredentials? credentials, out string? error)
    {
        credentials = null;
        error = null;
        apiId = apiId?.Trim();
        apiHash = apiHash?.Trim();
        if (!int.TryParse(apiId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
        {
            error = "API ID must be a positive number.";
            return false;
        }
        if (string.IsNullOrEmpty(apiHash) || !HashPattern().IsMatch(apiHash))
        {
            error = "API hash must be the 32-character hexadecimal value shown on my.telegram.org.";
            return false;
        }
        credentials = new ApiCredentials(id, apiHash.ToLowerInvariant());
        return true;
    }

    [GeneratedRegex("^[0-9a-fA-F]{32}$")]
    private static partial Regex HashPattern();

    public override string ToString() => $"ApiCredentials(id={ApiId}, hash=[redacted])";
}

public sealed class ApiCredentialStore(AppPaths paths)
{
    public ApiCredentials? Load()
    {
        if (ApiCredentials.TryCreate(Environment.GetEnvironmentVariable("TELESIMPLE_API_ID"),
                Environment.GetEnvironmentVariable("TELESIMPLE_API_HASH"), out var env, out _))
            return env;

        var raw = SecretStore.ReadString(paths.ApiCredentialsFile);
        if (raw == null) return null;
        var parts = raw.Split('\n');
        return parts.Length == 2 && ApiCredentials.TryCreate(parts[0], parts[1], out var c, out _) ? c : null;
    }

    public void Save(ApiCredentials credentials) =>
        SecretStore.WriteString(paths.ApiCredentialsFile, $"{credentials.ApiId.ToString(CultureInfo.InvariantCulture)}\n{credentials.ApiHash}");

    public void Clear()
    {
        if (File.Exists(paths.ApiCredentialsFile)) File.Delete(paths.ApiCredentialsFile);
    }
}
