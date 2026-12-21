using System.Net.Sockets;
using System.Security.Authentication;
using Npgsql;
using Stoat.Core.Auth;
using Stoat.Core.Connections;
using Stoat.Core.Logging;
using Stoat.Core.Schema;

namespace Stoat.Data.Schema;

/// <summary>
/// Decides which catalogue failures are tolerated and turns the rest into <see cref="IntrospectionException"/>. Pure,
/// so each rule is unit tested. Messages never contain credentials: server messages come from PostgreSQL, and the
/// connection string has no password.
/// </summary>
internal static class CatalogErrors
{
    /// <summary>
    /// SQLSTATEs meaning "this server lacks that catalogue, column or function", after which a simpler query is worth
    /// trying: feature_not_supported, undefined_table, undefined_function, undefined_column, undefined_object.
    /// </summary>
    public static readonly IReadOnlySet<string> MissingFeatureStates = new HashSet<string>(StringComparer.Ordinal)
    {
        PostgresErrorCodes.FeatureNotSupported,
        PostgresErrorCodes.UndefinedTable,
        PostgresErrorCodes.UndefinedFunction,
        PostgresErrorCodes.UndefinedColumn,
        PostgresErrorCodes.UndefinedObject,
    };

    /// <summary>Whether a query that failed with <paramref name="exception"/> should be retried with its fallback.</summary>
    public static bool ShouldFallBack(Exception exception, CatalogQuery query) =>
        query.FallbackSql is not null && exception is PostgresException pg && MissingFeatureStates.Contains(pg.SqlState);

    /// <summary>
    /// Whether the foreign-key query's failure is tolerated, so the schema detail is returned without foreign keys:
    /// any missing-feature state, or insufficient_privilege on the catalogue. Connection failures, timeouts and
    /// cancellation are not tolerated (the rest of the detail would be just as unreliable).
    /// </summary>
    public static bool IsForeignKeyFailureTolerated(Exception exception) =>
        exception is PostgresException pg
        && (MissingFeatureStates.Contains(pg.SqlState) || pg.SqlState == PostgresErrorCodes.InsufficientPrivilege);

    /// <summary>
    /// Maps a failure to what the caller sees: the original <see cref="AuthException"/> when token generation failed
    /// (Npgsql may wrap it), an <see cref="IntrospectionException"/> for server, network and timeout failures, or null
    /// when the exception is not a database failure and should propagate unchanged.
    /// </summary>
    /// <param name="exception">The failure.</param>
    /// <param name="connection">The connection, for hints.</param>
    /// <param name="schema">The schema being read, if any, for the GRANT hint.</param>
    public static Exception? Map(Exception exception, ConnectionProfile connection, string? schema)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentNullException.ThrowIfNull(connection);

        if (exception is IntrospectionException)
        {
            return exception;
        }

        var chain = ExceptionChain.Flatten(exception);

        if (chain.OfType<AuthException>().FirstOrDefault() is { } auth)
        {
            return auth;
        }

        if (chain.OfType<PostgresException>().FirstOrDefault() is { } pg)
        {
            return new IntrospectionException(pg.SqlState, Redactor.Redact(pg.MessageText), Hint(pg, connection, schema), exception);
        }

        if (chain.OfType<SocketException>().FirstOrDefault() is { } socket)
        {
            var port = connection.EffectivePort;
            return new IntrospectionException(
                null,
                $"Could not reach {connection.Host}:{port} ({socket.SocketErrorCode}).",
                connection.IsLocalPostgres
                    ? $"Check that PostgreSQL is running on {connection.Host}:{port} and the port is published."
                    : "Check your network, VPN, proxy or firewall for outbound port 5432.",
                exception);
        }

        if (chain.OfType<AuthenticationException>().FirstOrDefault() is not null)
        {
            return new IntrospectionException(
                null,
                $"The TLS certificate for {connection.Host} could not be verified.",
                connection.IsLocalPostgres
                    ? "Check the local PostgreSQL server's TLS configuration."
                    : "Make sure your system trusts Amazon Root CA 1 and that no proxy intercepts TLS.",
                exception);
        }

        if (chain.Any(e => e is TimeoutException or OperationCanceledException))
        {
            return new IntrospectionException(
                null,
                "The catalogue query timed out.",
                connection.IsLocalPostgres
                    ? "The server may be busy or unreachable; try again."
                    : "The cluster may be busy or unreachable; try again.",
                exception);
        }

        if (chain.OfType<NpgsqlException>().FirstOrDefault() is { } npgsql)
        {
            return new IntrospectionException(null, Redactor.Redact(npgsql.Message), "Check your network, then try again.", exception);
        }

        return null;
    }

    private static string? Hint(PostgresException pg, ConnectionProfile connection, string? schema) => pg.SqlState switch
    {
        PostgresErrorCodes.InsufficientPrivilege when schema is not null => CatalogMapper.GrantUsageHint(schema, connection.DbUser),
        PostgresErrorCodes.InsufficientPrivilege => string.IsNullOrWhiteSpace(pg.Hint)
            ? $"Role '{connection.DbUser}' cannot read the catalogue; ask an administrator for access."
            : Redactor.Redact(pg.Hint),
        PostgresErrorCodes.InvalidSchemaName => CatalogMapper.SchemaGoneHint,
        PostgresErrorCodes.TooManyConnections => "The cluster has too many connections; close some and try again.",
        PostgresErrorCodes.SerializationFailure => "The catalogue changed while it was being read; try again.",
        _ => string.IsNullOrWhiteSpace(pg.Hint) ? null : Redactor.Redact(pg.Hint),
    };
}
