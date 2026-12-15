using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using Npgsql;
using Stoat.Core.Connections;
using Stoat.Core.Execution;
using Stoat.Core.Sql;
using Stoat.Data.Connections;

namespace Stoat.Data.Execution;

/// <summary>
/// Runs user SQL against an Aurora DSQL (or PostgreSQL) database on its own pooled <see cref="DsqlDataSource"/>. Each
/// request runs on one pooled connection, one statement per command, in order; the first failure stops it.
/// </summary>
/// <remarks>
/// <para><b>Timeouts.</b> User statements run with no client command timeout (<c>CommandTimeout = 0</c>): a query may
/// legitimately run for minutes, DSQL itself caps a transaction at five minutes, and the caller's cancellation token is
/// the way to stop one. Cancelling sends a PostgreSQL cancel request (Npgsql), then
/// <see cref="OperationCanceledException"/> propagates; the connection goes back to the pool, which rolls back any open
/// transaction (Npgsql's connector reset) or discards a broken connection.</para>
/// <para><b>Text results.</b> Every column is requested in text format and parsed by <see cref="ValueReader"/>, so no
/// type can make a result unreadable and arrays, json and the like arrive exactly as PostgreSQL prints them.</para>
/// <para><b>Statement text</b> is sent exactly as given, in one Parse message: Npgsql SQL rewriting is off
/// (<see cref="NpgsqlSwitches"/>), so the server refuses text that holds more than one statement and server positions
/// are relative to the text as given.</para>
/// <para><b>Read-only.</b> On a read-only connection, or when <see cref="QueryRequest.ReadOnlyTransaction"/> asks for it,
/// every batch runs inside <c>START TRANSACTION READ ONLY</c> ... <c>COMMIT</c> and transaction-control statements are
/// refused. PostgreSQL will not make that transaction writable once it has run a query, so no statement can lower
/// read-only for itself or the rest of the batch; the session-level read-only set by <see cref="DsqlDataSource"/> is a
/// second layer. Statements that visibly try to switch to read-write are refused without running anything
/// (<see cref="SqlStatementShape.CouldLeaveReadOnly"/>).</para>
/// <para><b>Truncation.</b> After <see cref="QueryRequest.MaxRows"/> rows, if another row exists the result is marked
/// truncated. A statement that only reads (<see cref="SqlStatementShape.IsCancellableQuery"/>) in a batch without
/// transaction control is then cancelled server-side so millions of rows are not drained; the resulting 57014 is
/// expected and ignored, and if the cancel broke the connection a fresh one is opened for the rest of the batch.
/// Anything else (a write with RETURNING, a statement inside the user's transaction) is drained to completion instead,
/// because cancelling it would undo a write or abort the user's transaction. The same applies when the batch's values
/// reach <see cref="ResultLimits.MaxBatchBytes"/> (the result is also marked <see cref="StatementResult.SizeLimited"/>);
/// a value longer than <see cref="ResultLimits.MaxValueChars"/> is cut, and notices beyond
/// <see cref="ResultLimits.MaxNotices"/> per statement are only counted.</para>
/// <para><b>Explain</b> runs <c>BEGIN</c> (or the read-only wrapper), <c>EXPLAIN ANALYZE</c> on the statement, then
/// always <c>ROLLBACK</c>, so a measured write is never kept.</para>
/// </remarks>
public sealed class DsqlQueryExecutor : IQueryExecutor
{
    /// <summary>Put before the statement in Explain mode; error positions are moved back by its length.</summary>
    internal const string ExplainPrefix = "EXPLAIN ANALYZE ";

    internal const string ReadOnlyTransactionControlMessage =
        "This connection is read-only and Stoat runs each batch in a read-only transaction, so statements that begin, end or manage a transaction cannot run here.";

    internal const string ReadOnlyEscapeMessage =
        "This connection is read-only, so statements that change the read-only setting of the session or transaction cannot run here.";

    private const string StartReadOnly = "START TRANSACTION READ ONLY";

