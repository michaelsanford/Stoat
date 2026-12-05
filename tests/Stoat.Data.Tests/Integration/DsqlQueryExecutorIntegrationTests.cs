using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Stoat.Core.Auth;
using Stoat.Core.Connections;
using Stoat.Core.Execution;
using Stoat.Data.Auth;
using Stoat.Data.Aws;
using Stoat.Data.Execution;

namespace Stoat.Data.Tests.Integration;

/// <summary>
/// Query execution against a real Aurora DSQL cluster, gated like <see cref="DsqlClusterIntegrationTests"/>: they run
/// only when <c>STOAT_IT_CLUSTER=&lt;profile&gt;:&lt;region&gt;:&lt;clusterId&gt;</c> is set and report as skipped
/// otherwise. They never change the cluster: only SELECTs of literals, catalogue views and <c>generate_series</c>,
/// deliberate errors, <c>EXPLAIN ANALYZE</c> of a SELECT, and one <c>CREATE TABLE</c> on a read-only connection that
/// must be refused (dropped and failed if it is not). Where DSQL behaviour is unconfirmed the assertion is loose and
/// the outcome is written to the test output.
/// </summary>
public sealed class DsqlQueryExecutorIntegrationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Write(string message) => TestContext.Current.TestOutputHelper?.WriteLine(message);

    private static ConnectionProfile Connection(bool readOnly = true)
    {
        var value = Environment.GetEnvironmentVariable(DsqlClusterIntegrationTests.EnvironmentVariable);
        if (string.IsNullOrWhiteSpace(value))
        {
            Assert.Skip($"{DsqlClusterIntegrationTests.EnvironmentVariable} is not set (format <profile>:<region>:<clusterId>).");
        }

        var parts = value.Split(':', StringSplitOptions.TrimEntries);
        Assert.True(parts.Length == 3 && parts.All(p => p.Length > 0), $"{DsqlClusterIntegrationTests.EnvironmentVariable} must be <profile>:<region>:<clusterId>.");
        return ConnectionProfile.CreateDefault(EnvironmentKind.Dev, parts[0], parts[1], parts[2], "integration") with { ReadOnly = readOnly };
    }

    private static IQueryExecutor Create(ConnectionProfile connection)
    {
        var resolver = new AwsCredentialResolver(NullLogger<AwsCredentialResolver>.Instance);
        var tokens = new DsqlAuthTokenProvider(resolver, TimeProvider.System, NullLogger<DsqlAuthTokenProvider>.Instance);
        return new DsqlQueryExecutorFactory(NullLoggerFactory.Instance).Create(new DirectTokenSession(connection, tokens));
    }

    private static Task<QueryBatchResult> Run(IQueryExecutor executor, params string[] statements) =>
        executor.ExecuteAsync(new QueryRequest(statements), Ct);

    private static void Dump(QueryBatchResult result)
    {
        foreach (var s in result.Completed)
        {
            Write($"#{s.StatementIndex} {s.CommandTag} affected={s.RowsAffected?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-"} rows={s.Rows.Count} truncated={s.Truncated} {s.Elapsed.TotalMilliseconds:F0} ms");
            Write("  columns: " + string.Join(", ", s.Columns.Select(c => $"{c.Name} {c.DataType} {c.Kind}")));
            foreach (var row in s.Rows.Take(5))
            {
                Write("  " + string.Join(" | ", row.Select(v => v is null ? "NULL" : $"{Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)} ({v.GetType().Name})")));
            }

            foreach (var n in s.Notices)
            {
                Write($"  notice {n.Severity} {n.SqlState} {n.Message}");
            }
        }

        if (result.Error is { } e)
        {
            Write($"error #{e.StatementIndex} {e.Kind} {e.SqlState} at {e.Position?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-"}: {e.Message} (detail: {e.Detail}; hint: {e.Hint})");
        }
    }

    [Fact]
    public async Task ReadsTypedValues()
    {
        await using var executor = Create(Connection());

        var result = await Run(
            executor,
            "SELECT 1::int8 AS i, 1.5::numeric(12,2) AS n, true AS b, 'x'::text AS t, now() AS ts, current_date AS d, " +
            "'1 day'::interval AS iv, '{\"a\":1}'::jsonb AS j, gen_random_uuid() AS u, ARRAY[1,2] AS a, NULL AS z");

        Dump(result);
        Assert.True(result.Succeeded);
        var statement = Assert.Single(result.Completed);
        Assert.Equal("SELECT 1", statement.CommandTag);
        Assert.Null(statement.RowsAffected);
        var row = Assert.Single(statement.Rows);
        Assert.Equal(1L, row[0]);
        Assert.Equal(1.50m, row[1]);
        Assert.Equal(true, row[2]);
        Assert.Equal("x", row[3]);
        Assert.Equal(TimeSpan.Zero, Assert.IsType<DateTimeOffset>(row[4]).Offset);
        Assert.IsType<DateOnly>(row[5]);
        Assert.Equal(TimeSpan.FromDays(1), row[6]);
        Assert.Equal("{\"a\": 1}", row[7]);
        Assert.IsType<Guid>(row[8]);
        Assert.Equal("{1,2}", row[9]);
        Assert.Null(row[10]);

        Assert.Equal(
            [ResultValueKind.Number, ResultValueKind.Number, ResultValueKind.Boolean, ResultValueKind.Text, ResultValueKind.Timestamp, ResultValueKind.Date,
                ResultValueKind.Interval, ResultValueKind.Json, ResultValueKind.Uuid, ResultValueKind.Array, ResultValueKind.Text],
            statement.Columns.Select(c => c.Kind));
        Assert.Equal("numeric(12,2)", statement.Columns[1].DataType.Replace(" ", string.Empty, StringComparison.Ordinal));
    }

    [Fact]
    public async Task SyntaxErrorReportsItsPosition()
    {
        await using var executor = Create(Connection());

        var result = await Run(executor, "SELECT 1", "SELEC 1");

        Dump(result);
        Assert.Single(result.Completed);
        var error = Assert.IsType<QueryError>(result.Error);
        Assert.Equal(1, error.StatementIndex);
        Assert.Equal("42601", error.SqlState);
        Assert.Equal(QueryErrorKind.Syntax, error.Kind);
        Assert.Equal(1, error.Position);
    }

    [Fact]
    public async Task UndefinedTableIsUndefinedObject()
    {
        await using var executor = Create(Connection());

        var result = await Run(executor, $"SELECT * FROM stoat_missing_{Guid.NewGuid():N}");

        Dump(result);
        var error = Assert.IsType<QueryError>(result.Error);
        Assert.Equal("42P01", error.SqlState);
        Assert.Equal(QueryErrorKind.UndefinedObject, error.Kind);
        Assert.Equal(15, error.Position);
    }

    [Fact]
    public async Task ExplainAnalyzeReturnsThePlan()
    {
        await using var executor = Create(Connection());

        var result = await executor.ExecuteAsync(new QueryRequest(["SELECT count(*) FROM generate_series(1, 1000)"], QueryMode.Explain), Ct);

        Dump(result);
        Assert.True(result.Succeeded, result.Error?.Message);
        var plan = Assert.Single(result.Completed);
        var column = Assert.Single(plan.Columns);
        Assert.Equal("QUERY PLAN", column.Name);
        Assert.Equal(ResultValueKind.Text, column.Kind);
        Assert.NotEmpty(plan.Rows);
        Assert.Equal("EXPLAIN", plan.CommandTag);
    }

    [Fact]
    public async Task ExplainErrorPositionIsRelativeToTheStatement()
    {
        await using var executor = Create(Connection());

        var result = await executor.ExecuteAsync(new QueryRequest([$"SELECT * FROM stoat_missing_{Guid.NewGuid():N}"], QueryMode.Explain), Ct);

        Dump(result);
        var error = Assert.IsType<QueryError>(result.Error);
        Assert.Equal(QueryErrorKind.UndefinedObject, error.Kind);
        Assert.Equal(15, error.Position);
    }

    [Fact]
    public async Task TruncatesAtMaxRowsAndCarriesOn()
    {
        await using var executor = Create(Connection());
        var stopwatch = Stopwatch.StartNew();

        var result = await executor.ExecuteAsync(
            new QueryRequest(["SELECT g FROM generate_series(1, 100000) g", "SELECT 2"], MaxRows: 1000),
            Ct);

        Write($"took {stopwatch.ElapsedMilliseconds} ms");
        Dump(result);
        Assert.True(result.Succeeded, result.Error?.Message);
        Assert.Equal(2, result.Completed.Count);
        Assert.True(result.Completed[0].Truncated);
        Assert.Equal(1000, result.Completed[0].Rows.Count);
        Assert.Equal(2L, Assert.Single(result.Completed[1].Rows)[0]);
    }

    [Fact]
    public async Task CancelsALongQuery()
    {
        await using var executor = Create(Connection());

        // pg_sleep may not be available on DSQL; fall back to a large cross join.
        var probe = await Run(executor, "SELECT pg_sleep(0)");
        Dump(probe);
        var longQuery = probe.Succeeded
            ? "SELECT pg_sleep(60)"
            : "SELECT count(*) FROM generate_series(1, 100000) a, generate_series(1, 100000) b";
        Write($"long query: {longQuery}");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromSeconds(2));
        var stopwatch = Stopwatch.StartNew();

        var thrown = await Record.ExceptionAsync(() => executor.ExecuteAsync(new QueryRequest([longQuery]), cts.Token));

        Write($"cancel returned after {stopwatch.ElapsedMilliseconds} ms: {thrown?.GetType().Name ?? "no exception"}");
        Assert.IsAssignableFrom<OperationCanceledException>(thrown);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(20), "Cancellation took too long.");

        var after = await Run(executor, "SELECT 1");
        Dump(after);
        Assert.True(after.Succeeded, after.Error?.Message);
    }

    [Fact]
    public async Task WriteOnAReadOnlyConnectionIsRefused()
    {
        var connection = Connection(readOnly: true);
        await using var executor = Create(connection);
        var table = $"stoat_it_never_{Guid.NewGuid():N}";

        var result = await Run(executor, "SELECT 1", $"CREATE TABLE {table} (id int PRIMARY KEY)");

        Dump(result);
        if (result.Succeeded)
        {
            await using var cleanup = Create(connection with { ReadOnly = false });
            await Run(cleanup, $"DROP TABLE IF EXISTS {table}");
            Assert.Fail("A read-only connection accepted CREATE TABLE.");
        }

        var error = result.Error!;
        Assert.Equal(1, error.StatementIndex);
        Assert.Equal(QueryErrorKind.ReadOnly, error.Kind);
        Assert.Equal("25006", error.SqlState);
    }

    [Fact]
    public async Task ReadOnlyEscapeIsRefusedWithoutRunning()
    {
        await using var executor = Create(Connection(readOnly: true));

        var result = await Run(executor, "SELECT 1", "SET SESSION CHARACTERISTICS AS TRANSACTION READ WRITE");

        Dump(result);
        Assert.Empty(result.Completed);
        Assert.Equal(QueryErrorKind.ReadOnly, result.Error?.Kind);
        Assert.Null(result.Error?.SqlState);
    }

    [Fact]
    public async Task ExplicitTransactionBatchHolds()
    {
        // Read-write connection, but the batch only reads.
        await using var executor = Create(Connection(readOnly: false));

        var result = await Run(executor, "BEGIN", "SELECT 1", "COMMIT");

        Dump(result);
        Assert.True(result.Succeeded, result.Error?.Message);
        Assert.Equal(["BEGIN", "SELECT 1", "COMMIT"], result.Completed.Select(s => s.CommandTag));
    }

    /// <summary>A minimal token session: a fresh token per request, no background refresh.</summary>
    private sealed class DirectTokenSession(ConnectionProfile connection, IAuthTokenProvider tokens) : ITokenSession
    {
        public ConnectionProfile Connection { get; } = connection;

        public TokenStatus Status => new(TokenState.None, null, null);

        public event EventHandler<TokenStatus>? StatusChanged
        {
            add { }
            remove { }
        }

        public Task<AuthToken> GetTokenAsync(CancellationToken cancellationToken) => tokens.GenerateAsync(Connection, cancellationToken);

        public Task RefreshNowAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
