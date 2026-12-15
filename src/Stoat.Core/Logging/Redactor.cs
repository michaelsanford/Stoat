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

    /// <summary>
    /// Returns <paramref name="text"/> with credential-looking content replaced by <see cref="Mask"/>. Never throws: if a
    /// pattern times out on hostile input, the whole text is masked.
    /// </summary>
    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? string.Empty;
        }

        try
        {
            return RedactCore(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return Mask;
        }
    }

    private static string RedactCore(string text)
    {
        var result = PemPrivateKeyPattern().Replace(text, Mask);
        result = UriUserInfoPattern().Replace(result, "${prefix}" + Mask);
        result = SqlEscapePasswordPattern().Replace(result, "${key}'" + Mask + "'");
        result = SqlDollarPasswordPattern().Replace(result, "${key}'" + Mask + "'");
        result = SqlPasswordPattern().Replace(result, "${key}'" + Mask + "'");
        result = ConnectionStringPasswordPattern().Replace(result, "${key}" + Mask);
        result = SigV4Pattern().Replace(result, "${key}" + Mask);
        result = NamedSecretPattern().Replace(result, "${key}" + Mask);
        result = BearerPattern().Replace(result, "${key}" + Mask);
        result = AccessKeyIdPattern().Replace(result, "${prefix}" + Mask);
        return result;
    }

    private const int MatchTimeoutMs = 500;

    [GeneratedRegex(
        @"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z0-9 ]*PRIVATE KEY-----",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: MatchTimeoutMs)]
    private static partial Regex PemPrivateKeyPattern();

    [GeneratedRegex(
        @"(?<prefix>\b[a-z][a-z0-9+.\-]*://[^/\s:@]+:)[^/\s@]+(?=@)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: MatchTimeoutMs)]
    private static partial Regex UriUserInfoPattern();

    [GeneratedRegex(
        @"(?<key>\bPASSWORD\s+)'(?:[^']|'')*'",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: MatchTimeoutMs)]
    private static partial Regex SqlPasswordPattern();

    // PASSWORD E'...' (backslash escapes) and PASSWORD $tag$...$tag$.
    [GeneratedRegex(
        @"(?<key>\bPASSWORD\s+)E'(?:[^'\\]|\\[\s\S]|'')*'",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: MatchTimeoutMs)]
    private static partial Regex SqlEscapePasswordPattern();

    [GeneratedRegex(
        @"(?<key>\bPASSWORD\s+)\$(?<tag>(?:[A-Za-z_][A-Za-z0-9_]*)?)\$[\s\S]*?\$\k<tag>\$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: MatchTimeoutMs)]
    private static partial Regex SqlDollarPasswordPattern();

    // Connection string Password=/Pwd= followed by ';', allowing '&' or ',' inside unquoted passwords.
    [GeneratedRegex(
        @"(?<key>(?:^|;\s*)\b(?:password|pwd)\s*=\s*)(?:""(?:[^""\\]|\\.)*""|'(?:[^']|'')*'|[^;\r\n""']+)(?=;)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: MatchTimeoutMs)]
    private static partial Regex ConnectionStringPasswordPattern();

    // X-Amz-Signature=, X-Amz-Credential=, X-Amz-Security-Token= in URLs/headers/URL-encoded forms, and
    // Credential=/Signature= in an Authorization header. Values run to the next separator.
    [GeneratedRegex(
        @"(?<key>\b(?:X-Amz-(?:Signature|Credential|Security-Token)|Credential|Signature)(?:=|:\s*|%3D))[^&\s""',;]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: MatchTimeoutMs)]
    private static partial Regex SigV4Pattern();

    // key=value, key: value, "key": "value", \"key\":\"value\", key = 'value'. Quoted values may contain escapes/separators.
    [GeneratedRegex(
        @"(?<key>(?:\\?[""'])?\b(?:aws_secret_access_key|aws_session_token|aws_security_token|secret[_-]?access[_-]?key|session[_-]?token|security[_-]?token|auth[_-]?token|access[_-]?token|refresh[_-]?token|client[_-]?secret|x[_-]?api[_-]?key|password|passwd|pwd)(?:\\?[""'])?\s*[:=]\s*)(?:\\?""(?:[^""\\]|\\.)*\\?""|'(?:[^']|'')*'|[^\s""',;&]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: MatchTimeoutMs)]
    private static partial Regex NamedSecretPattern();

    [GeneratedRegex(
        @"(?<key>\b(?:Bearer|Basic)\s+)[A-Za-z0-9\-._~+/]+=*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: MatchTimeoutMs)]
    private static partial Regex BearerPattern();

    [GeneratedRegex(
        @"(?<![A-Za-z0-9])(?<prefix>AKIA|ASIA|ABIA|ACCA)[A-Z0-9]{16}(?![A-Za-z0-9])",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: MatchTimeoutMs)]
    private static partial Regex AccessKeyIdPattern();
}
