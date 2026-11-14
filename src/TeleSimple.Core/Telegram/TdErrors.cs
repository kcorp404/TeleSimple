using System.Globalization;
using System.Text.RegularExpressions;
using TdLib;

namespace TeleSimple.Core.Telegram;

/// <summary>A failed TDLib request with a message suitable for showing to the user.</summary>
public sealed class TdRequestException(TdApi.Error error, string userMessage) : Exception(userMessage)
{
    public TdApi.Error Error { get; } = error;
    public int Code => Error.Code;
    public string RawMessage => Error.Message ?? "";
    /// <summary>Seconds to wait before retrying, for FLOOD_WAIT / 429 errors.</summary>
    public int? RetryAfterSeconds => TdErrors.RetryAfter(Error);
    public bool IsFloodWait => RetryAfterSeconds.HasValue;
    public bool IsNotFound => Code == 404;
}

public static partial class TdErrors
{
    /// <summary>Error code used by non-Telegram engines; the message is already human text.</summary>
    public const int ExternalCode = 599;

    public static TdRequestException External(string message, int code = ExternalCode) =>
        new(new TdApi.Error { Code = code, Message = message }, message);

    public static TdRequestException Wrap(TdApi.Error error) => new(error, Describe(error));

    public static int? RetryAfter(TdApi.Error error)
    {
        var msg = error.Message ?? "";
        var m = RetryAfterPattern().Match(msg);
        if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var s)) return s;
        m = FloodWaitPattern().Match(msg);
        if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out s)) return s;
        return null;
    }

    [GeneratedRegex(@"retry after (\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex RetryAfterPattern();
    [GeneratedRegex(@"FLOOD_WAIT_(\d+)")]
    private static partial Regex FloodWaitPattern();

    public static string FormatWait(int seconds) => seconds switch
    {
        < 60 => $"{seconds} seconds",
        < 3600 => $"{(seconds + 59) / 60} minutes",
        _ => $"{(seconds + 3599) / 3600} hours",
    };

    /// <summary>Turns a TDLib error into short, human, actionable text.</summary>
    public static string Describe(TdApi.Error error)
    {
        var msg = error.Message ?? "";
        if (RetryAfter(error) is { } wait)
            return $"Too many attempts. Please try again in {FormatWait(wait)}.";

        if (error.Code == ExternalCode) return msg;

        return msg switch
        {
            "PHONE_NUMBER_INVALID" => "That phone number isn't valid. Include the country code, for example +44 7700 900123.",
            "PHONE_NUMBER_BANNED" => "This phone number is banned from Telegram.",
            "PHONE_NUMBER_FLOOD" => "This number has requested too many codes. Try again later.",
            "PHONE_CODE_INVALID" => "That code is incorrect. Check it and try again.",
            "PHONE_CODE_EMPTY" => "Enter the code you received.",
            "PHONE_CODE_EXPIRED" => "That code has expired. Request a new one.",
            "PHONE_NUMBER_UNOCCUPIED" => "There's no Telegram account for this number yet.",
            "PASSWORD_HASH_INVALID" => "Incorrect password.",
            "EMAIL_CODE_INVALID" => "That email code is incorrect.",
            "EMAIL_INVALID" or "EMAIL_ADDRESS_INVALID" => "That email address isn't valid.",
            "FIRSTNAME_INVALID" => "Please enter a valid first name.",
            "API_ID_INVALID" or "API_ID_PUBLISHED_FLOOD" =>
                "Telegram rejected the API ID / hash. Check the values from my.telegram.org in Settings → Advanced → API credentials.",
            "AUTH_KEY_UNREGISTERED" or "SESSION_REVOKED" or "AUTH_KEY_DUPLICATED" or "USER_DEACTIVATED" =>
                "This session is no longer valid. Please sign in again.",
            "CHAT_WRITE_FORBIDDEN" => "You can't send messages in this chat.",
            "CHAT_RESTRICTED" or "USER_BANNED_IN_CHANNEL" => "You're restricted from posting here.",
            "CHAT_ADMIN_REQUIRED" or "Not enough rights" => "You need administrator rights to do that.",
            "MESSAGE_TOO_LONG" => "The message is too long. Split it into several messages.",
            "MESSAGE_EMPTY" => "The message is empty.",
            "MESSAGE_NOT_MODIFIED" => "Nothing changed.",
            "MESSAGE_ID_INVALID" or "Message not found" => "That message no longer exists.",
            "MESSAGE_EDIT_TIME_EXPIRED" => "This message can no longer be edited.",
            "MESSAGE_DELETE_FORBIDDEN" => "You can't delete this message for everyone.",
            "USER_IS_BLOCKED" or "YOU_BLOCKED_USER" => "This user is blocked.",
            "USER_PRIVACY_RESTRICTED" => "This user's privacy settings don't allow that.",
            "CHANNEL_PRIVATE" or "CHAT_FORBIDDEN" => "This chat is private or you were removed from it.",
            "INVITE_HASH_EXPIRED" or "INVITE_HASH_INVALID" => "This invite link is invalid or has expired.",
            "USERNAME_NOT_OCCUPIED" or "USERNAME_INVALID" => "No one has that username.",
            "FILE_REFERENCE_EXPIRED" => "The file reference expired. Reopen the chat and try again.",
            "Request aborted" => "The request was cancelled because the connection was closed.",
            "Chat not found" => "That chat isn't available.",
            "Have no write access to the chat" => "You can't send messages in this chat.",
            "Wrong database encryption key" or "Wrong password" when error.Code == 401 =>
                "The local Telegram database could not be unlocked.",
            _ when error.Code == 401 => "You've been signed out. Please sign in again.",
            _ when error.Code == 406 => "", // TDLib: error must not be shown to the user
            _ when msg.StartsWith("Can't parse entities", StringComparison.Ordinal) => "The formatting in this message couldn't be parsed.",
            _ => $"Telegram error {error.Code}: {Humanize(msg)}",
        };
    }

    private static string Humanize(string msg) =>
        msg.Length > 0 && msg.All(c => char.IsUpper(c) || c == '_' || char.IsDigit(c))
            ? CultureInfo.InvariantCulture.TextInfo.ToTitleCase(msg.Replace('_', ' ').ToLowerInvariant())
            : msg;
}
