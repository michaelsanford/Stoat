using System.Text.Json;

namespace Stoat.Core.Settings;

/// <summary>
/// Stores <see cref="UserSettings"/> as JSON in a folder given by the caller.
/// Reads tolerate a missing or corrupt file; writes go to a temporary file that then replaces the target.
/// File work runs on the thread pool, so a caller on the UI thread never blocks on disk.
/// </summary>
/// <remarks>
/// A corrupt file reads as the defaults, but is first renamed to <c>settings.json.corrupt-{yyyyMMddTHHmmssfffZ}</c> so the
/// next save cannot silently destroy it. Other IO errors (locked file, access denied) propagate.
/// </remarks>
public sealed class JsonSettingsStore : ISettingsStore, IDisposable
{
    /// <summary>File name inside the settings folder.</summary>
    public const string FileName = "settings.json";

    private const int MaxFileBytes = 1024 * 1024;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeProvider _time;

    /// <summary>Creates a settings store backed by <paramref name="directory"/>.</summary>
    /// <param name="directory">Folder that holds the settings file; created on first save.</param>
    /// <param name="timeProvider">Clock for corrupt-file timestamps; <see cref="TimeProvider.System"/> when null.</param>
    public JsonSettingsStore(string directory, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        Directory = directory;
        FilePath = Path.Join(directory, FileName);
        _time = timeProvider ?? TimeProvider.System;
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
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Removed between the check and the read.
            return UserSettings.Default;
        }
        catch (JsonException)
        {
            // Corrupt: keep a copy, then fall back to defaults; transient I/O locks propagate.
            PreserveCorruptFile();
            return UserSettings.Default;
        }
    }

    private void PreserveCorruptFile()
    {
        var stamp = _time.GetUtcNow().ToString("yyyyMMdd'T'HHmmssfff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        var target = $"{FilePath}.corrupt-{stamp}";
        if (File.Exists(target))
        {
            target = $"{target}-{Guid.NewGuid():N}";
        }

        File.Move(FilePath, target);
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
