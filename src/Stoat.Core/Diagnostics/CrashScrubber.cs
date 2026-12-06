using System.Text;
using System.Text.RegularExpressions;
using Stoat.Core.Logging;

namespace Stoat.Core.Diagnostics;

/// <summary>
/// Decides which parts of an exception may appear in a crash report, and masks what is left. Exception messages are
/// dropped by default: PostgreSQL messages and details quote row values and SQL, and AWS messages carry ARNs and
/// account ids. Only a few framework exception types keep their message, and only after <see cref="Scrub"/>.
/// </summary>
public static partial class CrashScrubber
{
    /// <summary>Longest message kept, after masking.</summary>
    public const int MaxMessageLength = 300;

    // Exact types only: a subclass can override Message with anything.
    private static readonly HashSet<Type> MessageAllowList =
    [
        typeof(NullReferenceException),
        typeof(InvalidOperationException),
        typeof(NotSupportedException),
        typeof(NotImplementedException),
        typeof(InvalidCastException),
        typeof(IndexOutOfRangeException),
        typeof(ObjectDisposedException),
        typeof(OutOfMemoryException),
        typeof(InsufficientExecutionStackException),
        typeof(TimeoutException),
        typeof(FormatException),
        typeof(KeyNotFoundException),
        typeof(OperationCanceledException),
        typeof(TaskCanceledException),
        typeof(ArithmeticException),
        typeof(DivideByZeroException),
        typeof(OverflowException),
    ];

    // Their messages can embed the argument's value ("Actual value was ..."), so only the parameter name is kept.
    private static readonly HashSet<Type> ArgumentTypes =
    [
        typeof(ArgumentException),
        typeof(ArgumentNullException),
        typeof(ArgumentOutOfRangeException),
    ];

    private static readonly string[] SafeTypePrefixes =
        ["System.", "Microsoft.", "Avalonia.", "AvaloniaEdit.", "CommunityToolkit.", "Stoat.", "Npgsql.", "Amazon."];

    /// <summary>
    /// The message to show for <paramref name="exception"/>, or null when it must be omitted. Argument exceptions give
    /// their parameter name only.
    /// </summary>
    public static string? SafeMessage(Exception exception, string? homeDirectory)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var type = exception.GetType();
        if (ArgumentTypes.Contains(type))
        {
            var name = ((ArgumentException)exception).ParamName;
            return name is not null && IdentifierPattern().IsMatch(name) ? $"Parameter: {name}" : null;
        }

        return MessageAllowList.Contains(type) ? Scrub(exception.Message, homeDirectory) : null;
    }

    /// <summary>
    /// Masks credentials (<see cref="Redactor"/>), URLs, ARNs, AWS hostnames, 12-digit account ids, email addresses,
    /// connection-string values, profile names and quoted literals (except .NET type names), replaces
    /// <paramref name="homeDirectory"/> with <c>~</c>, folds the text to one line and caps its length.
    /// </summary>
    public static string Scrub(string? text, string? homeDirectory)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var result = Redactor.Redact(text);
        result = MaskHome(result, homeDirectory);
        result = UrlPattern().Replace(result, "[url]");
        result = ArnPattern().Replace(result, "[arn]");
        result = EmailPattern().Replace(result, "[email]");
        result = ConnectionValuePattern().Replace(result, "${key}" + Redactor.Mask);
        result = ProfilePattern().Replace(result, "${key}[profile]");
        result = WhitespacePattern().Replace(result, " ").Trim();
        result = QuotedPattern().Replace(result, MaskQuoted);
        result = AwsHostPattern().Replace(result, "[host]");
        result = AccountIdPattern().Replace(result, "[account]");
        return Truncate(result, MaxMessageLength);
    }

    /// <summary>
    /// Keeps <paramref name="code"/> only when it looks like an error code (SQLSTATE, SDK error code, IAM action):
    /// letters, digits and <c>_ . : -</c>, at most 64 characters.
    /// </summary>
    public static string? SafeCode(string? code) =>
        code is not null && CodePattern().IsMatch(code) ? code : null;

    private static string MaskHome(string text, string? home)
    {
        if (string.IsNullOrWhiteSpace(home) || home.Length < 2)
        {
            return text;
        }

        var trimmed = home.TrimEnd('/', '\\');
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var result = text.Replace(trimmed, "~", comparison);
        var other = trimmed.Contains('\\', StringComparison.Ordinal) ? trimmed.Replace('\\', '/') : trimmed.Replace('/', '\\');
        return result.Replace(other, "~", comparison);
    }

    private static string MaskQuoted(Match match)
    {
        var quote = match.Value[0];
        var inner = match.Value[1..^1];
        return IsTypeName(inner) ? match.Value : $"{quote}[value]{quote}";
    }

    private static bool IsTypeName(string text) =>
        text.Length <= 200
        && TypeNamePattern().IsMatch(text)
        && SafeTypePrefixes.Any(p => text.StartsWith(p, StringComparison.Ordinal));

    private static string Truncate(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }

        var cut = max - 3;
        if (char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }

        return new StringBuilder(text, 0, cut, max).Append("...").ToString();
    }

    private const int MatchTimeoutMs = 500;

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,63}\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: MatchTimeoutMs)]
    private static partial Regex IdentifierPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_.:\-]{1,64}\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: MatchTimeoutMs)]
    private static partial Regex CodePattern();

    [GeneratedRegex(@"\b[A-Za-z][A-Za-z0-9+.\-]*://[^\s'""<>`]+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: MatchTimeoutMs)]
    private static partial Regex UrlPattern();

    [GeneratedRegex(@"\barn:aws[A-Za-z\-]*:[^\s'""`,;]*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: MatchTimeoutMs)]
    private static partial Regex ArnPattern();

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)*\.[A-Za-z]{2,}", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: MatchTimeoutMs)]
    private static partial Regex EmailPattern();

    [GeneratedRegex(
        @"(?<key>\b(?:host|server|data source|username|user id|user|uid|database|initial catalog|port)\s*=\s*)(?:""[^""]*""|'[^']*'|[^\s;'""]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: MatchTimeoutMs)]
    private static partial Regex ConnectionValuePattern();

    [GeneratedRegex(@"(?<key>\bprofile(?:\s+name)?\s*[:=]?\s*)(?!\[)[A-Za-z0-9_.@+\-]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: MatchTimeoutMs)]
    private static partial Regex ProfilePattern();

    [GeneratedRegex(@"(?<![A-Za-z0-9])'(?:[^'\r\n]|'')*'(?![A-Za-z0-9])|""[^""\r\n]*""|`[^`\r\n]*`", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: MatchTimeoutMs)]
    private static partial Regex QuotedPattern();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_`]*(?:[.+][A-Za-z_][A-Za-z0-9_`]*)+(?:\[[A-Za-z0-9_.`+, \[\]]*\])?\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: MatchTimeoutMs)]
    private static partial Regex TypeNamePattern();

    [GeneratedRegex(@"\b(?:[A-Za-z0-9\-]+\.)+(?:on\.aws|amazonaws\.com(?:\.cn)?|aws\.dev)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: MatchTimeoutMs)]
    private static partial Regex AwsHostPattern();

    [GeneratedRegex(@"(?<!\d)\d{12}(?!\d)", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: MatchTimeoutMs)]
    private static partial Regex AccountIdPattern();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: MatchTimeoutMs)]
    private static partial Regex WhitespacePattern();
}
