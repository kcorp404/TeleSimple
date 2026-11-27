using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TeleSimple.Core.Accounts;
using TeleSimple.Services;

namespace TeleSimple.ViewModels;

/// <summary>
/// Account-type step: shown on first run and as the first page of the "Add account" wizard.
/// </summary>
public sealed partial class PlatformChoiceViewModel(bool isAdditional) : ObservableObject
{
    public const string WhatsAppRiskNote =
        "Unofficial · use at your own risk. WhatsApp's Terms of Service don't allow third-party clients, and accounts using them can be restricted.";

    public const string SignalRiskNote =
        "Unofficial · use at your own risk. Runs signal-cli, an independent client Signal doesn't make or support. The first setup downloads about 185 MB (a Java runtime and signal-cli).";

    public bool IsAdditional { get; } = isAdditional;
    public string Heading => IsAdditional ? "Add an account" : "Welcome to TeleSimple";
    public string Intro => IsAdditional
        ? "Choose the kind of account to add. It opens alongside your others; switch any time from the account button."
        : "TeleSimple is an independent, unofficial messaging client. Choose the account you'd like to set up first — you can add another later.";

    public bool WhatsAppAvailable { get; } = AppHost.WhatsAppAvailable;
    public string WhatsAppNote => WhatsAppAvailable
        ? WhatsAppRiskNote
        : "The WhatsApp component (telesimple-wa.exe) is missing from this installation.";

    [ObservableProperty] private bool _busy;
    [ObservableProperty] private string? _error;

    [RelayCommand]
    private Task ChooseTelegram() => Choose(Platform.Telegram);

    [RelayCommand]
    private Task ChooseWhatsApp() => Choose(Platform.WhatsApp);

    [RelayCommand]
    private Task ChooseSignal() => Choose(Platform.Signal);

    private async Task Choose(Platform platform)
    {
        if (Busy) return;
        var host = AppHost.Current;
        if (IsAdditional && host.Accounts.Accounts.Count >= AccountRegistry.MaxAccounts)
        {
            Error = $"TeleSimple supports up to {AccountRegistry.MaxAccounts} accounts.";
            return;
        }
        Busy = true;
        Error = null;
        try
        {
            if (IsAdditional) await host.AddAccountAsync(platform);
            else await host.ChoosePlatformAsync(platform);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.IO.IOException)
        {
            Error = ex.Message;
        }
        finally
        {
            Busy = false;
        }
    }

    [RelayCommand]
    private void Cancel() => MainViewModel.Instance.RestoreSession();
}
