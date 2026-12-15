using System.Text.RegularExpressions;

namespace Stoat.App.Tests.Guard;

/// <summary>No XAML may hard-code a font size; sizes come from the generated type tokens.</summary>
public sealed partial class FontSizeLiteralGuardTests
{
    private static readonly string GeneratedDir =
        Path.Join(RepoPaths.Root, "src", "Stoat.App", "Themes", "Generated") + Path.DirectorySeparatorChar;

    public static TheoryData<string> XamlFiles()
    {
        var data = new TheoryData<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Join(RepoPaths.Root, "src"), "*.axaml", SearchOption.AllDirectories)
                     .Where(f => !f.StartsWith(GeneratedDir, StringComparison.OrdinalIgnoreCase))
                     .Where(f => !IsBuildOutput(f))
                     .Order(StringComparer.Ordinal))
        {
            data.Add(Path.GetRelativePath(RepoPaths.Root, file).Replace('\\', '/'));
        }

        return data;
    }

    [Theory]
    [InlineData("<TextBlock FontSize=\"12\" />")]
    [InlineData("<Setter Property=\"FontSize\" Value=\"13\" />")]
    [InlineData("<Setter Property=\"FontSize\" Value=\"13.5\" />")]
    [InlineData("<TextBlock FontSize='11' />")]
    public void Numeric_font_sizes_are_found(string xaml) => Assert.NotEmpty(Scan(xaml));

    [Theory]
    [InlineData("<TextBlock FontSize=\"{StaticResource UiBodyFontSize}\" />")]
    [InlineData("<Setter Property=\"FontSize\" Value=\"{DynamicResource CodeEditorFontSize}\" />")]
    [InlineData("<!-- FontSize=\"12\" -->")]
    [InlineData("<TextBlock Tag=\"FontSize 12\" />")]
    public void Token_references_and_comments_are_ignored(string xaml) => Assert.Empty(Scan(xaml));

    [Fact]
    public void Scan_covers_ui_sources()
    {
        var files = XamlFiles().Select(row => row.Data).ToList();
        Assert.Contains("src/Stoat.App/Views/MainWindow.axaml", files);
        Assert.Contains("src/Stoat.App/Themes/Controls.axaml", files);
        Assert.DoesNotContain(files, f => f.Contains("/Themes/Generated/", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(XamlFiles))]
    public void File_has_no_numeric_font_sizes(string relativePath)
    {
        var findings = Scan(File.ReadAllText(Path.Join(RepoPaths.Root, relativePath)));
        Assert.True(
            findings.Count == 0,
            $"{relativePath} hard-codes font sizes; use the type token resources instead:\n"
            + string.Join('\n', findings.Select(f => $"  line {f.Line}: {f.Text}")));
    }

    private static List<(int Line, string Text)> Scan(string xaml)
    {
        var blanked = CommentPattern().Replace(xaml, m => Regex.Replace(m.Value, @"[^\r\n]", " "));
        var findings = new List<(int, string)>();
        foreach (Match m in LiteralPattern().Matches(blanked))
        {
            var line = 1 + blanked.AsSpan(0, m.Index).Count('\n');
            findings.Add((line, m.Value));
        }

        return findings;
    }

    private static bool IsBuildOutput(string path)
    {
        var sep = Path.DirectorySeparatorChar;
        return path.Contains($"{sep}bin{sep}", StringComparison.OrdinalIgnoreCase)
            || path.Contains($"{sep}obj{sep}", StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline, matchTimeoutMilliseconds: 500)]
    private static partial Regex CommentPattern();

    [GeneratedRegex(@"(?:\bFontSize\s*=\s*|Property\s*=\s*[""']FontSize[""']\s+Value\s*=\s*)[""']\s*\d[^""']*[""']", RegexOptions.None, matchTimeoutMilliseconds: 500)]
    private static partial Regex LiteralPattern();
}
