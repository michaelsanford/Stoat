using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Stoat.Core.Auth;
using Stoat.Core.Connections;
using Stoat.Data.Auth;
using Stoat.Data.Aws;
using Stoat.Data.Clusters;
using Stoat.Data.Connections;

namespace Stoat.Data.Tests.Integration;

/// <summary>
/// Integration tests against a real Aurora DSQL cluster. They run only when <c>STOAT_IT_CLUSTER</c> is set, formatted
/// <c>&lt;profile&gt;:&lt;region&gt;:&lt;clusterId&gt;</c>, for example <c>stoat-it:us-east-1:abcdefghijklmnopqrstuvwxyz</c>.
/// The profile comes from your normal AWS files (SSO profiles must already be signed in) and needs
/// <c>dsql:ListClusters</c>, <c>dsql:GetCluster</c> and <c>dsql:DbConnectAdmin</c> on the cluster. Without the
/// variable every test here reports as skipped.
/// </summary>
/// <remarks>
/// <see cref="ReadOnlyBehaviourOnARealCluster"/> settles whether DSQL honours session-level read-only: it prints the
/// outcome, and checks that a write is rejected through whichever mechanism the data source selected. It only ever
/// attempts <c>CREATE TABLE</c> inside a read-only session or transaction; if that unexpectedly succeeds the table is
/// dropped and the test fails.
/// </remarks>
public sealed class DsqlClusterIntegrationTests
{
    public const string EnvironmentVariable = "STOAT_IT_CLUSTER";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (string Profile, string Region, string ClusterId) Target()
    {
        var value = Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (string.IsNullOrWhiteSpace(value))
        {
            Assert.Skip($"{EnvironmentVariable} is not set (format <profile>:<region>:<clusterId>).");
        }

        var parts = value.Split(':', StringSplitOptions.TrimEntries);
        Assert.True(parts.Length == 3 && parts.All(p => p.Length > 0), $"{EnvironmentVariable} must be <profile>:<region>:<clusterId>.");
        return (parts[0], parts[1], parts[2]);
    }

    private static ConnectionProfile Connection(bool readOnly)
    {
        var (profile, region, clusterId) = Target();
        return ConnectionProfile.CreateDefault(EnvironmentKind.Dev, profile, region, clusterId, "integration") with { ReadOnly = readOnly };
    }

    private static AwsCredentialResolver Resolver() => new(NullLogger<AwsCredentialResolver>.Instance);

    private static DsqlAuthTokenProvider Tokens(IAwsCredentialResolver resolver) =>
        new(resolver, TimeProvider.System, NullLogger<DsqlAuthTokenProvider>.Instance);

    private static void Write(string message) => TestContext.Current.TestOutputHelper?.WriteLine(message);

    [Fact]
    public async Task ListsTheClusterWithDetails()
    {
        var (profile, region, clusterId) = Target();
        using var catalog = new DsqlClusterCatalog(Resolver(), NullLogger<DsqlClusterCatalog>.Instance);

        var clusters = await catalog.ListAsync(profile, region, Ct);

        var cluster = Assert.Single(clusters, c => c.Id == clusterId);
        Assert.NotEqual(DsqlClusterCatalog.UnknownStatus, cluster.Status);
        Write($"{cluster.Id} {cluster.Status} {cluster.Endpoint} name={cluster.Name} peers={cluster.MultiRegionPeers.Count}");
    }

    [Fact]
    public async Task GeneratesAnAdminToken()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var token = await new DsqlAuthTokenProvider(Resolver(), time, NullLogger<DsqlAuthTokenProvider>.Instance)
            .GenerateAsync(Connection(readOnly: false), Ct);

