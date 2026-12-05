using Amazon.Runtime;
using Stoat.Core.Auth;

namespace Stoat.Data.Aws;

/// <summary>
/// Resolves AWS credentials for a named profile from the shared AWS files, using the SDK's own profile
/// resolution (SSO, assume-role, credential_process, web identity, static keys). Credentials stay in memory.
/// </summary>
public interface IAwsCredentialResolver
{
    /// <summary>
    /// The cached, non-interactive credentials for a profile. SSO profiles never start a sign-in from here:
    /// an expired SSO session surfaces as <see cref="AuthException"/> with <see cref="AuthFailureKind.SsoExpired"/>
    /// when the credentials are used.
    /// </summary>
    /// <exception cref="AuthException">The profile is missing or invalid.</exception>
    Task<AWSCredentials> ResolveAsync(string profileName, CancellationToken cancellationToken);

    /// <summary>
    /// Credentials for a profile. With <paramref name="allowInteractiveSignIn"/> true and an SSO profile, returns
    /// fresh, uncached credentials that start the SDK sign-in flow (device code shown through
    /// <see cref="ISsoSignInPrompt"/>, browser opened through <see cref="IBrowserLauncher"/>) when no valid SSO
    /// token is cached. Otherwise the same as <see cref="ResolveAsync(string, CancellationToken)"/>.
    /// </summary>
    /// <exception cref="AuthException">The profile is missing or invalid, or interactive sign-in is not configured.</exception>
    Task<AWSCredentials> ResolveAsync(string profileName, bool allowInteractiveSignIn, CancellationToken cancellationToken);

    /// <summary>
    /// Resolves the profile and fetches credentials now (non-interactive), so failures surface early with a
    /// specific code. Used by "Test connection" and before listing clusters.
    /// </summary>
    /// <exception cref="AuthException">Resolution or credential retrieval failed.</exception>
    Task<AWSCredentials> EnsureCredentialsAsync(string profileName, CancellationToken cancellationToken);

    /// <summary>
    /// Drops cached credentials for one profile, or for all profiles when <paramref name="profileName"/> is null.
    /// Call when the AWS files change or after SSO sign-in.
    /// </summary>
    void Invalidate(string? profileName = null);
}
