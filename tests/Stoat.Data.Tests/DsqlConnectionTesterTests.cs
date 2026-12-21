using System.Net.Sockets;
using System.Security.Authentication;
using Npgsql;
using Stoat.Core.Auth;
using Stoat.Core.Connections;
using Stoat.Data.Aws;
using Stoat.Data.Connections;

namespace Stoat.Data.Tests;

public sealed class DsqlConnectionTesterTests
{
    private readonly FakeResolver _resolver = new();
    private readonly FakeTokens _tokens = new();
    private readonly FakeProbe _probe = new();
    private readonly ListLogger<DsqlConnectionTester> _logger = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private DsqlConnectionTester Tester() => new(_resolver, _tokens, _logger, _probe);

    private sealed class FakeTokens : IAuthTokenProvider
    {
        public Exception? Error { get; set; }

        public int Calls { get; private set; }

        public Task<AuthToken> GenerateAsync(ConnectionProfile connection, CancellationToken cancellationToken)
        {
            Calls++;
            return Error is null
                ? Task.FromResult(new AuthToken("tester-token-value", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(15)))
                : Task.FromException<AuthToken>(Error);
        }
    }

    private sealed class FakeProbe : IDatabaseProbe
    {
        public Exception? Error { get; set; }

        public bool? ReadOnly { get; set; }

        public AuthToken? Token { get; private set; }

        public Task<ProbeResult> RunAsync(ConnectionProfile connection, AuthToken token, IProgress<ConnectionTestStage>? progress, CancellationToken cancellationToken)
        {
            Token = token;
            if (Error is not null)
            {
                return Task.FromException<ProbeResult>(Error);
            }

            progress?.Report(ConnectionTestStage.Querying);
            return Task.FromResult(new ProbeResult(TimeSpan.FromMilliseconds(12), "16.9", connection.ReadOnly ? ReadOnly : null));
        }

        public string? LocalPassword { get; private set; }

        public Task<ProbeResult> RunLocalAsync(ConnectionProfile connection, string? password, IProgress<ConnectionTestStage>? progress, CancellationToken cancellationToken)
        {
            LocalPassword = password;
            if (Error is not null)
            {
                return Task.FromException<ProbeResult>(Error);
            }

            progress?.Report(ConnectionTestStage.Querying);
            return Task.FromResult(new ProbeResult(TimeSpan.FromMilliseconds(4), "16.6", connection.ReadOnly ? ReadOnly : null));
        }
    }

    private sealed class SyncProgress : IProgress<ConnectionTestStage>
    {
        public List<ConnectionTestStage> Stages { get; } = [];

        public void Report(ConnectionTestStage value) => Stages.Add(value);
    }

