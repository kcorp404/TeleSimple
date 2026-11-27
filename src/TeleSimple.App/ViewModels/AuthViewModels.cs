using System.Diagnostics;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QRCoder;
using TeleSimple.Core.Storage;
using TeleSimple.Core.Telegram;
using TeleSimple.Services;

namespace TeleSimple.ViewModels;

/// <summary>First-run screen: the user supplies their own Telegram API credentials.</summary>
public sealed partial class SetupViewModel(bool allowCancel) : ObservableObject
{
    [ObservableProperty] private string _apiId = "";
    [ObservableProperty] private string _apiHash = "";
    [ObservableProperty] private string? _error;
    [ObservableProperty] private bool _busy;
    public bool AllowCancel { get; } = allowCancel;

    [RelayCommand]
    private static void OpenMyTelegram() =>
        Process.Start(new ProcessStartInfo("https://my.telegram.org/apps") { UseShellExecute = true });

    [RelayCommand]
    private async Task Continue()
    {
        if (!ApiCredentials.TryCreate(ApiId, ApiHash, out var creds, out var error))
        {
            Error = error;
            return;
        }
        Error = null;
        Busy = true;
        try
        {
            await AppHost.Current.SaveCredentialsAndStartAsync(creds!);
        }
        finally
        {
            Busy = false;
        }
    }

    [RelayCommand]
    private async Task Cancel() => await AppHost.Current.CancelSetupAsync();
}

public enum AuthStep { Phone, Qr, Code, PairCode, Password, PasswordRecovery, Registration, Email, EmailCode, Unsupported }

/// <summary>
/// Drives the sign-in flow strictly from the session's authorization state. Telegram uses phone
/// + code (or QR); WhatsApp links as a companion device by QR or by an 8-character pairing code.
/// </summary>
public sealed partial class AuthViewModel : ObservableObject
{
    private readonly TdSession _session;


    [ObservableProperty] private AuthStep _step = AuthStep.Phone;
    [ObservableProperty] private string _phone = "";
    [ObservableProperty] private string _code = "";
    [ObservableProperty] private string _password = "";
    [ObservableProperty] private string _recoveryCode = "";
    [ObservableProperty] private string _newPassword = "";
    [ObservableProperty] private string _firstName = "";
    [ObservableProperty] private string _lastName = "";
    [ObservableProperty] private string _email = "";
    [ObservableProperty] private string _emailCode = "";
    [ObservableProperty] private string? _error;
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private ImageSource? _qrImage;
    [ObservableProperty] private string _codeHint = "";
    [ObservableProperty] private string _codeTarget = "";
    [ObservableProperty] private bool _canResend;
    [ObservableProperty] private string? _passwordHint;
    [ObservableProperty] private string? _recoveryPattern;
    [ObservableProperty] private bool _hasRecoveryEmail;
    [ObservableProperty] private string? _terms;
    [ObservableProperty] private string? _emailPattern;
    [ObservableProperty] private string _unsupportedText = "";
    [ObservableProperty] private string _pairCode = "";

    public bool IsAdditionalAccount => AppHost.Current.Accounts.Accounts.Count > 1;
    public bool IsLinkedDevice => _session.IsLinkedDevice;
    public bool ShowCredentialsLink => !IsLinkedDevice;
    private bool IsSignal => _session.IsSignal;
    /// <summary>Signal links by QR code only.</summary>
    public bool CanUsePhone => !IsSignal;

    public string PhoneHeading => IsLinkedDevice ? "Link with phone number" : "Sign in to Telegram";
    public string PhoneHint => IsLinkedDevice
        ? "Enter the phone number of your WhatsApp account, with the country code. You'll get a code to type on your phone."
        : "Enter your phone number with the country code.";
    public string PhoneSubmitText => IsLinkedDevice ? "Get code" : "Continue";
    public string UseQrText => IsLinkedDevice ? "Link with QR code instead" : "Log in by QR code instead";
    public string QrHeading => IsLinkedDevice ? $"Link {_session.PlatformName}" : "Scan to sign in";
    public string QrHint => IsSignal
        ? "On your phone, open Signal → Settings → Linked devices → Link new device, then point the camera at this code. A new code appears if this one expires. Older messages stay on your phone; new ones show up here."
        : IsLinkedDevice
        ? "On your phone, open WhatsApp → Settings → Linked devices → Link a device, then point the camera at this code. Your phone needs to stay online for the first sync."
        : "On your phone, open Telegram → Settings → Devices → Link Desktop Device, then point the camera at this code.";
    public string UsePhoneText => IsLinkedDevice ? "Link with phone number instead" : "Log in with phone number instead";
    public string Disclaimer => IsSignal
        ? "TeleSimple links to Signal through signal-cli, an independent open-source client (GPL-3.0). It isn't affiliated with Signal or the Signal Technology Foundation. Use at your own risk."
        : IsLinkedDevice
        ? "TeleSimple links to WhatsApp as a companion device, like WhatsApp Web. It isn't affiliated with WhatsApp or Meta."
        : "TeleSimple is an unofficial client built on Telegram's open TDLib library. It is not developed or endorsed by Telegram.";

