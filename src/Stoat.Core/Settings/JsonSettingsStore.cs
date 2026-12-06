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

    private const int MaxFileBytes = 1024 * 1024;

    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Creates a settings store backed by <paramref name="directory"/>.</summary>
    /// <param name="directory">Folder that holds the settings file; created on first save.</param>
    public JsonSettingsStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        Directory = directory;
        FilePath = Path.Join(directory, FileName);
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
        if (!File.Exists(FilePath))
        {
            return UserSettings.Default;
        }

        try
        {
            byte[] raw;
            var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            await using (stream.ConfigureAwait(false))
            {
                raw = await SecureFileSystem.ReadBytesBoundedAsync(stream, MaxFileBytes, cancellationToken).ConfigureAwait(false);
            }

            var settings = JsonSerializer.Deserialize(raw, SettingsJsonContext.Default.UserSettings);
            return settings ?? UserSettings.Default;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            // Missing or corrupt: fall back to defaults; transient I/O locks propagate.
            return UserSettings.Default;
        }
    }

    private async Task WriteAsync(UserSettings settings, CancellationToken cancellationToken)
    {
        SecureFileSystem.CreateDirectory(Directory);
        var temp = Path.Join(Directory, $".{FileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            var stream = SecureFileSystem.OpenStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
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
            SecureFileSystem.TryDeleteTempFile(temp);
        }
    }
}
