using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;

namespace Stoat.App.Services;

/// <summary>Shows a folder in the platform's file manager (Explorer, Finder, the desktop's default).</summary>
public interface IFolderLauncher
{
    /// <summary>Creates the folder if needed and opens it.</summary>
    /// <returns>True when the platform accepted the request.</returns>
    Task<bool> OpenAsync(string path);
}

/// <summary>Opens folders through the main window's platform launcher.</summary>
public sealed class AvaloniaFolderLauncher : IFolderLauncher
{
    public async Task<bool> OpenAsync(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        try
        {
            Directory.CreateDirectory(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        var window = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        return TopLevel.GetTopLevel(window) is { } top && await top.Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(path));
    }
}
