namespace Stoat.Core.Aws;

/// <summary>One <c>key = value</c> line. Keys are lower-cased; <see cref="Line"/> is 1-based.</summary>
/// <remarks>
/// For keys the caller asked to redact, <see cref="Value"/> is <see cref="AwsIniReader.RedactedValue"/> when the
/// file had a value and empty when it did not; the original text is never stored.
/// </remarks>
internal readonly record struct IniProperty(string Key, string Value, int Line);

/// <summary>A <c>[header]</c> block. Repeated headers with identical text are merged into the first one.</summary>
internal sealed class IniSection(string header, int line)
{
    private readonly Dictionary<string, IniProperty> _properties = new(StringComparer.Ordinal);

    /// <summary>The text between the brackets, trimmed.</summary>
    public string Header { get; } = header;

    /// <summary>Line of the first occurrence of the header.</summary>
    public int Line { get; } = line;

    /// <summary>Properties by lower-cased key; a later line for the same key replaces an earlier one.</summary>
    public IReadOnlyDictionary<string, IniProperty> Properties => _properties;

    internal void Set(IniProperty property) => _properties[property.Key] = property;
}

/// <summary>A problem in an INI file, reported by line without echoing the line's text.</summary>
internal sealed record IniIssue(int Line, string Message);

/// <summary>The result of reading one INI file: sections in first-seen order plus any problems.</summary>
internal sealed record IniDocument(IReadOnlyList<IniSection> Sections, IReadOnlyList<IniIssue> Issues)
{
    public static IniDocument Empty { get; } = new([], []);
}

/// <summary>
/// A tolerant tokenizer for the AWS shared config and credentials files, following the rules the AWS CLI and SDKs
/// share: <c>[section]</c> headers, <c>key = value</c> properties, full-line comments starting with <c>#</c> or
/// <c>;</c>, inline comments only when the marker follows whitespace, case-insensitive keys, indented continuation
/// and sub-property lines (e.g. <c>s3 =</c> followed by <c>  max_concurrent_requests = 10</c>) skipped, a leading
/// BOM and CRLF line endings accepted. Malformed lines are reported and skipped; reading never throws.
/// </summary>
internal static class AwsIniReader
{
    /// <summary>Stand-in stored for a redacted key that had a value.</summary>
    public const string RedactedValue = "[redacted]";

    /// <summary>Reads <paramref name="text"/>. Values of keys in <paramref name="redactKeys"/> are never stored.</summary>
    public static IniDocument Read(string? text, IReadOnlySet<string>? redactKeys = null)
    {
        if (string.IsNullOrEmpty(text))
        {
            return IniDocument.Empty;
        }

        var sections = new List<IniSection>();
        var byHeader = new Dictionary<string, IniSection>(StringComparer.Ordinal);
        var issues = new List<IniIssue>();

        IniSection? current = null;
        var inInvalidSection = false;
        var reportedOrphan = false;
        var afterProperty = false;
        var lastPropertyIndent = 0;
        var lineNumber = 0;

        var span = text.AsSpan();
        var lines = span.Split('\n');
        while (lines.MoveNext())
        {
            lineNumber++;
            var line = span[lines.Current];
            if (!line.IsEmpty && line[^1] == '\r')
            {
                line = line[..^1];
            }

            if (lineNumber == 1)
            {
                line = StripBom(line);
            }

            var trimmed = line.Trim();

            if (trimmed.IsEmpty || trimmed[0] is '#' or ';')
            {
                continue;
            }

            var indent = 0;
            while (indent < line.Length && char.IsWhiteSpace(line[indent]))
            {
                indent++;
            }

            if (afterProperty && indent > 0 && (indent > lastPropertyIndent || trimmed.IndexOf('=') < 0))
            {
                // Continuation of the previous value or a nested sub-property: not used by Stoat, skipped safely.
                continue;
            }

            if (trimmed[0] == '[')
            {
                afterProperty = false;
                lastPropertyIndent = 0;
                current = null;
                inInvalidSection = true;
                var close = trimmed.IndexOf(']');
                if (close < 0)
                {
                    issues.Add(new IniIssue(lineNumber, "Section header has no closing ']'; the section is ignored."));
                    continue;
                }

                var rest = trimmed[(close + 1)..].TrimStart();
                if (!rest.IsEmpty && rest[0] is not ('#' or ';'))
                {
                    issues.Add(new IniIssue(lineNumber, "Unexpected text after section header; the section is ignored."));
                    continue;
                }

                var header = trimmed[1..close].Trim().ToString();
                if (header.Length == 0)
                {
                    issues.Add(new IniIssue(lineNumber, "Section header is empty; the section is ignored."));
                    continue;
                }

                if (!byHeader.TryGetValue(header, out current))
                {
                    current = new IniSection(header, lineNumber);
                    byHeader.Add(header, current);
                    sections.Add(current);
                }

                inInvalidSection = false;
                continue;
            }

            var equals = trimmed.IndexOf('=');
            if (equals <= 0)
            {
                afterProperty = false;
                issues.Add(new IniIssue(
                    lineNumber,
                    equals == 0 ? "Property has no name; the line is ignored." : "Expected 'key = value'; the line is ignored."));
                continue;
            }

            afterProperty = true;
            lastPropertyIndent = indent;
            if (current is null)
            {
                if (!inInvalidSection && !reportedOrphan)
                {
                    issues.Add(new IniIssue(lineNumber, "Property appears before any section header; it is ignored."));
                    reportedOrphan = true;
                }

                continue;
            }

            var key = trimmed[..equals].Trim().ToString().ToLowerInvariant();
            var rawValue = StripInlineComment(trimmed[(equals + 1)..]);
            var value = redactKeys is not null && redactKeys.Contains(key)
                ? (rawValue.IsEmpty ? string.Empty : RedactedValue)
                : rawValue.ToString();
            current.Set(new IniProperty(key, value, lineNumber));
        }

        return new IniDocument(sections, issues);
    }

    private static ReadOnlySpan<char> StripBom(ReadOnlySpan<char> line) =>
        !line.IsEmpty && line[0] == '﻿' ? line[1..] : line;

    /// <summary>Removes an inline comment: <c>#</c> or <c>;</c> that follows a space or tab. Returns the trimmed value.</summary>
    private static ReadOnlySpan<char> StripInlineComment(ReadOnlySpan<char> value)
    {
        // Scan before trimming so a marker right after "= " still counts as following whitespace.
        for (var i = 1; i < value.Length; i++)
        {
            if (value[i] is '#' or ';' && value[i - 1] is ' ' or '\t')
            {
                return value[..i].Trim();
            }
        }

        return value.Trim();
    }
}
