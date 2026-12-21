using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using Npgsql;
using Stoat.Core.Auth;
using Stoat.Core.Connections;

namespace Stoat.Data.Connections;

/// <summary>How read-only is enforced for a <see cref="DsqlDataSource"/>.</summary>
public enum ReadOnlyEnforcement
{
    /// <summary>The connection is not read-only; statements run as written.</summary>
    NotRequested,

    /// <summary>
    /// Read-only was requested but no physical connection has been opened yet, so session support is unknown.
    /// Callers must treat this like <see cref="PerTransaction"/>.
    /// </summary>
    Pending,

    /// <summary>Every physical connection so far verified <c>transaction_read_only = on</c> at session level.</summary>
    Session,

    /// <summary>
    /// Session-level read-only failed or did not verify on at least one physical connection. Callers must run every
    /// statement inside <c>START TRANSACTION READ ONLY</c> ... <c>COMMIT</c>.
    /// </summary>
    PerTransaction,
}

/// <summary>
/// A pooled Npgsql data source for one saved connection. Each new physical connection gets a fresh DSQL token from
/// the connection's <see cref="ITokenSession"/>, is opened with <c>sslmode=verify-full</c>, and lives at most
/// <see cref="DsqlDataSourceFactory.MaxConnectionLifetime"/> so DSQL's 60-minute cap never surprises a query: an old
/// connection is replaced on its next use.
/// </summary>
/// <remarks>
/// <para><b>Read-only.</b> When <see cref="ConnectionProfile.ReadOnly"/> is set, each new physical connection runs
/// <c>SET SESSION CHARACTERISTICS AS TRANSACTION READ ONLY</c> (falling back to
/// <c>SET default_transaction_read_only = on</c>) and verifies with <c>SHOW transaction_read_only</c>. DSQL support for
/// the session-level form is not confirmed. If it fails or does not verify, <see cref="SessionReadOnlySupported"/>
/// becomes false for the life of this data source and <see cref="RequiresReadOnlyTransactionWrapper"/> stays true.
/// The session setting is a second layer only: the query executor runs every batch on a read-only connection inside
/// <c>START TRANSACTION READ ONLY</c> ... <c>COMMIT</c> whatever this reports, because a statement the client did not
/// recognise could lower a session-level setting.</para>
/// <para>Pooled connections are returned without <c>DISCARD ALL</c> (<c>No Reset On Close</c>) so the verified session
/// setting survives reuse. Callers must not change session characteristics.</para>
/// <para>Only asynchronous opening is supported: a synchronous open would block on token generation.</para>
/// </remarks>
public sealed class DsqlDataSource : IAsyncDisposable, IDisposable
{
    private const int Unknown = 0;
    private const int Supported = 1;
    private const int Unsupported = 2;

    private readonly ITokenSession _tokenSession;
    private readonly ILogger _logger;
    private readonly NpgsqlDataSource _inner;
    private int _sessionReadOnly = Unknown;

    internal DsqlDataSource(ITokenSession tokenSession, NpgsqlConnectionStringBuilder settings, ILogger logger)
    {
        _tokenSession = tokenSession;
        _logger = logger;
        Connection = tokenSession.Connection;

        var builder = new NpgsqlDataSourceBuilder(settings.ConnectionString);
        builder.UsePasswordProvider(
            _ => throw new NotSupportedException("Open DSQL connections asynchronously; token generation must not block."),
            GetPasswordAsync);
        if (Connection.ReadOnly)
        {
            builder.UsePhysicalConnectionInitializer(
                _ => throw new NotSupportedException("Open DSQL connections asynchronously."),
                InitializeReadOnlyAsync);
        }

        _inner = builder.Build();
    }

    /// <summary>The saved connection this data source serves.</summary>
    public ConnectionProfile Connection { get; }

    /// <summary>The connection string, without any password. Safe to show in diagnostics.</summary>
    public string ConnectionString => _inner.ConnectionString;

    /// <summary>
    /// Null until the first physical connection is opened with read-only requested; then true while every physical
    /// connection verified session-level read-only, false once any did not (sticky).
    /// Always null when <see cref="ConnectionProfile.ReadOnly"/> is false.
    /// </summary>
    public bool? SessionReadOnlySupported => Volatile.Read(ref _sessionReadOnly) switch
    {
        Supported => true,
        Unsupported => false,
        _ => null,
    };

