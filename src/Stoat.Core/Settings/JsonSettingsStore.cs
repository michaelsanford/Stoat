using System.Text.Json;

namespace Stoat.Core.Settings;

/// <summary>
/// Stores <see cref="UserSettings"/> as JSON in a folder given by the caller.
/// Reads tolerate a missing or corrupt file; writes go to a temporary file that then replaces the target.
/// File work runs on the thread pool, so a caller on the UI thread never blocks on disk.
/// </summary>
public sealed class JsonSettingsStore : ISettingsStore, IDisposable
{
    /// <summary>File name inside the settings folder.</summary>
    public const string FileName = "settings.json";

    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <param name="directory">Folder that holds the settings file; created on first save.</param>
    public JsonSettingsStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        Directory = directory;
        FilePath = Path.Combine(directory, FileName);
    }

    /// <summary>The settings folder.</summary>
    public string Directory { get; }

    /// <summary>Full path of the settings file.</summary>
    public string FilePath { get; }

    /// <summary>A store in the platform configuration folder.</summary>
    public static JsonSettingsStore ForCurrentUser() => new(AppPaths.ConfigDirectory);

    public async Task<UserSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => ReadAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(UserSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(() => WriteAsync(settings, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    private async Task<UserSettings> ReadAsync(CancellationToken cancellationToken)
    {
        try
        {
            var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            await using (stream.ConfigureAwait(false))
            {
                var settings = await JsonSerializer
                    .DeserializeAsync(stream, SettingsJsonContext.Default.UserSettings, cancellationToken)
                    .ConfigureAwait(false);
                return settings ?? UserSettings.Default;
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Missing, locked or corrupt: fall back to defaults; the next save replaces the file.
            return UserSettings.Default;
        }
    }

    private async Task WriteAsync(UserSettings settings, CancellationToken cancellationToken)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var temp = Path.Combine(Directory, $".{FileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true);
            await using (stream.ConfigureAwait(false))
            {
                await JsonSerializer
                    .SerializeAsync(stream, settings, SettingsJsonContext.Default.UserSettings, cancellationToken)
                    .ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, FilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }
}
