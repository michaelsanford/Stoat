using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Stoat.Core.Logging;
using Stoat.Core.Settings;

namespace Stoat.Core.History;

/// <summary>How a statement run ended.</summary>
public enum QueryOutcome
{
    Succeeded,
    Failed,
    Cancelled,
}

/// <summary>One statement run on a saved connection. Never holds result data.</summary>
/// <param name="ConnectionId">The saved connection it ran on.</param>
/// <param name="At">When it started.</param>
/// <param name="Sql">The statement text; stores mask credential-looking content and truncate very long text.</param>
/// <param name="Outcome">How it ended.</param>
/// <param name="Elapsed">How long it ran.</param>
/// <param name="Rows">Rows returned or affected, when known.</param>
/// <param name="SqlState">The PostgreSQL SQLSTATE of a failure, such as <c>42P01</c>.</param>
public sealed record QueryHistoryEntry(
    Guid ConnectionId,
    DateTimeOffset At,
    string Sql,
    QueryOutcome Outcome,
    TimeSpan Elapsed,
    long? Rows,
    string? SqlState);

/// <summary>Per-connection history of statements run.</summary>
public interface IQueryHistoryStore
{
    /// <summary>The connection's history, newest first, at most <see cref="QueryHistory.MaxEntries"/> entries.</summary>
    Task<IReadOnlyList<QueryHistoryEntry>> LoadAsync(Guid connectionId, CancellationToken cancellationToken);

    /// <summary>Records a run under its <see cref="QueryHistoryEntry.ConnectionId"/>, after <see cref="QueryHistory.Prepare"/>.</summary>
    Task AppendAsync(QueryHistoryEntry entry, CancellationToken cancellationToken);

    /// <summary>Forgets the connection's history.</summary>
    Task ClearAsync(Guid connectionId, CancellationToken cancellationToken);
}

/// <summary>Limits and normalisation shared by every <see cref="IQueryHistoryStore"/>.</summary>
public static class QueryHistory
{
    /// <summary>Entries kept per connection.</summary>
    public const int MaxEntries = 500;

    /// <summary>Extra lines a history file may hold before it is rewritten down to <see cref="MaxEntries"/>.</summary>
    public const int CompactionSlack = 50;

    /// <summary>Characters of statement text kept per entry (64 KiB); longer text is cut and gets <see cref="TruncationNote"/>.</summary>
    public const int MaxSqlLength = 64 * 1024;

    /// <summary>Appended to statement text cut at <see cref="MaxSqlLength"/>.</summary>
    public const string TruncationNote = "\n-- [Stoat: statement truncated to 64 KiB in history]";

    /// <summary>
    /// The entry as stores keep it: statement text passed through <see cref="Redactor.Redact"/>, then cut to
    /// <see cref="MaxSqlLength"/> characters (never inside a surrogate pair) with <see cref="TruncationNote"/> appended.
    /// </summary>
    /// <remarks>Preparing an entry this method returned is free: the result is remembered, so callers and stores may both call it.</remarks>
    public static QueryHistoryEntry Prepare(QueryHistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (Prepared.TryGetValue(entry, out _))
        {
            return entry;
        }

        var prepared = PrepareCore(entry);
        Prepared.AddOrUpdate(prepared, Marker);
        return prepared;
    }

    // Entries Prepare returned, by reference (records compare by value, so equal text from elsewhere is prepared again).
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<QueryHistoryEntry, object> Prepared = new();
    private static readonly object Marker = new();

    private static QueryHistoryEntry PrepareCore(QueryHistoryEntry entry)
    {
        // Bound the slice scanned by regexes while leaving headroom so a secret spanning MaxSqlLength is still masked.
        const int RedactHeadroom = 4096;
        var source = entry.Sql.Length > MaxSqlLength + RedactHeadroom
            ? entry.Sql[..(MaxSqlLength + RedactHeadroom)]
            : entry.Sql;
        var sql = Redactor.Redact(source);
        if (sql.Length > MaxSqlLength)
        {
            var cut = char.IsHighSurrogate(sql[MaxSqlLength - 1]) ? MaxSqlLength - 1 : MaxSqlLength;
            sql = string.Concat(sql.AsSpan(0, cut), TruncationNote);
        }

        return string.Equals(sql, entry.Sql, StringComparison.Ordinal) ? entry : entry with { Sql = sql };
    }
}

