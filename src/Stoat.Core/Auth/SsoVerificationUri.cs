namespace Stoat.Core.Auth;

/// <summary>
/// Decides whether an IAM Identity Center device-authorisation URL may be shown or opened: HTTPS, no user info, default
/// port, and a host in an AWS domain (<c>amazonaws.com</c>, <c>amazonaws.com.cn</c>, <c>awsapps.com</c>, <c>awsapps.cn</c>
/// or <c>aws</c>). The URL comes from AWS over TLS, but Stoat opens it in the user's browser, so anything else is refused.
/// </summary>
public static class SsoVerificationUri
{
    private static readonly string[] AllowedSuffixes = [".amazonaws.com", ".amazonaws.com.cn", ".awsapps.com", ".awsapps.cn", ".aws"];

    /// <summary>True, with the parsed URI, when <paramref name="raw"/> is a safe verification URL.</summary>
    public static bool IsSafe(string? raw, out Uri uri)
    {
        if (Uri.TryCreate(raw, UriKind.Absolute, out var parsed)
            && parsed.Scheme == Uri.UriSchemeHttps
            && parsed.IsDefaultPort
            && string.IsNullOrEmpty(parsed.UserInfo)
            && parsed.HostNameType == UriHostNameType.Dns
            && AllowedSuffixes.Any(s => parsed.IdnHost.EndsWith(s, StringComparison.OrdinalIgnoreCase)))
        {
            uri = parsed;
            return true;
        }

        uri = null!;
        return false;
    }
}
