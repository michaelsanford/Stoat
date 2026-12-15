using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Stoat.Core.Settings;

namespace Stoat.Core.Logging;

/// <summary>
/// Writes structured log entries as JSON lines to local files: one file per UTC day, rolled over by size, with only the
/// newest <see cref="JsonLinesFileLoggerOptions.MaxRetainedFiles"/> kept.
/// </summary>
/// <remarks>
/// <para>Logging never blocks the caller: entries go into a bounded queue drained by a background writer. When the
/// queue is full the oldest entry is dropped and counted (<see cref="DroppedCount"/>); the writer then records how many
/// were lost.</para>
/// <para>Every string written (message, state values, exception message) passes through <see cref="Redactor"/>.
/// Redaction is a safety net: see <see cref="LogCategories"/> for what call sites must never log.</para>
/// <para>Each line has <c>timestamp</c> (ISO-8601 UTC), <c>level</c>, <c>category</c>, <c>eventId</c>, optional
/// <c>eventName</c>, <c>message</c>, optional <c>state</c> (structured template values) and optional
/// <c>exception</c> (<c>type</c> and redacted <c>message</c>). Scopes are not recorded.</para>
/// </remarks>
public sealed class JsonLinesFileLoggerProvider : ILoggerProvider, IAsyncDisposable
{
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(5);

    // Log files are read as text, never embedded in HTML, so readable escaping is safe here.
    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly JsonLinesFileLoggerOptions _options;
    private readonly TimeProvider _time;
    private readonly Func<CancellationToken, ValueTask>? _beforeWrite;
    private readonly Channel<LogEntry> _channel;
    private readonly ConcurrentDictionary<string, JsonLinesFileLogger> _loggers = new(StringComparer.Ordinal);
    private readonly Task _writerLoop;
    private readonly Regex _fileNamePattern;
    private long _dropped;
    private int _disposed;

    // Writer state, touched only by the writer loop.
    private FileStream? _stream;
    private DateOnly _day;
    private int _index;
    private long _size;

    /// <summary>Creates a JSON-lines file logger provider writing to <paramref name="directory"/>.</summary>
    /// <param name="directory">Folder for the log files; created on first write.</param>
    /// <param name="options">Settings; defaults when null.</param>
    /// <param name="timeProvider">Clock for timestamps; <see cref="TimeProvider.System"/> when null.</param>
    public JsonLinesFileLoggerProvider(string directory, JsonLinesFileLoggerOptions? options = null, TimeProvider? timeProvider = null)
        : this(directory, options, timeProvider, beforeWrite: null)
    {
    }

