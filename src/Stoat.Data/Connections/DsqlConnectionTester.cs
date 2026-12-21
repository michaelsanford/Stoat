using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Security.Authentication;
using Microsoft.Extensions.Logging;
using Npgsql;
using Stoat.Core.Auth;
using Stoat.Core.Connections;
using Stoat.Core.Logging;
using Stoat.Data.Aws;

namespace Stoat.Data.Connections;

/// <summary>What a successful probe of the database measured.</summary>
internal sealed record ProbeResult(TimeSpan Latency, string? ServerVersion, bool? SessionReadOnlyVerified);

/// <summary>Opens one connection with a token or password and runs the test queries. Replaced in tests.</summary>
internal interface IDatabaseProbe
{
    /// <summary>Connects (reporting <see cref="ConnectionTestStage.Querying"/> once connected) and runs the test queries.</summary>
    Task<ProbeResult> RunAsync(ConnectionProfile connection, AuthToken token, IProgress<ConnectionTestStage>? progress, CancellationToken cancellationToken);

    /// <summary>Connects to a local PostgreSQL server (reporting <see cref="ConnectionTestStage.Querying"/> once connected) and runs the test queries.</summary>
    Task<ProbeResult> RunLocalAsync(ConnectionProfile connection, string? password, IProgress<ConnectionTestStage>? progress, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Local PostgreSQL probe is not implemented.");
}

/// <summary>
/// "Test connection": for DSQL, resolves credentials, generates a token directly from <see cref="IAuthTokenProvider"/>
/// (never through a live <see cref="ITokenSession"/>), opens a single non-pooled connection with
/// <c>sslmode=verify-full</c>, runs <c>SELECT 1</c> (timed) and <c>SHOW server_version</c>, and verifies session-level
/// read-only when requested. For local PostgreSQL, resolves an explicit password or <c>PGPASSWORD</c>/<c>.pgpass</c>
/// fallback, connects with <c>sslmode=prefer</c>, and runs the same probe queries. Every failure becomes a result with
/// the real code and a one-line hint; only cancellation throws.
/// </summary>
public sealed class DsqlConnectionTester : IConnectionTester
{
    public const string CodeInvalidRole = "InvalidRole";
    public const string CodeHostNotFound = "HostNotFound";
    public const string CodeTimeout = "Timeout";
    public const string CodeTlsFailure = "TlsFailure";
    public const string CodeConnectionFailed = "ConnectionFailed";
    public const string CodeInvalidHost = "InvalidHost";
    public const string CodeInvalidPort = "InvalidPort";
    public const string CodeInvalidDatabase = "InvalidDatabase";
    public const string CodePasswordRequired = "PasswordRequired";

    private readonly IAwsCredentialResolver _resolver;
    private readonly IAuthTokenProvider _tokens;
    private readonly IDatabaseProbe _probe;
    private readonly PgPassResolver _pgPass;
    private readonly ILogger<DsqlConnectionTester> _logger;

    public DsqlConnectionTester(IAwsCredentialResolver resolver, IAuthTokenProvider tokens, ILogger<DsqlConnectionTester> logger)
        : this(resolver, tokens, logger, new NpgsqlProbe(), PgPassResolver.Default)
    {
    }

    internal DsqlConnectionTester(
        IAwsCredentialResolver resolver,
        IAuthTokenProvider tokens,
        ILogger<DsqlConnectionTester> logger,
        IDatabaseProbe probe,
        PgPassResolver? pgPass = null)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(probe);
        _resolver = resolver;
        _tokens = tokens;
        _logger = logger;
        _probe = probe;
        _pgPass = pgPass ?? PgPassResolver.Default;
    }

    /// <inheritdoc />
    /// <exception cref="OperationCanceledException">The test was cancelled.</exception>
    public Task<ConnectionTestResult> TestAsync(ConnectionProfile connection, IProgress<ConnectionTestStage>? progress, CancellationToken cancellationToken) =>
        TestAsync(connection, password: null, progress, cancellationToken);

