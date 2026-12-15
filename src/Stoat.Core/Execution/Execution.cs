using Stoat.Core.Auth;
using Stoat.Core.Connections;

namespace Stoat.Core.Execution;

/// <summary>What a request does with its statements.</summary>
public enum QueryMode
{
    /// <summary>Runs each statement and returns its rows or command tag.</summary>
    Run,

    /// <summary>
    /// Runs <c>EXPLAIN ANALYZE</c> on the single statement, inside a transaction that is always rolled back, so a
    /// write is measured but never kept. The result's rows are the plan's text lines.
    /// </summary>
    Explain,
}

/// <summary>
/// One or more statements to run, in order, on one connection, so an explicit <c>BEGIN</c> ... <c>COMMIT</c> in the
/// batch holds. Each statement is sent on its own, without its trailing semicolon. Running stops at the first error.
/// </summary>
/// <param name="Statements">Statement texts, as the user wrote them. At least one; exactly one in Explain mode.</param>
/// <param name="Mode">Run or Explain.</param>
/// <param name="MaxRows">Rows kept per result; reading stops after this many and the result is marked truncated.</param>
/// <param name="ReadOnlyTransaction">
/// Runs the batch inside <c>START TRANSACTION READ ONLY</c> even on a writable connection, so the server refuses any
/// write (25006) that the client's classification did not see, for example <c>SELECT nextval(...)</c> or a function
/// that writes. Read-only connections always run this way.
/// </param>
public sealed record QueryRequest(IReadOnlyList<string> Statements, QueryMode Mode = QueryMode.Run, int MaxRows = QueryRequest.DefaultMaxRows, bool ReadOnlyTransaction = false)
{
    /// <summary>Rows kept per result set unless the caller asks for fewer.</summary>
    public const int DefaultMaxRows = 10_000;
}

/// <summary>How a column's values are typed, for rendering, sorting and export.</summary>
public enum ResultValueKind
{
    /// <summary><see cref="string"/>: text, varchar, char, name, and anything without a richer mapping.</summary>
    Text,

    /// <summary><see cref="long"/> (int2, int4, int8, oid), <see cref="decimal"/> (numeric), <see cref="double"/> (float4, float8). A numeric too large for decimal arrives as its text.</summary>
    Number,

    /// <summary><see cref="bool"/>.</summary>
    Boolean,

    /// <summary><see cref="DateTimeOffset"/> in UTC for timestamptz; <see cref="DateTime"/> (unspecified kind) for timestamp.</summary>
    Timestamp,

    /// <summary><see cref="DateOnly"/>.</summary>
    Date,

    /// <summary><see cref="TimeOnly"/> for time; <see cref="string"/> for timetz.</summary>
    Time,

    /// <summary><see cref="TimeSpan"/>; an interval with months arrives as its PostgreSQL text.</summary>
    Interval,

    /// <summary><see cref="Guid"/>.</summary>
    Uuid,

    /// <summary><see cref="string"/> holding the JSON text exactly as the server sent it (json, jsonb).</summary>
    Json,

    /// <summary><see cref="byte"/>[] (bytea).</summary>
    Binary,

    /// <summary><see cref="string"/>: the array in PostgreSQL text form, e.g. <c>{1,2,3}</c>.</summary>
    Array,
}

/// <summary>A result column.</summary>
/// <param name="Name">The column name as the server reported it.</param>
/// <param name="DataType">The PostgreSQL type, e.g. <c>numeric(12,2)</c> or <c>timestamp with time zone</c>.</param>
/// <param name="Kind">How its values are typed.</param>
public sealed record ResultColumn(string Name, string DataType, ResultValueKind Kind);

/// <summary>A notice the server sent while the statement ran (e.g. a WARNING).</summary>
public sealed record QueryNotice(string Severity, string SqlState, string Message);

/// <summary>The outcome of one statement.</summary>
/// <param name="StatementIndex">Which statement of the request, from 0.</param>
/// <param name="Columns">The result columns; empty for a statement that returns no rows.</param>
/// <param name="Rows">The rows, each with one value per column: null for SQL NULL, otherwise as <see cref="ResultValueKind"/> describes.</param>
/// <param name="CommandTag">The server's command tag, e.g. <c>SELECT 25</c>, <c>UPDATE 3</c>, <c>CREATE TABLE</c>.</param>
/// <param name="RowsAffected">Rows inserted, updated or deleted; null when the statement is not DML.</param>
/// <param name="Truncated">More rows existed than were kept (<see cref="QueryRequest.MaxRows"/>, or the batch's memory budget); the rest were not read.</param>
/// <param name="Elapsed">Time from sending the statement to reading its last kept row.</param>
/// <param name="Notices">Notices raised while it ran, at most <see cref="ResultLimits.MaxNotices"/>.</param>
/// <param name="OmittedNotices">Notices raised after the first <see cref="ResultLimits.MaxNotices"/>, counted but not kept.</param>
/// <param name="SizeLimited">Reading stopped because the batch reached <see cref="ResultLimits.MaxBatchBytes"/>.</param>
public sealed record StatementResult(
    int StatementIndex,
    IReadOnlyList<ResultColumn> Columns,
    IReadOnlyList<object?[]> Rows,
    string CommandTag,
    long? RowsAffected,
    bool Truncated,
    TimeSpan Elapsed,
    IReadOnlyList<QueryNotice> Notices,
    int OmittedNotices = 0,
    bool SizeLimited = false)
{
    /// <summary>The statement returned a row set (possibly empty).</summary>
    public bool HasRows => Columns.Count > 0;
}

