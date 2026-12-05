namespace Stoat.App.Tests.Guard;

/// <summary>No colour in UI code may bypass the generated token resources.</summary>
public sealed class ColourLiteralGuardTests
{
    private static readonly string GeneratedDir =
        Path.Combine(RepoPaths.Root, "src", "Stoat.App", "Themes", "Generated") + Path.DirectorySeparatorChar;

    public static TheoryData<string> SourceFiles()
    {
        var src = Path.Combine(RepoPaths.Root, "src");
        var data = new TheoryData<string>();
        foreach (var file in Directory.EnumerateFiles(src, "*.*", SearchOption.AllDirectories)
                     .Where(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".axaml", StringComparison.OrdinalIgnoreCase))
                     .Where(f => !f.StartsWith(GeneratedDir, StringComparison.OrdinalIgnoreCase))
                     .Where(f => !IsBuildOutput(f))
                     .Order(StringComparer.Ordinal))
        {
            data.Add(Path.GetRelativePath(RepoPaths.Root, file).Replace('\\', '/'));
        }

        return data;
    }

    [Fact]
    public void Scan_covers_ui_sources()
    {
        var files = SourceFiles().Select(row => row.Data).ToList();
        Assert.Contains("src/Stoat.App/Views/MainWindow.axaml", files);
        Assert.Contains("src/Stoat.App/App.axaml.cs", files);
        Assert.DoesNotContain(files, f => f.Contains("/Themes/Generated/", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(SourceFiles))]
    public void File_has_no_colour_literals(string relativePath)
    {
        var path = Path.Combine(RepoPaths.Root, relativePath);
        var text = File.ReadAllText(path);
        var findings = relativePath.EndsWith(".axaml", StringComparison.OrdinalIgnoreCase)
            ? ColourLiteralScanner.ScanXaml(text)
            : ColourLiteralScanner.ScanCSharp(text);

        Assert.True(
            findings.Count == 0,
            $"{relativePath} hard-codes colours; use the generated token resources instead:\n"
            + string.Join('\n', findings.Select(f => $"  line {f.Line}: {f.Text} ({f.Rule})")));
    }

    private static bool IsBuildOutput(string path)
    {
        var sep = Path.DirectorySeparatorChar;
        return path.Contains($"{sep}bin{sep}", StringComparison.OrdinalIgnoreCase)
            || path.Contains($"{sep}obj{sep}", StringComparison.OrdinalIgnoreCase);
    }
}