    /// <inheritdoc />
    /// <exception cref="OperationCanceledException">The test was cancelled.</exception>
    public Task<ConnectionTestResult> TestAsync(
        ConnectionProfile connection,
        string? password,
        IProgress<ConnectionTestStage>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return connection.IsLocalPostgres
            ? TestLocalAsync(connection, password, progress, cancellationToken)
            : TestDsqlAsync(connection, progress, cancellationToken);
    }

    private async Task<ConnectionTestResult> TestDsqlAsync(ConnectionProfile connection, IProgress<ConnectionTestStage>? progress, CancellationToken cancellationToken)
    {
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
            var probeProgress = new StageProgress(progress, reported => stage = reported);
            var probe = await _probe.RunAsync(connection, token, probeProgress, cancellationToken).ConfigureAwait(false);

            Log.TestSucceeded(
                _logger,
                connection.Id,
                (long)probe.Latency.TotalMilliseconds,
                probe.SessionReadOnlyVerified is { } readOnlyVerified ? (readOnlyVerified ? "verified" : "unavailable") : "not requested");

            var hint = probe.SessionReadOnlyVerified == false
                ? "Session-level read-only is not available; Stoat will run each statement in a read-only transaction."
                : null;
            return new ConnectionTestResult(true, probe.Latency, null, null, hint, probe.ServerVersion, probe.SessionReadOnlyVerified);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = MapFailure(ex, connection);
            Log.TestFailed(_logger, connection.Id, stage, result.Code);
            return result;
        }
    }

    private async Task<ConnectionTestResult> TestLocalAsync(
        ConnectionProfile connection,
        string? password,
        IProgress<ConnectionTestStage>? progress,
        CancellationToken cancellationToken)
    {
        if (!ConnectionValidator.IsLocalOrPrivateHost(connection.Host))
        {
            return new ConnectionTestResult(false, null, CodeInvalidHost, "Host must be localhost, a Docker/local hostname (.localhost, .local, .internal) or a private IP address.", "Use localhost, host.docker.internal or a private network address.");
        }

        if (connection.EffectivePort is < 1 or > ConnectionValidator.MaxPort)
        {
            return new ConnectionTestResult(false, null, CodeInvalidPort, "Port must be between 1 and 65535.", "Enter the published PostgreSQL port.");
        }

        if (string.IsNullOrWhiteSpace(connection.EffectiveDatabase))
        {
            return new ConnectionTestResult(false, null, CodeInvalidDatabase, "Database name is required.", "Enter the database name to connect to.");
        }

        if (string.IsNullOrWhiteSpace(connection.DbUser))
        {
            return new ConnectionTestResult(false, null, CodeInvalidRole, "Username is required.", "Enter the PostgreSQL username.");
        }

        var stage = ConnectionTestStage.Connecting;
        Log.TestStarted(_logger, connection.Id, connection.Environment);
        try
        {
            var effectivePassword = !string.IsNullOrEmpty(password) ? password : _pgPass.Resolve(connection);
            progress?.Report(stage);
            var probeProgress = new StageProgress(progress, reported => stage = reported);
            var probe = await _probe.RunLocalAsync(connection, effectivePassword, probeProgress, cancellationToken).ConfigureAwait(false);

            Log.TestSucceeded(
                _logger,
                connection.Id,
                (long)probe.Latency.TotalMilliseconds,
                probe.SessionReadOnlyVerified is { } readOnlyVerified ? (readOnlyVerified ? "verified" : "unavailable") : "not requested");

            var hint = probe.SessionReadOnlyVerified == false
                ? "Session-level read-only is not available; Stoat will run each statement in a read-only transaction."
                : null;
            return new ConnectionTestResult(true, probe.Latency, null, null, hint, probe.ServerVersion, probe.SessionReadOnlyVerified);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = MapFailure(ex, connection);
            Log.TestFailed(_logger, connection.Id, stage, result.Code);
            return result;
        }
    }

    /// <summary>Maps a failure from any stage to a result with a real code and a one-line hint.</summary>
    internal static ConnectionTestResult MapFailure(Exception exception, ConnectionProfile connection)
    {
        var chain = ExceptionChain.Flatten(exception);
        var isLocal = connection.IsLocalPostgres;
        var port = connection.EffectivePort;

        if (chain.OfType<AuthException>().FirstOrDefault() is { } auth)
        {
            return Fail(auth.Code, auth.Message, AuthHint(auth, connection));
        }

        if (chain.OfType<PostgresException>().FirstOrDefault() is { } pg)
        {
            return Fail(pg.SqlState, Redactor.Redact(pg.MessageText), PostgresHint(pg.SqlState, connection));
        }

        if (chain.OfType<SocketException>().FirstOrDefault() is { } socket)
        {
            if (socket.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain)
            {
                return Fail(
                    CodeHostNotFound,
                    $"Host {connection.Host} was not found.",
                    isLocal ? "Check the hostname or container address." : "Check the cluster ID and region.");
            }

            return Fail(
                socket.SocketErrorCode.ToString(),
                $"Could not reach {connection.Host}:{port} ({socket.SocketErrorCode}).",
                isLocal
                    ? $"Check that PostgreSQL is running on {connection.Host}:{port} and the port is published."
                    : "Check your network, VPN, proxy or firewall for outbound port 5432.");
        }

        if (chain.OfType<AuthenticationException>().FirstOrDefault() is not null)
        {
            return Fail(
                CodeTlsFailure,
                $"The TLS certificate for {connection.Host} could not be verified.",
                isLocal
                    ? "Check the local PostgreSQL server's TLS configuration."
                    : "Make sure your system trusts Amazon Root CA 1 and that no proxy intercepts TLS.");
        }

        if (chain.Any(e => e is TimeoutException or OperationCanceledException))
        {
            return Fail(
                CodeTimeout,
                $"{connection.Host} did not respond in time.",
                isLocal
                    ? $"Check that PostgreSQL is running on {connection.Host}:{port} and try again."
                    : "Check the endpoint and your network, then try again.");
        }

        if (chain.OfType<NpgsqlException>().FirstOrDefault() is { } npgsql)
        {
            if (isLocal && IsMissingPasswordException(npgsql))
            {
                return Fail(
                    CodePasswordRequired,
                    $"Server {connection.Host}:{port} requires a password for user '{connection.DbUser}'.",
                    "Enter a password, or configure PGPASSWORD or .pgpass.");
            }

            return Fail(
                CodeConnectionFailed,
                Redactor.Redact(npgsql.Message),
                isLocal
                    ? $"Check that PostgreSQL is running on {connection.Host}:{port} and try again."
                    : "Check the endpoint and your network, then try again.");
        }

        if (isLocal)
        {
            return Fail(CodeConnectionFailed, Redactor.Redact(exception.Message), "Check the host, port and credentials, then try again.");
        }

        var mapped = AwsErrorMapper.Map(exception, connection.AwsProfile);
        return Fail(mapped.Code, mapped.Message, AuthHint(mapped, connection));
    }

    internal static bool IsMissingPasswordException(Exception exception) =>
        ExceptionChain.Flatten(exception).OfType<NpgsqlException>().Any(e =>
            e.Message.Contains("No password has been provided", StringComparison.OrdinalIgnoreCase));

    private static ConnectionTestResult Fail(string code, string message, string? hint) => new(false, null, code, message, hint);

    private static string? AuthHint(AuthException auth, ConnectionProfile connection) => auth.Kind switch
    {
        AuthFailureKind.PasswordRequired => "Enter a password, or configure PGPASSWORD or .pgpass.",
        AuthFailureKind.ProfileNotFound => $"Check that profile '{connection.AwsProfile}' exists in your AWS config.",
        AuthFailureKind.SsoExpired => $"Sign in with AWS SSO, or run 'aws sso login --profile {connection.AwsProfile}'.",
        AuthFailureKind.AccessDenied => $"Grant {auth.Code} to the IAM identity for profile '{connection.AwsProfile}'.",
        AuthFailureKind.Network => "Check your network, VPN or proxy.",
        AuthFailureKind.CredentialSource => $"Check the credential source for profile '{connection.AwsProfile}'.",
        _ => null,
    };

    private static string? PostgresHint(string sqlState, ConnectionProfile connection)
    {
        if (connection.IsLocalPostgres)
        {
            return sqlState switch
            {
                "28000" or "28P01" => $"Check the username and password for '{connection.DbUser}', or configure PGPASSWORD or .pgpass.",
                "42501" => $"User '{connection.DbUser}' lacks a privilege the test needs.",
                "3D000" => $"Database '{connection.EffectiveDatabase}' does not exist on {connection.Host}:{connection.EffectivePort}.",
                "53300" => "The server has too many connections; close some and try again.",
                _ => null,
            };
        }

        return sqlState switch
        {
            "28000" or "28P01" => connection.RoleKind == DbRoleKind.Admin
                ? $"Check that the IAM identity has dsql:DbConnectAdmin on cluster {connection.ClusterId}."
                : $"Check that the IAM identity has dsql:DbConnect on cluster {connection.ClusterId} and is mapped to role '{connection.DbUser}'.",
            "42501" => $"Role '{connection.DbUser}' lacks a privilege the test needs.",
            "3D000" => "DSQL has one database, postgres; check the endpoint.",
            "53300" => "The cluster has too many connections; close some and try again.",
            _ => null,
        };
    }

    /// <summary>The real probe: one non-pooled Npgsql connection with the token or password from a password provider.</summary>
    private sealed class NpgsqlProbe : IDatabaseProbe
    {
        public Task<ProbeResult> RunAsync(ConnectionProfile connection, AuthToken token, IProgress<ConnectionTestStage>? progress, CancellationToken cancellationToken)
        {
            var settings = DsqlDataSourceFactory.CreateSettings(connection, pooling: false);
            var builder = new NpgsqlDataSourceBuilder(settings.ConnectionString);
            builder.UsePasswordProvider(_ => token.Value, (_, _) => ValueTask.FromResult(token.Value));
            return ProbeAsync(builder, connection, progress, cancellationToken);
        }

        public Task<ProbeResult> RunLocalAsync(ConnectionProfile connection, string? password, IProgress<ConnectionTestStage>? progress, CancellationToken cancellationToken)
        {
            var settings = DsqlDataSourceFactory.CreateSettings(connection, pooling: false);
            var builder = new NpgsqlDataSourceBuilder(settings.ConnectionString);
            if (!string.IsNullOrEmpty(password))
            {
                builder.UsePasswordProvider(
                    _ => throw new NotSupportedException("Open local PostgreSQL connections asynchronously."),
                    (_, _) => ValueTask.FromResult(password));
            }

            return ProbeAsync(builder, connection, progress, cancellationToken);
        }

        private static async Task<ProbeResult> ProbeAsync(
            NpgsqlDataSourceBuilder builder,
            ConnectionProfile connection,
            IProgress<ConnectionTestStage>? progress,
            CancellationToken cancellationToken)
        {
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
                var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                return result is null or DBNull ? null : Convert.ToString(result, CultureInfo.InvariantCulture);
            }
            catch (PostgresException)
            {
                return null; // The version is informational; never fail the test over it.
            }
        }
    }

    private sealed class StageProgress(IProgress<ConnectionTestStage>? inner, Action<ConnectionTestStage> onStage) : IProgress<ConnectionTestStage>
    {
        public void Report(ConnectionTestStage value)
        {
            onStage(value);
            inner?.Report(value);
        }
    }
}
