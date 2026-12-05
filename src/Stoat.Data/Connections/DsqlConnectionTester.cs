using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Security.Authentication;
using Microsoft.Extensions.Logging;
using Npgsql;
using Stoat.Core.Auth;
using Stoat.Core.Connections;
using Stoat.Data.Aws;

namespace Stoat.Data.Connections;

/// <summary>What a successful probe of the database measured.</summary>
internal sealed record ProbeResult(TimeSpan Latency, string? ServerVersion, bool? SessionReadOnlyVerified);

/// <summary>Opens one connection with a token and runs the test queries. Replaced in tests.</summary>
internal interface IDatabaseProbe
{
    /// <summary>Connects (reporting <see cref="ConnectionTestStage.Querying"/> once connected) and runs the test queries.</summary>
    Task<ProbeResult> RunAsync(ConnectionProfile connection, AuthToken token, IProgress<ConnectionTestStage>? progress, CancellationToken cancellationToken);
}

/// <summary>
/// "Test connection": resolves credentials, generates a token directly from <see cref="IAuthTokenProvider"/> (never
/// through a live <see cref="ITokenSession"/>, so testing cannot disturb open sessions), opens a single non-pooled
/// connection with <c>sslmode=verify-full</c>, runs <c>SELECT 1</c> (timed) and <c>SHOW server_version</c>, and, when
/// the connection is read-only, checks whether session-level read-only verifies. Every failure becomes a result with
/// the real code (SDK error code, IAM action or SQLSTATE) and a one-line hint; only cancellation throws.
/// </summary>
public sealed class DsqlConnectionTester : IConnectionTester
{
    public const string CodeInvalidRole = "InvalidRole";
    public const string CodeHostNotFound = "HostNotFound";
    public const string CodeTimeout = "Timeout";
    public const string CodeTlsFailure = "TlsFailure";
    public const string CodeConnectionFailed = "ConnectionFailed";

    private readonly IAwsCredentialResolver _resolver;
    private readonly IAuthTokenProvider _tokens;
    private readonly IDatabaseProbe _probe;
    private readonly ILogger<DsqlConnectionTester> _logger;

    public DsqlConnectionTester(IAwsCredentialResolver resolver, IAuthTokenProvider tokens, ILogger<DsqlConnectionTester> logger)
        : this(resolver, tokens, logger, new NpgsqlProbe())
    {
    }

