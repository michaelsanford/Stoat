using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Stoat.Core.Logging;

namespace Stoat.Core.Tests.Logging;

public sealed partial class JsonLinesFileLoggerProviderTests : IDisposable
{
    private const string AccessKeyId = "AKIAIOSFODNN7EXAMPLE";
    private const string SecretKey = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";

    private static readonly KeyValuePair<string, object?>[] PrimitiveState =
    [
        new("NullVal", null),
        new("BoolVal", true),
        new("IntVal", 1),
        new("LongVal", 2L),
        new("DecimalVal", 3.5m),
        new("DoubleVal", 4.25d),
        new("NanVal", double.NaN),
        new("InfVal", double.PositiveInfinity),
        new("ShortVal", (short)7),
        new("UIntVal", 8u),
        new("FloatVal", 1.5f),
        new("DtVal", new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc)),
        new("DtoVal", new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero)),
    ];

    private readonly TempDirectory _dir = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 4, 13, 5, 9, TimeSpan.Zero));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task Writes_one_valid_json_object_per_line_with_structured_fields()
    {
        await using var provider = new JsonLinesFileLoggerProvider(_dir.Path, timeProvider: _time);
        var logger = provider.CreateLogger(LogCategories.Auth);

        var id = Guid.Parse("8d3c1a4e-2f6b-4c55-9a77-0b1e2d3f4a5b");
        Opened(logger, id, "us-east-1", 42, true);
        Plain(logger, LogLevel.Warning, "Second line");
        await provider.DisposeAsync();

        var lines = await ReadLinesAsync("stoat-2026-12-04.jsonl");
        Assert.Equal(2, lines.Count);
        using var first = JsonDocument.Parse(lines[0]);
        var root = first.RootElement;
        Assert.Equal("2026-12-04T13:05:09.0000000Z", root.GetProperty("timestamp").GetString());
        Assert.Equal("Information", root.GetProperty("level").GetString());
        Assert.Equal(LogCategories.Auth, root.GetProperty("category").GetString());
        Assert.Equal(4200, root.GetProperty("eventId").GetInt32());
        Assert.Equal("Opened", root.GetProperty("eventName").GetString());
        Assert.Equal("Opened 8d3c1a4e-2f6b-4c55-9a77-0b1e2d3f4a5b in us-east-1 after 42 ms (True)", root.GetProperty("message").GetString());
        var state = root.GetProperty("state");
        Assert.Equal("8d3c1a4e-2f6b-4c55-9a77-0b1e2d3f4a5b", state.GetProperty("ConnectionId").GetString());
        Assert.Equal("us-east-1", state.GetProperty("Region").GetString());
        Assert.Equal(42, state.GetProperty("ElapsedMs").GetInt32());
        Assert.True(state.GetProperty("Cached").GetBoolean());
        Assert.False(state.TryGetProperty("{OriginalFormat}", out _));
        Assert.False(root.TryGetProperty("exception", out _));

        using var second = JsonDocument.Parse(lines[1]);
        Assert.Equal("Warning", second.RootElement.GetProperty("level").GetString());
    }

    [Fact]
    public async Task Redacts_message_state_and_exception()
    {
        await using var provider = new JsonLinesFileLoggerProvider(_dir.Path, timeProvider: _time);
        var logger = provider.CreateLogger(LogCategories.Aws);
        var exception = new InvalidOperationException($"Bad credentials aws_secret_access_key={SecretKey}");

        var detail = $"X-Amz-Signature=deadbeef{SecretKey}";
        Failed(logger, exception, AccessKeyId, detail);
        await provider.DisposeAsync();

        var text = string.Join('\n', await ReadLinesAsync("stoat-2026-12-04.jsonl"));
        Assert.DoesNotContain("IOSFODNN7", text, StringComparison.Ordinal);
        Assert.DoesNotContain("bPxRfiCY", text, StringComparison.Ordinal);
        Assert.DoesNotContain("deadbeef", text, StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        Assert.Equal("System.InvalidOperationException", root.GetProperty("exception").GetProperty("type").GetString());
        Assert.Equal("Bad credentials aws_secret_access_key=[REDACTED]", root.GetProperty("exception").GetProperty("message").GetString());
        Assert.Equal("X-Amz-Signature=[REDACTED]", root.GetProperty("state").GetProperty("Detail").GetString());
        Assert.StartsWith("Using key AKIA[REDACTED]", root.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Respects_minimum_level()
    {
        await using var provider = new JsonLinesFileLoggerProvider(_dir.Path, new JsonLinesFileLoggerOptions { MinimumLevel = LogLevel.Warning }, _time);
        var logger = provider.CreateLogger("Test");

        Assert.False(logger.IsEnabled(LogLevel.Information));
        Assert.True(logger.IsEnabled(LogLevel.Warning));
        Assert.False(logger.IsEnabled(LogLevel.None));
        Plain(logger, LogLevel.Debug, "debug");
        Plain(logger, LogLevel.Information, "info");
        Plain(logger, LogLevel.Warning, "warn");
        Plain(logger, LogLevel.Critical, "critical");
        await provider.DisposeAsync();

        var levels = (await ReadLinesAsync("stoat-2026-12-04.jsonl"))
            .Select(l => JsonElement.Parse(l).GetProperty("level").GetString());
        Assert.Equal(["Warning", "Critical"], levels);
    }

    [Fact]
    public void Default_minimum_level_is_information()
    {
        using var provider = new JsonLinesFileLoggerProvider(_dir.Path);

        Assert.Equal(LogLevel.Information, provider.MinimumLevel);
        Assert.False(provider.CreateLogger("x").IsEnabled(LogLevel.Debug));
    }

    [Fact]
    public async Task Rotates_by_size_and_keeps_only_the_newest_files()
    {
        var options = new JsonLinesFileLoggerOptions { MaxFileBytes = 1024, MaxRetainedFiles = 3 };
        await using var provider = new JsonLinesFileLoggerProvider(_dir.Path, options, _time);
        var logger = provider.CreateLogger("Test");
        var padding = new string('x', 300);

        for (var i = 0; i < 40; i++)
        {
            Padded(logger, i, padding);
        }

        await provider.DisposeAsync();

        var files = Directory.GetFiles(_dir.Path).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(3, files.Length);
        Assert.All(files, f => Assert.Matches(@"^stoat-2026-12-04(\.\d+)?\.jsonl$", f));
        Assert.All(Directory.GetFiles(_dir.Path), f => Assert.InRange(new FileInfo(f).Length, 1, 1024));
        Assert.DoesNotContain("stoat-2026-12-04.jsonl", files);

        // The newest entry survives in the highest-numbered file.
        var newest = files.MaxBy(f => int.Parse(f!.Split('.')[1], System.Globalization.CultureInfo.InvariantCulture));
        var last = (await ReadLinesAsync(newest!))[^1];
        Assert.Equal(39, JsonElement.Parse(last).GetProperty("state").GetProperty("Index").GetInt32());
    }

    [Fact]
    public async Task Starts_a_new_file_each_utc_day()
    {
        await using var provider = new JsonLinesFileLoggerProvider(_dir.Path, timeProvider: _time);
        var logger = provider.CreateLogger("Test");

        Plain(logger, LogLevel.Information, "today");
        _time.Advance(TimeSpan.FromDays(1));
        Plain(logger, LogLevel.Information, "tomorrow");
        await provider.DisposeAsync();

        Assert.Single(await ReadLinesAsync("stoat-2026-12-04.jsonl"));
        Assert.Single(await ReadLinesAsync("stoat-2026-12-05.jsonl"));
    }

    [Fact]
    public async Task Logging_never_blocks_when_the_writer_is_slow_and_drops_oldest()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var provider = new JsonLinesFileLoggerProvider(
            _dir.Path,
            new JsonLinesFileLoggerOptions { QueueCapacity = 16 },
            _time,
            _ => new ValueTask(gate.Task));
        try
        {
            var logger = provider.CreateLogger("Test");

            var watch = Stopwatch.StartNew();
            for (var i = 0; i < 5000; i++)
            {
                Entry(logger, i);
            }

            watch.Stop();

            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"Logging took {watch.Elapsed}.");
            Assert.InRange(provider.DroppedCount, 5000 - 17, 5000);
        }
        finally
        {
            gate.TrySetResult();
        }

        await provider.DisposeAsync();
        var lines = await ReadLinesAsync("stoat-2026-12-04.jsonl");
        var indexes = lines
            .Select(l => JsonElement.Parse(l))
            .Where(e => e.GetProperty("category").GetString() == "Test")
            .Select(e => e.GetProperty("state").GetProperty("Index").GetInt32())
            .ToList();
        Assert.Contains(4999, indexes);
        Assert.Contains(lines, l => l.Contains("\"eventName\":\"LogEntriesDropped\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Entries_after_dispose_are_ignored()
    {
        await using var provider = new JsonLinesFileLoggerProvider(_dir.Path, timeProvider: _time);
        var logger = provider.CreateLogger("Test");
        await provider.DisposeAsync();

        Plain(logger, LogLevel.Information, "late");
        provider.Dispose();

        Assert.False(Directory.Exists(_dir.Path));
    }

    [Fact]
    public void Same_category_returns_the_same_logger()
    {
        using var provider = new JsonLinesFileLoggerProvider(_dir.Path);

        Assert.Same(provider.CreateLogger("a"), provider.CreateLogger("a"));
    }

    [Fact]
    public async Task Serializes_all_primitive_types_and_non_finite_doubles_safely()
    {
        await using var provider = new JsonLinesFileLoggerProvider(_dir.Path, timeProvider: _time);
        var logger = provider.CreateLogger("Types");

        using (logger.BeginScope("ignored"))
        {
            logger.Log(
                LogLevel.Information,
                new EventId(5000),
                PrimitiveState,
                null,
                static (_, _) => "types");
        }

        await provider.DisposeAsync();

        var line = Assert.Single(await ReadLinesAsync("stoat-2026-12-04.jsonl"));
        using var doc = JsonDocument.Parse(line);
        var state = doc.RootElement.GetProperty("state");
        Assert.Equal(JsonValueKind.Null, state.GetProperty("NullVal").ValueKind);
        Assert.Equal(3.5m, state.GetProperty("DecimalVal").GetDecimal());
        Assert.Equal(4.25d, state.GetProperty("DoubleVal").GetDouble());
        Assert.Equal("NaN", state.GetProperty("NanVal").GetString());
        Assert.Equal("Infinity", state.GetProperty("InfVal").GetString());
        Assert.Equal(7, state.GetProperty("ShortVal").GetInt32());
        Assert.Equal(8L, state.GetProperty("UIntVal").GetInt64());
        Assert.Equal("2026-12-04T12:00:00.0000000Z", state.GetProperty("DtVal").GetString());
    }

    [Fact]
    public async Task Resumes_rollover_from_highest_existing_index()
    {
        Directory.CreateDirectory(_dir.Path);
        await File.WriteAllTextAsync(Path.Join(_dir.Path, "stoat-2026-12-04.jsonl"), new string('a', 1100), Ct);
        await File.WriteAllTextAsync(Path.Join(_dir.Path, "stoat-2026-12-04.1.jsonl"), new string('b', 1100), Ct);

        await using var provider = new JsonLinesFileLoggerProvider(
            _dir.Path,
            new JsonLinesFileLoggerOptions { MaxFileBytes = 1024, MaxRetainedFiles = 5 },
            _time);
        var logger = provider.CreateLogger("Resume");
        Plain(logger, LogLevel.Information, "next");
        await provider.DisposeAsync();

        Assert.True(File.Exists(Path.Join(_dir.Path, "stoat-2026-12-04.2.jsonl")));
        Assert.Equal(1100, new FileInfo(Path.Join(_dir.Path, "stoat-2026-12-04.jsonl")).Length);
        Assert.Equal(1100, new FileInfo(Path.Join(_dir.Path, "stoat-2026-12-04.1.jsonl")).Length);
    }

    [Fact]
    public async Task Write_failures_never_crash_logger_or_dispose()
    {
        Directory.CreateDirectory(_dir.Path);
        var blocker = Path.Join(_dir.Path, "not-a-dir");
        await File.WriteAllTextAsync(blocker, "file", Ct);

        await using var provider = new JsonLinesFileLoggerProvider(Path.Join(blocker, "logs"), timeProvider: _time);
        var logger = provider.CreateLogger("Fail");
        Plain(logger, LogLevel.Error, "dropped quietly");
        await provider.DisposeAsync();
    }

    private async Task<List<string>> ReadLinesAsync(string fileName)
    {
        var lines = await File.ReadAllLinesAsync(Path.Join(_dir.Path, fileName), Ct);
        return [.. lines.Where(l => l.Length > 0)];
    }

    [LoggerMessage(EventId = 4200, Level = LogLevel.Information, Message = "Opened {ConnectionId} in {Region} after {ElapsedMs} ms ({Cached})")]
    private static partial void Opened(ILogger logger, Guid connectionId, string region, int elapsedMs, bool cached);

    [LoggerMessage(EventId = 4201, Message = "{Text}")]
    private static partial void Plain(ILogger logger, LogLevel level, string text);

    [LoggerMessage(EventId = 4202, Level = LogLevel.Error, Message = "Using key {KeyId}; detail {Detail}")]
    private static partial void Failed(ILogger logger, Exception exception, string keyId, string detail);

    [LoggerMessage(EventId = 4203, Level = LogLevel.Information, Message = "Entry {Index} {Padding}")]
    private static partial void Padded(ILogger logger, int index, string padding);

    [LoggerMessage(EventId = 4204, Level = LogLevel.Information, Message = "Entry {Index}")]
    private static partial void Entry(ILogger logger, int index);
}