    /// <summary>The current read-only enforcement mode.</summary>
    public ReadOnlyEnforcement ReadOnlyEnforcement => !Connection.ReadOnly
        ? ReadOnlyEnforcement.NotRequested
        : SessionReadOnlySupported switch
        {
            true => ReadOnlyEnforcement.Session,
            false => ReadOnlyEnforcement.PerTransaction,
            null => ReadOnlyEnforcement.Pending,
        };

    /// <summary>
    /// True when the executor must wrap each statement in <c>START TRANSACTION READ ONLY</c> ... <c>COMMIT</c>: read-only
    /// is requested and session-level read-only is not (yet) verified.
    /// </summary>
    public bool RequiresReadOnlyTransactionWrapper => Connection.ReadOnly && SessionReadOnlySupported != true;

    /// <summary>Opens a pooled connection. A new physical connection fetches a token (or local password) and, when read-only, sets up the session.</summary>
    /// <exception cref="AuthException">The token could not be generated, or local PostgreSQL requires a password.</exception>
    /// <exception cref="NpgsqlException">Connecting failed.</exception>
    public async ValueTask<NpgsqlConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        if (_tokenSession is ILocalPasswordSession local)
        {
            try
            {
                var connection = await _inner.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
                local.ReportConnected();
                return connection;
            }
            catch (PostgresException pg) when (pg.SqlState is PostgresErrorCodes.InvalidPassword or PostgresErrorCodes.InvalidAuthorizationSpecification)
            {
                var error = new AuthException(
                    AuthFailureKind.PasswordRequired,
                    pg.SqlState,
                    $"Password authentication failed for user '{Connection.DbUser}' on {Connection.Host}:{Connection.EffectivePort}.",
                    pg);
                local.ReportPasswordRequired(error);
                Log.LocalPasswordRequired(_logger, Connection.Id, pg.SqlState);
                throw error;
            }
            catch (NpgsqlException ex) when (DsqlConnectionTester.IsMissingPasswordException(ex))
            {
                var error = new AuthException(
                    AuthFailureKind.PasswordRequired,
                    DsqlConnectionTester.CodePasswordRequired,
                    $"Server {Connection.Host}:{Connection.EffectivePort} requires a password for user '{Connection.DbUser}'.",
                    ex);
                local.ReportPasswordRequired(error);
                Log.LocalPasswordRequired(_logger, Connection.Id, error.Code);
                throw error;
            }
            catch (NpgsqlException ex) when (ExceptionChain.Flatten(ex).OfType<AuthException>().FirstOrDefault() is { } auth)
            {
                ExceptionDispatchInfo.Throw(auth);
                throw;
            }
        }

        // Acquire or validate the token before entering Npgsql so auth failures propagate directly
        // through Stoat code instead of crossing Npgsql's external-code password callback.
        _ = await _tokenSession.GetTokenAsync(cancellationToken).ConfigureAwait(false);
        return await _inner.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Closes idle physical connections, for example after the token session changed credentials.</summary>
    public void ClearPool() => _inner.Clear();

    public ValueTask DisposeAsync() => _inner.DisposeAsync();

    public void Dispose() => _inner.Dispose();

    private async ValueTask<string> GetPasswordAsync(NpgsqlConnectionStringBuilder settings, CancellationToken cancellationToken)
    {
        if (_tokenSession is ILocalPasswordSession local)
        {
            // Never throw AuthException from inside Npgsql's callback (breaks Just My Code debugging);
            // return empty string so OpenConnectionAsync catches and maps the missing-password or 28P01 failure.
            return local.ResolvePassword() ?? string.Empty;
        }

        var token = await _tokenSession.GetTokenAsync(cancellationToken).ConfigureAwait(false);
        return token.Value;
    }

    private async Task InitializeReadOnlyAsync(NpgsqlConnection connection)
    {
        // Bounded by the command timeout; Npgsql gives the initializer no cancellation token.
        var verified = await ReadOnlySession.TryEnableAsync(connection, CancellationToken.None).ConfigureAwait(false);
        RecordSessionReadOnly(verified);
    }

    internal void RecordSessionReadOnly(bool verified)
    {
        if (verified)
        {
            if (Interlocked.CompareExchange(ref _sessionReadOnly, Supported, Unknown) == Unknown)
            {
                Log.SessionReadOnlyVerified(_logger, Connection.Id);
            }

            return;
        }

        if (Interlocked.Exchange(ref _sessionReadOnly, Unsupported) != Unsupported)
        {
            Log.SessionReadOnlyUnavailable(_logger, Connection.Id);
        }
    }
}