    public AuthViewModel(TdSession session)
    {
        _session = session;
        if (session.IsLinkedDevice) Step = AuthStep.Qr;
        else _ = PrefillCountryCodeAsync();
    }

    private async Task PrefillCountryCodeAsync()
    {
        try
        {
            var code = await _session.SendAsync(new TdLib.TdApi.GetCountryCode());
            if (string.IsNullOrEmpty(Phone) && !string.IsNullOrEmpty(code.Text_))
            {
                var countries = await _session.SendAsync(new TdLib.TdApi.GetCountries());
                var c = countries.Countries_?.FirstOrDefault(x => x.CountryCode == code.Text_);
                if (c?.CallingCodes is { Length: > 0 } cc) AppHost.Current.Post(() => { if (string.IsNullOrEmpty(Phone)) Phone = "+" + cc[0] + " "; });
            }
        }
        catch (TdRequestException)
        {
            // Offline or unavailable: the user simply types the full number.
        }
    }

    public void Apply(AuthSnapshot s)
    {
        Busy = false;
        switch (s.Stage)
        {
            case AuthStage.WaitPhoneNumber:
                if (Step != AuthStep.Qr) Step = AuthStep.Phone;
                break;
            case AuthStage.WaitOtherDeviceConfirmation:
                // WhatsApp rotates its QR every ~20 s; don't pull the user off the phone-number path.
                if (!(IsLinkedDevice && Step is AuthStep.Phone or AuthStep.PairCode)) Step = AuthStep.Qr;
                QrImage = RenderQr(s.QrLink);
                if (s.FailureMessage != null) Error = s.FailureMessage;
                break;
            case AuthStage.WaitCode when s.PairCode != null:
                Step = AuthStep.PairCode;
                PairCode = s.PairCode.Length == 8 ? s.PairCode[..4] + "-" + s.PairCode[4..] : s.PairCode;
                CodeTarget = (s.PhoneNumber ?? Phone).Trim().TrimStart('+');
                break;
            case AuthStage.WaitCode:

                Step = AuthStep.Code;
                Code = "";
                CodeHint = s.CodeDeliveryDescription ?? "";
                CodeTarget = (s.PhoneNumber ?? Phone).Trim().TrimStart('+');
                CanResend = s.CanResendCode;
                break;
            case AuthStage.WaitPassword:
                Step = AuthStep.Password;
                PasswordHint = s.PasswordHint;
                HasRecoveryEmail = s.HasRecoveryEmail;
                RecoveryPattern = s.RecoveryEmailPattern;
                break;
            case AuthStage.WaitRegistration:
                Step = AuthStep.Registration;
                Terms = s.TermsOfService;
                break;
            case AuthStage.WaitEmailAddress:
                Step = AuthStep.Email;
                break;
            case AuthStage.WaitEmailCode:
                Step = AuthStep.EmailCode;
                EmailPattern = s.EmailPattern;
                break;
            case AuthStage.WaitPremiumPurchase:
                Step = AuthStep.Unsupported;
                UnsupportedText = "Telegram requires a Premium purchase to sign in with this number from this region. Purchases aren't supported in TeleSimple; sign in once from an official app, then try again.";
                break;
        }
    }

