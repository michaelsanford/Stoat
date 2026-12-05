using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;

namespace Stoat.App.Services;

/// <summary>Saves a tab's SQL to a file.</summary>
public interface ISqlFileSaver
{
    /// <summary>
    /// Writes <paramref name="text"/> to <paramref name="existingPath"/>, or asks where with the platform's save picker.
    /// Returns the path written, or null when the picker was cancelled.
    /// </summary>
    /// <exception cref="IOException">The file could not be written.</exception>
    /// <exception cref="UnauthorizedAccessException">No permission to write there.</exception>
    Task<string?> SaveAsync(string suggestedName, string? existingPath, string text);
}

/// <summary>Writes UTF-8 without a byte-order mark, through the main window's storage provider.</summary>
public sealed class AvaloniaSqlFileSaver : ISqlFileSaver
{
    private static readonly FilePickerFileType SqlFiles = new("SQL") { Patterns = ["*.sql"], MimeTypes = ["application/sql"] };

    public async Task<string?> SaveAsync(string suggestedName, string? existingPath, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var path = existingPath;
        if (path is null)
        {
            var window = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
            if (window is null || TopLevel.GetTopLevel(window)?.StorageProvider is not { CanSave: true } storage)
            {
                return null;
            }

            var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save SQL",
                SuggestedFileName = suggestedName + ".sql",
                DefaultExtension = "sql",
                FileTypeChoices = [SqlFiles],
                ShowOverwritePrompt = true,
            });
            path = file?.TryGetLocalPath();
            if (path is null)
            {
                return null;
            }
        }

        await File.WriteAllTextAsync(path, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)).ConfigureAwait(false);
        return path;
    }
}