        Assert.Contains("Action=DbConnectAdmin", token.Value, StringComparison.Ordinal);
        Assert.Equal(ConnectionProfile.DefaultTokenLifetime, token.ExpiresAt - token.IssuedAt);
    }

    [Fact]
    public async Task TestConnectionSucceeds()
    {
        var resolver = Resolver();
        var tester = new DsqlConnectionTester(resolver, Tokens(resolver), NullLogger<DsqlConnectionTester>.Instance);

        var result = await tester.TestAsync(Connection(readOnly: true), null, Ct);

        Assert.True(result.Success, $"{result.Code}: {result.Message} ({result.Hint})");
        Assert.NotNull(result.Latency);
        Assert.NotNull(result.SessionReadOnlyVerified);
        Write($"latency={result.Latency?.TotalMilliseconds:F0} ms version={result.ServerVersion} sessionReadOnly={result.SessionReadOnlyVerified}");
    }

    [Fact]
    public async Task ReadOnlyBehaviourOnARealCluster()
    {
        var resolver = Resolver();
        var connection = Connection(readOnly: true);
        await using var session = new DirectTokenSession(connection, Tokens(resolver));
        await using var dataSource = new DsqlDataSourceFactory(NullLoggerFactory.Instance).Create(session);

        await using var db = await dataSource.OpenConnectionAsync(Ct);
        Write($"SessionReadOnlySupported={dataSource.SessionReadOnlySupported} enforcement={dataSource.ReadOnlyEnforcement}");
        Assert.NotEqual(ReadOnlyEnforcement.Pending, dataSource.ReadOnlyEnforcement);

        var table = $"stoat_it_ro_{Guid.NewGuid():N}";
        var ddl = $"CREATE TABLE {table} (id int PRIMARY KEY)";
        var wrap = dataSource.RequiresReadOnlyTransactionWrapper;

        var error = await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            try
            {
                if (wrap)
                {
                    await Exec(db, "START TRANSACTION READ ONLY");
                    Write($"transaction_read_only inside START TRANSACTION READ ONLY = {await Scalar(db, "SHOW transaction_read_only")}");
                }

                await Exec(db, ddl);
            }
            finally
            {
                if (wrap)
                {
                    await Exec(db, "ROLLBACK");
                }
            }

            // Reached only if the write was accepted: clean up, then fail below.
            await using var cleanupSource = new DsqlDataSourceFactory(NullLoggerFactory.Instance)
                .Create(new DirectTokenSession(connection with { ReadOnly = false }, Tokens(resolver)));
            await using var cleanup = await cleanupSource.OpenConnectionAsync(Ct);
            await Exec(cleanup, $"DROP TABLE IF EXISTS {table}");
        });

        Write($"Write rejected with SQLSTATE {error.SqlState}: {error.MessageText}");
        Assert.Equal(PostgresErrorCodes.ReadOnlySqlTransaction, error.SqlState);
    }

    [Fact]
    public async Task ResetOnCloseBehaviourOnARealCluster()
    {
        var resolver = Resolver();
        var rwConnection = Connection(readOnly: false);
        var roConnection = Connection(readOnly: true);

        await ProbeResetAsync("read-write", rwConnection, resolver);
        await ProbeResetAsync("read-only", roConnection, resolver);
    }

    [Fact]
    public async Task ServerRefusesMultiStatementTextWithRewritingOff()
    {
        var profile = Connection(readOnly: false);
        var settings = DsqlDataSourceFactory.CreateSettings(profile, pooling: false);
        Assert.True(NpgsqlSwitches.SqlRewritingDisabled);
        await using var session = new DirectTokenSession(profile, Tokens(Resolver()));
        var builder = new NpgsqlDataSourceBuilder(settings.ConnectionString);
        builder.UsePasswordProvider(
            _ => throw new NotSupportedException(),
            async (_, ct) => (await session.GetTokenAsync(ct)).Value);
        await using var ds = builder.Build();
        await using var db = await ds.OpenConnectionAsync(Ct);

        // What the executor would send if the splitter ever missed a semicolon: Npgsql no longer splits it, and the
        // server refuses more than one statement in an extended-protocol command.
        await using var command = new NpgsqlCommand("SELECT 1; SELECT 2", db);
        var refused = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync(Ct));
        Assert.Equal("42601", refused.SqlState);
    }

    private static async Task ProbeResetAsync(string label, ConnectionProfile profile, AwsCredentialResolver resolver)
    {
        var settings = DsqlDataSourceFactory.CreateSettings(profile, pooling: true);
        settings.NoResetOnClose = false;
        await using var session = new DirectTokenSession(profile, Tokens(resolver));
        var builder = new NpgsqlDataSourceBuilder(settings.ConnectionString);
        builder.UsePasswordProvider(
            _ => throw new NotSupportedException(),
            async (_, ct) => (await session.GetTokenAsync(ct)).Value);
        if (profile.ReadOnly)
        {
            builder.UsePhysicalConnectionInitializer(
                _ => throw new NotSupportedException(),
                async db => await ReadOnlySession.TryEnableAsync(db, CancellationToken.None));
        }

        await using var ds = builder.Build();
        await using (var db1 = await ds.OpenConnectionAsync(Ct))
        {
            Assert.Equal("1", await Scalar(db1, "SELECT 1"));
        }

        var ex = await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var db2 = await ds.OpenConnectionAsync(Ct);
            var roAfterReset = await Scalar(db2, "SHOW transaction_read_only");
            Write($"{label} NoResetOnClose=false reuse succeeded; transaction_read_only={roAfterReset}");
        });
        Write($"{label} NoResetOnClose=false reuse failed with SQLSTATE {ex.SqlState}: {ex.MessageText}");
        Assert.Equal(PostgresErrorCodes.FeatureNotSupported, ex.SqlState);
    }

    private static async Task Exec(NpgsqlConnection db, string sql)
    {
        await using var command = new NpgsqlCommand(sql, db);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<string?> Scalar(NpgsqlConnection db, string sql)
    {
        await using var command = new NpgsqlCommand(sql, db);
        return Convert.ToString(await command.ExecuteScalarAsync(Ct), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>A minimal token session for these tests: a fresh token per request, no background refresh.</summary>
    private sealed class DirectTokenSession(ConnectionProfile connection, IAuthTokenProvider tokens) : ITokenSession
    {
        public ConnectionProfile Connection { get; } = connection;

        public TokenStatus Status => new(TokenState.None, null, null);

        public event EventHandler<TokenStatus>? StatusChanged
        {
            add { }
            remove { }
        }

        public Task<AuthToken> GetTokenAsync(CancellationToken cancellationToken) => tokens.GenerateAsync(Connection, cancellationToken);

        public Task RefreshNowAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
