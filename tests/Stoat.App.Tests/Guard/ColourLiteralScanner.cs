using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia.Media;

namespace Stoat.App.Tests.Guard;

/// <summary>A colour literal found in source, with its 1-based line.</summary>
internal sealed record ColourFinding(int Line, string Text, string Rule);

/// <summary>
/// Finds colours written directly in UI source instead of coming from the generated token resources.
/// C#: hex colours inside string literals, and Color.Parse / Color.From* / new Color(...) / Colors.X / Brushes.X in code.
/// XAML: hex colours anywhere outside comments and xmlns declarations, and named colours on brush properties.
/// Comments are ignored in both, so "#region", issue numbers and namespace URIs never match.
/// </summary>
internal static partial class ColourLiteralScanner
{
    private static readonly HashSet<string> NamedColours = typeof(Colors)
        .GetProperties(BindingFlags.Public | BindingFlags.Static)
        .Where(p => p.PropertyType == typeof(Color) && p.Name != nameof(Colors.Transparent))
        .Select(p => p.Name)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<ColourFinding> ScanCSharp(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var (code, strings) = SplitCSharp(source);
        var findings = new List<ColourFinding>();
        AddMatches(findings, strings, HexColour(), "hex colour in string");
        AddMatches(findings, code, ColourApi(), "colour API");
        return findings;
    }

    public static IReadOnlyList<ColourFinding> ScanXaml(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var text = Blank(source, XamlComment());
        text = Blank(text, XmlnsDeclaration());
        var findings = new List<ColourFinding>();
        AddMatches(findings, text, HexColour(), "hex colour");
        AddNamedColourMatches(findings, text, BrushAttribute());
        AddNamedColourMatches(findings, text, SetterValue());
        return findings;
    }

    private static void AddNamedColourMatches(List<ColourFinding> findings, string text, Regex regex)
    {
        foreach (Match m in regex.Matches(text).Where(m => NamedColours.Contains(m.Groups["value"].Value)))
        {
            findings.Add(new ColourFinding(LineOf(text, m.Index), m.Value, "named colour"));
        }
    }

    /// <summary>
    /// Splits C# into code (comments and literals blanked) and literal contents (everything else blanked).
    /// Both keep the original length and line breaks, so match offsets map back to lines.
    /// </summary>
    internal static (string Code, string Strings) SplitCSharp(string s)
    {
        var code = new StringBuilder(s.Length);
        var strings = new StringBuilder(s.Length);
        var i = 0;

        void Emit(bool isCode, bool isString, int count)
        {
            for (var k = 0; k < count && i < s.Length; k++, i++)
            {
                var c = s[i];
                var keep = c is '\n' or '\r';
                code.Append(isCode || keep ? c : ' ');
                strings.Append(isString || keep ? c : ' ');
            }
        }

        while (i < s.Length)
        {
            var c = s[i];
            var next = i + 1 < s.Length ? s[i + 1] : '\0';
            if (c == '/' && next == '/')
            {
                var end = s.IndexOf('\n', i);
                Emit(false, false, (end < 0 ? s.Length : end) - i);
            }
            else if (c == '/' && next == '*')
            {
                var end = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                Emit(false, false, (end < 0 ? s.Length : end + 2) - i);
            }
            else if (c == '"' && next == '"' && i + 2 < s.Length && s[i + 2] == '"')
            {
                var quotes = 0;
                while (i + quotes < s.Length && s[i + quotes] == '"')
                {
                    quotes++;
                }

                var fence = new string('"', quotes);
                var end = s.IndexOf(fence, i + quotes, StringComparison.Ordinal);
                Emit(false, true, (end < 0 ? s.Length : end + quotes) - i);
            }
            else if (VerbatimPrefix(s, i) is var prefix and > 0)
            {
                // @"..." with "" as the escaped quote; $@ and @$ prefixes too.
                var j = i + prefix + 1;
                while (j < s.Length && !(s[j] == '"' && (j + 1 >= s.Length || s[j + 1] != '"')))
                {
                    j += s[j] == '"' ? 2 : 1;
                }

                Emit(false, true, Math.Min(s.Length, j + 1) - i);
            }
            else if (c is '"' or '\'')
            {
                var j = i + 1;
                while (j < s.Length && s[j] != c && s[j] != '\n')
                {
                    j += s[j] == '\\' ? 2 : 1;
                }

                Emit(false, true, Math.Min(s.Length, j + 1) - i);
            }
            else
            {
                Emit(true, false, 1);
            }
        }

        return (code.ToString(), strings.ToString());
    }

    private static int VerbatimPrefix(string s, int i)
    {
        static char At(string s, int k) => k < s.Length ? s[k] : '\0';
        var first = At(s, i);
        if (first == '@' && At(s, i + 1) == '"')
        {
            return 1;
        }

        var second = At(s, i + 1);
        var interpolatedVerbatim = (first == '$' && second == '@') || (first == '@' && second == '$');
        return interpolatedVerbatim && At(s, i + 2) == '"' ? 2 : 0;
    }

    private static void AddMatches(List<ColourFinding> findings, string text, Regex regex, string rule)
    {
        foreach (Match m in regex.Matches(text))
        {
            findings.Add(new ColourFinding(LineOf(text, m.Index), m.Value, rule));
        }
    }

    private static string Blank(string text, Regex regex) =>
        regex.Replace(text, m => new string(m.Value.Select(ch => ch is '\n' or '\r' ? ch : ' ').ToArray()));

    private static int LineOf(string text, int index)
    {
        var line = 1;
        for (var k = 0; k < index; k++)
        {
            if (text[k] == '\n')
            {
                line++;
            }
        }

        return line;
    }

    // '#' then 3, 4, 6 or 8 hex digits, not part of a longer word, URI fragment or character reference.
    [GeneratedRegex(@"(?<![\w/&#])#(?:[0-9A-Fa-f]{8}|[0-9A-Fa-f]{6}|[0-9A-Fa-f]{3,4})(?!\w)")]
    private static partial Regex HexColour();

    [GeneratedRegex(@"\b(?:Color\s*\.\s*(?:Parse|TryParse|From\w+)\s*\(|new\s+Color\s*\(|Colors\s*\.\s*[A-Z]\w*|Brushes\s*\.\s*[A-Z]\w*)")]
    private static partial Regex ColourApi();

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex XamlComment();

    [GeneratedRegex(@"\bxmlns(?::[\w.-]+)?\s*=\s*""[^""]*""")]
    private static partial Regex XmlnsDeclaration();

    [GeneratedRegex(@"\b[\w.]*(?:Brush|Background|Foreground|Fill|Stroke|Color)\s*=\s*""(?<value>[A-Za-z]+)""")]
    private static partial Regex BrushAttribute();

    [GeneratedRegex(@"Property\s*=\s*""[\w.]*(?:Brush|Background|Foreground|Fill|Stroke|Color)""\s+Value\s*=\s*""(?<value>[A-Za-z]+)""")]
    private static partial Regex SetterValue();
}
