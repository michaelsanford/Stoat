using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Stoat.TokenGen;

/// <summary>Options that tie generated output to the consuming assembly.</summary>
public sealed record EmitOptions(string AssemblyName, string Namespace, string OutputFolder);

/// <summary>A generated file: path relative to the output directory, and its contents.</summary>
public sealed record GeneratedFile(string RelativePath, string Content);

/// <summary>
/// Emits Avalonia resources from a <see cref="TokenSet"/>.
/// Resource key contract, used by every view:
/// colours are "{Token}Color" (Color) and "{Token}Brush" (SolidColorBrush) in each theme dictionary, e.g. SurfaceCanvasBrush;
/// spacing and sizes are doubles named "{Token}", e.g. Space2, RowTree, BarH;
/// radii are CornerRadius named "{Token}", e.g. RadiusSm;
/// families are FontSans and FontMono; each type style "{Style}" exposes {Style}FontFamily, {Style}FontSize,
/// {Style}LineHeight, {Style}FontWeight and {Style}LetterSpacing, and a TextBlock class of the token name (e.g. ui-dense).
/// </summary>
public static partial class Emitter
{
    private const string Header = "Generated from design/tokens.json by tools/Stoat.TokenGen. Do not edit.";
    private const string AvaloniaNs = "https://github.com/avaloniaui";
    private const string XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    /// <summary>
    /// Fluent palette slots mapped to semantic tokens, so stock Fluent controls follow the active theme.
    /// Slots not listed keep Fluent's defaults for the base variant.
    /// </summary>
    internal static readonly IReadOnlyList<(string Slot, string Token)> FluentPalette =
    [
        ("Accent", "accent"),
        ("RegionColor", "surface-canvas"),
        ("AltHigh", "surface-canvas"),
        ("AltMediumHigh", "surface-canvas"),
        ("AltMedium", "surface-panel"),
        ("AltMediumLow", "surface-panel"),
        ("AltLow", "surface-panel"),
        ("BaseHigh", "text-emphasis"),
        ("BaseMediumHigh", "text-primary"),
        ("BaseMedium", "text-muted"),
        ("BaseMediumLow", "border-default"),
        ("BaseLow", "border-subtle"),
        ("ChromeAltLow", "text-primary"),
        ("ChromeDisabledHigh", "border-subtle"),
        ("ChromeDisabledLow", "text-muted"),
        ("ChromeGray", "text-muted"),
        ("ChromeHigh", "border-default"),
        ("ChromeLow", "surface-elevated"),
        ("ChromeMedium", "surface-panel"),
        ("ChromeMediumLow", "surface-panel"),
        ("ChromeWhite", "text-emphasis"),
        ("ErrorText", "status-error"),
        ("ListLow", "surface-hover"),
        ("ListMedium", "surface-selection"),
    ];

    public static IReadOnlyList<GeneratedFile> Emit(TokenSet set, EmitOptions options)
    {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentNullException.ThrowIfNull(options);
        ValidateOptions(options);
        var files = new List<GeneratedFile>();
        var resolved = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        foreach (var theme in set.Themes)
        {
            ValidateThemeId(theme.Id);
            resolved.Add(theme.Id, TokenLoader.ResolveColors(set, theme.Id));
            var pascal = RequireIdentifier(Values.ToPascal(theme.Id), $"theme id '{theme.Id}'");
            files.Add(new GeneratedFile($"{pascal}.axaml", ThemeDictionary(set, resolved[theme.Id])));
        }

        files.Add(new GeneratedFile("Tokens.axaml", TokensDictionary(set)));
        files.Add(new GeneratedFile("TypeStyles.axaml", TypeStyles(set)));
        files.Add(new GeneratedFile("StoatThemes.g.cs", ThemesClass(set, resolved, options)));
        return files;
    }