    internal DsqlConnectionTester(IAwsCredentialResolver resolver, IAuthTokenProvider tokens, ILogger<DsqlConnectionTester> logger, IDatabaseProbe probe)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(probe);
        _resolver = resolver;
        _tokens = tokens;
        _logger = logger;
        _probe = probe;
    }

    /// <inheritdoc />
    /// <exception cref="OperationCanceledException">The test was cancelled.</exception>
    public async Task<ConnectionTestResult> TestAsync(ConnectionProfile connection, IProgress<ConnectionTestStage>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);

        if (string.IsNullOrWhiteSpace(connection.DbUser))
        {
            return new ConnectionTestResult(false, null, CodeInvalidRole, "A custom database role needs a role name.", "Enter the PostgreSQL role mapped to your IAM identity.");
        }

        var stage = ConnectionTestStage.ResolvingCredentials;
        Log.TestStarted(_logger, connection.Id, connection.Environment);
        try
        {
            progress?.Report(stage);
            await _resolver.EnsureCredentialsAsync(connection.AwsProfile, cancellationToken).ConfigureAwait(false);

            stage = ConnectionTestStage.GeneratingToken;
            progress?.Report(stage);
            var token = await _tokens.GenerateAsync(connection, cancellationToken).ConfigureAwait(false);

            stage = ConnectionTestStage.Connecting;
            progress?.Report(stage);
            var probe = await _probe.RunAsync(connection, token, progress, cancellationToken).ConfigureAwait(false);

            Log.TestSucceeded(
                _logger,
                connection.Id,
                (long)probe.Latency.TotalMilliseconds,
                probe.SessionReadOnlyVerified switch { true => "verified", false => "unavailable", null => "not requested" });

            var hint = probe.SessionReadOnlyVerified == false
                ? "Session-level read-only is not available; Stoat will run each statement in a read-only transaction."
                : null;
            return new ConnectionTestResult(true, probe.Latency, null, null, hint, probe.ServerVersion, probe.SessionReadOnlyVerified);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var result = MapFailure(ex, connection);
            Log.TestFailed(_logger, connection.Id, stage, result.Code);
            return result;
        }
    }

    /// <summary>Maps a failure from any stage to a result with a real code and a one-line hint.</summary>
    internal static ConnectionTestResult MapFailure(Exception exception, ConnectionProfile connection)
    {
        var chain = Chain(exception).ToList();

        if (chain.OfType<AuthException>().FirstOrDefault() is { } auth)
        {
            return Fail(auth.Code, auth.Message, AuthHint(auth, connection));
        }

        if (chain.OfType<PostgresException>().FirstOrDefault() is { } pg)
        {
            return Fail(pg.SqlState, pg.MessageText, PostgresHint(pg.SqlState, connection));
        }

        if (chain.OfType<SocketException>().FirstOrDefault() is { } socket)
        {
            return socket.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain
                ? Fail(CodeHostNotFound, $"Host {connection.Host} was not found.", "Check the cluster id and region.")
                : Fail(socket.SocketErrorCode.ToString(), $"Could not reach {connection.Host}:{DsqlDataSourceFactory.Port} ({socket.SocketErrorCode}).", "Check your network, VPN, proxy or firewall for outbound port 5432.");
        }

        if (chain.OfType<AuthenticationException>().FirstOrDefault() is not null)
        {
            return Fail(
                CodeTlsFailure,
                $"The TLS certificate for {connection.Host} could not be verified.",
                "Make sure your system trusts Amazon Root CA 1 and that no proxy intercepts TLS.");
        }

        if (chain.Any(e => e is TimeoutException or OperationCanceledException))
        {
            return Fail(CodeTimeout, $"{connection.Host} did not respond in time.", "Check the endpoint and your network, then try again.");
        }

        if (chain.OfType<NpgsqlException>().FirstOrDefault() is { } npgsql)
        {
            return Fail(CodeConnectionFailed, npgsql.Message, "Check the endpoint and your network, then try again.");
        }

        var mapped = AwsErrorMapper.Map(exception, connection.AwsProfile);
        return Fail(mapped.Code, mapped.Message, AuthHint(mapped, connection));
    }

    private static ConnectionTestResult Fail(string code, string message, string? hint) => new(false, null, code, message, hint);

    private static string ConnectAction(ConnectionProfile connection) =>
        connection.RoleKind == DbRoleKind.Admin ? "dsql:DbConnectAdmin" : "dsql:DbConnect";

    private static string? AuthHint(AuthException auth, ConnectionProfile connection) => auth.Kind switch
    {
        AuthFailureKind.ProfileNotFound => $"Check that profile '{connection.AwsProfile}' exists in your AWS config.",
        AuthFailureKind.SsoExpired => $"Sign in with AWS SSO, or run 'aws sso login --profile {connection.AwsProfile}'.",
        AuthFailureKind.AccessDenied => $"Grant {auth.Code} to the IAM identity for profile '{connection.AwsProfile}'.",
        AuthFailureKind.Network => "Check your network, VPN or proxy.",
        AuthFailureKind.CredentialSource => $"Check the credential source for profile '{connection.AwsProfile}'.",
        _ => null,
    };

    private static string? PostgresHint(string sqlState, ConnectionProfile connection) => sqlState switch
    {
        "28000" or "28P01" => connection.RoleKind == DbRoleKind.Admin
            ? $"Check that the IAM identity has {ConnectAction(connection)} on cluster {connection.ClusterId}."
            : $"Check that the IAM identity has {ConnectAction(connection)} on cluster {connection.ClusterId} and is mapped to role '{connection.DbUser}'.",
        "42501" => $"Role '{connection.DbUser}' lacks a privilege the test needs.",
        "3D000" => "DSQL has one database, postgres; check the endpoint.",
        "53300" => "The cluster has too many connections; close some and try again.",
        _ => null,
    };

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

    /// <summary>The real probe: one non-pooled Npgsql connection with the token from a password provider.</summary>
    private sealed class NpgsqlProbe : IDatabaseProbe
    {
        public async Task<ProbeResult> RunAsync(ConnectionProfile connection, AuthToken token, IProgress<ConnectionTestStage>? progress, CancellationToken cancellationToken)
        {
            var settings = DsqlDataSourceFactory.CreateSettings(connection, pooling: false);
            var builder = new NpgsqlDataSourceBuilder(settings.ConnectionString);
            builder.UsePasswordProvider(_ => token.Value, (_, _) => ValueTask.FromResult(token.Value));

            await using var dataSource = builder.Build();
            await using var db = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

            progress?.Report(ConnectionTestStage.Querying);

            var stopwatch = Stopwatch.StartNew();
            await using (var ping = new NpgsqlCommand("SELECT 1", db))
            {
                _ = await ping.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            }

            stopwatch.Stop();

            var version = await TryScalarAsync(db, "SHOW server_version", cancellationToken).ConfigureAwait(false)
                ?? await TryScalarAsync(db, "SELECT version()", cancellationToken).ConfigureAwait(false);

            bool? readOnly = connection.ReadOnly
                ? await ReadOnlySession.TryEnableAsync(db, cancellationToken).ConfigureAwait(false)
                : null;

            return new ProbeResult(stopwatch.Elapsed, version, readOnly);
        }

        private static async Task<string?> TryScalarAsync(NpgsqlConnection db, string sql, CancellationToken cancellationToken)
        {
            try
            {
                await using var command = new NpgsqlCommand(sql, db);
                return Convert.ToString(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
            }
            catch (PostgresException)
            {
                return null; // The version is informational; never fail the test over it.
            }
        }
    }
}
