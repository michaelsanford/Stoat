using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Stoat.Core.Auth;
using Stoat.Core.Connections;
using Stoat.Core.Execution;
using Stoat.Data.Aws;
using Stoat.Data.Execution;

namespace Stoat.Data.Tests.Execution;

public sealed class DsqlQueryExecutorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static PostgresException Pg(string sqlState, string message = "boom", int position = 0) =>
        new(message, "ERROR", "ERROR", sqlState, null, null, position);

    [Fact]
    public async Task ValidationRejectsInvalidRequests()
    {
        var source = new FakeExecutionSource(Profiles.Create());
        await using var executor = new DsqlQueryExecutor(source, NullLogger.Instance);

        await Assert.ThrowsAsync<ArgumentNullException>(() => executor.ExecuteAsync(null!, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => executor.ExecuteAsync(new QueryRequest([]), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => executor.ExecuteAsync(new QueryRequest(["   "]), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => executor.ExecuteAsync(new QueryRequest(["SELECT 1", "SELECT 2"], QueryMode.Explain), Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => executor.ExecuteAsync(new QueryRequest(["SELECT 1"], MaxRows: 0), Ct));
    }

    [Fact]
    public async Task DisposeIsIdempotentAndRejectsSubsequentExecutions()
    {
        var source = new FakeExecutionSource(Profiles.Create());
        var executor = new DsqlQueryExecutor(source, NullLogger.Instance);

        await executor.DisposeAsync();
        await executor.DisposeAsync();

        Assert.Equal(1, source.DisposeCalls);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => executor.ExecuteAsync(new QueryRequest(["SELECT 1"]), Ct));
    }

    [Fact]
    public async Task FactoryValidatesArgumentsAndCreatesExecutor()
    {
        Assert.Throws<ArgumentNullException>(() => new DsqlQueryExecutorFactory(null!));

        var factory = new DsqlQueryExecutorFactory(NullLoggerFactory.Instance);
        Assert.Throws<ArgumentNullException>(() => factory.Create(null!));

        var profile = Profiles.Create(readOnly: true);
        await using var executor = factory.Create(new FakeTokenSession(profile));
        Assert.Equal(profile, executor.Connection);
    }

    [Theory]
    [InlineData(QueryMode.Run)]
    [InlineData(QueryMode.Explain)]
    public async Task ReadOnlyRefusesEscapesBeforeRunningAnything(QueryMode mode)
    {
        var source = new FakeExecutionSource(Profiles.Create(readOnly: true));
        await using var executor = new DsqlQueryExecutor(source, NullLogger.Instance);

        var result = await executor.ExecuteAsync(new QueryRequest(["SET SESSION CHARACTERISTICS AS TRANSACTION READ WRITE"], mode), Ct);

        Assert.Empty(result.Completed);
        Assert.NotNull(result.Error);
        Assert.Equal(QueryErrorKind.ReadOnly, result.Error.Kind);
        Assert.Equal(DsqlQueryExecutor.ReadOnlyEscapeMessage, result.Error.Message);
        Assert.Empty(source.Sessions[0].ControlSql);
        Assert.Empty(source.Sessions[0].ExecutedSql);
    }

    [Fact]
    public async Task WrapperModeRefusesTransactionControlAcrossWholeBatchBeforeStarting()
    {
        var source = new FakeExecutionSource(Profiles.Create(readOnly: true));
        await using var executor = new DsqlQueryExecutor(source, NullLogger.Instance);

        var result = await executor.ExecuteAsync(new QueryRequest(["SELECT 1", "BEGIN"]), Ct);

        Assert.Empty(result.Completed);
        Assert.NotNull(result.Error);
        Assert.Equal(1, result.Error.StatementIndex);
        Assert.Equal(QueryErrorKind.ReadOnly, result.Error.Kind);
        Assert.Equal(DsqlQueryExecutor.ReadOnlyTransactionControlMessage, result.Error.Message);
        Assert.Empty(source.Sessions[0].ControlSql);
        Assert.Empty(source.Sessions[0].ExecutedSql);
    }

    [Fact]
    public async Task WrapperModeWrapsBatchInReadOnlyTransactionAndCommits()
    {
        var source = new FakeExecutionSource(Profiles.Create(readOnly: true));
        source.NextSession.OnReader = sql => FakeResultReader.Rows([new ResultColumn("n", "int4", ResultValueKind.Number)], [ValueReader.ColumnParser.Int64], [["42"]]);
        await using var executor = new DsqlQueryExecutor(source, NullLogger.Instance);

        var result = await executor.ExecuteAsync(new QueryRequest(["SELECT 42", "SELECT 43"]), Ct);

        Assert.Null(result.Error);
        Assert.Equal(2, result.Completed.Count);
        Assert.Equal(42L, result.Completed[0].Rows[0][0]);
        Assert.Equal(["START TRANSACTION READ ONLY", "COMMIT"], source.Sessions[0].ControlSql);
        Assert.Equal(["SELECT 42", "SELECT 43"], source.Sessions[0].ExecutedSql);
    }

    [Fact]
    public async Task WrapperModeRollsBackOnStatementFailureAndReturnsPartialCompleted()
    {
        var source = new FakeExecutionSource(Profiles.Create(readOnly: true));
        source.NextSession.OnReader = sql => sql == "SELECT 1"
            ? FakeResultReader.Command(StatementType.Select, 1)
            : throw Pg("25006", "cannot execute CREATE TABLE in a read-only transaction");
        await using var executor = new DsqlQueryExecutor(source, NullLogger.Instance);

        var result = await executor.ExecuteAsync(new QueryRequest(["SELECT 1", "CREATE TABLE t (id int)"]), Ct);

        Assert.Single(result.Completed);
        Assert.NotNull(result.Error);
        Assert.Equal(1, result.Error.StatementIndex);
        Assert.Equal(QueryErrorKind.ReadOnly, result.Error.Kind);
        Assert.Equal(["START TRANSACTION READ ONLY", "ROLLBACK"], source.Sessions[0].ControlSql);
    }

    [Fact]
    public async Task WrapperModeReturnsErrorWhenStartOrCommitFails()
    {
        var startFailSource = new FakeExecutionSource(Profiles.Create(readOnly: true));
        startFailSource.NextSession.OnControl = (sql, _) =>
        {
            if (sql == "START TRANSACTION READ ONLY")
            {
                throw Pg("08006", "connection lost");
            }
        };
        await using var startFailExec = new DsqlQueryExecutor(startFailSource, NullLogger.Instance);
        var startResult = await startFailExec.ExecuteAsync(new QueryRequest(["SELECT 1"]), Ct);
        Assert.Empty(startResult.Completed);
        Assert.Equal(QueryErrorKind.Connection, startResult.Error?.Kind);

        var commitFailSource = new FakeExecutionSource(Profiles.Create(readOnly: true));
        commitFailSource.NextSession.OnControl = (sql, _) =>
        {
            if (sql == "COMMIT")
            {
                throw Pg("40001", "serialization failure");
            }
        };
        commitFailSource.NextSession.OnReader = _ => FakeResultReader.Command(StatementType.Select, 0);
        await using var commitFailExec = new DsqlQueryExecutor(commitFailSource, NullLogger.Instance);
        var commitResult = await commitFailExec.ExecuteAsync(new QueryRequest(["SELECT 1"]), Ct);
        Assert.Single(commitResult.Completed);
        Assert.Equal(QueryErrorKind.Conflict, commitResult.Error?.Kind);
        Assert.Equal(["START TRANSACTION READ ONLY", "COMMIT", "ROLLBACK"], commitFailSource.Sessions[0].ControlSql);
    }

    [Fact]
    public async Task ReadOnlyConnectionAlwaysRunsInsideAReadOnlyTransaction()
    {
        var source = new FakeExecutionSource(Profiles.Create(readOnly: true));
        source.NextSession.OnReader = _ => FakeResultReader.Command(StatementType.Select, 1);
        await using var executor = new DsqlQueryExecutor(source, NullLogger.Instance);

        // A quoted, concatenated set_config passes the client's checks; the server's read-only transaction refuses it.
        var result = await executor.ExecuteAsync(new QueryRequest(["SELECT \"set_config\"('default_transaction_' || 'read_only', 'off', false)", "CALL maybe_mutate()"]), Ct);

        Assert.Null(result.Error);
        Assert.Equal(["START TRANSACTION READ ONLY", "COMMIT"], source.Sessions[0].ControlSql);
    }

    [Fact]
    public async Task ReadOnlyTransactionRequestWrapsAWritableConnectionAndReportsTheServersRefusal()
    {
        var source = new FakeExecutionSource(Profiles.Create(readOnly: false));
        source.NextSession.OnReader = sql => sql == "SELECT 1"
            ? FakeResultReader.Command(StatementType.Select, 1)
            : throw Pg("25006", "cannot execute nextval() in a read-only transaction");
        await using var executor = new DsqlQueryExecutor(source, NullLogger.Instance);

        var result = await executor.ExecuteAsync(new QueryRequest(["SELECT 1", "SELECT nextval('s')"], ReadOnlyTransaction: true), Ct);

        Assert.Equal(QueryErrorKind.ReadOnly, result.Error?.Kind);
        Assert.Equal("25006", result.Error?.SqlState);
        Assert.Equal(["START TRANSACTION READ ONLY", "ROLLBACK"], source.Sessions[0].ControlSql);
    }

    [Fact]
    public async Task WritableConnectionRunsWithoutAWrapperByDefault()
    {
        var source = new FakeExecutionSource(Profiles.Create(readOnly: false));
        source.NextSession.OnReader = _ => FakeResultReader.Command(StatementType.Insert, 1);
        await using var executor = new DsqlQueryExecutor(source, NullLogger.Instance);

        var result = await executor.ExecuteAsync(new QueryRequest(["INSERT INTO t VALUES (1)"]), Ct);

        Assert.Null(result.Error);
        Assert.Empty(source.Sessions[0].ControlSql);
    }

    [Fact]
    public async Task ExplainWrapsInBeginRollbackAndShiftsErrorPosition()
    {
        var rwSource = new FakeExecutionSource(Profiles.Create(readOnly: false));
        rwSource.NextSession.OnReader = sql =>
        {
            Assert.Equal("EXPLAIN ANALYZE SELECT * FROM missing", sql);
            throw Pg("42P01", "relation \"missing\" does not exist", position: DsqlQueryExecutor.ExplainPrefix.Length + 15);
        };
        await using var rwExec = new DsqlQueryExecutor(rwSource, NullLogger.Instance);

        var result = await rwExec.ExecuteAsync(new QueryRequest(["SELECT * FROM missing"], QueryMode.Explain), Ct);

        Assert.NotNull(result.Error);
        Assert.Equal(15, result.Error.Position);
        Assert.Equal(["BEGIN", "ROLLBACK"], rwSource.Sessions[0].ControlSql);

        var roSource = new FakeExecutionSource(Profiles.Create(readOnly: true));
        roSource.NextSession.OnReader = _ => FakeResultReader.Rows([new ResultColumn("QUERY PLAN", "text", ResultValueKind.Text)], [ValueReader.ColumnParser.Text], [["Seq Scan"]]);
        await using var roExec = new DsqlQueryExecutor(roSource, NullLogger.Instance);

        var roResult = await roExec.ExecuteAsync(new QueryRequest(["SELECT 1"], QueryMode.Explain), Ct);
        Assert.Null(roResult.Error);
        Assert.Equal(["START TRANSACTION READ ONLY", "ROLLBACK"], roSource.Sessions[0].ControlSql);
    }

    [Fact]
    public async Task ExplainRollsBackOnCancellationAndClearsPoolIfRollbackFails()
    {
        using var cts = new CancellationTokenSource();
        var source = new FakeExecutionSource(Profiles.Create(readOnly: false));
        source.NextSession.OnReader = _ =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        };
        source.NextSession.OnControl = (sql, _) =>
        {
            if (sql == "ROLLBACK")
            {
                throw new NpgsqlException("rollback failed");
            }
        };
        await using var executor = new DsqlQueryExecutor(source, NullLogger.Instance);

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            executor.ExecuteAsync(new QueryRequest(["DELETE FROM orders"], QueryMode.Explain), cts.Token));

        Assert.Equal(["BEGIN", "ROLLBACK"], source.Sessions[0].ControlSql);
        Assert.Equal(1, source.ClearPoolCalls);
        Assert.True(source.Sessions[0].Disposed);
    }

    [Fact]
    public async Task TruncatedPureReadCancelsAndContinuesNextStatement()
    {
        var source = new FakeExecutionSource(Profiles.Create(readOnly: false));
        FakeResultReader? firstReader = null;
        source.NextSession.OnReader = sql =>
        {
            if (sql == "SELECT n FROM big")
            {
                firstReader = FakeResultReader.Rows(
                    [new ResultColumn("n", "int4", ResultValueKind.Number)],
                    [ValueReader.ColumnParser.Int64],
                    [["1"], ["2"], ["3"]],
                    nextResultThrows: Pg(PostgresErrorCodes.QueryCanceled, "canceling statement due to user request"));
                return firstReader;
            }

            return FakeResultReader.Rows(
                [new ResultColumn("ok", "int4", ResultValueKind.Number)],
                [ValueReader.ColumnParser.Int64],
                [["99"]]);
        };
        await using var executor = new DsqlQueryExecutor(source, NullLogger.Instance);

        var result = await executor.ExecuteAsync(new QueryRequest(["SELECT n FROM big", "SELECT 99"], MaxRows: 2), Ct);

        Assert.Null(result.Error);
        Assert.Equal(2, result.Completed.Count);
        Assert.True(result.Completed[0].Truncated);
        Assert.Equal(2, result.Completed[0].Rows.Count);
        Assert.Equal("SELECT 2", result.Completed[0].CommandTag);
        Assert.True(firstReader!.CancelCalled);
        Assert.Equal(99L, result.Completed[1].Rows[0][0]);
    }

    [Fact]
    public async Task LongValuesAreCutAndTheBatchStopsAtItsMemoryBudget()
    {
        var source = new FakeExecutionSource(Profiles.Create(readOnly: false));
        var big = new string('x', ResultLimits.MaxValueChars + 10);
        source.NextSession.OnReader = sql => sql == "SELECT 2"
            ? FakeResultReader.Rows([new ResultColumn("n", "int4", ResultValueKind.Number)], [ValueReader.ColumnParser.Int64], [["2"]])
            : new FakeResultReader(
                [new ResultColumn("doc", "jsonb", ResultValueKind.Json)],
                [ValueReader.ColumnParser.Text],
                rowCount: 10,
                cellProvider: (_, _) => big,
                nextResultThrows: Pg(PostgresErrorCodes.QueryCanceled, "canceling statement due to user request"));
        await using var executor = new DsqlQueryExecutor(source, NullLogger.Instance) { MaxBatchBytes = 300_000 };

        var result = await executor.ExecuteAsync(new QueryRequest(["SELECT doc FROM t", "SELECT 2"]), Ct);

        Assert.Null(result.Error);
        var first = result.Completed[0];
        Assert.True(first.Truncated);
        Assert.True(first.SizeLimited);
        Assert.Equal(3, first.Rows.Count);
        var value = Assert.IsType<string>(first.Rows[0][0]);
        Assert.EndsWith(ResultLimits.CutMarker(big.Length), value, StringComparison.Ordinal);
        Assert.Equal(ResultLimits.MaxValueChars + ResultLimits.CutMarker(big.Length).Length, value.Length);

        // The budget is the batch's: a later statement keeps nothing more.
        Assert.True(result.Completed[1].SizeLimited);
        Assert.Empty(result.Completed[1].Rows);
    }

    [Fact]
    public async Task NoticesBeyondTheCapAreCountedNotKept()
    {
        var source = new FakeExecutionSource(Profiles.Create());
        source.NextSession.OnReader = _ =>
        {
            for (var i = 0; i < ResultLimits.MaxNotices + 5; i++)
            {
                source.NextSession.RaiseNotice("NOTICE", "00000", $"n{i}");
            }

            return FakeResultReader.Command(StatementType.Select, 0);
        };
        await using var executor = new DsqlQueryExecutor(source, NullLogger.Instance);

        var result = await executor.ExecuteAsync(new QueryRequest(["DO $$ BEGIN END $$"]), Ct);

        var stmt = Assert.Single(result.Completed);
        Assert.Equal(ResultLimits.MaxNotices, stmt.Notices.Count);
        Assert.Equal(5, stmt.OmittedNotices);
    }

    [Fact]
    public async Task TruncatedWriteOrTransactionalBatchDrainsWithoutCancelling()
    {
        var source = new FakeExecutionSource(Profiles.Create(readOnly: false));
        var writeReader = FakeResultReader.Rows(
            [new ResultColumn("id", "int4", ResultValueKind.Number)],
            [ValueReader.ColumnParser.Int64],
            [["1"], ["2"]],
            statementType: StatementType.Insert,
            statementRows: 2);
        source.NextSession.OnReader = _ => writeReader;
        await using var executor = new DsqlQueryExecutor(source, NullLogger.Instance);

        var result = await executor.ExecuteAsync(new QueryRequest(["INSERT INTO t VALUES (1), (2) RETURNING id"], MaxRows: 1), Ct);

        Assert.Null(result.Error);
        Assert.True(result.Completed[0].Truncated);
        Assert.False(writeReader.CancelCalled);
        Assert.True(writeReader.NextResultCalls > 0);
    }

    [Fact]
    public async Task DrainTimeoutDropsSessionAndReopensInANewWrapper()
    {
        var source = new FakeExecutionSource(Profiles.Create(readOnly: true));
        var session1 = source.NextSession;
        var session2 = new FakeExecutionSession
        {
            OnReader = _ => FakeResultReader.Rows(
                [new ResultColumn("n", "int4", ResultValueKind.Number)],
                [ValueReader.ColumnParser.Int64],
                [["2"]]),
        };
        source.QueuedSessions.Enqueue(session2);

        session1.OnReader = _ =>
        {
            // Simulate a server that ignores CancelRequest (NextResultAsync blocks until drain timeout),
            // the reopened connection starts a new read-only wrapper for the rest of the batch.
            return FakeResultReader.HangOnNextResult(
                [new ResultColumn("n", "int4", ResultValueKind.Number)],
                [ValueReader.ColumnParser.Int64],
                [["1"], ["2"]]);
        };

        await using var executor = new DsqlQueryExecutor(source, NullLogger.Instance, TimeSpan.FromMilliseconds(25));

        var result = await executor.ExecuteAsync(new QueryRequest(["SELECT 1", "SELECT 2"], MaxRows: 1), Ct);

        Assert.True(session1.Disposed);
        Assert.Null(result.Error);
        Assert.Equal(2, result.Completed.Count);
        Assert.Equal(["START TRANSACTION READ ONLY", "COMMIT"], session2.ControlSql);
        Assert.Equal(["SELECT 2"], session2.ExecutedSql);
    }

    [Fact]
    public async Task UnreadableColumnValueWarnsOnceAndRedactsNotices()
    {
        var logger = new ListLogger<DsqlQueryExecutor>();
        var source = new FakeExecutionSource(Profiles.Create());
        var reader = new FakeResultReader(
            [new ResultColumn("bad", "int4", ResultValueKind.Number)],
            [ValueReader.ColumnParser.Int64],
            rowCount: 2,
            isNull: (_, _) => false,
            cellProvider: (_, _) => throw new FormatException("secret-value-in-message"));
        source.NextSession.OnReader = _ =>
        {
            source.NextSession.RaiseNotice("NOTICE", "00000", "PASSWORD 'super-secret-password'");
            return reader;
        };
        await using var executor = new DsqlQueryExecutor(source, logger);

        var result = await executor.ExecuteAsync(new QueryRequest(["SELECT bad FROM t"]), Ct);

        Assert.Null(result.Error);
        var stmt = Assert.Single(result.Completed);
        Assert.Equal("(unreadable: int4)", stmt.Rows[0][0]);
        Assert.Equal("(unreadable: int4)", stmt.Rows[1][0]);
        var notice = Assert.Single(stmt.Notices);
        Assert.DoesNotContain("super-secret-password", notice.Message, StringComparison.Ordinal);

        var warnings = logger.Entries.Where(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning).ToList();
        Assert.Single(warnings);
        Assert.DoesNotContain("secret-value-in-message", logger.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AuthExceptionAndCallerCancellationPropagateDirectly()
    {
        var authSource = new FakeExecutionSource(Profiles.Create())
        {
            OpenError = new AuthException(AuthFailureKind.SsoExpired, AuthCodes.SsoTokenExpired, "SSO expired"),
        };
        await using var authExec = new DsqlQueryExecutor(authSource, NullLogger.Instance);
        var authEx = await Assert.ThrowsAsync<AuthException>(() => authExec.ExecuteAsync(new QueryRequest(["SELECT 1"]), Ct));
        Assert.Equal(AuthFailureKind.SsoExpired, authEx.Kind);

        var wrappedAuthSource = new FakeExecutionSource(Profiles.Create());
        wrappedAuthSource.NextSession.OnReader = _ =>
            throw new NpgsqlException("auth failed", new AuthException(AuthFailureKind.AccessDenied, "dsql:DbConnect", "denied"));
        await using var wrappedExec = new DsqlQueryExecutor(wrappedAuthSource, NullLogger.Instance);
        var wrapped = await Assert.ThrowsAsync<AuthException>(() => wrappedExec.ExecuteAsync(new QueryRequest(["SELECT 1"]), Ct));
        Assert.Equal(AuthFailureKind.AccessDenied, wrapped.Kind);

        using var cts = new CancellationTokenSource();
        var cancelSource = new FakeExecutionSource(Profiles.Create());
        cancelSource.NextSession.OnReader = _ =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        };
        await using var cancelExec = new DsqlQueryExecutor(cancelSource, NullLogger.Instance);
        await Assert.ThrowsAsync<OperationCanceledException>(() => cancelExec.ExecuteAsync(new QueryRequest(["SELECT 1"]), cts.Token));
    }

    private sealed class FakeExecutionSource(ConnectionProfile connection) : IDsqlExecutionSource
    {
        public ConnectionProfile Connection { get; } = connection;

        public Exception? OpenError { get; set; }

        public FakeExecutionSession NextSession { get; } = new();

        public Queue<FakeExecutionSession> QueuedSessions { get; } = new();

        public List<FakeExecutionSession> Sessions { get; } = [];

        public int ClearPoolCalls { get; private set; }

        public int DisposeCalls { get; private set; }

        public ValueTask<IDsqlExecutionSession> OpenSessionAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (OpenError is not null)
            {
                return ValueTask.FromException<IDsqlExecutionSession>(OpenError);
            }

            var session = Sessions.Count == 0
                ? NextSession
                : QueuedSessions.Count > 0 ? QueuedSessions.Dequeue() : new FakeExecutionSession();
            Sessions.Add(session);
            return ValueTask.FromResult<IDsqlExecutionSession>(session);
        }

        public void ClearPool() => ClearPoolCalls++;

        public ValueTask DisposeAsync()
        {
            DisposeCalls++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeExecutionSession : IDsqlExecutionSession
    {
        public bool IsOpen { get; set; } = true;

        public bool Disposed { get; private set; }

        public List<string> ControlSql { get; } = [];

        public List<string> ExecutedSql { get; } = [];

        public Action<string, int>? OnControl { get; set; }

        public Func<string, FakeResultReader>? OnReader { get; set; }

        public event Action<string, string, string>? NoticeReceived;

        public void RaiseNotice(string severity, string sqlState, string message) =>
            NoticeReceived?.Invoke(severity, sqlState, message);

        public Task ExecuteControlAsync(string sql, int timeoutSeconds, CancellationToken cancellationToken)
        {
            ControlSql.Add(sql);
            OnControl?.Invoke(sql, timeoutSeconds);
            return Task.CompletedTask;
        }

        public Task<IDsqlResultReader> ExecuteReaderAsync(string sql, CancellationToken cancellationToken)
        {
            ExecutedSql.Add(sql);
            var reader = OnReader?.Invoke(sql) ?? FakeResultReader.Command(StatementType.Select, 0);
            return Task.FromResult<IDsqlResultReader>(reader);
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            IsOpen = false;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeResultReader(
        IReadOnlyList<ResultColumn> columns,
        ValueReader.ColumnParser[] parsers,
        int rowCount,
        Func<int, int, string?>? cellProvider = null,
        Func<int, int, bool>? isNull = null,
        StatementType statementType = StatementType.Select,
        ulong statementRows = 0,
        Exception? nextResultThrows = null,
        bool hangOnNextResult = false) : IDsqlResultReader
    {
        private int _row = -1;

        public bool CancelCalled { get; private set; }

        public int NextResultCalls { get; private set; }

        public static FakeResultReader Command(StatementType type, ulong rows) =>
            new([], [], 0, statementType: type, statementRows: rows);

        public static FakeResultReader Rows(
            IReadOnlyList<ResultColumn> columns,
            ValueReader.ColumnParser[] parsers,
            string?[][] data,
            StatementType statementType = StatementType.Select,
            ulong? statementRows = null,
            Exception? nextResultThrows = null) =>
            new(
                columns,
                parsers,
                data.Length,
                (r, c) => data[r][c],
                null,
                statementType,
                statementRows ?? (ulong)data.Length,
                nextResultThrows);

        public static FakeResultReader HangOnNextResult(
            IReadOnlyList<ResultColumn> columns,
            ValueReader.ColumnParser[] parsers,
            string?[][] data) =>
            new(columns, parsers, data.Length, (r, c) => data[r][c], hangOnNextResult: true);

        public IReadOnlyList<ResultColumn> ReadColumns(out ValueReader.ColumnParser[] colParsers)
        {
            colParsers = parsers;
            return columns;
        }

        public Task<bool> ReadAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _row++;
            return Task.FromResult(_row < rowCount);
        }

        public bool IsDBNull(int ordinal) => isNull?.Invoke(_row, ordinal) ?? (cellProvider?.Invoke(_row, ordinal) is null);

        public string GetString(int ordinal) => cellProvider?.Invoke(_row, ordinal) ?? string.Empty;

        public async Task<bool> NextResultAsync(CancellationToken cancellationToken)
        {
            NextResultCalls++;
            if (hangOnNextResult)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            if (nextResultThrows is not null)
            {
                throw nextResultThrows;
            }

            return false;
        }

        public void Cancel() => CancelCalled = true;

        public (StatementType Type, ulong Rows, uint Oid) GetStatementMetadata() => (statementType, statementRows, 0);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