/// <summary>
/// Keeps each connection's history as JSON Lines in <c>{directory}/{connectionId:N}.jsonl</c>, oldest first.
/// </summary>
/// <remarks>
/// Appends add one line. When a file reaches <see cref="QueryHistory.MaxEntries"/> plus
/// <see cref="QueryHistory.CompactionSlack"/> lines it is rewritten atomically (temporary file, then replace) with the
/// newest <see cref="QueryHistory.MaxEntries"/> readable entries. Unreadable lines are skipped on load. Operations on
/// one instance are serialised and run on the thread pool; use one instance per process.
/// </remarks>
public sealed class JsonLinesQueryHistoryStore : IQueryHistoryStore, IDisposable
{
    /// <summary>Extension of each connection's history file.</summary>
    public const string FileExtension = ".jsonl";

    private const long MaxReadBytes = 64L * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly SemaphoreSlim _gate = new(1, 1);

    // Line counts per connection file, read once per file and kept up to date by appends. Guarded by _gate.
    private readonly Dictionary<Guid, int> _lineCounts = [];

    /// <summary>Creates a history store under <paramref name="directory"/>.</summary>
    /// <param name="directory">Folder that holds the history files; created on first append.</param>
    public JsonLinesQueryHistoryStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        Directory = directory;
    }

    /// <summary>The history folder.</summary>
    public string Directory { get; }

    /// <summary>A store in the platform history folder (<see cref="AppPaths.HistoryDirectory"/>).</summary>
    public static JsonLinesQueryHistoryStore ForCurrentUser() => new(AppPaths.HistoryDirectory);

    /// <summary>Full path of a connection's history file.</summary>
    public string FilePathFor(Guid connectionId) =>
        Path.Join(Directory, connectionId.ToString("N", System.Globalization.CultureInfo.InvariantCulture) + FileExtension);

    public async Task<IReadOnlyList<QueryHistoryEntry>> LoadAsync(Guid connectionId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => ReadAsync(connectionId, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task AppendAsync(QueryHistoryEntry entry, CancellationToken cancellationToken)
    {
        var prepared = QueryHistory.Prepare(entry);
        var line = JsonSerializer.Serialize(prepared, QueryHistoryJsonContext.Default.QueryHistoryEntry);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(() => WriteAsync(prepared.ConnectionId, line, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ClearAsync(Guid connectionId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _lineCounts.Remove(connectionId);
            var path = FilePathFor(connectionId);
            await Task.Run(
                () =>
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                    }
                },
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    private async Task<IReadOnlyList<QueryHistoryEntry>> ReadAsync(Guid connectionId, CancellationToken cancellationToken)
    {
        var entries = await ReadEntriesAsync(FilePathFor(connectionId), cancellationToken).ConfigureAwait(false);
        var newestFirst = new List<QueryHistoryEntry>(Math.Min(entries.Count, QueryHistory.MaxEntries));
        for (var i = entries.Count - 1; i >= 0 && newestFirst.Count < QueryHistory.MaxEntries; i--)
        {
            newestFirst.Add(entries[i].Entry);
        }

        return newestFirst;
    }

    /// <summary>The readable entries in a file, oldest first, with their original lines.</summary>
    private static async Task<List<(QueryHistoryEntry Entry, string Line)>> ReadEntriesAsync(string path, CancellationToken cancellationToken)
    {
        var entries = new List<(QueryHistoryEntry, string)>();
        try
        {
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, useAsync: true);
            await using (stream.ConfigureAwait(false))
            {
                if (stream.CanSeek && stream.Length > MaxReadBytes)
                {
                    throw new IOException($"History file exceeds {MaxReadBytes} byte safety limit.");
                }

                using var reader = new StreamReader(stream, Utf8, detectEncodingFromByteOrderMarks: true);
                long bytesRead = 0;
                while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
                {
                    bytesRead += (line.Length + 1L) * sizeof(char);
                    if (bytesRead > MaxReadBytes * 2)
                    {
                        throw new IOException($"History file exceeds {MaxReadBytes} byte safety limit.");
                    }

                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    try
                    {
                        if (JsonSerializer.Deserialize(line, QueryHistoryJsonContext.Default.QueryHistoryEntry) is { } entry)
                        {
                            entries.Add((entry, line));
                        }
                    }
                    catch (JsonException)
                    {
                        // A torn or hand-edited line: skip it, keep the rest.
                    }
                }
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }

        return entries;
    }

    private async Task WriteAsync(Guid connectionId, string line, CancellationToken cancellationToken)
    {
        var path = FilePathFor(connectionId);
        try
        {
            SecureFileSystem.CreateDirectory(Directory);
            var needsLineBreak = false;
            if (!_lineCounts.TryGetValue(connectionId, out var count))
            {
                (count, needsLineBreak) = await InspectAsync(path, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();

            // Past this point the line is written whole: a cancelled half-write would tear it.
            var text = needsLineBreak ? $"\n{line}\n" : $"{line}\n";
            var stream = SecureFileSystem.OpenStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, useAsync: true, bufferSize: 4096);
            await using (stream.ConfigureAwait(false))
            {
                var bytes = Utf8.GetBytes(text);
                await stream.WriteAsync(bytes, CancellationToken.None).ConfigureAwait(false);
                await stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            }

            count++;
            if (count >= QueryHistory.MaxEntries + QueryHistory.CompactionSlack)
            {
                count = await CompactAsync(path).ConfigureAwait(false);
            }

            _lineCounts[connectionId] = count;
        }
        catch
        {
            // Recount from disk next time.
            _lineCounts.Remove(connectionId);
            throw;
        }
    }

    /// <summary>Counts lines and reports whether the file ends inside a line (a torn earlier write).</summary>
    private static async Task<(int Lines, bool EndsMidLine)> InspectAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return (0, false);
        }

        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, useAsync: true);
        var buffer = new byte[64 * 1024];
        var lines = 0;
        var last = (byte)'\n';
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            lines += buffer.AsSpan(0, read).Count((byte)'\n');
            last = buffer[read - 1];
        }

        return last == (byte)'\n' ? (lines, false) : (lines + 1, true);
    }

    /// <summary>Rewrites the file with its newest readable entries; returns how many it kept.</summary>
    private async Task<int> CompactAsync(string path)
    {
        var entries = await ReadEntriesAsync(path, CancellationToken.None).ConfigureAwait(false);
        var keep = entries.Skip(Math.Max(0, entries.Count - QueryHistory.MaxEntries)).Select(e => e.Line).ToList();
        var temp = Path.Join(Directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            {
                await using var stream = SecureFileSystem.OpenStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, useAsync: true, bufferSize: 64 * 1024);
                await using var writer = new StreamWriter(stream, Utf8, leaveOpen: true) { NewLine = "\n" };
                foreach (var line in keep)
                {
                    await writer.WriteLineAsync(line).ConfigureAwait(false);
                }

                await writer.FlushAsync().ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, path, overwrite: true);
            return keep.Count;
        }
        finally
        {
            SecureFileSystem.TryDeleteTempFile(temp);
        }
    }
}

