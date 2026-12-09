using Stoat.Core.History;
using Stoat.Core.Logging;

namespace Stoat.Core.Tests.History;

public sealed class QueryHistoryStoreTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 5, 9, 30, 0, TimeSpan.Zero);

    private readonly TempDirectory _temp = new();
    private readonly JsonLinesQueryHistoryStore _store;
    private readonly Guid _connection = Guid.NewGuid();

    public QueryHistoryStoreTests()
    {
        _store = new JsonLinesQueryHistoryStore(_temp.Path);
    }

    public void Dispose()
    {
        _store.Dispose();
        _temp.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private QueryHistoryEntry Entry(int n, Guid? connection = null, string? sql = null) => new(
        connection ?? _connection,
        Start.AddSeconds(n),
        sql ?? $"SELECT {n}",
        QueryOutcome.Succeeded,
        TimeSpan.FromMilliseconds(n),
        n,
        null);

    private async Task AppendManyAsync(IQueryHistoryStore store, int count)
    {
        for (var i = 0; i < count; i++)
        {
            await store.AppendAsync(Entry(i), Ct);
        }
    }

    private int LinesOnDisk() => File.ReadAllLines(_store.FilePathFor(_connection)).Count(l => l.Length > 0);

    [Fact]
    public async Task Missing_file_loads_empty_and_creates_nothing()
    {
        Assert.Empty(await _store.LoadAsync(_connection, Ct));
        Assert.False(Directory.Exists(_temp.Path));
    }

    [Fact]
    public async Task Round_trips_every_field()
    {
        var entry = new QueryHistoryEntry(_connection, Start, "SELECT * FROM acme.orders\nWHERE id = 'é'", QueryOutcome.Failed, TimeSpan.FromSeconds(1.5), null, "42P01");
        await _store.AppendAsync(entry, Ct);

        Assert.Equal(entry, Assert.Single(await _store.LoadAsync(_connection, Ct)));
        Assert.Equal(entry, Assert.Single(await new JsonLinesQueryHistoryStore(_temp.Path).LoadAsync(_connection, Ct)));
    }

    [Fact]
    public async Task Writes_one_line_per_entry_with_readable_outcome()
    {
        await AppendManyAsync(_store, 3);
        var lines = File.ReadAllLines(_store.FilePathFor(_connection));
        Assert.Equal(3, lines.Length);
        Assert.All(lines, l => Assert.Contains("\"outcome\":\"Succeeded\"", l, StringComparison.Ordinal));
        Assert.EndsWith(_connection.ToString("N") + ".jsonl", _store.FilePathFor(_connection), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Loads_newest_first()
    {
        await AppendManyAsync(_store, 5);
        var loaded = await _store.LoadAsync(_connection, Ct);
        Assert.Equal(["SELECT 4", "SELECT 3", "SELECT 2", "SELECT 1", "SELECT 0"], loaded.Select(e => e.Sql));
    }

    [Fact]
    public async Task Caps_history_and_rewrites_when_slack_is_used_up()
    {
        const int below = QueryHistory.MaxEntries + QueryHistory.CompactionSlack - 1;
        await AppendManyAsync(_store, below);
        Assert.Equal(below, LinesOnDisk());

        var loaded = await _store.LoadAsync(_connection, Ct);
        Assert.Equal(QueryHistory.MaxEntries, loaded.Count);
        Assert.Equal($"SELECT {below - 1}", loaded[0].Sql);

        await _store.AppendAsync(Entry(9999), Ct);
        Assert.Equal(QueryHistory.MaxEntries, LinesOnDisk());
        loaded = await _store.LoadAsync(_connection, Ct);
        Assert.Equal(QueryHistory.MaxEntries, loaded.Count);
        Assert.Equal("SELECT 9999", loaded[0].Sql);
        Assert.Equal($"SELECT {below - QueryHistory.MaxEntries + 1}", loaded[^1].Sql);
        Assert.Empty(Directory.GetFiles(_temp.Path, "*.tmp"));
    }

    [Fact]
    public async Task A_new_instance_counts_existing_lines_before_compacting()
    {
        await AppendManyAsync(_store, QueryHistory.MaxEntries + QueryHistory.CompactionSlack - 1);
        using var other = new JsonLinesQueryHistoryStore(_temp.Path);
        await other.AppendAsync(Entry(9999), Ct);
        Assert.Equal(QueryHistory.MaxEntries, LinesOnDisk());
    }

    [Fact]
    public async Task Skips_corrupt_lines()
    {
        await _store.AppendAsync(Entry(1), Ct);
        var path = _store.FilePathFor(_connection);
        await File.AppendAllTextAsync(path, "not json\n{\"sql\":null,\"outcome\":\"Succeeded\"}\n{\"truncated\":\n\n[1,2]\n", Ct);
        await _store.AppendAsync(Entry(2), Ct);

        var loaded = await new JsonLinesQueryHistoryStore(_temp.Path).LoadAsync(_connection, Ct);
        Assert.Equal(["SELECT 2", "SELECT 1"], loaded.Select(e => e.Sql));
    }

    [Fact]
    public async Task A_torn_last_line_does_not_swallow_the_next_entry()
    {
        await _store.AppendAsync(Entry(1), Ct);
        await File.AppendAllTextAsync(_store.FilePathFor(_connection), "{\"connectionId\":\"", Ct);

        using var reopened = new JsonLinesQueryHistoryStore(_temp.Path);
        await reopened.AppendAsync(Entry(2), Ct);

        Assert.Equal(["SELECT 2", "SELECT 1"], (await reopened.LoadAsync(_connection, Ct)).Select(e => e.Sql));
    }

    [Fact]
    public async Task Redacts_credentials_before_writing()
    {
        const string secret = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";
        await _store.AppendAsync(Entry(1, sql: $"SELECT set_config('x', 'aws_secret_access_key={secret}', false) -- AKIAIOSFODNN7EXAMPLE"), Ct);

        var raw = await File.ReadAllTextAsync(_store.FilePathFor(_connection), Ct);
        Assert.DoesNotContain(secret, raw, StringComparison.Ordinal);
        Assert.DoesNotContain("AKIAIOSFODNN7EXAMPLE", raw, StringComparison.Ordinal);

        var sql = Assert.Single(await _store.LoadAsync(_connection, Ct)).Sql;
        Assert.Contains(Redactor.Mask, sql, StringComparison.Ordinal);
        Assert.StartsWith("SELECT set_config(", sql, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Truncates_huge_sql()
    {
        var huge = "SELECT '" + new string('x', QueryHistory.MaxSqlLength * 2) + "'";
        await _store.AppendAsync(Entry(1, sql: huge), Ct);

        var sql = Assert.Single(await _store.LoadAsync(_connection, Ct)).Sql;
        Assert.Equal(QueryHistory.MaxSqlLength + QueryHistory.TruncationNote.Length, sql.Length);
        Assert.EndsWith(QueryHistory.TruncationNote, sql, StringComparison.Ordinal);
        Assert.StartsWith(huge[..QueryHistory.MaxSqlLength], sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Truncation_never_splits_a_surrogate_pair()
    {
        var sql = new string('x', QueryHistory.MaxSqlLength - 1) + "\U0001F600" + "tail";
        var prepared = QueryHistory.Prepare(Entry(1, sql: sql));
        Assert.Equal(new string('x', QueryHistory.MaxSqlLength - 1) + QueryHistory.TruncationNote, prepared.Sql);
    }

    [Fact]
    public void Prepare_returns_the_same_entry_when_nothing_changes()
    {
        var entry = Entry(1);
        Assert.Same(entry, QueryHistory.Prepare(entry));
    }

    [Fact]
    public async Task Clear_forgets_one_connection_only()
    {
        var other = Guid.NewGuid();
        await _store.AppendAsync(Entry(1), Ct);
        await _store.AppendAsync(Entry(2, other), Ct);

        await _store.ClearAsync(_connection, Ct);

        Assert.Empty(await _store.LoadAsync(_connection, Ct));
        Assert.False(File.Exists(_store.FilePathFor(_connection)));
        Assert.Single(await _store.LoadAsync(other, Ct));

        await _store.ClearAsync(Guid.NewGuid(), Ct);
        await _store.AppendAsync(Entry(3), Ct);
        Assert.Equal("SELECT 3", Assert.Single(await _store.LoadAsync(_connection, Ct)).Sql);
    }

    [Fact]
    public async Task Clear_before_any_write_is_harmless() => await _store.ClearAsync(_connection, Ct);

    [Fact]
    public async Task Keeps_connections_separate()
    {
        var other = Guid.NewGuid();
        await _store.AppendAsync(Entry(1), Ct);
        await _store.AppendAsync(Entry(2, other), Ct);
        await _store.AppendAsync(Entry(3), Ct);

        Assert.Equal(["SELECT 3", "SELECT 1"], (await _store.LoadAsync(_connection, Ct)).Select(e => e.Sql));
        Assert.Equal(["SELECT 2"], (await _store.LoadAsync(other, Ct)).Select(e => e.Sql));
        Assert.Equal(2, Directory.GetFiles(_temp.Path, "*.jsonl").Length);
    }

    [Fact]
    public async Task Concurrent_appends_are_all_kept()
    {
        await Task.WhenAll(Enumerable.Range(0, 200).Select(i => Task.Run(() => _store.AppendAsync(Entry(i), Ct), Ct)));

        var loaded = await _store.LoadAsync(_connection, Ct);
        Assert.Equal(200, loaded.Count);
        Assert.Equal(200, loaded.Select(e => e.Sql).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(200, LinesOnDisk());
    }

    [Fact]
    public async Task Concurrent_appends_across_the_cap_stay_capped()
    {
        await Task.WhenAll(Enumerable.Range(0, 1200).Select(i => Task.Run(() => _store.AppendAsync(Entry(i), Ct), Ct)));

        Assert.Equal(QueryHistory.MaxEntries, (await _store.LoadAsync(_connection, Ct)).Count);
        Assert.True(LinesOnDisk() < QueryHistory.MaxEntries + QueryHistory.CompactionSlack);
    }

    [Fact]
    public async Task Honours_cancellation()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _store.AppendAsync(Entry(1), cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _store.LoadAsync(_connection, cancelled.Token));
        Assert.Empty(await _store.LoadAsync(_connection, Ct));
    }

    [Fact]
    public async Task Failed_append_invalidates_cached_line_count_so_next_append_succeeds()
    {
        await _store.AppendAsync(Entry(1), Ct);
        var path = _store.FilePathFor(_connection);
        File.Delete(path);
        Directory.CreateDirectory(path);

        await Assert.ThrowsAnyAsync<Exception>(() => _store.AppendAsync(Entry(2), Ct));
        Directory.Delete(path);

        await _store.AppendAsync(Entry(3), Ct);
        var loaded = await _store.LoadAsync(_connection, Ct);
        Assert.Single(loaded);
        Assert.Equal("SELECT 3", loaded[0].Sql);
    }

    [Fact]
    public void Rejects_a_blank_directory() => Assert.Throws<ArgumentException>(() => new JsonLinesQueryHistoryStore(" "));

    // In memory

    [Fact]
    public async Task In_memory_store_behaves_like_the_file_store()
    {
        var store = new InMemoryQueryHistoryStore();
        var other = Guid.NewGuid();
        Assert.Empty(await store.LoadAsync(_connection, Ct));

        await store.AppendAsync(Entry(1), Ct);
        await store.AppendAsync(Entry(2, other), Ct);
        await store.AppendAsync(Entry(3, sql: "SELECT 'password=hunter2'"), Ct);

        var loaded = await store.LoadAsync(_connection, Ct);
        Assert.Equal(2, loaded.Count);
        Assert.Equal($"SELECT 'password={Redactor.Mask}'", loaded[0].Sql);
        Assert.Equal("SELECT 1", loaded[1].Sql);

        await store.ClearAsync(_connection, Ct);
        Assert.Empty(await store.LoadAsync(_connection, Ct));
        Assert.Single(await store.LoadAsync(other, Ct));
    }

    [Fact]
    public async Task In_memory_store_caps_and_truncates()
    {
        var store = new InMemoryQueryHistoryStore();
        await AppendManyAsync(store, QueryHistory.MaxEntries + 10);
        var loaded = await store.LoadAsync(_connection, Ct);
        Assert.Equal(QueryHistory.MaxEntries, loaded.Count);
        Assert.Equal($"SELECT {QueryHistory.MaxEntries + 9}", loaded[0].Sql);
        Assert.Equal("SELECT 10", loaded[^1].Sql);

        await store.AppendAsync(Entry(1, sql: new string('x', QueryHistory.MaxSqlLength + 1)), Ct);
        Assert.EndsWith(QueryHistory.TruncationNote, (await store.LoadAsync(_connection, Ct))[0].Sql, StringComparison.Ordinal);
    }

    [Fact]
    public async Task In_memory_store_honours_cancellation()
    {
        var store = new InMemoryQueryHistoryStore();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.AppendAsync(Entry(1), cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.LoadAsync(_connection, cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.ClearAsync(_connection, cancelled.Token));
    }
}