    internal static string ThemeDictionary(TokenSet set, IReadOnlyDictionary<string, string> colors)
    {
        var sb = Begin("ResourceDictionary");
        foreach (var c in set.Colors)
        {
            var key = RequireIdentifier(Values.ToPascal(c.Name), $"colour token '{c.Name}'");
            var hex = EscapeXml(colors[c.Name]);
            sb.Append(CultureInfo.InvariantCulture, $"  <Color x:Key=\"{key}Color\">{hex}</Color>\n");
            sb.Append(CultureInfo.InvariantCulture, $"  <SolidColorBrush x:Key=\"{key}Brush\" Color=\"{hex}\" />\n");
        }

        return sb.Append("</ResourceDictionary>\n").ToString();
    }

    internal static string TokensDictionary(TokenSet set)
    {
        var sb = Begin("ResourceDictionary");
        sb.Append("  <!-- Spacing -->\n");
        foreach (var d in set.Spacing)
        {
            AppendDouble(sb, RequireIdentifier(Values.ToPascal(d.Name), $"spacing token '{d.Name}'"), d.Pixels);
        }

        sb.Append("  <!-- Sizes -->\n");
        foreach (var d in set.Sizes)
        {
            AppendDouble(sb, RequireIdentifier(Values.ToPascal(d.Name), $"size token '{d.Name}'"), d.Pixels);
        }

        sb.Append("  <!-- Radii -->\n");
        foreach (var d in set.Radii)
        {
            var key = RequireIdentifier(Values.ToPascal(d.Name), $"radius token '{d.Name}'");
            sb.Append(CultureInfo.InvariantCulture, $"  <CornerRadius x:Key=\"{key}\">{Num(d.Pixels)}</CornerRadius>\n");
        }

        sb.Append("  <!-- Families -->\n");
        foreach (var (name, family) in set.Families)
        {
            var key = RequireIdentifier(Values.ToPascal(name), $"font family '{name}'");
            sb.Append(CultureInfo.InvariantCulture, $"  <FontFamily x:Key=\"Font{key}\">{EscapeXml(family)}</FontFamily>\n");
        }

        sb.Append("  <!-- Type styles -->\n");
        foreach (var s in set.TypeStyles)
        {
            var k = RequireIdentifier(Values.ToPascal(s.Name), $"type style '{s.Name}'");
            sb.Append(CultureInfo.InvariantCulture, $"  <FontFamily x:Key=\"{k}FontFamily\">{EscapeXml(set.Families[s.Family])}</FontFamily>\n");
            AppendDouble(sb, $"{k}FontSize", s.FontSize);
            AppendDouble(sb, $"{k}LineHeight", s.LineHeight);
            sb.Append(CultureInfo.InvariantCulture, $"  <FontWeight x:Key=\"{k}FontWeight\">{s.FontWeight}</FontWeight>\n");
            AppendDouble(sb, $"{k}LetterSpacing", s.LetterSpacing);
        }

        return sb.Append("</ResourceDictionary>\n").ToString();
    }

    internal static string TypeStyles(TokenSet set)
    {
        var sb = Begin("Styles");
        foreach (var s in set.TypeStyles)
        {
            ValidateStyleSelectorName(s.Name);
            var k = RequireIdentifier(Values.ToPascal(s.Name), $"type style '{s.Name}'");
            sb.Append(CultureInfo.InvariantCulture, $"  <Style Selector=\"TextBlock.{EscapeXml(s.Name)}\">\n");
            sb.Append(CultureInfo.InvariantCulture, $"    <Setter Property=\"FontFamily\" Value=\"{{StaticResource {k}FontFamily}}\" />\n");
            sb.Append(CultureInfo.InvariantCulture, $"    <Setter Property=\"FontSize\" Value=\"{{StaticResource {k}FontSize}}\" />\n");
            sb.Append(CultureInfo.InvariantCulture, $"    <Setter Property=\"LineHeight\" Value=\"{{StaticResource {k}LineHeight}}\" />\n");
            sb.Append(CultureInfo.InvariantCulture, $"    <Setter Property=\"FontWeight\" Value=\"{{StaticResource {k}FontWeight}}\" />\n");
            sb.Append(CultureInfo.InvariantCulture, $"    <Setter Property=\"LetterSpacing\" Value=\"{{StaticResource {k}LetterSpacing}}\" />\n");
            sb.Append("  </Style>\n");
        }

        return sb.Append("</Styles>\n").ToString();
    }