/// <summary>Keeps history in memory: for tests and the designer. Applies the same limits as the file store.</summary>
public sealed class InMemoryQueryHistoryStore : IQueryHistoryStore
{
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, List<QueryHistoryEntry>> _entries = [];

    public Task<IReadOnlyList<QueryHistoryEntry>> LoadAsync(Guid connectionId, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<IReadOnlyList<QueryHistoryEntry>>(cancellationToken);
        }

        lock (_lock)
        {
            IReadOnlyList<QueryHistoryEntry> result = _entries.TryGetValue(connectionId, out var list)
                ? [.. Enumerable.Reverse(list)]
                : [];
            return Task.FromResult(result);
        }
    }

    public Task AppendAsync(QueryHistoryEntry entry, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        var prepared = QueryHistory.Prepare(entry);
        lock (_lock)
        {
            if (!_entries.TryGetValue(prepared.ConnectionId, out var list))
            {
                list = [];
                _entries[prepared.ConnectionId] = list;
            }

            list.Add(prepared);
            if (list.Count > QueryHistory.MaxEntries)
            {
                list.RemoveRange(0, list.Count - QueryHistory.MaxEntries);
            }
        }

        return Task.CompletedTask;
    }

    public Task ClearAsync(Guid connectionId, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        lock (_lock)
        {
            _entries.Remove(connectionId);
        }

        return Task.CompletedTask;
    }
}

/// <summary>Source-generated serializer metadata for history lines, so history survives trimming.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(QueryHistoryEntry))]
internal sealed partial class QueryHistoryJsonContext : JsonSerializerContext;
