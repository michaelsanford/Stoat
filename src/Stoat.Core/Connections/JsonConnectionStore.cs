using System.Globalization;
using System.Text.Json;
using Stoat.Core.Settings;

namespace Stoat.Core.Connections;

/// <summary>
/// Stores saved connections as <c>connections.json</c> in a folder given by the caller. Metadata only: the file format
/// has no field for any credential or token.
/// </summary>
/// <remarks>
/// A missing file reads as no connections. A corrupt file also reads as no connections, but is first renamed to
/// <c>connections.json.corrupt-{yyyyMMddTHHmmssfffZ}</c> so the next save cannot silently destroy it. Other IO errors
/// (locked file, access denied) propagate, because treating them as empty would let the next save wipe real data.
/// Writes go to a temporary file that then replaces the target. Loads and saves are serialised and run on the thread
/// pool, so a caller on the UI thread never blocks on disk.
/// </remarks>
public sealed class JsonConnectionStore : IConnectionStore, IDisposable
{
    /// <summary>File name inside the folder.</summary>
    public const string FileName = "connections.json";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeProvider _time;

    /// <param name="directory">Folder that holds the file; created on first save.</param>
    /// <param name="timeProvider">Clock for corrupt-file timestamps; <see cref="TimeProvider.System"/> when null.</param>
    public JsonConnectionStore(string directory, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        Directory = directory;
        FilePath = Path.Combine(directory, FileName);
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>The folder.</summary>
    public string Directory { get; }

    /// <summary>Full path of <c>connections.json</c>.</summary>
    public string FilePath { get; }

    /// <summary>A store in the platform configuration folder (<see cref="AppPaths.ConfigDirectory"/>).</summary>
    public static JsonConnectionStore ForCurrentUser() => new(AppPaths.ConfigDirectory);

    public async Task<IReadOnlyList<ConnectionProfile>> LoadAsync(CancellationToken cancellationToken = default)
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

    public async Task SaveAsync(IReadOnlyList<ConnectionProfile> connections, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connections);
        var document = new ConnectionsDocument { Connections = [.. connections.Select(StoredConnection.From)] };
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(() => WriteAsync(document, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    private async Task<IReadOnlyList<ConnectionProfile>> ReadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(FilePath))
        {
            return [];
        }

        try
        {
            ConnectionsDocument? document;
            var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            await using (stream.ConfigureAwait(false))
            {
                document = await JsonSerializer
                    .DeserializeAsync(stream, ConnectionsJsonContext.Default.ConnectionsDocument, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (document?.Connections is null)
            {
                throw new JsonException("The connections list is missing.");
            }

            return [.. document.Connections.Select(c => c?.ToProfile() ?? throw new JsonException("A saved connection is null."))];
        }
        catch (FileNotFoundException)
        {
            return [];
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
        catch (JsonException)
        {
            PreserveCorruptFile();
            return [];
        }
    }

    private void PreserveCorruptFile()
    {
        var stamp = _time.GetUtcNow().ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture);
        var target = $"{FilePath}.corrupt-{stamp}";
        if (File.Exists(target))
        {
            target = $"{target}-{Guid.NewGuid():N}";
        }

        File.Move(FilePath, target);
    }

    private async Task WriteAsync(ConnectionsDocument document, CancellationToken cancellationToken)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var temp = Path.Combine(Directory, $".{FileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true);
            await using (stream.ConfigureAwait(false))
            {
                await JsonSerializer
                    .SerializeAsync(stream, document, ConnectionsJsonContext.Default.ConnectionsDocument, cancellationToken)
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
