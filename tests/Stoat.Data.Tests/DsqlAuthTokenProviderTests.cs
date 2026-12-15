using Amazon;
using Amazon.Runtime;
using Microsoft.Extensions.Time.Testing;
using Stoat.Core.Auth;
using Stoat.Core.Connections;
using Stoat.Data.Auth;
using Stoat.Data.Aws;

namespace Stoat.Data.Tests;

public sealed class DsqlAuthTokenProviderTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 15, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _time = new(Now);
    private readonly FakeResolver _resolver = new();
    private readonly ListLogger<DsqlAuthTokenProvider> _logger = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Call(AWSCredentials Credentials, RegionEndpoint Region, string Host, TimeSpan ExpiresIn, bool Admin);

    private (DsqlAuthTokenProvider Provider, List<Call> Calls) Create(Func<Call, Task<string>>? behaviour = null)
    {
        var calls = new List<Call>();
        var provider = new DsqlAuthTokenProvider(
            _resolver,
            _time,
            _logger,
            (credentials, region, host, expiresIn, admin) =>
            {
                var call = new Call(credentials, region, host, expiresIn, admin);
                calls.Add(call);
                return behaviour?.Invoke(call) ?? Task.FromResult("signed-token-value");
            });
        return (provider, calls);
    }

    [Fact]
    public async Task AdminRoleUsesTheAdminGenerator()
    {
        var (provider, calls) = Create();

        var token = await provider.GenerateAsync(Profiles.Create(DbRoleKind.Admin), Ct);

        var call = Assert.Single(calls);
        Assert.True(call.Admin);
        Assert.Equal("abcdefghijklmnopqrstuvwxyz.dsql.us-east-1.on.aws", call.Host);
        Assert.Equal(RegionEndpoint.USEast1, call.Region);
        Assert.Same(_resolver.Credentials, call.Credentials);
        Assert.Equal("signed-token-value", token.Value);
    }

    [Fact]
    public async Task CustomRoleUsesTheDbConnectGenerator()
    {
        var (provider, calls) = Create();

        await provider.GenerateAsync(Profiles.Create(DbRoleKind.Custom, "reporting"), Ct);

        Assert.False(Assert.Single(calls).Admin);
    }

    [Fact]
    public async Task ExpiryIsIssuedAtPlusLifetime()
    {
        var (provider, calls) = Create();
        var lifetime = TimeSpan.FromMinutes(30);

        var token = await provider.GenerateAsync(Profiles.Create(lifetime: lifetime), Ct);

        Assert.Equal(lifetime, Assert.Single(calls).ExpiresIn);
        Assert.Equal(Now, token.IssuedAt);
        Assert.Equal(Now + lifetime, token.ExpiresAt);
    }

    [Fact]
    public async Task ReportedEndpointIsUsedAsTheHost()
    {
        var (provider, calls) = Create();

        await provider.GenerateAsync(Profiles.Create(endpoint: "abc.dsql-fnh4.us-east-1.on.aws"), Ct);

        Assert.Equal("abc.dsql-fnh4.us-east-1.on.aws", Assert.Single(calls).Host);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(60 * 24 * 8)]
    public async Task LifetimeOutsideDsqlLimitsIsRejected(int minutes)
    {
        var (provider, calls) = Create();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => provider.GenerateAsync(Profiles.Create(lifetime: TimeSpan.FromMinutes(minutes)), Ct));
        Assert.Empty(calls);
    }

    [Fact]
    public async Task GeneratorFailuresAreMapped()
    {
        var (provider, _) = Create(_ => throw new AmazonClientException("No valid SSO Token could be found."));

        var ex = await Assert.ThrowsAsync<AuthException>(() => provider.GenerateAsync(Profiles.Create(), Ct));

        Assert.Equal(AuthFailureKind.SsoExpired, ex.Kind);
    }

    [Fact]
    public async Task ResolverFailuresPropagate()
    {
        _resolver.ResolveError = new AuthException(AuthFailureKind.ProfileNotFound, AuthCodes.ProfileNotFound, "missing");
        var (provider, _) = Create();

        var ex = await Assert.ThrowsAsync<AuthException>(() => provider.GenerateAsync(Profiles.Create(), Ct));

        Assert.Equal(AuthCodes.ProfileNotFound, ex.Code);
    }

    [Fact]
    public async Task CancellationIsHonoured()
    {
        var never = new TaskCompletionSource<string>();
        var (provider, _) = Create(_ => never.Task);
        using var cts = new CancellationTokenSource();

        var pending = provider.GenerateAsync(Profiles.Create(), cts.Token);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public async Task TokenIsNeverLogged()
    {
        var (provider, _) = Create();

        await provider.GenerateAsync(Profiles.Create(), Ct);

        Assert.NotEmpty(_logger.Entries);
        Assert.DoesNotContain("signed-token-value", _logger.AllText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(DbRoleKind.Admin, "DbConnectAdmin")]
    [InlineData(DbRoleKind.Custom, "DbConnect")]
    public async Task SdkGeneratorSignsLocallyForTheRightAction(DbRoleKind role, string action)
    {
        // The real SDK path with static test credentials: presigning is local, no request is sent.
        var provider = new DsqlAuthTokenProvider(_resolver, _time, _logger);

        var token = await provider.GenerateAsync(Profiles.Create(role, role == DbRoleKind.Custom ? "reporting" : null), Ct);

        Assert.StartsWith("abcdefghijklmnopqrstuvwxyz.dsql.us-east-1.on.aws/?Action=" + action + "&", token.Value, StringComparison.Ordinal);
        Assert.Contains("X-Amz-Expires=900", token.Value, StringComparison.Ordinal);
    }
}