    // Bounds Stoat's own short statements (BEGIN, COMMIT, ROLLBACK); user statements have no client timeout.
    private static readonly int ControlTimeoutSeconds = (int)DsqlDataSourceFactory.DefaultCommandTimeout.TotalSeconds;
    private static readonly int RollbackTimeoutSeconds = 5;
    private static readonly TimeSpan DefaultEarlyDrainTimeout = TimeSpan.FromMilliseconds(2500);

    private readonly IDsqlExecutionSource _source;
    private readonly ILogger _logger;
    private readonly TimeSpan _earlyDrainTimeout;
    private int _disposed;

    internal DsqlQueryExecutor(DsqlDataSource dataSource, ILogger logger)
        : this(new NpgsqlExecutionSource(dataSource), logger)
    {
    }

    internal DsqlQueryExecutor(IDsqlExecutionSource source, ILogger logger, TimeSpan? earlyDrainTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(logger);
        _source = source;
        _logger = logger;
        _earlyDrainTimeout = earlyDrainTimeout ?? DefaultEarlyDrainTimeout;
    }

    /// <summary>Bytes of values one batch keeps; tests lower it.</summary>
    internal long MaxBatchBytes { get; init; } = ResultLimits.MaxBatchBytes;

    /// <inheritdoc />
    public ConnectionProfile Connection => _source.Connection;

    private Guid ConnectionId => _source.Connection.Id;

