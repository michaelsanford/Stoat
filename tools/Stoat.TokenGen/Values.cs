using System.Globalization;
using System.Text.RegularExpressions;

namespace Stoat.TokenGen;

/// <summary>Parses CSS-flavoured token values into native forms.</summary>
public static partial class Values
{
    private static readonly HashSet<string> CssOnlyFamilies = new(StringComparer.OrdinalIgnoreCase)
    {
        "-apple-system", "BlinkMacSystemFont", "system-ui", "ui-sans-serif", "ui-monospace",
        "sans-serif", "serif", "monospace", "cursive", "fantasy",
    };

    /// <summary>
    /// Converts a CSS colour (#rgb, #rgba, #rrggbb, #rrggbbaa, rgb(), rgba()) to Avalonia's #AARRGGBB, upper case.
    /// CSS puts alpha last; Avalonia puts it first.
    /// </summary>
    public static string ToArgbHex(string css)
    {
        ArgumentNullException.ThrowIfNull(css);
        var s = css.Trim();
        if (s.StartsWith('#'))
        {
            var hex = s[1..];
            if (!HexRegex().IsMatch(hex))
            {
                throw new FormatException($"Invalid hex colour '{css}'.");
            }

            hex = hex.Length switch
            {
                3 or 4 => string.Concat(hex.Select(c => new string(c, 2))),
                6 or 8 => hex,
                _ => throw new FormatException($"Invalid hex colour length '{css}'."),
            };
            var rgb = hex[..6];
            var alpha = hex.Length == 8 ? hex[6..8] : "FF";
            return ("#" + alpha + rgb).ToUpperInvariant();
        }

        var m = RgbaRegex().Match(s);
        if (m.Success)
        {
            var r = ParseChannel(m.Groups["r"].Value, css);
            var g = ParseChannel(m.Groups["g"].Value, css);
            var b = ParseChannel(m.Groups["b"].Value, css);
            var a = m.Groups["a"].Success ? ParseAlpha(m.Groups["a"].Value, css) : 255;
            return string.Create(CultureInfo.InvariantCulture, $"#{a:X2}{r:X2}{g:X2}{b:X2}");
        }

        throw new FormatException($"Unsupported colour '{css}'.");
    }

    /// <summary>Returns the alias target for "{name}", or null when the value is not an alias.</summary>
    public static string? AliasTarget(string raw)
    {
        var t = raw.Trim();
        return t.Length > 2 && t[0] == '{' && t[^1] == '}' ? t[1..^1].Trim() : null;
    }

    /// <summary>Parses "12px" or "12" to 12.</summary>
    public static double ParsePixels(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var v = value.Trim();
        if (v.EndsWith("px", StringComparison.OrdinalIgnoreCase))
        {
            v = v[..^2];
        }

        return RequireFinite(double.Parse(v, NumberStyles.Float, CultureInfo.InvariantCulture), value);
    }

    /// <summary>
    /// Resolves a CSS line height against the font size: "18px" is absolute, a bare number is a multiplier.
    /// </summary>
    public static double ResolveLineHeight(string value, double fontSize, bool isBareNumber) =>
        isBareNumber
            ? Math.Round(RequireFinite(double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture), value) * fontSize, 2)
            : ParsePixels(value);

    /// <summary>Resolves "0.06em" against the font size to px; "1px" stays as is.</summary>
    public static double ResolveLetterSpacing(string? value, double fontSize)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return 0;
        }

        var v = value.Trim();
        return v.EndsWith("em", StringComparison.OrdinalIgnoreCase)
            ? Math.Round(RequireFinite(double.Parse(v[..^2], NumberStyles.Float, CultureInfo.InvariantCulture), value) * fontSize, 2)
            : ParsePixels(v);
    }

    /// <summary>
    /// Turns a CSS font stack into an Avalonia FontFamily string: quotes removed, CSS-only generic and vendor
    /// names dropped, and families with an embedded source replaced by their resource URI.
    /// </summary>
    public static string ToFontFamily(string cssStack, IReadOnlyDictionary<string, string> embedded)
    {
        ArgumentNullException.ThrowIfNull(cssStack);
        ArgumentNullException.ThrowIfNull(embedded);
        var names = cssStack
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(n => n.Trim('"', '\''))
            .Where(n => n.Length > 0 && !CssOnlyFamilies.Contains(n))
            .Select(n => embedded.TryGetValue(n, out var uri) ? uri : n)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        return string.Join(", ", names);
    }

    /// <summary>"surface-canvas" to "SurfaceCanvas", "space-1" to "Space1".</summary>
    public static string ToPascal(string kebab)
    {
        ArgumentNullException.ThrowIfNull(kebab);
        return string.Concat(
            kebab.Split(['-', '_', ' '], StringSplitOptions.RemoveEmptyEntries)
                .Select(p => char.ToUpperInvariant(p[0]) + p[1..]));
    }

    /// <summary>WCAG relative luminance of an #AARRGGBB colour, ignoring alpha.</summary>
    public static double RelativeLuminance(string argb)
    {
        ArgumentNullException.ThrowIfNull(argb);
        static double Channel(string h)
        {
            var c = int.Parse(h, NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Channel(argb[3..5])) + (0.7152 * Channel(argb[5..7])) + (0.0722 * Channel(argb[7..9]));
    }

    private static int ParseChannel(string v, string css)
    {
        var n = double.Parse(v, NumberStyles.Float, CultureInfo.InvariantCulture);
        return !double.IsFinite(n) || n is < 0 or > 255 ? throw new FormatException($"Channel out of range in '{css}'.") : (int)Math.Round(n);
    }

    private static int ParseAlpha(string v, string css)
    {
        var pct = v.EndsWith('%');
        var n = double.Parse(pct ? v[..^1] : v, NumberStyles.Float, CultureInfo.InvariantCulture);
        if (pct)
        {
            n /= 100;
        }

        return !double.IsFinite(n) || n is < 0 or > 1 ? throw new FormatException($"Alpha out of range in '{css}'.") : (int)Math.Round(n * 255);
    }

    private static double RequireFinite(double value, string raw) =>
        double.IsFinite(value) ? value : throw new FormatException($"Non-finite number '{raw}'.");

    [GeneratedRegex("^[0-9a-fA-F]+$")]
    private static partial Regex HexRegex();

    [GeneratedRegex(@"^rgba?\(\s*(?<r>[\d.]+)\s*,\s*(?<g>[\d.]+)\s*,\s*(?<b>[\d.]+)\s*(?:,\s*(?<a>[\d.]+%?)\s*)?\)$", RegexOptions.IgnoreCase)]
    private static partial Regex RgbaRegex();
}
