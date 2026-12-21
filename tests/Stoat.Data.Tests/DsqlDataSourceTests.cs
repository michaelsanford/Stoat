using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Stoat.Core.Auth;
using Stoat.Core.Connections;
using Stoat.Data.Connections;

namespace Stoat.Data.Tests;

public sealed class DsqlDataSourceTests
{
    private static NpgsqlConnectionStringBuilder Parse(DsqlDataSource dataSource) => new(dataSource.ConnectionString);

    private static DsqlDataSource Create(ConnectionProfile connection) =>
        new DsqlDataSourceFactory(NullLoggerFactory.Instance).Create(new FakeTokenSession(connection));

    public static TheoryData<ConnectionProfile> AllShapes => new()
    {
        Profiles.Create(),
        Profiles.Create(DbRoleKind.Custom, "reporting"),
        Profiles.Create(readOnly: true),
        Profiles.Create(endpoint: "abc.dsql.us-east-1.on.aws"),
    };

    [Theory]
    [MemberData(nameof(AllShapes))]
    public async Task ConnectionStringInvariants(ConnectionProfile connection)
    {
        await using var dataSource = Create(connection);
        var settings = Parse(dataSource);

        Assert.Equal(SslMode.VerifyFull, settings.SslMode);
        Assert.True(string.IsNullOrEmpty(settings.Password));
        Assert.DoesNotContain("session-token-value", dataSource.ConnectionString, StringComparison.Ordinal);
        Assert.DoesNotContain("password", dataSource.ConnectionString, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(connection.Host, settings.Host);
        Assert.Equal(5432, settings.Port);
        Assert.Equal("postgres", settings.Database);
        Assert.Equal(connection.DbUser, settings.Username);
        Assert.True(settings.Pooling);
        Assert.InRange(settings.ConnectionLifetime, 1, (int)TimeSpan.FromMinutes(60).TotalSeconds - 1);
        Assert.True(settings.Timeout > 0);
        Assert.True(settings.NoResetOnClose);
        Assert.False(settings.IncludeErrorDetail);
        Assert.False(settings.LogParameters);
    }

    [Theory]
    [InlineData(DbRoleKind.Admin, null, "admin")]
    [InlineData(DbRoleKind.Custom, "reporting", "reporting")]
    public void UsernameFollowsRole(DbRoleKind role, string? custom, string expected)
    {
        Assert.Equal(expected, DsqlDataSourceFactory.CreateSettings(Profiles.Create(role, custom), pooling: true).Username);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void VerifyFullHoldsWithAndWithoutPooling(bool pooling)
    {
        var settings = DsqlDataSourceFactory.CreateSettings(Profiles.Create(), pooling);

        Assert.Equal(SslMode.VerifyFull, settings.SslMode);
        Assert.Equal(pooling, settings.Pooling);
        Assert.Null(settings.Password);
    }

    [Fact]
    public void CustomRoleWithoutNameIsRejected()
    {
        Assert.Throws<ArgumentException>(() => DsqlDataSourceFactory.CreateSettings(Profiles.Create(DbRoleKind.Custom), pooling: true));
    }

    [Theory]
    [InlineData("a.dsql.us-east-1.on.aws,b.dsql.us-east-1.on.aws", "us-east-1")]
    [InlineData("a.dsql.us-east-1.on.aws:5432", "us-east-1")]
    [InlineData("/tmp/pgsock", "us-east-1")]
    [InlineData("host\\path", "us-east-1")]
    [InlineData("bad host", "us-east-1")]
    [InlineData("a.dsql.us-east-1.on.aws", "")]
    [InlineData("a.dsql.us-east-1.on.aws", "us east-1")]
    [InlineData("a.dsql.us-east-1.on.aws", "us-east-1\n")]
    public void UnsafeHostOrRegionIsRejected(string host, string region)
    {
        var profile = Profiles.Create(endpoint: host) with { Region = region };
        Assert.Throws<ArgumentException>(() => DsqlDataSourceFactory.CreateSettings(profile, pooling: true));
    }

    [Theory]
    [InlineData("attacker.example.com", "us-east-1")]
    [InlineData("a.dsql.us-west-2.on.aws", "us-east-1")]
    [InlineData("dsql.us-east-1.on.aws", "us-east-1")]
    [InlineData("a.b.us-east-1.on.aws", "us-east-1")]
    [InlineData("a.dsql.us-east-1.on.aws.example.com", "us-east-1")]
    public void HostThatIsNotADsqlEndpointInTheRegionIsRejected(string host, string region)
    {
        var profile = Profiles.Create(endpoint: host) with { Region = region };
        Assert.Throws<ArgumentException>(() => DsqlDataSourceFactory.CreateSettings(profile, pooling: true));
    }

    [Theory]
    [InlineData("abcdefghijklmnopqrstuvwxyz.dsql.us-east-1.on.aws", "us-east-1")]
    [InlineData("ABC.DSQL.us-east-1.on.aws", "us-east-1")]
    [InlineData("abc.dsql-fnh4.us-east-1.on.aws", "us-east-1")]
    [InlineData("abc.vpce-0123.dsql-fnh4.us-east-1.vpce.amazonaws.com", "us-east-1")]
    public void DsqlEndpointsInTheRegionAreAccepted(string host, string region) =>
        DsqlDataSourceFactory.ValidateHostAndRegion(host, region);

    [Fact]
    public void OverlongOrBlankHostIsRejected()
    {
        var profile = Profiles.Create(endpoint: new string('a', 254));
        Assert.Throws<ArgumentException>(() => DsqlDataSourceFactory.CreateSettings(profile, pooling: true));
        Assert.Throws<ArgumentException>(() => DsqlDataSourceFactory.ValidateHostAndRegion("", "us-east-1"));
        Assert.Throws<ArgumentException>(() => DsqlDataSourceFactory.ValidateHostAndRegion("   ", "us-east-1"));
    }

    [Fact]
    public void VerifyFullAndRevocationCheckAreEnabled()
    {
        var settings = DsqlDataSourceFactory.CreateSettings(Profiles.Create(), pooling: true);
        Assert.Equal(SslMode.VerifyFull, settings.SslMode);
        Assert.True(settings.CheckCertificateRevocation);
    }

    [Fact]
    public void LifetimeConstantIsUnderTheDsqlCap()
    {
        Assert.True(DsqlDataSourceFactory.MaxConnectionLifetime < TimeSpan.FromMinutes(60));
    }

    [Fact]
    public async Task ReadWriteConnectionNeedsNoWrapper()
    {
        await using var dataSource = Create(Profiles.Create(readOnly: false));

        Assert.Equal(ReadOnlyEnforcement.NotRequested, dataSource.ReadOnlyEnforcement);
        Assert.Null(dataSource.SessionReadOnlySupported);
        Assert.False(dataSource.RequiresReadOnlyTransactionWrapper);
    }

    [Fact]
    public async Task ReadOnlyRequiresTheWrapperUntilVerified()
    {
        await using var dataSource = Create(Profiles.Create(readOnly: true));

        Assert.Equal(ReadOnlyEnforcement.Pending, dataSource.ReadOnlyEnforcement);
        Assert.True(dataSource.RequiresReadOnlyTransactionWrapper);

        dataSource.RecordSessionReadOnly(verified: true);
        Assert.Equal(ReadOnlyEnforcement.Session, dataSource.ReadOnlyEnforcement);
        Assert.True(dataSource.SessionReadOnlySupported);
        Assert.False(dataSource.RequiresReadOnlyTransactionWrapper);
    }

    [Fact]
    public async Task OneFailedVerificationFallsBackToPerTransactionForGood()
    {
        await using var dataSource = Create(Profiles.Create(readOnly: true));

        dataSource.RecordSessionReadOnly(verified: true);
        dataSource.RecordSessionReadOnly(verified: false);
        dataSource.RecordSessionReadOnly(verified: true);

        Assert.Equal(ReadOnlyEnforcement.PerTransaction, dataSource.ReadOnlyEnforcement);
        Assert.False(dataSource.SessionReadOnlySupported);
        Assert.True(dataSource.RequiresReadOnlyTransactionWrapper);
    }

    [Fact]
    public async Task OpenConnectionAsync_propagates_auth_exception_before_entering_npgsql()
    {
        var expected = new AuthException(AuthFailureKind.SsoExpired, "SsoTokenExpired", "Expired");
        await using var dataSource = new DsqlDataSourceFactory(NullLoggerFactory.Instance)
            .Create(new FailingTokenSession(Profiles.Create(), expected));

        var actual = await Assert.ThrowsAsync<AuthException>(async () =>
            await dataSource.OpenConnectionAsync(TestContext.Current.CancellationToken));

        Assert.Same(expected, actual);
    }

    [Fact]
    public void ClearPoolAndSyncDisposeWorkWithoutOpeningConnections()
    {
        using var dataSource = Create(Profiles.Create(readOnly: true));

        dataSource.ClearPool();
        dataSource.RecordSessionReadOnly(verified: true);
        Assert.Equal(ReadOnlyEnforcement.Session, dataSource.ReadOnlyEnforcement);

        dataSource.RecordSessionReadOnly(verified: false);
        Assert.Equal(ReadOnlyEnforcement.PerTransaction, dataSource.ReadOnlyEnforcement);

        // Sticky: once PerTransaction, a subsequent verification cannot flip back to Session.
        dataSource.RecordSessionReadOnly(verified: true);
        Assert.Equal(ReadOnlyEnforcement.PerTransaction, dataSource.ReadOnlyEnforcement);
    }

    [Fact]
    public void LocalPostgresSettingsUsePreferTlsCustomPortAndDatabaseAndNeverStorePassword()
    {
        var rw = ConnectionProfile.CreateLocalPostgres(EnvironmentKind.Dev, "localhost", 5433, "appdb", "appuser", "Local RW");
        var rwSettings = DsqlDataSourceFactory.CreateSettings(rw, pooling: true);
        Assert.Equal(SslMode.Prefer, rwSettings.SslMode);
        Assert.Equal("localhost", rwSettings.Host);
        Assert.Equal(5433, rwSettings.Port);
        Assert.Equal("appdb", rwSettings.Database);
        Assert.Equal("appuser", rwSettings.Username);
        Assert.False(rwSettings.NoResetOnClose);
        Assert.True(string.IsNullOrEmpty(rwSettings.Password));

        var ro = rw with { ReadOnly = true };
        var roSettings = DsqlDataSourceFactory.CreateSettings(ro, pooling: true);
        Assert.True(roSettings.NoResetOnClose);
        Assert.Equal(SslMode.Prefer, roSettings.SslMode);
    }

    [Theory]
    [InlineData("example.com")]
    [InlineData("169.254.169.254")]
    [InlineData("0.0.0.0")]
    [InlineData("8.8.8.8")]
    public void LocalPostgresRejectsNonLocalOrMetadataHosts(string host)
    {
        var local = ConnectionProfile.CreateLocalPostgres(EnvironmentKind.Dev, host, 5432, "postgres", "postgres", "Bad Local");
        Assert.Throws<ArgumentException>(() => DsqlDataSourceFactory.CreateSettings(local, pooling: true));
    }

    private sealed class FailingTokenSession(ConnectionProfile connection, Exception failure) : ITokenSession
    {
        public ConnectionProfile Connection { get; } = connection;

        public TokenStatus Status { get; } = new(TokenState.SsoExpired, null, null);

        public event EventHandler<TokenStatus>? StatusChanged
        {
            add { }
            remove { }
        }

        public Task<AuthToken> GetTokenAsync(CancellationToken cancellationToken) =>
            Task.FromException<AuthToken>(failure);

        public Task RefreshNowAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
