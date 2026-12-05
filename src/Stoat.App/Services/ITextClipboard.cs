using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;

namespace Stoat.App.Services;

/// <summary>Puts text on the clipboard, for "Copy" buttons.</summary>
public interface ITextClipboard
{
    Task SetTextAsync(string text);
}

/// <summary>The main window's clipboard.</summary>
public sealed class AvaloniaTextClipboard : ITextClipboard
{
    public async Task SetTextAsync(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var window = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (TopLevel.GetTopLevel(window)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
        }
    }
}