    /// <inheritdoc />
    /// <exception cref="ArgumentException">No statements, an empty statement, or not exactly one statement in Explain mode.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="QueryRequest.MaxRows"/> is less than 1.</exception>
    public async Task<QueryBatchResult> ExecuteAsync(QueryRequest request, CancellationToken cancellationToken)
    {
        Validate(request);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var stopwatch = Stopwatch.StartNew();
        var run = new BatchRun(this, request, cancellationToken);
        try
        {
            var result = await run.ExecuteAsync().ConfigureAwait(false);
            if (result.Error is { } error)
            {
                Log.StatementFailed(_logger, error.StatementIndex, ConnectionId, error.Kind, error.SqlState ?? "none");
            }

            Log.BatchFinished(_logger, ConnectionId, stopwatch.ElapsedMilliseconds, result.Completed.Count, request.Statements.Count, result.Error?.Kind.ToString() ?? "Succeeded");
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Log.BatchCancelled(_logger, ConnectionId, stopwatch.ElapsedMilliseconds);
            throw;
        }
        finally
        {
            await run.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            await _source.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static void Validate(QueryRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Statements);
        if (request.Statements.Count == 0)
        {
            throw new ArgumentException("A request needs at least one statement.", nameof(request));
        }

        if (request.Statements.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException("A statement is empty.", nameof(request));
        }

        if (request.Statements.Any(SqlStatementShape.HasSemicolon))
        {
            throw new ArgumentException("Each statement must be a single statement without top-level semicolons.", nameof(request));
        }

        if (request.Mode == QueryMode.Explain && request.Statements.Count != 1)
        {
            throw new ArgumentException("Explain takes exactly one statement.", nameof(request));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(request.MaxRows, 1, nameof(request));
    }

    /// <summary>One request: its connection (replaced if a truncation cancel broke it), notices and transaction state.</summary>
    private sealed class BatchRun(DsqlQueryExecutor owner, QueryRequest request, CancellationToken cancellationToken) : IAsyncDisposable
    {
        private readonly List<QueryNotice> _notices = [];
        private int _omittedNotices;

        // Approximate bytes of values kept so far in this batch.
        private long _keptBytes;
        private readonly Lock _noticeLock = new();
        private IDsqlExecutionSession? _session;
        private bool _wrap;
        private bool _inWrapper;

        private ILogger Logger => owner._logger;

        private Guid ConnectionId => owner.ConnectionId;

        public async Task<QueryBatchResult> ExecuteAsync()
        {
            var opened = await TryOpenAsync().ConfigureAwait(false);
            if (opened is not null)
            {
                return new QueryBatchResult([], opened);
            }

            // Read-only is enforced by the server on every batch: a session-level setting could be lowered by a statement
            // the client did not recognise, but PostgreSQL refuses to make a read-only transaction writable once it has run
            // a query. ReadOnlyTransaction asks for the same on a writable connection, to detect writes before confirming.
            _wrap = owner.Connection.ReadOnly || request.ReadOnlyTransaction;
            Log.BatchStarted(Logger, request.Statements.Count, request.Mode, ConnectionId, _wrap);

            return request.Mode == QueryMode.Explain
                ? await ExplainAsync().ConfigureAwait(false)
                : await RunAsync().ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            if (_session is { } session)
            {
                _session = null;
                session.NoticeReceived -= OnNotice;
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }

        private async Task<QueryBatchResult> RunAsync()
        {
            var statements = request.Statements;
            for (var i = 0; i < statements.Count; i++)
            {
                if (Refusal(i, statements[i]) is { } refused)
                {
                    Log.StatementRefused(Logger, i, ConnectionId);
                    return new QueryBatchResult([], refused);
                }
            }

            var allowCancel = !statements.Any(SqlStatementShape.IsTransactionControl);
            var completed = new List<StatementResult>(statements.Count);

            if (_wrap && await TryBeginWrapperAsync(0).ConfigureAwait(false) is { } beginError)
            {
                return new QueryBatchResult(completed, beginError);
            }

            for (var i = 0; i < statements.Count; i++)
            {
                StatementOutcome outcome;
                try
                {
                    outcome = await RunStatementAsync(i, statements[i], allowCancel).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    var error = MapOrRethrow(ex, i, 0);
                    await TryRollbackAsync().ConfigureAwait(false);
                    return new QueryBatchResult(completed, error);
                }

                completed.Add(outcome.Result);
                if (outcome.Interrupted && await RecoverAfterInterruptAsync(i, statements).ConfigureAwait(false) is { } recoverError)
                {
                    return new QueryBatchResult(completed, recoverError);
                }
            }

            if (_inWrapper)
            {
                var last = statements.Count - 1;
                try
                {
                    await ControlAsync("COMMIT").ConfigureAwait(false);
                    _inWrapper = false;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    var error = MapOrRethrow(ex, last, 0);
                    await TryRollbackAsync().ConfigureAwait(false);
                    return new QueryBatchResult(completed, error);
                }
            }

            return new QueryBatchResult(completed, null);
        }

        private async Task<QueryBatchResult> ExplainAsync()
        {
            var statement = request.Statements[0];
            if (Refusal(0, statement) is { } refused)
            {
                Log.StatementRefused(Logger, 0, ConnectionId);
                return new QueryBatchResult([], refused);
            }

            try
            {
                await ControlAsync(_wrap ? StartReadOnly : "BEGIN").ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                return new QueryBatchResult([], MapOrRethrow(ex, 0, 0));
            }

            _inWrapper = true;
            try
            {
                var outcome = await RunStatementAsync(0, ExplainPrefix + statement, allowCancel: false).ConfigureAwait(false);
                return new QueryBatchResult([outcome.Result], null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                return new QueryBatchResult([], MapOrRethrow(ex, 0, ExplainPrefix.Length));
            }
            finally
            {
                // Always roll back an open wrapper transaction so a measured write is never kept, even on cancellation.
                if (_inWrapper)
                {
                    var rolledBack = await TryRollbackAsync().ConfigureAwait(false);
                    if (!rolledBack)
                    {
                        await DisposeAsync().ConfigureAwait(false);
                        owner._source.ClearPool();
                    }
                }
            }
        }

        private QueryError? Refusal(int index, string statement)
        {
            if (owner.Connection.ReadOnly && SqlStatementShape.CouldLeaveReadOnly(statement))
            {
                return new QueryError(index, null, ReadOnlyEscapeMessage, null, null, null, QueryErrorKind.ReadOnly);
            }

            return _wrap && SqlStatementShape.IsTransactionControl(statement)
                ? new QueryError(index, null, ReadOnlyTransactionControlMessage, null, null, null, QueryErrorKind.ReadOnly)
                : null;
        }

        private async Task<StatementOutcome> RunStatementAsync(int index, string sql, bool allowCancel)
        {
            var session = _session!;
            lock (_noticeLock)
            {
                _notices.Clear();
                _omittedNotices = 0;
            }

            var stopwatch = Stopwatch.StartNew();
            var reader = await session.ExecuteReaderAsync(sql, cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                var columns = reader.ReadColumns(out var parsers);
                var rows = new List<object?[]>();
                var truncated = false;
                var sizeLimited = false;
                if (columns.Count > 0)
                {
                    var warned = new bool[columns.Count];
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        if (rows.Count == request.MaxRows || _keptBytes >= owner.MaxBatchBytes)
                        {
                            truncated = true;
                            sizeLimited = rows.Count < request.MaxRows;
                            break;
                        }

                        rows.Add(ReadRow(reader, columns, parsers, warned));
                    }
                }

                var elapsed = stopwatch.Elapsed;
                var interrupted = false;
                if (truncated && allowCancel && SqlStatementShape.IsCancellableQuery(sql))
                {
                    interrupted = await StopEarlyAsync(reader).ConfigureAwait(false);
                    Log.ResultTruncated(Logger, request.MaxRows, ConnectionId, interrupted ? "cancelled" : "completed");
                }
                else
                {
                    while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                    {
                        // A statement is one result; anything further is consumed so the connection stays usable.
                    }

                    if (truncated)
                    {
                        Log.ResultTruncated(Logger, request.MaxRows, ConnectionId, "drained");
                    }
                }

                if (columns.Count == 0)
                {
                    elapsed = stopwatch.Elapsed;
                }

                var (rawType, count, oid) = reader.GetStatementMetadata();
                var type = interrupted ? StatementType.Unknown : rawType;
                var tag = StatementShape.CommandTag(type, count, oid, rows.Count, sql);

                List<QueryNotice> notices;
                int omittedNotices;
                lock (_noticeLock)
                {
                    notices = [.. _notices];
                    omittedNotices = _omittedNotices;
                }

                var result = new StatementResult(
                    index,
                    columns,
                    rows,
                    tag,
                    StatementShape.RowsAffected(type, count),
                    truncated,
                    elapsed,
                    notices,
                    omittedNotices,
                    sizeLimited);
                return new StatementOutcome(result, interrupted);
            }
        }

        // Cancels a truncated read-only statement and consumes what is left. True when it was cut short (the server
        // raised 57014, timed out draining, or the connection broke), which may have aborted the read-only wrapper transaction.
        private async Task<bool> StopEarlyAsync(IDsqlResultReader reader)
        {
            // Cancel does blocking network I/O (a separate cancel-request connection): keep it off the caller's thread.
            await Task.Run(reader.Cancel, CancellationToken.None).ConfigureAwait(false);
            using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            drainCts.CancelAfter(owner._earlyDrainTimeout);
            try
            {
                bool more;
                do
                {
                    more = await reader.NextResultAsync(drainCts.Token).ConfigureAwait(false);
                }
                while (more);

                return false;
            }
            catch (Exception ex) when (ex is PostgresException { SqlState: PostgresErrorCodes.QueryCanceled } or NpgsqlException or IOException
                || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                if (drainCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    // Server ignored CancelRequest: drop this still-streaming connection rather than draining millions of rows.
                    await DisposeAsync().ConfigureAwait(false);
                }

                return true;
            }
        }

        // After a truncation cancel: restore a usable connection and, in wrapper mode, a fresh read-only transaction.
        private async Task<QueryError?> RecoverAfterInterruptAsync(int index, IReadOnlyList<string> statements)
        {
            var more = index + 1 < statements.Count;
            var open = _session?.IsOpen == true;
            if (_inWrapper)
            {
                if (open)
                {
                    await TryRollbackAsync().ConfigureAwait(false);
                }

                _inWrapper = false;
            }

            if (!more)
            {
                return null;
            }

            if (!open)
            {
                await DisposeAsync().ConfigureAwait(false);
                if (await TryOpenAsync(index + 1).ConfigureAwait(false) is { } openError)
                {
                    return openError;
                }


                Log.ConnectionReopened(Logger, ConnectionId);
            }

            return _wrap ? await TryBeginWrapperAsync(index + 1).ConfigureAwait(false) : null;
        }

        private async Task<QueryError?> TryOpenAsync(int index = 0)
        {
            try
            {
                var session = await owner._source.OpenSessionAsync(cancellationToken).ConfigureAwait(false);
                session.NoticeReceived += OnNotice;
                _session = session;
                return null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                return MapOrRethrow(ex, index, 0);
            }
        }

        private async Task<QueryError?> TryBeginWrapperAsync(int index)
        {
            try
            {
                await ControlAsync(StartReadOnly).ConfigureAwait(false);
                _inWrapper = true;
                return null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                return MapOrRethrow(ex, index, 0);
            }
        }

        private Task ControlAsync(string sql) =>
            _session!.ExecuteControlAsync(sql, ControlTimeoutSeconds, cancellationToken);

        // Best effort: returns false when ROLLBACK failed on a still-open connection.
        private async Task<bool> TryRollbackAsync()
        {
            if (!_inWrapper || _session is not { IsOpen: true } session)
            {
                _inWrapper = false;
                return true;
            }

            _inWrapper = false;
            try
            {
                await session.ExecuteControlAsync("ROLLBACK", RollbackTimeoutSeconds, CancellationToken.None).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or IOException)
            {
                Log.RollbackFailed(Logger, ConnectionId, ex.GetType().Name);
                return false;
            }
        }

        // A statement failure becomes a QueryError; the caller's cancellation and token failures propagate.
        private QueryError MapOrRethrow(Exception exception, int index, int prefixLength)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (QueryErrorMapper.FindAuthException(exception) is { } auth)
            {
                ExceptionDispatchInfo.Throw(auth);
            }

            if (QueryErrorMapper.FromException(exception, index, prefixLength) is { } error)
            {
                return error;
            }

            ExceptionDispatchInfo.Throw(exception);
            throw new UnreachableException();
        }

        private object?[] ReadRow(IDsqlResultReader reader, IReadOnlyList<ResultColumn> columns, ValueReader.ColumnParser[] parsers, bool[] warned)
        {
            var row = new object?[columns.Count];
            long bytes = 24 + (8L * row.Length);
            for (var i = 0; i < row.Length; i++)
            {
                if (reader.IsDBNull(i))
                {
                    continue;
                }

                try
                {
                    var text = reader.GetString(i);
                    if (text.Length > ResultLimits.MaxValueChars)
                    {
                        // Kept as text, never parsed: a cut JSON or array value is not that value any more.
                        text = string.Concat(text.AsSpan(0, ResultLimits.MaxValueChars), ResultLimits.CutMarker(text.Length));
                        bytes += 2L * text.Length;
                        row[i] = text;
                        continue;
                    }

                    bytes += 2L * text.Length;
                    row[i] = ValueReader.Parse(parsers[i], text);
                }
                catch (Exception ex) when (ex is InvalidCastException or NotSupportedException or InvalidOperationException or FormatException or System.Text.DecoderFallbackException)
                {
                    // One unreadable value must not fail the query. Never log the value.
                    if (!warned[i])
                    {
                        warned[i] = true;
                        Log.ValueUnreadable(Logger, i, columns[i].DataType, ConnectionId, ex.GetType().Name);
                    }

                    row[i] = $"(unreadable: {columns[i].DataType})";
                }
            }

            _keptBytes += bytes;
            return row;
        }

        private void OnNotice(string severity, string sqlState, string message)
        {
            var notice = new QueryNotice(severity, sqlState, Stoat.Core.Logging.Redactor.Redact(message));
            lock (_noticeLock)
            {
                if (_notices.Count < ResultLimits.MaxNotices)
                {
                    _notices.Add(notice);
                }
                else
                {
                    _omittedNotices++;
                }
            }
        }
    }

    private readonly record struct StatementOutcome(StatementResult Result, bool Interrupted);
}
