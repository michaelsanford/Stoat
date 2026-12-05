using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using Npgsql;
using Npgsql.PostgresTypes;
using Stoat.Core.Connections;
using Stoat.Core.Execution;
using Stoat.Data.Connections;
using ConnectionState = System.Data.ConnectionState;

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
/// <para><b>Statement text</b> is sent exactly as given. With no parameters Npgsql only splits on top-level
/// semicolons, which a single statement does not contain, so server positions are relative to the text as given.</para>
/// <para><b>Read-only.</b> When the data source cannot rely on session-level read-only
/// (<see cref="DsqlDataSource.RequiresReadOnlyTransactionWrapper"/>, checked after opening), the batch runs inside
/// <c>START TRANSACTION READ ONLY</c> ... <c>COMMIT</c> and transaction-control statements are refused. On any
/// read-only connection, statements that could switch it to read-write are refused without running anything
/// (<see cref="StatementShape.CouldLeaveReadOnly"/>).</para>
/// <para><b>Truncation.</b> After <see cref="QueryRequest.MaxRows"/> rows, if another row exists the result is marked
/// truncated. A statement that only reads (<see cref="StatementShape.IsCancellableQuery"/>) in a batch without
/// transaction control is then cancelled server-side so millions of rows are not drained; the resulting 57014 is
/// expected and ignored, and if the cancel broke the connection a fresh one is opened for the rest of the batch.
/// Anything else (a write with RETURNING, a statement inside the user's transaction) is drained to completion instead,
/// because cancelling it would undo a write or abort the user's transaction.</para>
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

    private readonly DsqlDataSource _dataSource;
    private readonly ILogger _logger;
    private int _disposed;

    internal DsqlQueryExecutor(DsqlDataSource dataSource, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ArgumentNullException.ThrowIfNull(logger);
        _dataSource = dataSource;
        _logger = logger;
    }

    /// <inheritdoc />
    public ConnectionProfile Connection => _dataSource.Connection;

    private Guid ConnectionId => _dataSource.Connection.Id;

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
            await _dataSource.DisposeAsync().ConfigureAwait(false);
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
        private readonly Lock _noticeLock = new();
        private NpgsqlConnection? _db;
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

            _wrap = owner._dataSource.RequiresReadOnlyTransactionWrapper;
            Log.BatchStarted(Logger, request.Statements.Count, request.Mode, ConnectionId, _wrap);

            return request.Mode == QueryMode.Explain
                ? await ExplainAsync().ConfigureAwait(false)
                : await RunAsync().ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            if (_db is { } db)
            {
                _db = null;
                db.Notice -= OnNotice;
                await db.DisposeAsync().ConfigureAwait(false);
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

            var allowCancel = !statements.Any(StatementShape.IsTransactionControl);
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
                    outcome = await RunStatementAsync(i, statements[i], 0, allowCancel).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    var error = MapOrRethrow(ex, i, 0);
                    await TryRollbackAsync().ConfigureAwait(false);
                    return new QueryBatchResult(completed, error);
                }

                completed.Add(outcome.Result);
                if (outcome.Interrupted && await RecoverAfterInterruptAsync(i, more: i + 1 < statements.Count).ConfigureAwait(false) is { } recoverError)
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
                var outcome = await RunStatementAsync(0, ExplainPrefix + statement, ExplainPrefix.Length, allowCancel: false).ConfigureAwait(false);
                return new QueryBatchResult([outcome.Result], null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                return new QueryBatchResult([], MapOrRethrow(ex, 0, ExplainPrefix.Length));
            }
            finally
            {
                // Always: a measured write must never be kept. On cancellation the pool's reset rolls back instead.
                if (!cancellationToken.IsCancellationRequested)
                {
                    await TryRollbackAsync().ConfigureAwait(false);
                }
            }
        }

        private QueryError? Refusal(int index, string statement)
        {
            if (owner.Connection.ReadOnly && StatementShape.CouldLeaveReadOnly(statement))
            {
                return new QueryError(index, null, ReadOnlyEscapeMessage, null, null, null, QueryErrorKind.ReadOnly);
            }

            return _wrap && StatementShape.IsTransactionControl(statement)
                ? new QueryError(index, null, ReadOnlyTransactionControlMessage, null, null, null, QueryErrorKind.ReadOnly)
                : null;
        }

        private async Task<StatementOutcome> RunStatementAsync(int index, string sql, int prefixLength, bool allowCancel)
        {
            var db = _db!;
            lock (_noticeLock)
            {
                _notices.Clear();
            }

            var stopwatch = Stopwatch.StartNew();
            var command = new NpgsqlCommand(sql, db) { CommandTimeout = 0, AllResultTypesAreUnknown = true };
            await using (command.ConfigureAwait(false))
            {
                var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    // A live view: Npgsql fills in the statement type and row count when the command completes.
#pragma warning disable CS0618 // Statements is obsolete in favour of NpgsqlBatch, which cannot request text results (AllResultTypesAreUnknown is internal there).
                    var statementInfo = reader.Statements;
#pragma warning restore CS0618
                    var columns = ReadColumns(reader, out var parseNames);
                    var rows = new List<object?[]>();
                    var truncated = false;
                    if (columns.Count > 0)
                    {
                        var warned = new bool[columns.Count];
                        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        {
                            if (rows.Count == request.MaxRows)
                            {
                                truncated = true;
                                break;
                            }

                            rows.Add(ReadRow(reader, columns, parseNames, warned));
                        }
                    }

                    var elapsed = stopwatch.Elapsed;
                    var interrupted = false;
                    if (truncated && allowCancel && StatementShape.IsCancellableQuery(sql))
                    {
                        interrupted = await StopEarlyAsync(command, reader).ConfigureAwait(false);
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

                    var info = statementInfo.Count > 0 ? statementInfo[0] : null;
                    var type = interrupted || info is null ? StatementType.Unknown : info.StatementType;
                    var count = info?.Rows ?? 0;
                    var tag = StatementShape.CommandTag(type, count, info?.OID ?? 0, rows.Count, sql);

                    List<QueryNotice> notices;
                    lock (_noticeLock)
                    {
                        notices = [.. _notices];
                    }

                    var result = new StatementResult(
                        index,
                        columns,
                        rows,
                        tag,
                        StatementShape.RowsAffected(type, count),
                        truncated,
                        elapsed,
                        notices);
                    return new StatementOutcome(result, interrupted);
                }
            }
        }

        // Cancels a truncated read-only statement and consumes what is left. True when it was cut short (the server
        // raised 57014 or the connection broke), which may have aborted the read-only wrapper transaction.
        private async Task<bool> StopEarlyAsync(NpgsqlCommand command, NpgsqlDataReader reader)
        {
            // Cancel does blocking network I/O (a separate cancel-request connection): keep it off the caller's thread.
            await Task.Run(command.Cancel, CancellationToken.None).ConfigureAwait(false);
            try
            {
                while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                {
                }

                await reader.DisposeAsync().ConfigureAwait(false);
                return false;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && QueryErrorMapper.FindAuthException(ex) is null)
            {
                // Expected: 57014 "canceling statement due to user request" (surfaced by Npgsql as
                // OperationCanceledException), or a broken connection if the server ignored the cancel request.
                try
                {
                    await reader.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception disposeError) when (disposeError is NpgsqlException or OperationCanceledException or InvalidOperationException or IOException)
                {
                    // Already reported as interrupted; the pool discards a broken connection.
                }

                return true;
            }
        }

        // After a truncation cancel: restore a usable connection and, in wrapper mode, a fresh read-only transaction.
        private async Task<QueryError?> RecoverAfterInterruptAsync(int index, bool more)
        {
            var open = _db?.FullState == ConnectionState.Open;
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
                var db = await owner._dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
                db.Notice += OnNotice;
                _db = db;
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

        private async Task ControlAsync(string sql)
        {
            var command = new NpgsqlCommand(sql, _db) { CommandTimeout = ControlTimeoutSeconds };
            await using (command.ConfigureAwait(false))
            {
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        // Best effort: a failure here leaves the rollback to the pool's connector reset.
        private async Task TryRollbackAsync()
        {
            if (!_inWrapper || _db is not { FullState: ConnectionState.Open } db)
            {
                _inWrapper = false;
                return;
            }

            _inWrapper = false;
            try
            {
                var command = new NpgsqlCommand("ROLLBACK", db) { CommandTimeout = RollbackTimeoutSeconds };
                await using (command.ConfigureAwait(false))
                {
                    await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or IOException)
            {
                Log.RollbackFailed(Logger, ConnectionId, ex.GetType().Name);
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

        private static List<ResultColumn> ReadColumns(NpgsqlDataReader reader, out string[] parseNames)
        {
            var columns = new List<ResultColumn>(reader.FieldCount);
            parseNames = new string[reader.FieldCount];
            for (var i = 0; i < reader.FieldCount; i++)
            {
                var type = reader.GetPostgresType(i);
                var dataType = type is UnknownBackendType
                    ? $"oid {reader.GetDataTypeOID(i).ToString(System.Globalization.CultureInfo.InvariantCulture)}"
                    : reader.GetDataTypeName(i);
                var kind = ValueReader.KindOf(type);
                parseNames[i] = kind == ResultValueKind.Array || type.Namespace != "pg_catalog" ? string.Empty : type.InternalName;
                columns.Add(new ResultColumn(reader.GetName(i), dataType, kind));
            }

            return columns;
        }

        private object?[] ReadRow(NpgsqlDataReader reader, List<ResultColumn> columns, string[] parseNames, bool[] warned)
        {
            var row = new object?[columns.Count];
            for (var i = 0; i < row.Length; i++)
            {
                if (reader.IsDBNull(i))
                {
                    continue;
                }

                try
                {
                    row[i] = ValueReader.Parse(parseNames[i], reader.GetString(i));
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

            return row;
        }

        private void OnNotice(object sender, NpgsqlNoticeEventArgs e)
        {
            var notice = new QueryNotice(e.Notice.Severity, e.Notice.SqlState, Stoat.Core.Logging.Redactor.Redact(e.Notice.MessageText));
            lock (_noticeLock)
            {
                _notices.Add(notice);
            }
        }
    }

    private readonly record struct StatementOutcome(StatementResult Result, bool Interrupted);
}
