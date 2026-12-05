using Amazon.Runtime;
using Stoat.Core.Auth;
using Stoat.Data.Auth;
using Stoat.Data.Aws;

namespace Stoat.Data.Tests;

public sealed class SdkSsoSignInTests
{
    private readonly FakePrompt _prompt = new();
    private readonly FakeBrowser _browser = new();
    private readonly ListLogger<AwsCredentialResolver> _resolverLogger = new();
    private readonly ListLogger<SdkSsoSignIn> _logger = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private AwsCredentialResolver Resolver(Func<SimulatedSsoCredentials, Task<RefreshingAWSCredentials.CredentialsRefreshState>> refresh) =>
        new(_ => new CredentialLookup(true, new SimulatedSsoCredentials(refresh)), _resolverLogger, _prompt, _browser);

    [Fact]
    public async Task RunsTheDeviceFlowThenHidesThePromptAndInvalidatesTheCache()
    {
        var resolver = Resolver(credentials =>
        {
            // What the SDK does when no valid token is cached: raise the verification callback, then poll.
            credentials.Options.SsoVerificationCallback!(new SsoVerificationArguments
            {
                UserCode = "WXYZ-1234",
                VerificationUri = "https://device.sso.us-east-1.amazonaws.com/",
            });
            return Task.FromResult(SimulatedSsoCredentials.Fresh());
        });
        var cachedBefore = await resolver.ResolveAsync("dev", Ct);
        using var signIn = new SdkSsoSignIn(resolver, _prompt, _logger);

        await signIn.SignInAsync("dev", Ct);

        Assert.Equal("WXYZ-1234", Assert.Single(_prompt.Shown).UserCode);
        Assert.Single(_browser.Opened);
        Assert.Equal(1, _prompt.HideCalls);
        Assert.NotSame(cachedBefore, await resolver.ResolveAsync("dev", Ct));
    }

    [Fact]
    public async Task FailureIsMappedAndThePromptHidden()
    {
        var resolver = Resolver(_ => throw new Amazon.SSOOIDC.Model.AccessDeniedException("denied"));
        using var signIn = new SdkSsoSignIn(resolver, _prompt, _logger);

        var ex = await Assert.ThrowsAsync<AuthException>(() => signIn.SignInAsync("dev", Ct));

        Assert.Equal(AuthCodes.SsoAuthorizationDenied, ex.Code);
        Assert.Equal(1, _prompt.HideCalls);
    }

    [Fact]
    public async Task CancellingStopsWaitingAndHidesThePrompt()
    {
        var never = new TaskCompletionSource<RefreshingAWSCredentials.CredentialsRefreshState>();
        var resolver = Resolver(_ => never.Task);
        using var signIn = new SdkSsoSignIn(resolver, _prompt, _logger);
        using var cts = new CancellationTokenSource();

        var pending = signIn.SignInAsync("dev", cts.Token);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(1, _prompt.HideCalls);
    }

    [Fact]
    public async Task NonSsoProfileIsRefused()
    {
        var resolver = new FakeResolver();
        using var signIn = new SdkSsoSignIn(resolver, _prompt, _logger);

        var ex = await Assert.ThrowsAsync<AuthException>(() => signIn.SignInAsync("dev", Ct));

        Assert.Equal(AuthCodes.NotSsoProfile, ex.Code);
        Assert.Equal(("dev", true), Assert.Single(resolver.Calls));
    }
}