    private static ImageSource? RenderQr(string? link)
    {
        if (string.IsNullOrEmpty(link)) return null;
        using var gen = new QRCodeGenerator();
        using var data = gen.CreateQrCode(link, QRCodeGenerator.ECCLevel.M);
        var dark = AppHost.Current.Theme.IsDark;
        var png = new PngByteQRCode(data).GetGraphic(10,
            dark ? [236, 236, 233, 255] : [24, 25, 27, 255],
            dark ? [21, 22, 25, 255] : [255, 255, 255, 255], drawQuietZones: true);
        return ImageCache.FromBytes(png);
    }

    private async Task Run(Func<Task> action)
    {
        Error = null;
        Busy = true;
        try
        {
            await action();
            // Busy is cleared when TDLib reports the next authorization state.
        }
        catch (TdRequestException ex)
        {
            Busy = false;
            Error = ex.Message;
        }
    }

    [RelayCommand]
    private Task SubmitPhone()
    {
        if (TdSession.NormalizePhone(Phone).Length < 6)
        {
            Error = "Enter your phone number in international format, including the country code.";
            return Task.CompletedTask;
        }

        return Run(() => _session.SubmitPhoneNumberAsync(Phone));
    }

    [RelayCommand]
    private Task UseQr() => Run(async () =>
    {
        Step = AuthStep.Qr;
        await _session.RequestQrCodeAsync();
        if (IsLinkedDevice) Busy = false;
    });

    [RelayCommand]
    private void UsePhone()
    {

        Error = null;
        Busy = false;
        Step = AuthStep.Phone;
    }

    [RelayCommand]
    private Task SubmitCode()
    {
        if (string.IsNullOrWhiteSpace(Code)) { Error = "Enter the code you received."; return Task.CompletedTask; }
        return Run(() => _session.SubmitCodeAsync(Code));
    }

    partial void OnCodeChanged(string value)
    {
        // Submit automatically once the expected number of digits is typed (as official apps do).
        var digits = value.Count(char.IsDigit);
        if (Step == AuthStep.Code && !Busy && digits >= 5 && digits == value.Trim().Length && digits <= 6 && _session.Auth.CodeLength == digits)
            SubmitCodeCommand.Execute(null);
    }

    [RelayCommand] private Task Resend() => Run(_session.ResendCodeAsync);

    [RelayCommand]
    private Task SubmitPassword()
    {
        if (string.IsNullOrEmpty(Password)) { Error = "Enter your two-step verification password."; return Task.CompletedTask; }
        var pwd = Password;
        return Run(async () =>
        {
            await _session.SubmitPasswordAsync(pwd);
            Password = "";
        });
    }

    [RelayCommand]
    private Task ForgotPassword() => Run(async () =>
    {
        await _session.RequestPasswordRecoveryAsync();
        Busy = false;
        Step = AuthStep.PasswordRecovery;
    });

    [RelayCommand]
    private Task SubmitRecovery() => Run(() =>
        _session.SendAsync(new TdLib.TdApi.RecoverAuthenticationPassword { RecoveryCode = RecoveryCode.Trim(), NewPassword = NewPassword, NewHint = "" }));

    [RelayCommand]
    private Task SubmitRegistration()
    {
        if (string.IsNullOrWhiteSpace(FirstName)) { Error = "Enter your first name."; return Task.CompletedTask; }
        return Run(() => _session.RegisterAsync(FirstName, LastName));
    }

    [RelayCommand] private Task SubmitEmail() => Run(() => _session.SubmitEmailAddressAsync(Email));
    [RelayCommand] private Task SubmitEmailCode() => Run(() => _session.SubmitEmailCodeAsync(EmailCode));

    [RelayCommand]
    private void WrongNumber()
    {

        Step = AuthStep.Phone;
        Error = null;
    }

    [RelayCommand]
    private async Task CancelAddAccount()
    {
        if (_session.Auth.Stage == AuthStage.Ready) return;
        await AppHost.Current.RemoveAccountSlotAsync(_session.Slot);
    }

    [RelayCommand] private void ChangeCredentials() => MainViewModel.Instance.ShowSetup(allowCancel: true);

    /// <summary>Back to the account-type choice, discarding this not-yet-signed-in slot.</summary>
    [RelayCommand]
    private async Task ChooseOtherType()
    {
        if (_session.Auth.Stage == AuthStage.Ready) return;
        if (await AppHost.Current.DiscardUnusedSlotAsync()) MainViewModel.Instance.ShowAddAccount();
    }
}
