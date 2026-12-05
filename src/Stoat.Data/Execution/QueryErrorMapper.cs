using System.Net.Sockets;
using System.Security.Authentication;
using Npgsql;
using Stoat.Core.Auth;
using Stoat.Core.Execution;
using Stoat.Core.Logging;

namespace Stoat.Data.Execution;

/// <summary>
/// Turns statement failures into <see cref="QueryError"/>. Pure, so every rule is unit tested. Server text is passed
/// through verbatim except that <see cref="Redactor.Redact"/> runs over it defensively; connection failures get a plain
/// description and never the connection string.
/// </summary>
/// <remarks>
/// DSQL codes, from the AWS documentation (Aurora DSQL user guide, "Cluster quotas and database limits",
/// https://docs.aws.amazon.com/aurora-dsql/latest/userguide/CHAP_quotas.html, and "Troubleshooting issues in Aurora
/// DSQL", https://docs.aws.amazon.com/aurora-dsql/latest/userguide/troubleshooting.html, both read 2026-12-05):
/// <list type="bullet">
/// <item>54000 for the transaction row limit (3,000 rows), the 10 MiB transaction size limit, the 5-minute transaction
/// age limit ("transaction age limit of 300s exceeded"), key, row and column size limits and object-count limits;
/// 54011 for column-count limits; 53200 for the per-transaction memory limit; 53100 disk full; 53300 and 53400 for
/// connection count and rate. All are <see cref="QueryErrorKind.Limit"/>.</item>
/// <item>40001 for optimistic-concurrency conflicts, with OC000 (change conflict) or OC001 (schema updated) in the
/// message: <see cref="QueryErrorKind.Conflict"/>.</item>
/// <item>08P01 for an oversized message (10 MiB): class 08, so <see cref="QueryErrorKind.Connection"/>.</item>
/// <item>XX000 "server unavailable" is transient but stays <see cref="QueryErrorKind.Other"/>; hints are the UI's job.</item>
/// </list>
/// </remarks>
internal static class QueryErrorMapper
{
    /// <summary>Class 42 and class 3x codes meaning a named object does not exist.</summary>
    private static readonly HashSet<string> UndefinedObjectStates = new(StringComparer.Ordinal)
    {
        PostgresErrorCodes.UndefinedTable, // 42P01
        PostgresErrorCodes.UndefinedColumn, // 42703
        PostgresErrorCodes.UndefinedFunction, // 42883
        PostgresErrorCodes.UndefinedObject, // 42704
        PostgresErrorCodes.UndefinedParameter, // 42P02
        PostgresErrorCodes.InvalidSchemaName, // 3F000
        PostgresErrorCodes.InvalidCatalogName, // 3D000
    };

    /// <summary>The kind of a server error by its SQLSTATE.</summary>
    public static QueryErrorKind Classify(string? sqlState) => sqlState switch
    {
        null or { Length: not 5 } => QueryErrorKind.Other,
        _ when UndefinedObjectStates.Contains(sqlState) => QueryErrorKind.UndefinedObject,
        PostgresErrorCodes.InsufficientPrivilege => QueryErrorKind.Permission,
        PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected => QueryErrorKind.Conflict,
        PostgresErrorCodes.ReadOnlySqlTransaction => QueryErrorKind.ReadOnly,
        PostgresErrorCodes.FeatureNotSupported => QueryErrorKind.Unsupported,
        PostgresErrorCodes.QueryCanceled => QueryErrorKind.Timeout,
        _ when sqlState.StartsWith("42", StringComparison.Ordinal) => QueryErrorKind.Syntax,
        _ when sqlState.StartsWith("53", StringComparison.Ordinal) || sqlState.StartsWith("54", StringComparison.Ordinal) => QueryErrorKind.Limit,
        _ when sqlState.StartsWith("08", StringComparison.Ordinal) => QueryErrorKind.Connection,
        _ => QueryErrorKind.Other,
    };

    /// <summary>
    /// A server error. <paramref name="prefixLength"/> is the length of text Stoat put before the user's statement
    /// (<c>EXPLAIN ANALYZE </c>); the position is moved back by it, and becomes null if it falls inside the prefix.
    /// </summary>
    public static QueryError FromPostgres(PostgresException exception, int statementIndex, int prefixLength = 0)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return new QueryError(
            statementIndex,
            exception.SqlState,
            Redactor.Redact(exception.MessageText),
            NullIfEmpty(exception.Detail),
            NullIfEmpty(exception.Hint),
            AdjustPosition(exception.Position, prefixLength),
            Classify(exception.SqlState));
    }

    /// <summary>
    /// Maps any failure while running a statement. Returns null when it is not a database or connection failure
    /// (the caller lets it propagate). Token failures are not mapped: find them first with <see cref="FindAuthException"/>.
    /// </summary>
    public static QueryError? FromException(Exception exception, int statementIndex, int prefixLength = 0)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var chain = Chain(exception).ToList();

        if (chain.OfType<PostgresException>().FirstOrDefault() is { } pg)
        {
            return FromPostgres(pg, statementIndex, prefixLength);
        }

        string? message = null;
        if (chain.OfType<SocketException>().FirstOrDefault() is { } socket)
        {
            message = $"Could not reach the cluster ({socket.SocketErrorCode}).";
        }
        else if (chain.OfType<AuthenticationException>().Any())
        {
            message = "The cluster's TLS certificate could not be verified.";
        }
        else if (chain.Any(e => e is TimeoutException))
        {
            message = "The connection to the cluster timed out.";
        }
        else if (chain.OfType<NpgsqlException>().FirstOrDefault() is { } npgsql)
        {
            message = $"The connection to the cluster failed: {Redactor.Redact(npgsql.Message)}";
        }
        else if (chain.Any(e => e is IOException))
        {
            message = "The connection to the cluster was lost.";
        }

        return message is null ? null : new QueryError(statementIndex, null, message, null, null, null, QueryErrorKind.Connection);
    }

    /// <summary>A token failure anywhere in the chain (Npgsql wraps password-provider failures).</summary>
    public static AuthException? FindAuthException(Exception exception) => Chain(exception).OfType<AuthException>().FirstOrDefault();

    /// <summary>
    /// A server position (1-based, 0 = none) made relative to the user's statement: null when absent or inside the
    /// <paramref name="prefixLength"/> characters Stoat added.
    /// </summary>
    public static int? AdjustPosition(int position, int prefixLength)
    {
        if (position <= 0)
        {
            return null;
        }

        var adjusted = position - prefixLength;
        return adjusted >= 1 ? adjusted : null;
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : Redactor.Redact(value);

    private static IEnumerable<Exception> Chain(Exception exception)
    {
        for (Exception? e = exception; e is not null; e = e.InnerException)
        {
            yield return e;
            if (e is AggregateException aggregate)
            {
                foreach (var inner in aggregate.Flatten().InnerExceptions)
                {
                    foreach (var nested in Chain(inner))
                    {
                        yield return nested;
                    }
                }

                yield break;
            }
        }
    }
}
