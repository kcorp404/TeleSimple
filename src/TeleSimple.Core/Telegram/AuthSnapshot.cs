using TdLib;

namespace TeleSimple.Core.Telegram;

public enum AuthStage
{
    Initializing,
    WaitPhoneNumber,
    WaitOtherDeviceConfirmation,
    WaitCode,
    WaitEmailAddress,
    WaitEmailCode,
    WaitPassword,
    WaitRegistration,
    WaitPremiumPurchase,
    Ready,
    LoggingOut,
    Closing,
    Closed,
    Failed,
}

/// <summary>Immutable view of TDLib's authorization state, safe to hand to the UI.</summary>
public sealed record AuthSnapshot(AuthStage Stage)
{
    public string? PhoneNumber { get; init; }
    public string? CodeDeliveryDescription { get; init; }
    public int CodeLength { get; init; }
    public bool CanResendCode { get; init; }
    public int ResendTimeoutSeconds { get; init; }
    public string? PasswordHint { get; init; }
    public bool HasRecoveryEmail { get; init; }
    public string? RecoveryEmailPattern { get; init; }
    public string? QrLink { get; init; }
    /// <summary>WhatsApp "link with phone number" code to type on the phone.</summary>
    public string? PairCode { get; init; }
    public string? TermsOfService { get; init; }
    public string? EmailPattern { get; init; }
    public string? FailureMessage { get; init; }

    public static AuthSnapshot From(TdApi.AuthorizationState state) => state switch
    {
        TdApi.AuthorizationState.AuthorizationStateWaitTdlibParameters => new(AuthStage.Initializing),
        TdApi.AuthorizationState.AuthorizationStateWaitPhoneNumber => new(AuthStage.WaitPhoneNumber),
        TdApi.AuthorizationState.AuthorizationStateWaitOtherDeviceConfirmation q => new(AuthStage.WaitOtherDeviceConfirmation) { QrLink = q.Link },
        TdApi.AuthorizationState.AuthorizationStateWaitCode c => new(AuthStage.WaitCode)
        {
            PhoneNumber = c.CodeInfo?.PhoneNumber,
            CodeDeliveryDescription = DescribeCodeType(c.CodeInfo?.Type),
            CodeLength = CodeLengthOf(c.CodeInfo?.Type),
            CanResendCode = c.CodeInfo?.NextType != null,
            ResendTimeoutSeconds = c.CodeInfo?.Timeout ?? 0,
        },
        TdApi.AuthorizationState.AuthorizationStateWaitEmailAddress => new(AuthStage.WaitEmailAddress),
        TdApi.AuthorizationState.AuthorizationStateWaitEmailCode e => new(AuthStage.WaitEmailCode)
        {
            EmailPattern = e.CodeInfo?.EmailAddressPattern,
            CodeLength = e.CodeInfo?.Length ?? 0,
        },
        TdApi.AuthorizationState.AuthorizationStateWaitPassword p => new(AuthStage.WaitPassword)
        {
            PasswordHint = string.IsNullOrWhiteSpace(p.PasswordHint) ? null : p.PasswordHint,
            HasRecoveryEmail = p.HasRecoveryEmailAddress,
            RecoveryEmailPattern = p.RecoveryEmailAddressPattern,
        },
        TdApi.AuthorizationState.AuthorizationStateWaitRegistration r => new(AuthStage.WaitRegistration) { TermsOfService = r.TermsOfService?.Text?.Text },
        TdApi.AuthorizationState.AuthorizationStateWaitPremiumPurchase => new(AuthStage.WaitPremiumPurchase),
        TdApi.AuthorizationState.AuthorizationStateReady => new(AuthStage.Ready),
        TdApi.AuthorizationState.AuthorizationStateLoggingOut => new(AuthStage.LoggingOut),
        TdApi.AuthorizationState.AuthorizationStateClosing => new(AuthStage.Closing),
        TdApi.AuthorizationState.AuthorizationStateClosed => new(AuthStage.Closed),
        _ => new(AuthStage.Failed) { FailureMessage = $"Unsupported authorization state {state.GetType().Name}." },
    };

    public static string DescribeCodeType(TdApi.AuthenticationCodeType? type) => type switch
    {
        TdApi.AuthenticationCodeType.AuthenticationCodeTypeTelegramMessage => "We've sent the code to the Telegram app on your other device.",
        TdApi.AuthenticationCodeType.AuthenticationCodeTypeSms => "We've sent you a code by SMS.",
        TdApi.AuthenticationCodeType.AuthenticationCodeTypeSmsWord w => $"We've sent you an SMS with a word starting with \"{w.FirstLetter}\".",
        TdApi.AuthenticationCodeType.AuthenticationCodeTypeSmsPhrase p => $"We've sent you an SMS with a phrase starting with \"{p.FirstWord}\".",
        TdApi.AuthenticationCodeType.AuthenticationCodeTypeCall => "Telegram will call you and dictate the code.",
        TdApi.AuthenticationCodeType.AuthenticationCodeTypeFlashCall => "Telegram will place a flash call; enter the calling number.",
        TdApi.AuthenticationCodeType.AuthenticationCodeTypeMissedCall m => $"Telegram will place a missed call; enter the last digits of the number starting {m.PhoneNumberPrefix}.",
        TdApi.AuthenticationCodeType.AuthenticationCodeTypeFragment f => $"Get the code from Fragment: {f.Url}",
        _ => "Enter the code you received.",
    };

    private static int CodeLengthOf(TdApi.AuthenticationCodeType? type) => type switch
    {
        TdApi.AuthenticationCodeType.AuthenticationCodeTypeTelegramMessage t => t.Length,
        TdApi.AuthenticationCodeType.AuthenticationCodeTypeSms s => s.Length,
        TdApi.AuthenticationCodeType.AuthenticationCodeTypeCall c => c.Length,
        TdApi.AuthenticationCodeType.AuthenticationCodeTypeMissedCall m => m.Length,
        TdApi.AuthenticationCodeType.AuthenticationCodeTypeFragment f => f.Length,
        _ => 0,
    };
}
