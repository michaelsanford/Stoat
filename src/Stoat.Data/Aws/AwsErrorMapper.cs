using System.Globalization;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Amazon.Runtime;
using Stoat.Core.Auth;

namespace Stoat.Data.Aws;

/// <summary>Stable codes Stoat uses in <see cref="AuthException.Code"/> when the SDK has no error code of its own.</summary>
public static class AuthCodes
{
    public const string ProfileNotFound = "ProfileNotFound";
    public const string InvalidProfile = "InvalidProfile";
    public const string NotSsoProfile = "NotSsoProfile";
    public const string SsoSignInUnavailable = "SsoSignInUnavailable";
    public const string SsoTokenExpired = "SsoTokenExpired";
    public const string SsoTokenNotFound = "SsoTokenNotFound";
    public const string SsoAuthorizationDenied = "SsoAuthorizationDenied";
    public const string CredentialProcessFailed = "CredentialProcessFailed";
    public const string AssumeRole = "sts:AssumeRole";
    public const string NetworkError = "NetworkError";
    public const string Timeout = "Timeout";
    public const string Unknown = "Unknown";
}

/// <summary>
/// Maps AWS SDK exceptions to <see cref="AuthException"/> with a specific kind and code. Messages are written here,
/// never copied from the credential source, so they cannot carry secrets.
/// </summary>
/// <remarks>
/// Verified against AWSSDK.Core 4.1.1.3 (decompiled): <c>SSOTokenManager.GetTokenAsync</c> throws
/// <see cref="AmazonClientException"/> with "SSO Token has expired and can not be refreshed", "SSO Token has expired
/// and failed to refresh" or "No valid SSO Token could be found." when <c>SupportsGettingNewToken</c> is false;
/// <c>ProcessAWSCredentials</c> throws <see cref="ProcessAWSCredentialException"/>; the STS client wraps assume-role
/// failures as <see cref="AmazonClientException"/> "Error calling AssumeRole for role ..." with the
/// <see cref="AmazonServiceException"/> (error code <c>AccessDenied</c>, <c>ExpiredToken</c>, ...) as the inner exception.
/// </remarks>
public static partial class AwsErrorMapper
{
    private const string SsoExpiredMessage = "SSO Token has expired";
    private const string SsoNotFoundMessage = "No valid SSO Token could be found";
    private const string SsoNewTokenMessage = "Error generating new SSO token";
    private const string AssumeRoleMessage = "Error calling AssumeRole";

    private static readonly HashSet<string> AccessDeniedCodes = new(StringComparer.Ordinal)
    {
        "AccessDenied", "AccessDeniedException",
    };

    private static readonly HashSet<string> InvalidCredentialCodes = new(StringComparer.Ordinal)
    {
        "UnrecognizedClientException", "UnrecognizedClient", "InvalidClientTokenId", "SignatureDoesNotMatch",
        "InvalidSignatureException", "IncompleteSignature", "MissingAuthenticationToken",
    };

    private static readonly HashSet<string> ExpiredCredentialCodes = new(StringComparer.Ordinal)
    {
        "ExpiredToken", "ExpiredTokenException", "RequestExpired",
    };

    /// <summary>Maps any exception raised while resolving credentials or calling AWS.</summary>
    /// <param name="exception">The exception to map. An <see cref="AuthException"/> is returned unchanged.</param>
    /// <param name="profileName">The AWS profile, for the message.</param>
    /// <param name="iamAction">The IAM action being performed (e.g. <c>dsql:ListClusters</c>), used as the code for access denied.</param>
    /// <param name="isSsoProfile">True when the credentials come from SSO, so expired session credentials map to <see cref="AuthFailureKind.SsoExpired"/>.</param>
    public static AuthException Map(Exception exception, string profileName, string? iamAction = null, bool isSsoProfile = false)
    {
        ArgumentNullException.ThrowIfNull(exception);

        var chain = Flatten(exception).ToList();

        if (chain.OfType<AuthException>().FirstOrDefault() is { } existing)
        {
            return existing;
        }

        if (chain.OfType<ProcessAWSCredentialException>().FirstOrDefault() is { } process)
        {
            // The SDK message embeds the process's stderr; keep only the exit code.
            var exit = ExitCodeRegex().Match(process.Message);
            var detail = exit.Success ? string.Create(CultureInfo.InvariantCulture, $" (exit code {exit.Groups[1].Value})") : string.Empty;
            return new AuthException(
                AuthFailureKind.CredentialSource,
                AuthCodes.CredentialProcessFailed,
                $"credential_process for profile '{profileName}' failed{detail}. Run it in a terminal to see its output.");
        }

        if (MapSso(chain, profileName, exception) is { } sso)
        {
            return sso;
        }

        var assumeRole = chain.OfType<AmazonClientException>().Any(e => e.Message.StartsWith(AssumeRoleMessage, StringComparison.Ordinal));

        if (chain.OfType<AmazonServiceException>().FirstOrDefault() is { } service)
        {
            return MapService(service, profileName, iamAction, isSsoProfile, assumeRole, exception);
        }

        if (MapNetwork(chain, exception) is { } network)
        {
            return network;
        }

        if (chain.OfType<ArgumentNullException>().FirstOrDefault(e => e.Message.Contains("Property cannot be empty", StringComparison.Ordinal)) is not null
            || chain.OfType<InvalidDataException>().Any())
        {
            return new AuthException(
                AuthFailureKind.ProfileNotFound,
                AuthCodes.InvalidProfile,
                $"AWS profile '{profileName}' is incomplete or invalid and cannot produce credentials.",
                exception);
        }

        if (assumeRole)
        {
            return new AuthException(
                AuthFailureKind.CredentialSource,
                AuthCodes.AssumeRole,
                $"Assuming the role for profile '{profileName}' failed.",
                exception);
        }

        return new AuthException(
            AuthFailureKind.Unknown,
            AuthCodes.Unknown,
            $"Getting AWS credentials for profile '{profileName}' failed ({exception.GetType().Name}).",
            exception);
    }

