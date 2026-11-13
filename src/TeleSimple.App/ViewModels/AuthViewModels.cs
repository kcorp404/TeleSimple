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
    private async Task Cancel() => await AppHost.Current.StartAsync();
}

public enum AuthStep { Phone, Qr, Code, Password, PasswordRecovery, Registration, Email, EmailCode, Unsupported }

/// <summary>Drives the sign-in flow strictly from TDLib's authorization state.</summary>
public sealed partial class AuthViewModel : ObservableObject
{
    private readonly TdSession _session;
    private bool _phoneOverride;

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

    public bool IsAdditionalAccount => AppHost.Current.Accounts.Accounts.Count > 1;

    public AuthViewModel(TdSession session)
    {
        _session = session;
        _ = PrefillCountryCodeAsync();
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
                Step = AuthStep.Qr;
                QrImage = RenderQr(s.QrLink);
                break;
            case AuthStage.WaitCode:
                _phoneOverride = false;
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
        _phoneOverride = false;
        return Run(() => _session.SubmitPhoneNumberAsync(Phone));
    }

    [RelayCommand]
    private Task UseQr() => Run(async () =>
    {
        Step = AuthStep.Qr;
        await _session.RequestQrCodeAsync();
    });

    [RelayCommand]
    private void UsePhone()
    {
        _phoneOverride = true;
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
        _phoneOverride = true;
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
}
