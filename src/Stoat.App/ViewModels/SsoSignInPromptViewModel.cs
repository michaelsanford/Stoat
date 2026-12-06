using System.ComponentModel;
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
        var openUri = IsSafeVerificationUri(verification.VerificationUriComplete ?? verification.VerificationUri, out var parsed) ? parsed : null;
        var displayUri = IsSafeVerificationUri(verification.VerificationUri, out _) ? verification.VerificationUri : null;
        _dispatcher.Post(() =>
        {
            UserCode = verification.UserCode;
            VerificationUri = displayUri;
            _openUri = openUri;
            BrowserFailed = openUri is null;
            IsVisible = true;
            if (openUri is not null)
            {
                _ = OpenBrowserAsync();
            }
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
        if (_openUri is not { } uri)
        {
            return;
        }

        try
        {
            BrowserFailed = !await _browser.OpenAsync(uri);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException)
        {
            BrowserFailed = true;
        }
    }

    private static bool IsSafeVerificationUri(string? raw, out Uri? uri)
    {
        if (Uri.TryCreate(raw, UriKind.Absolute, out var parsed)
            && parsed.Scheme == Uri.UriSchemeHttps
            && string.IsNullOrEmpty(parsed.UserInfo))
        {
            uri = parsed;
            return true;
        }

        uri = null;
        return false;
    }
}
