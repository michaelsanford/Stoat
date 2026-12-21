using Amazon.Runtime;
using Stoat.Core.Auth;
using Stoat.Data.Aws;

namespace Stoat.Data.Tests;

public sealed class AwsCredentialResolverTests
{
    private readonly ListLogger<AwsCredentialResolver> _logger = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task MissingProfileIsProfileNotFound()
    {
        var resolver = new AwsCredentialResolver(_ => new CredentialLookup(false, null), _logger);

        var ex = await Assert.ThrowsAsync<AuthException>(() => resolver.ResolveAsync("nope", Ct));

        Assert.Equal(AuthFailureKind.ProfileNotFound, ex.Kind);
        Assert.Equal(AuthCodes.ProfileNotFound, ex.Code);
        Assert.Contains("'nope'", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvalidProfileIsReportedWithoutTheSdkMessage()
    {
        var resolver = new AwsCredentialResolver(_ => throw new InvalidDataException("Error reading source profile [base] for profile [dev]."), _logger);

        var ex = await Assert.ThrowsAsync<AuthException>(() => resolver.ResolveAsync("dev", Ct));

        Assert.Equal(AuthCodes.InvalidProfile, ex.Code);
    }

    [Fact]
    public async Task CachesPerProfileUntilInvalidated()
    {
        var lookups = 0;
        var resolver = new AwsCredentialResolver(
            _ =>
            {
                lookups++;
                return new CredentialLookup(true, new BasicAWSCredentials("test-access-key", "test-secret-key"));
            },
            _logger);

        var first = await resolver.ResolveAsync("dev", Ct);
        var second = await resolver.ResolveAsync("dev", Ct);
        Assert.Same(first, second);
        Assert.Equal(1, lookups);

        await resolver.ResolveAsync("prod", Ct);
        Assert.Equal(2, lookups);

        resolver.Invalidate("dev");
        var third = await resolver.ResolveAsync("dev", Ct);
        Assert.NotSame(first, third);
        Assert.Equal(3, lookups);

        resolver.Invalidate();
        await resolver.ResolveAsync("prod", Ct);
        Assert.Equal(4, lookups);
    }

    [Fact]
    public async Task BackgroundSsoNeverStartsALogin()
    {
        var sso = new SimulatedSsoCredentials(_ => Task.FromResult(SimulatedSsoCredentials.Fresh()));
        var resolver = new AwsCredentialResolver(_ => new CredentialLookup(true, sso), _logger, new FakePrompt(), new FakeBrowser());

        var credentials = (SSOAWSCredentials)await resolver.ResolveAsync("dev", Ct);

        Assert.Equal(AwsCredentialResolver.SsoClientName, credentials.Options.ClientName);
        Assert.False(credentials.Options.SupportsGettingNewToken);
        Assert.Null(credentials.Options.SsoVerificationCallback);
    }

    [Fact]
    public async Task ExpiredSsoInBackgroundSurfacesAsSsoExpired()
    {
        var sso = new SimulatedSsoCredentials(_ => throw new AmazonClientException("SSO Token has expired and can not be refreshed"));
        var resolver = new AwsCredentialResolver(_ => new CredentialLookup(true, sso), _logger);

        var ex = await Assert.ThrowsAsync<AuthException>(() => resolver.EnsureCredentialsAsync("dev", Ct));

        Assert.Equal(AuthFailureKind.SsoExpired, ex.Kind);
        Assert.Equal(AuthCodes.SsoTokenExpired, ex.Code);
    }

    [Fact]
    public async Task InteractiveSsoWiresThePromptAndBrowserAndIsNotCached()
    {
        var prompt = new FakePrompt();
        var browser = new FakeBrowser();
        var resolver = new AwsCredentialResolver(
            _ => new CredentialLookup(true, new SimulatedSsoCredentials(_ => Task.FromResult(SimulatedSsoCredentials.Fresh()))),
            _logger,
            prompt,
            browser);

        var interactive = (SSOAWSCredentials)await resolver.ResolveAsync("dev", allowInteractiveSignIn: true, Ct);
        var background = (SSOAWSCredentials)await resolver.ResolveAsync("dev", Ct);

        Assert.NotSame(interactive, background);
        Assert.True(interactive.Options.SupportsGettingNewToken);
        Assert.Equal("Stoat", interactive.Options.ClientName);
        Assert.NotNull(interactive.Options.SsoVerificationCallback);

        interactive.Options.SsoVerificationCallback!(new SsoVerificationArguments
        {
            UserCode = "ABCD-EFGH",
            VerificationUri = "https://device.sso.us-east-1.amazonaws.com/",
            VerificationUriComplete = "https://device.sso.us-east-1.amazonaws.com/?user_code=ABCD-EFGH",
        });

        var shown = Assert.Single(prompt.Shown);
        Assert.Equal("dev", shown.ProfileName);
        Assert.Equal("ABCD-EFGH", shown.UserCode);
        Assert.Equal(new Uri("https://device.sso.us-east-1.amazonaws.com/?user_code=ABCD-EFGH"), Assert.Single(browser.Opened));
        Assert.DoesNotContain("ABCD-EFGH", _logger.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VerificationUrlThatIsNotHttpsIsNotOpened()
    {
        var prompt = new FakePrompt();
        var browser = new FakeBrowser();

        AwsCredentialResolver.OnVerification(
            new SsoVerificationArguments { UserCode = "X", VerificationUri = "file:///etc/passwd" },
            "dev",
            prompt,
            browser,
            _logger);

        Assert.Empty(browser.Opened);
        var shown = Assert.Single(prompt.Shown);
        Assert.Equal(string.Empty, shown.VerificationUri);
        Assert.Null(shown.VerificationUriComplete);
        await Task.CompletedTask;
    }

    [Fact]
    public void VerificationUrlWithUserInfoIsWithheld()
    {
        var prompt = new FakePrompt();
        var browser = new FakeBrowser();

        AwsCredentialResolver.OnVerification(
            new SsoVerificationArguments
            {
                UserCode = "X",
                VerificationUri = "https://signin.aws.amazon.com@evil.example/start",
                VerificationUriComplete = "https://signin.aws.amazon.com@evil.example/start?code=X",
            },
            "dev",
            prompt,
            browser,
            _logger);

        Assert.Empty(browser.Opened);
        var shown = Assert.Single(prompt.Shown);
        Assert.Equal(string.Empty, shown.VerificationUri);
        Assert.Null(shown.VerificationUriComplete);
    }

    [Fact]
    public async Task AssumeRoleWrappingSsoConfiguresUnderlyingSsoCredentials()
    {
        var sso = new SimulatedSsoCredentials(_ => Task.FromResult(SimulatedSsoCredentials.Fresh()));
        using var role = new AssumeRoleAWSCredentials(sso, "arn:aws:iam::123456789012:role/Admin", "stoat-test");
        var resolver = new AwsCredentialResolver(_ => new CredentialLookup(true, role), _logger);

        await resolver.ResolveAsync("role-sso", allowInteractiveSignIn: false, Ct);

        Assert.Equal(AwsCredentialResolver.SsoClientName, sso.Options.ClientName);
        Assert.False(sso.Options.SupportsGettingNewToken);
    }

    [Fact]
    public async Task InteractiveWithoutPromptIsRefused()
    {
        var resolver = new AwsCredentialResolver(
            _ => new CredentialLookup(true, new SimulatedSsoCredentials(_ => Task.FromResult(SimulatedSsoCredentials.Fresh()))),
            _logger);

        var ex = await Assert.ThrowsAsync<AuthException>(() => resolver.ResolveAsync("dev", allowInteractiveSignIn: true, Ct));

        Assert.Equal(AuthCodes.SsoSignInUnavailable, ex.Code);
    }

    [Fact]
    public async Task LogsNeverContainSecrets()
    {
        var resolver = new AwsCredentialResolver(_ => new CredentialLookup(true, new BasicAWSCredentials("test-access-key", "test-secret-key")), _logger);

        await resolver.EnsureCredentialsAsync("dev", Ct);

        Assert.NotEmpty(_logger.Entries);
        Assert.DoesNotContain("test-access-key", _logger.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("test-secret-key", _logger.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProfileFoundWithNullCredentialsIsInvalidProfile()
    {
        var resolver = new AwsCredentialResolver(_ => new CredentialLookup(true, null), _logger);

        var ex = await Assert.ThrowsAsync<AuthException>(() => resolver.ResolveAsync("broken", Ct));

        Assert.Equal(AuthFailureKind.ProfileNotFound, ex.Kind);
        Assert.Equal(AuthCodes.InvalidProfile, ex.Code);
    }

    [Fact]
    public void OnVerificationLogsWhenBrowserRefusesToOpen()
    {
        var prompt = new FakePrompt();
        var browser = new FakeBrowser { Result = false };

        AwsCredentialResolver.OnVerification(
            new SsoVerificationArguments
            {
                UserCode = "ABCD-EFGH",
                VerificationUri = "https://device.sso.us-east-1.amazonaws.com/",
            },
            "dev",
            prompt,
            browser,
            _logger);

        Assert.Single(prompt.Shown);
        Assert.Single(browser.Opened);
        Assert.Contains("dev", _logger.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvalidateUnknownProfileIsNoOpAndDeepAssumeRoleChainStopsSafely()
    {
        var calls = 0;
        var resolver = new AwsCredentialResolver(
            _ =>
            {
                calls++;
                return new CredentialLookup(true, new BasicAWSCredentials("k", "s"));
            },
            _logger);

        _ = await resolver.ResolveAsync("dev", Ct);
        resolver.Invalidate("other");
        _ = await resolver.ResolveAsync("dev", Ct);
        Assert.Equal(1, calls);

        var roles = new List<AssumeRoleAWSCredentials>(10);
        try
        {
            AWSCredentials chain = new BasicAWSCredentials("k", "s");
            for (var i = 0; i < 10; i++)
            {
                var role = new AssumeRoleAWSCredentials(chain, $"arn:aws:iam::111122223333:role/R{i}", $"s{i}");
                roles.Add(role);
                chain = role;
            }

            Assert.Null(AwsCredentialsHelper.FindSsoCredentials(chain));
        }
        finally
        {
            foreach (var role in roles)
            {
                role.Dispose();
            }
        }
    }
}
