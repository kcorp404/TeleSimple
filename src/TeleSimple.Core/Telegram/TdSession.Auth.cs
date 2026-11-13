using TdLib;

namespace TeleSimple.Core.Telegram;

public sealed partial class TdSession
{
    public static string NormalizePhone(string phone)
    {
        var digits = new string(phone.Where(c => char.IsDigit(c)).ToArray());
        return digits.Length == 0 ? "" : "+" + digits;
    }

    public Task SubmitPhoneNumberAsync(string phone) =>
        SendAsync(new TdApi.SetAuthenticationPhoneNumber
        {
            PhoneNumber = NormalizePhone(phone),
            Settings = new TdApi.PhoneNumberAuthenticationSettings
            {
                AllowFlashCall = false,
                AllowMissedCall = false,
                IsCurrentPhoneNumber = false,
                AuthenticationTokens = [],
            },
        });

    public Task RequestQrCodeAsync() => SendAsync(new TdApi.RequestQrCodeAuthentication { OtherUserIds = [] });

    public Task SubmitCodeAsync(string code) =>
        SendAsync(new TdApi.CheckAuthenticationCode { Code = new string(code.Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray()) });

    public Task ResendCodeAsync() =>
        SendAsync(new TdApi.ResendAuthenticationCode { Reason = new TdApi.ResendCodeReason.ResendCodeReasonUserRequest() });

    public Task SubmitPasswordAsync(string password) =>
        SendAsync(new TdApi.CheckAuthenticationPassword { Password = password });

    public Task RequestPasswordRecoveryAsync() => SendAsync(new TdApi.RequestAuthenticationPasswordRecovery());

    public Task SubmitPasswordRecoveryCodeAsync(string code) =>
        SendAsync(new TdApi.CheckAuthenticationPasswordRecoveryCode { RecoveryCode = code.Trim() });

    public Task SubmitEmailAddressAsync(string email) =>
        SendAsync(new TdApi.SetAuthenticationEmailAddress { EmailAddress = email.Trim() });

    public Task SubmitEmailCodeAsync(string code) =>
        SendAsync(new TdApi.CheckAuthenticationEmailCode
        {
            Code = new TdApi.EmailAddressAuthentication.EmailAddressAuthenticationCode { Code = code.Trim() },
        });

    public Task RegisterAsync(string firstName, string lastName) =>
        SendAsync(new TdApi.RegisterUser { FirstName = firstName.Trim(), LastName = lastName.Trim(), DisableNotification = false });

    public Task LogOutAsync() => SendAsync(new TdApi.LogOut());
}