    private static AuthException? MapSso(List<Exception> chain, string profileName, Exception original)
    {
        foreach (var e in chain)
        {
            switch (e)
            {
                case Amazon.SSO.Model.UnauthorizedException:
                case Amazon.SSOOIDC.Model.ExpiredTokenException:
                case Amazon.SSOOIDC.Model.InvalidGrantException:
                    return SsoExpired(profileName, ((AmazonServiceException)e).ErrorCode ?? e.GetType().Name, original);
                case Amazon.SSOOIDC.Model.AccessDeniedException:
                    return new AuthException(
                        AuthFailureKind.SsoExpired,
                        AuthCodes.SsoAuthorizationDenied,
                        $"SSO sign-in for profile '{profileName}' was denied in the browser.",
                        original);
                case AmazonClientException when e.Message.StartsWith(SsoExpiredMessage, StringComparison.Ordinal):
                    return SsoExpired(profileName, AuthCodes.SsoTokenExpired, original);
                case AmazonClientException when e.Message.StartsWith(SsoNotFoundMessage, StringComparison.Ordinal)
                                             || e.Message.StartsWith(SsoNewTokenMessage, StringComparison.Ordinal):
                    return SsoExpired(profileName, AuthCodes.SsoTokenNotFound, original);
                default:
                    break;
            }
        }

        return null;
    }

    private static AuthException SsoExpired(string profileName, string code, Exception original) =>
        new(AuthFailureKind.SsoExpired, code, $"The SSO session for profile '{profileName}' has expired or was never started. Sign in with AWS SSO.", original);

    private static AuthException MapService(
        AmazonServiceException service,
        string profileName,
        string? iamAction,
        bool isSsoProfile,
        bool assumeRole,
        Exception original)
    {
        // The unmarshaller sets ErrorCode; an exception built without one (rare) falls back to its type name.
        var code = string.IsNullOrEmpty(service.ErrorCode) ? service.GetType().Name : service.ErrorCode;

        if (AccessDeniedCodes.Contains(code))
        {
            var action = assumeRole ? AuthCodes.AssumeRole : iamAction ?? code;
            return new AuthException(
                AuthFailureKind.AccessDenied,
                action,
                $"Profile '{profileName}' is not allowed to perform {action}.",
                original);
        }

        if (ExpiredCredentialCodes.Contains(code))
        {
            return isSsoProfile
                ? SsoExpired(profileName, code, original)
                : new AuthException(
                    AuthFailureKind.CredentialSource,
                    code,
                    $"The AWS session credentials for profile '{profileName}' have expired. Refresh them and try again.",
                    original);
        }

        if (InvalidCredentialCodes.Contains(code))
        {
            return new AuthException(
                AuthFailureKind.CredentialSource,
                code,
                $"AWS rejected the credentials for profile '{profileName}' ({code}). Check the access key or role configuration.",
                original);
        }

        if (MapNetwork(Flatten(service).Skip(1).ToList(), original) is { } network)
        {
            return network;
        }

        return new AuthException(
            assumeRole ? AuthFailureKind.CredentialSource : AuthFailureKind.Unknown,
            code,
            $"AWS returned {code} for profile '{profileName}'.",
            original);
    }

    private static AuthException? MapNetwork(List<Exception> chain, Exception original)
    {
        foreach (var e in chain)
        {
            switch (e)
            {
                case SocketException socket:
                    return Network(socket.SocketErrorCode.ToString(), original);
                case HttpRequestException http when http.HttpRequestError != HttpRequestError.Unknown:
                    return Network(http.HttpRequestError.ToString(), original);
                case TimeoutException:
                case TaskCanceledException:
                    return new AuthException(AuthFailureKind.Network, AuthCodes.Timeout, "AWS did not respond in time. Check your network, VPN or proxy.", original);
                default:
                    break;
            }
        }

        if (chain.OfType<HttpRequestException>().Any())
        {
            return Network(AuthCodes.NetworkError, original);
        }

        return null;
    }

    private static AuthException Network(string code, Exception original) =>
        new(AuthFailureKind.Network, code, $"Could not reach AWS ({code}). Check your network, VPN or proxy.", original);

    private static IEnumerable<Exception> Flatten(Exception exception)
    {
        var stack = new Stack<Exception>();
        stack.Push(exception);
        var seen = 0;
        while (stack.Count > 0 && seen++ < 32)
        {
            var current = stack.Pop();
            yield return current;
            if (current is AggregateException aggregate)
            {
                for (var i = aggregate.InnerExceptions.Count - 1; i >= 0; i--)
                {
                    stack.Push(aggregate.InnerExceptions[i]);
                }
            }
            else if (current.InnerException is { } inner)
            {
                stack.Push(inner);
            }
        }
    }

    [GeneratedRegex(@"non-zero exit value (-?\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex ExitCodeRegex();
}