    internal static string ThemesClass(TokenSet set, IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> resolved, EmitOptions o)
    {
        var sb = new StringBuilder();
        sb.Append("// <auto-generated>\n// ").Append(Header).Append("\n// </auto-generated>\n#nullable enable\n");
        sb.Append("using Avalonia.Controls;\nusing Avalonia.Markup.Xaml;\nusing Avalonia.Media;\nusing Avalonia.Styling;\nusing Avalonia.Themes.Fluent;\n\n");
        sb.Append(CultureInfo.InvariantCulture, $"namespace {o.Namespace};\n\n");
        sb.Append("/// <summary>A theme generated from the token file.</summary>\n");
        sb.Append("public sealed record StoatTheme(string Id, string Name, ThemeVariant Variant, bool IsDark);\n\n");
        sb.Append("/// <summary>Themes generated from design/tokens.json. Adding a theme there adds it here.</summary>\n");
        sb.Append("public static partial class StoatThemes\n{\n");

        foreach (var t in set.Themes)
        {
            var dark = Values.RelativeLuminance(resolved[t.Id]["surface-canvas"]) < 0.2;
            var idLiteral = EscapeCSharp(t.Id);
            var nameLiteral = EscapeCSharp(t.Name);
            sb.Append(CultureInfo.InvariantCulture,
                $"    public static readonly StoatTheme {Values.ToPascal(t.Id)} = new(\"{idLiteral}\", \"{nameLiteral}\", new ThemeVariant(\"{idLiteral}\", ThemeVariant.{(dark ? "Dark" : "Light")}), {(dark ? "true" : "false")});\n");
        }

        sb.Append("\n    /// <summary>All themes in token-file order. The first is the default.</summary>\n");
        sb.Append("    public static IReadOnlyList<StoatTheme> All { get; } = [")
            .AppendJoin(", ", set.Themes.Select(t => Values.ToPascal(t.Id)))
            .Append("];\n\n");
        sb.Append(CultureInfo.InvariantCulture, $"    public static StoatTheme Default => {Values.ToPascal(set.Themes[0].Id)};\n\n");

        sb.Append("    /// <summary>Adds every theme's token dictionary to the application and applies the default theme's Fluent palette.</summary>\n");
        sb.Append("    public static void Register(IResourceDictionary resources, FluentTheme fluent)\n    {\n");
        sb.Append("        ArgumentNullException.ThrowIfNull(resources);\n        ArgumentNullException.ThrowIfNull(fluent);\n");
        var assemblyLiteral = EscapeCSharp(o.AssemblyName);
        var folderLiteral = EscapeCSharp(o.OutputFolder);
        foreach (var k in set.Themes.Select(t => Values.ToPascal(t.Id)))
        {
            sb.Append(CultureInfo.InvariantCulture,
                $"        resources.ThemeDictionaries[{k}.Variant] = (ResourceDictionary)AvaloniaXamlLoader.Load(new Uri(\"avares://{assemblyLiteral}/{folderLiteral}/{k}.axaml\"));\n");
        }

        sb.Append("        ApplyFluentPalette(fluent, Default);\n    }\n\n");

        // FluentTheme.Palettes only accepts the Light and Dark variants, so each theme's palette is swapped into
        // the slot of its base variant when the theme is applied; custom variants inherit from that slot.
        sb.Append("    /// <summary>\n");
        sb.Append("    /// Puts the theme's Fluent palette in the slot of its base variant (Fluent accepts only Light and Dark),\n");
        sb.Append("    /// so stock Fluent controls follow the theme. Call before switching to the theme's variant.\n");
        sb.Append("    /// </summary>\n");
        sb.Append("    public static void ApplyFluentPalette(FluentTheme fluent, StoatTheme theme)\n    {\n");
        sb.Append("        ArgumentNullException.ThrowIfNull(fluent);\n        ArgumentNullException.ThrowIfNull(theme);\n");
        sb.Append("        fluent.Palettes[theme.IsDark ? ThemeVariant.Dark : ThemeVariant.Light] = CreateFluentPalette(theme);\n    }\n\n");

        sb.Append("    /// <summary>A new Fluent palette mapped from the theme's tokens.</summary>\n");
        sb.Append("    public static ColorPaletteResources CreateFluentPalette(StoatTheme theme)\n    {\n");
        sb.Append("        ArgumentNullException.ThrowIfNull(theme);\n");
        sb.Append("        return theme.Id switch\n        {\n");
        foreach (var t in set.Themes)
        {
            sb.Append(CultureInfo.InvariantCulture, $"            \"{EscapeCSharp(t.Id)}\" => new ColorPaletteResources\n            {{\n");
            foreach (var (slot, token) in FluentPalette)
            {
                sb.Append(CultureInfo.InvariantCulture, $"                {slot} = Color.Parse(\"{EscapeCSharp(resolved[t.Id][token])}\"),\n");
            }

            sb.Append("            },\n");
        }

        sb.Append("            _ => throw new ArgumentOutOfRangeException(nameof(theme), theme.Id, \"Unknown theme.\"),\n");
        sb.Append("        };\n    }\n}\n");
        return sb.ToString();
    }