    [Fact]
    public async Task SuccessReportsEveryStageLatencyAndVersion()
    {
        var progress = new SyncProgress();

        var result = await Tester().TestAsync(Profiles.Create(), progress, Ct);

        Assert.True(result.Success);
        Assert.Equal(TimeSpan.FromMilliseconds(12), result.Latency);
        Assert.Equal("16.9", result.ServerVersion);
        Assert.Null(result.SessionReadOnlyVerified);
        Assert.Equal(
            [ConnectionTestStage.ResolvingCredentials, ConnectionTestStage.GeneratingToken, ConnectionTestStage.Connecting, ConnectionTestStage.Querying],
            progress.Stages);
        Assert.Equal("tester-token-value", _probe.Token?.Value);
        Assert.DoesNotContain("tester-token-value", _logger.AllText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "read-only transaction")]
    public async Task ReadOnlyOutcomeIsReported(bool verified, string? hintFragment)
    {
        _probe.ReadOnly = verified;

        var result = await Tester().TestAsync(Profiles.Create(readOnly: true), null, Ct);

        Assert.True(result.Success);
        Assert.Equal(verified, result.SessionReadOnlyVerified);
        if (hintFragment is null)
        {
            Assert.Null(result.Hint);
        }
        else
        {
            Assert.Contains(hintFragment, result.Hint, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task CredentialFailureStopsBeforeTheToken()
    {
        _resolver.EnsureError = new AuthException(AuthFailureKind.SsoExpired, AuthCodes.SsoTokenExpired, "expired");

        var result = await Tester().TestAsync(Profiles.Create(), null, Ct);

        Assert.False(result.Success);
        Assert.Equal(AuthCodes.SsoTokenExpired, result.Code);
        Assert.Contains("aws sso login --profile dev", result.Hint, StringComparison.Ordinal);
        Assert.Equal(0, _tokens.Calls);
    }

    [Fact]
    public async Task TokenFailureUsesTheAuthCode()
    {
        _tokens.Error = new AuthException(AuthFailureKind.AccessDenied, "dsql:DbConnectAdmin", "denied");

        var result = await Tester().TestAsync(Profiles.Create(), null, Ct);

        Assert.Equal("dsql:DbConnectAdmin", result.Code);
        Assert.Contains("dsql:DbConnectAdmin", result.Hint, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("28000", DbRoleKind.Admin, "dsql:DbConnectAdmin")]
    [InlineData("28P01", DbRoleKind.Admin, "dsql:DbConnectAdmin")]
    [InlineData("28000", DbRoleKind.Custom, "dsql:DbConnect ")]
    public async Task PostgresAuthFailureHintNamesTheIamAction(string sqlState, DbRoleKind role, string action)
    {
        _probe.Error = new PostgresException("access denied", "FATAL", "FATAL", sqlState);

        var result = await Tester().TestAsync(Profiles.Create(role, role == DbRoleKind.Custom ? "reporting" : null), null, Ct);

        Assert.False(result.Success);
        Assert.Equal(sqlState, result.Code);
        Assert.Equal("access denied", result.Message);
        Assert.Contains(action, result.Hint, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownHostSuggestsCheckingClusterAndRegion()
    {
        _probe.Error = new NpgsqlException("Failed to connect", new SocketException((int)SocketError.HostNotFound));

        var result = await Tester().TestAsync(Profiles.Create(), null, Ct);

        Assert.Equal(DsqlConnectionTester.CodeHostNotFound, result.Code);
        Assert.Equal("Check the cluster ID and region.", result.Hint);
    }

    [Fact]
    public async Task RefusedConnectionUsesTheSocketError()
    {
        _probe.Error = new NpgsqlException("Failed to connect", new SocketException((int)SocketError.ConnectionRefused));

        var result = await Tester().TestAsync(Profiles.Create(), null, Ct);

        Assert.Equal("ConnectionRefused", result.Code);
    }

    [Fact]
    public async Task TimeoutIsReported()
    {
        _probe.Error = new NpgsqlException("Exception while connecting", new TimeoutException());

        var result = await Tester().TestAsync(Profiles.Create(), null, Ct);

        Assert.Equal(DsqlConnectionTester.CodeTimeout, result.Code);
    }

    [Fact]
    public async Task TlsFailureNeverOffersToDisableVerification()
    {
        _probe.Error = new NpgsqlException("Exception while connecting", new AuthenticationException("The remote certificate is invalid"));

        var result = await Tester().TestAsync(Profiles.Create(), null, Ct);

        Assert.Equal(DsqlConnectionTester.CodeTlsFailure, result.Code);
        Assert.DoesNotContain("disable", result.Hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sslmode", result.Hint, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CustomRoleWithoutNameFailsFast()
    {
        var result = await Tester().TestAsync(Profiles.Create(DbRoleKind.Custom), null, Ct);

        Assert.Equal(DsqlConnectionTester.CodeInvalidRole, result.Code);
        Assert.Equal(0, _tokens.Calls);
    }

    [Fact]
    public async Task CancellationThrows()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        _resolver.EnsureError = new OperationCanceledException(cts.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Tester().TestAsync(Profiles.Create(), null, cts.Token));
    }

    [Fact]
    public async Task HintsAreOneLineWithoutEmDashes()
    {
        var failures = new Exception[]
        {
            new AuthException(AuthFailureKind.ProfileNotFound, AuthCodes.ProfileNotFound, "x"),
            new AuthException(AuthFailureKind.SsoExpired, AuthCodes.SsoTokenExpired, "x"),
            new AuthException(AuthFailureKind.AccessDenied, "dsql:DbConnect", "x"),
            new AuthException(AuthFailureKind.Network, "NameResolutionError", "x"),
            new AuthException(AuthFailureKind.CredentialSource, AuthCodes.CredentialProcessFailed, "x"),
            new PostgresException("m", "FATAL", "FATAL", "28000"),
            new PostgresException("m", "FATAL", "FATAL", "42501"),
            new NpgsqlException("m", new SocketException((int)SocketError.HostNotFound)),
            new NpgsqlException("m", new AuthenticationException()),
            new NpgsqlException("m", new TimeoutException()),
        };

        foreach (var failure in failures)
        {
            var result = DsqlConnectionTester.MapFailure(failure, Profiles.Create());
            Assert.NotNull(result.Hint);
            Assert.DoesNotContain('\n', result.Hint);
            Assert.DoesNotContain('—', result.Hint);
            Assert.False(result.Success);
            Assert.NotNull(result.Code);
        }

        await Task.CompletedTask;
    }

    [Fact]
    public void MapsRemainingSqlStatesNpgsqlFallbackAndGenericFailure()
    {
        var profile = Profiles.Create();

        var dbMissing = DsqlConnectionTester.MapFailure(new PostgresException("no db", "FATAL", "FATAL", "3D000"), profile);
        Assert.Equal("3D000", dbMissing.Code);
        Assert.Contains("postgres", dbMissing.Hint, StringComparison.Ordinal);

        var tooMany = DsqlConnectionTester.MapFailure(new PostgresException("too many", "FATAL", "FATAL", "53300"), profile);
        Assert.Equal("53300", tooMany.Code);
        Assert.Contains("too many connections", tooMany.Hint, StringComparison.Ordinal);

        var unknownSql = DsqlConnectionTester.MapFailure(new PostgresException("odd", "ERROR", "ERROR", "99999"), profile);
        Assert.Equal("99999", unknownSql.Code);
        Assert.Null(unknownSql.Hint);

        var npgsqlSecret = DsqlConnectionTester.MapFailure(new NpgsqlException("connect failed with PASSWORD 'secret-pw'"), profile);
        Assert.Equal(DsqlConnectionTester.CodeConnectionFailed, npgsqlSecret.Code);
        Assert.DoesNotContain("secret-pw", npgsqlSecret.Message, StringComparison.Ordinal);

        var authUnknown = DsqlConnectionTester.MapFailure(new AuthException(AuthFailureKind.Unknown, "Odd", "odd"), profile);
        Assert.Equal("Odd", authUnknown.Code);
        Assert.Null(authUnknown.Hint);

        var generic = DsqlConnectionTester.MapFailure(new InvalidOperationException("unexpected"), profile);
        Assert.Equal(AuthCodes.Unknown, generic.Code);
    }

    [Fact]
    public async Task LocalPostgresReportsTwoStagesAndUsesExplicitPasswordOrPgPass()
    {
        var local = ConnectionProfile.CreateLocalPostgres(EnvironmentKind.Dev, "localhost", 5433, "appdb", "postgres", "Local");
        var pgPass = new PgPassResolver(getEnv: k => k == "PGPASSWORD" ? "env-pw" : null, fileExists: _ => false);
        var tester = new DsqlConnectionTester(_resolver, _tokens, _logger, _probe, pgPass);
        var progress = new SyncProgress();

        var explicitResult = await tester.TestAsync(local, "typed-pw", progress, Ct);
        Assert.True(explicitResult.Success);
        Assert.Equal([ConnectionTestStage.Connecting, ConnectionTestStage.Querying], progress.Stages);
        Assert.Equal("typed-pw", _probe.LocalPassword);
        Assert.Equal(0, _tokens.Calls);

        var envResult = await tester.TestAsync(local, null, null, Ct);
        Assert.True(envResult.Success);
        Assert.Equal("env-pw", _probe.LocalPassword);
    }

    [Fact]
    public async Task LocalPostgresFailureHintsAreSpecificToLocalPostgres()
    {
        var local = ConnectionProfile.CreateLocalPostgres(EnvironmentKind.Dev, "localhost", 5433, "appdb", "appuser", "Local");
        _probe.Error = new PostgresException("password authentication failed", "FATAL", "FATAL", "28P01");
        var authResult = await Tester().TestAsync(local, "wrong", null, Ct);
        Assert.False(authResult.Success);
        Assert.Contains("PGPASSWORD", authResult.Hint, StringComparison.Ordinal);
        Assert.DoesNotContain("dsql", authResult.Hint, StringComparison.OrdinalIgnoreCase);

        var socket = DsqlConnectionTester.MapFailure(new NpgsqlException("refused", new SocketException((int)SocketError.ConnectionRefused)), local);
        Assert.Contains("localhost:5433", socket.Hint, StringComparison.Ordinal);

        var dbMissing = DsqlConnectionTester.MapFailure(new PostgresException("no db", "FATAL", "FATAL", "3D000"), local);
        Assert.Contains("appdb", dbMissing.Hint, StringComparison.Ordinal);

        var missingPw = DsqlConnectionTester.MapFailure(
            new NpgsqlException("No password has been provided but the backend requires one (in SASL/SCRAM-SHA-256)"),
            local);
        Assert.Equal(DsqlConnectionTester.CodePasswordRequired, missingPw.Code);
        Assert.Contains("PGPASSWORD", missingPw.Hint, StringComparison.Ordinal);
    }
}
