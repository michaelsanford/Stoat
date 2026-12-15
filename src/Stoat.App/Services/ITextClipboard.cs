using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;

namespace Stoat.App.Services;

/// <summary>Puts text on the clipboard, for "Copy" buttons.</summary>
public interface ITextClipboard
{
    /// <summary>
    /// Puts <paramref name="text"/> on the clipboard. False when it could not (another program holds the clipboard, no
    /// window); never throws, because a failed copy must not close the app.
    /// </summary>
    Task<bool> SetTextAsync(string text);
}

/// <summary>The main window's clipboard.</summary>
public sealed class AvaloniaTextClipboard : ITextClipboard
{
    public async Task<bool> SetTextAsync(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var window = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (TopLevel.GetTopLevel(window)?.Clipboard is not { } clipboard)
        {
            return false;
        }

        try
        {
            await clipboard.SetTextAsync(text);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Platform clipboards fail for ordinary reasons (another program has it open); the caller says so.
            return false;
        }
    }
}
