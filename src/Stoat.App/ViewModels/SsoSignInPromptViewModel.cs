using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stoat.App.Services;
using Stoat.Core.Auth;

namespace Stoat.App.ViewModels;

/// <summary>
/// Shows the SSO device code and verification URL inline in the auth banner and opens the browser.
/// The SDK sign-in calls <see cref="Show"/> and <see cref="Hide"/> from any thread.
/// </summary>
public sealed partial class SsoSignInPromptViewModel : ObservableObject, ISsoSignInPrompt
{
    private readonly IUiDispatcher _dispatcher;
    private readonly IBrowserLauncher _browser;
    private Uri? _openUri;

    public SsoSignInPromptViewModel(IUiDispatcher dispatcher, IBrowserLauncher browser)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(browser);
        _dispatcher = dispatcher;
        _browser = browser;
    }

    [ObservableProperty]
    public partial bool IsVisible { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUserCode))]
    public partial string? UserCode { get; private set; }

    public bool HasUserCode => !string.IsNullOrEmpty(UserCode);

    [ObservableProperty]
    public partial string? VerificationUri { get; private set; }

    /// <summary>Set when the browser could not be opened, so the user knows to open the URL themselves.</summary>
    [ObservableProperty]
    public partial bool BrowserFailed { get; private set; }

    public void Show(SsoVerification verification)
    {
        ArgumentNullException.ThrowIfNull(verification);
        _dispatcher.Post(() =>
        {
            UserCode = verification.UserCode;
            VerificationUri = verification.VerificationUri;
            _openUri = Uri.TryCreate(verification.VerificationUriComplete ?? verification.VerificationUri, UriKind.Absolute, out var u) ? u : null;
            BrowserFailed = false;
            IsVisible = true;
            _ = OpenBrowserAsync();
        });
    }

    public void Hide() => _dispatcher.Post(() =>
    {
        IsVisible = false;
        UserCode = null;
        VerificationUri = null;
        _openUri = null;
        BrowserFailed = false;
    });

    /// <summary>"Open browser" again, if the first attempt was closed or failed.</summary>
    [RelayCommand]
    public async Task OpenBrowserAsync()
    {
        if (_openUri is null)
        {
            return;
        }

        var ok = await _browser.OpenAsync(_openUri);
        BrowserFailed = !ok;
    }
}