    /// <summary>Test constructor; <paramref name="beforeWrite"/> is awaited by the writer before each entry, to simulate a slow disk.</summary>
    internal JsonLinesFileLoggerProvider(
        string directory,
        JsonLinesFileLoggerOptions? options,
        TimeProvider? timeProvider,
        Func<CancellationToken, ValueTask>? beforeWrite)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        options ??= new JsonLinesFileLoggerOptions();
        options.Validate();
        Directory = directory;
        _options = options;
        _time = timeProvider ?? TimeProvider.System;
        _beforeWrite = beforeWrite;
        _fileNamePattern = new Regex(
            $@"^{Regex.Escape(options.FilePrefix)}-(?<day>\d{{4}}-\d{{2}}-\d{{2}})(?:\.(?<index>\d+))?\.jsonl\z",
            RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(250));
        _channel = Channel.CreateBounded<LogEntry>(
            new BoundedChannelOptions(options.QueueCapacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            },
            _ => Interlocked.Increment(ref _dropped));
        _writerLoop = Task.Run(WriteLoopAsync);
    }

    /// <summary>The log folder.</summary>
    public string Directory { get; }

    /// <summary>Least severe level written.</summary>
    public LogLevel MinimumLevel => _options.MinimumLevel;

    /// <summary>Entries dropped because the queue was full.</summary>
    public long DroppedCount => Interlocked.Read(ref _dropped);

    public ILogger CreateLogger(string categoryName) =>
        _loggers.GetOrAdd(categoryName, static (name, self) => new JsonLinesFileLogger(self, name), this);

    /// <summary>Stops accepting entries and waits briefly for the queue to drain.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _channel.Writer.TryComplete();
        try
        {
            _writerLoop.Wait(DrainTimeout);
        }
        catch (AggregateException)
        {
            // The writer swallows IO errors; anything else is not worth crashing shutdown for.
        }
    }

    /// <summary>Stops accepting entries and waits briefly for the queue to drain.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _channel.Writer.TryComplete();
        try
        {
            await _writerLoop.WaitAsync(DrainTimeout).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            // Best-effort drain on shutdown; do not block or fail disposal.
        }
    }

    internal void Enqueue(LogEntry entry) => _channel.Writer.TryWrite(entry);

    internal string FilePathFor(DateOnly day, int index) => Path.Join(
        Directory,
        index == 0
            ? $"{_options.FilePrefix}-{day:yyyy-MM-dd}.jsonl"
            : $"{_options.FilePrefix}-{day:yyyy-MM-dd}.{index.ToString(CultureInfo.InvariantCulture)}.jsonl");

    internal DateTimeOffset UtcNow() => _time.GetUtcNow();

    private async Task WriteLoopAsync()
    {
        var reader = _channel.Reader;
        var buffer = new ArrayBufferWriter<byte>(1024);
        long reportedDrops = 0;
        try
        {
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (reader.TryRead(out var entry))
                {
                    if (_beforeWrite is not null)
                    {
                        await _beforeWrite(CancellationToken.None).ConfigureAwait(false);
                    }

                    var drops = Interlocked.Read(ref _dropped);
                    if (drops > reportedDrops)
                    {
                        var notice = new LogEntry(
                            entry.Timestamp,
                            LogLevel.Warning,
                            LogCategories.Logging,
                            new EventId(1, "LogEntriesDropped"),
                            $"Dropped {drops - reportedDrops} log entries because the queue was full",
                            [new("Dropped", drops - reportedDrops)],
                            null,
                            null);
                        WriteEntry(notice, buffer);
                        reportedDrops = drops;
                    }

                    WriteEntry(entry, buffer);
                }

                FlushQuietly();
            }
        }
        finally
        {
            CloseStream();
        }
    }

    private void WriteEntry(LogEntry entry, ArrayBufferWriter<byte> buffer)
    {
        buffer.Clear();
        try
        {
            using var json = new Utf8JsonWriter(buffer, WriterOptions);
            Serialize(json, entry);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // An entry that cannot be serialised is dropped; the writer loop must keep running for the rest.
            return;
        }

        buffer.Write("\n"u8);
        try
        {
            EnsureFile(entry.Timestamp, buffer.WrittenCount);
            _stream!.Write(buffer.WrittenSpan);
            _size += buffer.WrittenCount;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Logging must never take the app down; drop the entry and reopen next time.
            CloseStream();
        }
    }

    private static void Serialize(Utf8JsonWriter json, LogEntry entry)
    {
        json.WriteStartObject();
        json.WriteString("timestamp", entry.Timestamp.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture));
        json.WriteString("level", LevelName(entry.Level));
        json.WriteString("category", entry.Category);
        json.WriteNumber("eventId", entry.EventId.Id);
        if (!string.IsNullOrEmpty(entry.EventId.Name))
        {
            json.WriteString("eventName", entry.EventId.Name);
        }

        json.WriteString("message", Redactor.Redact(entry.Message));
        if (entry.State is { Length: > 0 } state)
        {
            json.WriteStartObject("state");
            foreach (var (key, value) in state)
            {
                WriteValue(json, key, value);
            }

            json.WriteEndObject();
        }

        if (entry.ExceptionType is not null)
        {
            json.WriteStartObject("exception");
            json.WriteString("type", entry.ExceptionType);
            json.WriteString("message", Redactor.Redact(entry.ExceptionMessage));
            json.WriteEndObject();
        }

        json.WriteEndObject();
    }

    private static void WriteValue(Utf8JsonWriter json, string key, object? value)
    {
        switch (value)
        {
            case null:
                json.WriteNull(key);
                break;
            case bool b:
                json.WriteBoolean(key, b);
                break;
            case int i:
                json.WriteNumber(key, i);
                break;
            case long l:
                json.WriteNumber(key, l);
                break;
            case double d when double.IsFinite(d):
                json.WriteNumber(key, d);
                break;
            case decimal m:
                json.WriteNumber(key, m);
                break;
            default:
                json.WriteString(key, Redactor.Redact(value as string ?? Convert.ToString(value, CultureInfo.InvariantCulture)));
                break;
        }
    }

    private static string LevelName(LogLevel level) => level switch
    {
        LogLevel.Trace => "Trace",
        LogLevel.Debug => "Debug",
        LogLevel.Information => "Information",
        LogLevel.Warning => "Warning",
        LogLevel.Error => "Error",
        LogLevel.Critical => "Critical",
        _ => "None",
    };

    private void EnsureFile(DateTimeOffset timestamp, int nextBytes)
    {
        var day = DateOnly.FromDateTime(timestamp.UtcDateTime);
        if (_stream is not null && day == _day && (_size == 0 || _size + nextBytes <= _options.MaxFileBytes))
        {
            return;
        }

        if (_stream is null || day != _day)
        {
            _day = day;
            _index = HighestIndex(day);
        }
        else
        {
            _index++;
        }

        CloseStream();
        SecureFileSystem.CreateDirectory(Directory);
        while (true)
        {
            var path = FilePathFor(_day, _index);
            var info = new FileInfo(path);
            if (info.Exists && info.Length > 0 && info.Length + nextBytes > _options.MaxFileBytes)
            {
                _index++;
                continue;
            }

            _stream = SecureFileSystem.OpenStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, useAsync: false);
            _size = _stream.Length;
            if (_size == 0 || _size + nextBytes <= _options.MaxFileBytes)
            {
                break;
            }

            CloseStream();
            _index++;
        }

        Prune();
    }

    private int HighestIndex(DateOnly day)
    {
        var highest = 0;
        foreach (var (fileDay, index, _) in ExistingFiles())
        {
            if (fileDay == day && index > highest)
            {
                highest = index;
            }
        }

        return highest;
    }

    private void Prune()
    {
        var files = ExistingFiles()
            .OrderByDescending(f => f.Day)
            .ThenByDescending(f => f.Index)
            .Skip(_options.MaxRetainedFiles);
        foreach (var (_, _, path) in files)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Locked by a viewer; try again at the next rollover.
            }
        }
    }

    private List<(DateOnly Day, int Index, string Path)> ExistingFiles()
    {
        var result = new List<(DateOnly, int, string)>();
        if (!System.IO.Directory.Exists(Directory))
        {
            return result;
        }

        foreach (var path in System.IO.Directory.EnumerateFiles(Directory, $"{_options.FilePrefix}-*.jsonl"))
        {
            var match = _fileNamePattern.Match(Path.GetFileName(path));
            if (!match.Success
                || !DateOnly.TryParseExact(match.Groups["day"].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            {
                continue;
            }

            var index = match.Groups["index"].Success
                && int.TryParse(match.Groups["index"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var i) ? i : 0;
            result.Add((day, index, path));
        }

        return result;
    }

    private void FlushQuietly()
    {
        try
        {
            _stream?.Flush();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CloseStream();
        }
    }

    private void CloseStream()
    {
        try
        {
            _stream?.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Closing a broken log stream must not surface during shutdown or rollover.
        }

        _stream = null;
    }
}

/// <summary>A captured log entry. Strings are redacted when written, on the background writer.</summary>
internal sealed record LogEntry(
    DateTimeOffset Timestamp,
    LogLevel Level,
    string Category,
    EventId EventId,
    string Message,
    KeyValuePair<string, object?>[]? State,
    string? ExceptionType,
    string? ExceptionMessage);

internal sealed class JsonLinesFileLogger(JsonLinesFileLoggerProvider provider, string category) : ILogger
{
    private const string OriginalFormatKey = "{OriginalFormat}";

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None && logLevel >= provider.MinimumLevel;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel))
        {
            return;
        }

        ArgumentNullException.ThrowIfNull(formatter);
        provider.Enqueue(new LogEntry(
            provider.UtcNow(),
            logLevel,
            category,
            eventId,
            formatter(state, exception) ?? string.Empty,
            CaptureState(state),
            exception?.GetType().FullName,
            exception?.Message));
    }

    // Values are captured now (the state may be reused by the caller) as immutable primitives or strings.
    private static KeyValuePair<string, object?>[]? CaptureState<TState>(TState state)
    {
        if (state is not IReadOnlyList<KeyValuePair<string, object?>> pairs || pairs.Count == 0)
        {
            return null;
        }

        var captured = new List<KeyValuePair<string, object?>>(pairs.Count);
        for (var i = 0; i < pairs.Count; i++)
        {
            var (key, value) = pairs[i];
            if (key == OriginalFormatKey)
            {
                continue;
            }

            captured.Add(new(key, Capture(value)));
        }

        return captured.Count == 0 ? null : [.. captured];
    }

    private static object? Capture(object? value) => value switch
    {
        null or string or bool or int or long or double or decimal => value,
        short or byte or sbyte or ushort => Convert.ToInt32(value, CultureInfo.InvariantCulture),
        uint u => (long)u,
        float f => (double)f,
        DateTimeOffset dto => dto.ToString("O", CultureInfo.InvariantCulture),
        DateTime dt => dt.ToString("O", CultureInfo.InvariantCulture),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };
}
