using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;

namespace Stoat.App.Services;

/// <summary>Opens a URL in the user's browser, for example the SSO verification page.</summary>
public interface IBrowserLauncher
{
    /// <summary>Opens the specified HTTPS URI in the user's default browser.</summary>
    /// <returns>True when the platform accepted the request.</returns>
    Task<bool> OpenAsync(Uri uri);
}

/// <summary>Opens https URLs through the main window's platform launcher. Other schemes are refused.</summary>
public sealed class AvaloniaBrowserLauncher : IBrowserLauncher
{
    public async Task<bool> OpenAsync(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        var window = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        try
        {
            return TopLevel.GetTopLevel(window) is { } top && await top.Launcher.LaunchUriAsync(uri);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // No default browser, or the platform refused: report it rather than close the app.
            return false;
        }
    }
}