    private static void ValidateOptions(EmitOptions options)
    {
        if (!DottedNameRegex().IsMatch(options.AssemblyName))
        {
            throw new InvalidDataException($"Invalid assembly name '{options.AssemblyName}'.");
        }

        if (!DottedNameRegex().IsMatch(options.Namespace))
        {
            throw new InvalidDataException($"Invalid namespace '{options.Namespace}'.");
        }

        if (!FolderPathRegex().IsMatch(options.OutputFolder) || options.OutputFolder.Contains("..", StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Invalid output folder '{options.OutputFolder}'.");
        }
    }

    private static void ValidateThemeId(string id)
    {
        if (!TokenIdRegex().IsMatch(id))
        {
            throw new InvalidDataException($"Invalid theme id '{id}'.");
        }
    }

    private static void ValidateStyleSelectorName(string name)
    {
        if (!TokenIdRegex().IsMatch(name))
        {
            throw new InvalidDataException($"Invalid type style name '{name}'.");
        }
    }

    private static string RequireIdentifier(string value, string what) =>
        IdentifierRegex().IsMatch(value) ? value : throw new InvalidDataException($"Invalid identifier generated for {what}: '{value}'.");

    private static StringBuilder Begin(string rootElement)
    {
        var sb = new StringBuilder();
        sb.Append("<!-- ").Append(Header).Append(" -->\n");
        sb.Append(CultureInfo.InvariantCulture, $"<{rootElement} xmlns=\"{AvaloniaNs}\" xmlns:x=\"{XamlNs}\">\n");
        return sb;
    }

    private static void AppendDouble(StringBuilder sb, string key, double value) =>
        sb.Append(CultureInfo.InvariantCulture, $"  <x:Double x:Key=\"{key}\">{Num(value)}</x:Double>\n");

    private static string Num(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

    private static string EscapeXml(string s) =>
        s.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal)
            .Replace("'", "&apos;", StringComparison.Ordinal);

    private static string EscapeCSharp(string s) =>
        s.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\t", "\\t", StringComparison.Ordinal);

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex IdentifierRegex();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*(?:\\.[A-Za-z_][A-Za-z0-9_]*)*$")]
    private static partial Regex DottedNameRegex();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_-]*$")]
    private static partial Regex TokenIdRegex();

    [GeneratedRegex("^[A-Za-z0-9._/-]+$")]
    private static partial Regex FolderPathRegex();
}