/// <summary>Bounds on what one run keeps in memory, so a wide or chatty query cannot exhaust it.</summary>
public static class ResultLimits
{
    /// <summary>Text kept per value; a longer value is cut here and marked (see <see cref="CutMarker"/>).</summary>
    public const int MaxValueChars = 64 * 1024;

    /// <summary>Approximate bytes of values one batch keeps across all its statements; reading stops beyond it.</summary>
    public const long MaxBatchBytes = 256L * 1024 * 1024;

    /// <summary>Notices kept per statement; the rest are only counted.</summary>
    public const int MaxNotices = 1_000;

    /// <summary>Appended to a value cut at <see cref="MaxValueChars"/>, with the full length.</summary>
    public static string CutMarker(int fullLength) =>
        $"… (cut at {MaxValueChars.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} of {fullLength.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} characters)";
}

/// <summary>What kind of failure, for the hint and the action the Messages tab offers.</summary>
public enum QueryErrorKind
{
    /// <summary>Anything not listed below.</summary>
    Other,

    /// <summary>42601 and the rest of class 42 syntax errors.</summary>
    Syntax,

    /// <summary>42P01, 42703, 42883, 3F000 and similar: an object does not exist.</summary>
    UndefinedObject,

    /// <summary>42501.</summary>
    Permission,

    /// <summary>40001: an optimistic-concurrency conflict. Safe to retry.</summary>
    Conflict,

    /// <summary>25006: a write on a read-only transaction or connection.</summary>
    ReadOnly,

    /// <summary>A DSQL limit, such as the number of rows one transaction may modify. Splitting the work helps.</summary>
    Limit,

    /// <summary>0A000: the feature is not supported by DSQL.</summary>
    Unsupported,

    /// <summary>57014 raised by the server's statement timeout (not by the user's Cancel).</summary>
    Timeout,

    /// <summary>The connection failed or dropped (class 08, socket and TLS failures). No SQLSTATE position.</summary>
    Connection,

    /// <summary>
    /// No auth token: the AWS SSO session expired or the credentials could not produce one. Raised by the client before
    /// anything is sent, so there is no SQLSTATE; <see cref="QueryError.AuthFailure"/> says why.
    /// </summary>
    Auth,
}

/// <summary>A statement failed.</summary>
/// <param name="StatementIndex">Which statement of the request failed, from 0.</param>
/// <param name="SqlState">The five-character SQLSTATE; null for connection failures.</param>
/// <param name="Message">The server's message verbatim (or a plain description of a connection failure). Never contains credentials.</param>
/// <param name="Detail">The server's DETAIL, if any.</param>
/// <param name="Hint">The server's HINT, if any.</param>
/// <param name="Position">1-based character position in the failing statement's text as the user wrote it; null when not reported.</param>
/// <param name="Kind">The failure's kind.</param>
public sealed record QueryError(
    int StatementIndex,
    string? SqlState,
    string Message,
    string? Detail,
    string? Hint,
    int? Position,
    QueryErrorKind Kind)
{
    /// <summary>For <see cref="QueryErrorKind.Auth"/>: why no token could be had; null otherwise.</summary>
    public AuthFailureKind? AuthFailure { get; init; }
}

/// <summary>The outcome of a request: the statements that completed, then the error that stopped it, if any.</summary>
public sealed record QueryBatchResult(IReadOnlyList<StatementResult> Completed, QueryError? Error)
{
    public bool Succeeded => Error is null;
}

/// <summary>
/// Runs SQL for one connection. Implementations open pooled connections through the session's tokens with full TLS
/// verification and honour the connection's read-only setting (wrapping statements in a read-only transaction when the
/// session could not be made read-only). Never logs statement text or values above debug level.
/// </summary>
public interface IQueryExecutor : IAsyncDisposable
{
    /// <summary>The connection statements run against.</summary>
    ConnectionProfile Connection { get; }

    /// <summary>
    /// Runs <paramref name="request"/>. Server and connection errors come back in <see cref="QueryBatchResult.Error"/>
    /// with the statements completed before them; they are not thrown.
    /// </summary>
    /// <exception cref="OperationCanceledException">Cancelled by <paramref name="cancellationToken"/>; the server-side statement is cancelled too.</exception>
    /// <exception cref="AuthException">A token could not be generated.</exception>
    Task<QueryBatchResult> ExecuteAsync(QueryRequest request, CancellationToken cancellationToken);
}

/// <summary>Creates executors; each owns its connection pool (not the session) and must be disposed.</summary>
public interface IQueryExecutorFactory
{
    IQueryExecutor Create(ITokenSession session);
}
