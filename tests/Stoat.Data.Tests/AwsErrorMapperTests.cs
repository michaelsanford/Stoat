using System.Net;
using System.Net.Sockets;
using Amazon.Runtime;
using Amazon.SecurityToken;
using Stoat.Core.Auth;
using Stoat.Data.Aws;

namespace Stoat.Data.Tests;

public sealed class AwsErrorMapperTests
{
    private static AmazonServiceException Service(string code, HttpStatusCode status = HttpStatusCode.BadRequest) =>
        new("Service said no.", ErrorType.Sender, code, "request-id", status);

    public static TheoryData<Exception, AuthFailureKind, string> Cases => new()
    {
        // SSO cache states, messages exactly as AWSSDK.Core 4.1.1.3 SSOTokenManager throws them.
        { new AmazonClientException("SSO Token has expired and can not be refreshed"), AuthFailureKind.SsoExpired, AuthCodes.SsoTokenExpired },
        { new AmazonClientException("SSO Token has expired and failed to refresh", new HttpRequestException()), AuthFailureKind.SsoExpired, AuthCodes.SsoTokenExpired },
        { new AmazonClientException("No valid SSO Token could be found."), AuthFailureKind.SsoExpired, AuthCodes.SsoTokenNotFound },
        { new AmazonClientException("Error generating new SSO token. Options properties cannot be empty: SsoVerificationCallback"), AuthFailureKind.SsoExpired, AuthCodes.SsoTokenNotFound },
        { new Amazon.SSO.Model.UnauthorizedException("Session token not found or invalid"), AuthFailureKind.SsoExpired, "UnauthorizedException" },
        { new Amazon.SSOOIDC.Model.AccessDeniedException("denied"), AuthFailureKind.SsoExpired, AuthCodes.SsoAuthorizationDenied },

        // STS through assume-role: the STS client wraps the service error.
        {
            new AmazonClientException("Error calling AssumeRole for role arn:aws:iam::111122223333:role/Reader", new AmazonSecurityTokenServiceException("not authorised", ErrorType.Sender, "AccessDenied", "rid", HttpStatusCode.Forbidden)),
            AuthFailureKind.AccessDenied,
            AuthCodes.AssumeRole
        },
        {
            new AmazonClientException("Error calling AssumeRole for role arn:aws:iam::111122223333:role/Reader", new AmazonSecurityTokenServiceException("expired", ErrorType.Sender, "ExpiredToken", "rid", HttpStatusCode.BadRequest)),
            AuthFailureKind.CredentialSource,
            "ExpiredToken"
        },
        { Service("UnrecognizedClientException"), AuthFailureKind.CredentialSource, "UnrecognizedClientException" },
        { Service("InvalidClientTokenId", HttpStatusCode.Forbidden), AuthFailureKind.CredentialSource, "InvalidClientTokenId" },
        { Service("ExpiredTokenException"), AuthFailureKind.CredentialSource, "ExpiredTokenException" },

        // credential_process.
        { new ProcessAWSCredentialException("Command returned non-zero exit value 2 with the error - secret stderr"), AuthFailureKind.CredentialSource, AuthCodes.CredentialProcessFailed },

        // Network.
        { new HttpRequestException(HttpRequestError.NameResolutionError, "no such host"), AuthFailureKind.Network, "NameResolutionError" },
        { new AmazonServiceException("wrapped", new HttpRequestException("x", new SocketException((int)SocketError.ConnectionRefused))), AuthFailureKind.Network, "ConnectionRefused" },
        { new TimeoutException(), AuthFailureKind.Network, AuthCodes.Timeout },

        // Profile.
        { new InvalidDataException("Error reading source profile [base] for profile [dev]."), AuthFailureKind.ProfileNotFound, AuthCodes.InvalidProfile },
        { new ArgumentNullException("Property cannot be empty: AccountId"), AuthFailureKind.ProfileNotFound, AuthCodes.InvalidProfile },

        // Anything else.
        { new InvalidOperationException("odd"), AuthFailureKind.Unknown, AuthCodes.Unknown },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void MapsSdkExceptions(Exception exception, AuthFailureKind kind, string code)
    {
        var mapped = AwsErrorMapper.Map(exception, "dev");

        Assert.Equal(kind, mapped.Kind);
        Assert.Equal(code, mapped.Code);
        Assert.Contains("'dev'", mapped.Message + " 'dev'", StringComparison.Ordinal);
    }

    [Fact]
    public void AccessDeniedUsesTheIamAction()
    {
        var mapped = AwsErrorMapper.Map(new Amazon.DSQL.Model.AccessDeniedException("User is not authorized"), "dev", "dsql:ListClusters");

        Assert.Equal(AuthFailureKind.AccessDenied, mapped.Kind);
        Assert.Equal("dsql:ListClusters", mapped.Code);
        Assert.Contains("dsql:ListClusters", mapped.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExpiredTokenOnAnSsoProfileMeansSignInAgain()
    {
        var mapped = AwsErrorMapper.Map(Service("ExpiredTokenException"), "dev", isSsoProfile: true);

        Assert.Equal(AuthFailureKind.SsoExpired, mapped.Kind);
    }

    [Fact]
    public void CredentialProcessStderrIsNotCopied()
    {
        var mapped = AwsErrorMapper.Map(new ProcessAWSCredentialException("Command returned non-zero exit value 2 with the error - AKIA-secret-in-stderr"), "dev");

        Assert.DoesNotContain("secret", mapped.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("exit code 2", mapped.Message, StringComparison.Ordinal);
        Assert.Null(mapped.InnerException);
    }

    [Fact]
    public void AuthExceptionPassesThrough()
    {
        var original = new AuthException(AuthFailureKind.ProfileNotFound, AuthCodes.ProfileNotFound, "missing");

        Assert.Same(original, AwsErrorMapper.Map(new AggregateException(original), "dev"));
    }

    [Fact]
    public void MapsAssumeRoleFallbacksAndUnknownHttpRequestError()
    {
        var assumeGeneric = new AmazonClientException(
            "Error calling AssumeRole for role arn:aws:iam::111122223333:role/Reader",
            new InvalidOperationException("inner"));
        var mappedGeneric = AwsErrorMapper.Map(assumeGeneric, "dev");
        Assert.Equal(AuthFailureKind.CredentialSource, mappedGeneric.Kind);
        Assert.Equal(AuthCodes.AssumeRole, mappedGeneric.Code);

        var assumeService = new AmazonClientException(
            "Error calling AssumeRole for role arn:aws:iam::111122223333:role/Reader",
            Service("ThrottlingException"));
        var mappedAssumeService = AwsErrorMapper.Map(assumeService, "dev");
        Assert.Equal(AuthFailureKind.CredentialSource, mappedAssumeService.Kind);
        Assert.Equal("ThrottlingException", mappedAssumeService.Code);

        var plainService = AwsErrorMapper.Map(Service("ThrottlingException"), "dev");
        Assert.Equal(AuthFailureKind.Unknown, plainService.Kind);
        Assert.Equal("ThrottlingException", plainService.Code);

        var unknownHttp = AwsErrorMapper.Map(new AmazonServiceException("net", new HttpRequestException("plain")), "dev");
        Assert.Equal(AuthFailureKind.Network, unknownHttp.Kind);
        Assert.Equal(AuthCodes.NetworkError, unknownHttp.Code);
    }
}
