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
/// A connection this version cannot read is skipped and the others load; the file is first renamed the same way, so
/// the skipped record survives the next save. A file written by a newer format version loads, but saving is refused
/// (<see cref="NewerConnectionsFileException"/>) so its newer fields are never dropped.
/// Writes go to a temporary file that then replaces the target. Loads and saves are serialised and run on the thread
/// pool, so a caller on the UI thread never blocks on disk.
/// </remarks>
public sealed class JsonConnectionStore : IConnectionStore, IDisposable
{
    /// <summary>File name inside the folder.</summary>
    public const string FileName = "connections.json";

    private const int MaxFileBytes = 8 * 1024 * 1024;

    private readonly SemaphoreSlim _gate = new(1, 1);

    // Format version of the file last read (0 when none); one newer than this version writes blocks saves.
    private int _fileVersion;
    private readonly TimeProvider _time;

    /// <summary>Creates a store that persists connections in <paramref name="directory"/>.</summary>
    /// <param name="directory">Folder that holds the file; created on first save.</param>
    /// <param name="timeProvider">Clock for corrupt-file timestamps; <see cref="TimeProvider.System"/> when null.</param>
    public JsonConnectionStore(string directory, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        Directory = directory;
        FilePath = Path.Join(directory, FileName);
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
        if (Volatile.Read(ref _fileVersion) is var newer and > ConnectionsDocument.CurrentSchemaVersion)
        {
            throw new NewerConnectionsFileException(newer);
        }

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
        Volatile.Write(ref _fileVersion, 0);
        if (!File.Exists(FilePath))
        {
            return [];
        }

        try
        {
            byte[] raw;
            var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            await using (stream.ConfigureAwait(false))
            {
                raw = await SecureFileSystem.ReadBytesBoundedAsync(stream, MaxFileBytes, cancellationToken).ConfigureAwait(false);
            }

            var document = JsonSerializer.Deserialize(raw, ConnectionsJsonContext.Default.RawConnectionsDocument);

            if (document?.Connections is null)
            {
                throw new JsonException("The connections list is missing.");
            }

            Volatile.Write(ref _fileVersion, document.SchemaVersion);
            var loaded = new List<ConnectionProfile>(document.Connections.Count);
            var skipped = 0;
            foreach (var element in document.Connections)
            {
                try
                {
                    var stored = element.Deserialize(ConnectionsJsonContext.Default.StoredConnection)
                        ?? throw new JsonException("A saved connection is null.");
                    loaded.Add(stored.ToProfile());
                }
                catch (JsonException)
                {
                    skipped++;
                }
            }

            if (skipped > 0)
            {
                // Keep the whole file as it was, so the record this version could not read survives the next save.
                PreserveCorruptFile();
            }

            return loaded;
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
        SecureFileSystem.CreateDirectory(Directory);
        var temp = Path.Join(Directory, $".{FileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            var stream = SecureFileSystem.OpenStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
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
            SecureFileSystem.TryDeleteTempFile(temp);
        }
    }
}
