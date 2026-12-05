using System.Text.RegularExpressions;

namespace Stoat.Core.Logging;

/// <summary>
/// Masks credential-looking content in text bound for logs and crash reports. A safety net, not a licence to log
/// secrets: call sites must still never log credentials, token values, SQL text or result data at Information or above.
/// </summary>
/// <remarks>
/// Masks AWS access key ids (<c>AKIA</c>/<c>ASIA</c> plus 16 characters, the prefix is kept),
/// SigV4 query parameters and header parts (<c>X-Amz-Signature</c>, <c>X-Amz-Credential</c>,
/// <c>X-Amz-Security-Token</c>, <c>Credential=</c>, <c>Signature=</c>; a DSQL auth token is a presigned URL carrying
/// these), connection string <c>Password=</c> and <c>Pwd=</c>, assignments to secret-named keys such as
/// <c>aws_secret_access_key</c>, <c>aws_session_token</c>, <c>SecretAccessKey</c> or <c>"sessionToken":</c>,
/// and <c>Bearer</c> tokens.
/// </remarks>
public static partial class Redactor
{
    /// <summary>Replacement text for a masked value.</summary>
    public const string Mask = "[REDACTED]";

    /// <summary>Returns <paramref name="text"/> with credential-looking content replaced by <see cref="Mask"/>.</summary>
    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? string.Empty;
        }

        var result = SigV4Pattern().Replace(text, "${key}" + Mask);
        result = NamedSecretPattern().Replace(result, "${key}" + Mask);
        result = BearerPattern().Replace(result, "${key}" + Mask);
        result = AccessKeyIdPattern().Replace(result, "${prefix}" + Mask);
        return result;
    }

    // X-Amz-Signature=, X-Amz-Credential=, X-Amz-Security-Token= in URLs, and Credential=/Signature= in an
    // Authorization header. Values run to the next separator.
    [GeneratedRegex(
        @"(?<key>\b(?:X-Amz-(?:Signature|Credential|Security-Token)|Credential|Signature)=)[^&\s""',;]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SigV4Pattern();

    // key=value, key: value, "key": "value", key = 'value'. Quoted values may contain separators.
    [GeneratedRegex(
        @"(?<key>\b(?:aws_secret_access_key|aws_session_token|aws_security_token|secret_?access_?key|session_?token|security_?token|auth_?token|access_?token|refresh_?token|client_?secret|password|passwd|pwd)[""']?\s*[:=]\s*)(?:""[^""]*""|'[^']*'|[^\s""',;&]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NamedSecretPattern();

    [GeneratedRegex(@"(?<key>\bBearer\s+)[A-Za-z0-9\-._~+/]+=*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BearerPattern();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?<prefix>AKIA|ASIA)[A-Z0-9]{16}(?![A-Za-z0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex AccessKeyIdPattern();
}
