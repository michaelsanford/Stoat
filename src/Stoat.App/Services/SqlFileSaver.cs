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

/// <summary>Saves exported results to a file the user picks.</summary>
public interface IExportSaver
{
    /// <summary>
    /// Asks where to save with the platform's save picker, then lets <paramref name="write"/> stream the content as
    /// UTF-8. Returns the path written, or null when the picker was cancelled.
    /// </summary>
    /// <exception cref="IOException">The file could not be written.</exception>
    /// <exception cref="UnauthorizedAccessException">No permission to write there.</exception>
    Task<string?> ExportAsync(string suggestedName, string extension, Func<TextWriter, Task> write);
}

/// <summary>Writes UTF-8 without a byte-order mark, through the main window's storage provider.</summary>
public sealed class AvaloniaSqlFileSaver : ISqlFileSaver, IExportSaver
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

            var safeName = SanitizeFileName(suggestedName, "query");
            var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save SQL",
                SuggestedFileName = safeName + ".sql",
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

        await WriteAtomicallyAsync(
            path,
            tmp => File.WriteAllTextAsync(tmp, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))).ConfigureAwait(false);
        return path;
    }

    public async Task<string?> ExportAsync(string suggestedName, string extension, Func<TextWriter, Task> write)
    {
        ArgumentNullException.ThrowIfNull(extension);
        ArgumentNullException.ThrowIfNull(write);
        var window = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (window is null || TopLevel.GetTopLevel(window)?.StorageProvider is not { CanSave: true } storage)
        {
            return null;
        }

        var safeName = SanitizeFileName(suggestedName, "results");
        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export results",
            SuggestedFileName = safeName + "." + extension,
            DefaultExtension = extension,
            FileTypeChoices = [new FilePickerFileType(extension.ToUpperInvariant()) { Patterns = ["*." + extension] }],
            ShowOverwritePrompt = true,
        });
        if (file?.TryGetLocalPath() is not { } path)
        {
            return null;
        }

        // Written on the thread pool: an export of many rows must not block the UI.
        await Task.Run(() => WriteAtomicallyAsync(path, async tmp =>
        {
            await using var writer = new StreamWriter(tmp, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            await write(writer).ConfigureAwait(false);
        })).ConfigureAwait(false);
        return path;
    }

    private static string SanitizeFileName(string? name, string fallback)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return fallback;
        }

        var invalid = Path.GetInvalidFileNameChars();
        var buffer = new char[name.Length];
        var len = 0;
        foreach (var ch in name)
        {
            if (ch is not ('/' or '\\') && Array.IndexOf(invalid, ch) < 0)
            {
                buffer[len++] = ch;
            }
            else if (len > 0 && buffer[len - 1] != '-')
            {
                buffer[len++] = '-';
            }
        }

        var clean = new string(buffer, 0, len).Trim(' ', '.', '-');
        return clean.Length > 0 ? clean : fallback;
    }

    private static async Task WriteAtomicallyAsync(string path, Func<string, Task> writeTemp)
    {
        var dir = Path.GetDirectoryName(path);
        var temp = string.IsNullOrEmpty(dir)
            ? $"{path}.tmp-{Guid.NewGuid():N}"
            : Path.Join(dir, $".{Path.GetFileName(path)}.tmp-{Guid.NewGuid():N}");
        try
        {
            await writeTemp(temp).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try
                {
                    File.Delete(temp);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Best-effort temp-file cleanup; a locked or already-removed file is harmless.
                }
            }
        }
    }
}
