using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Stoat.Site.Tests;

/// <summary>The site's files, read from the repository's docs folder.</summary>
internal static class Site
{
    public static string Docs { get; } = Path.Combine(FindRoot(), "docs");

    public static IDocument Page { get; } = new HtmlParser().ParseDocument(File.ReadAllText(Path.Combine(Docs, "index.html")));

    /// <summary>Translation files by language tag (file name without extension).</summary>
    public static IEnumerable<string> Locales =>
        Directory.EnumerateFiles(Path.Combine(Docs, "i18n"), "*.json").Select(Path.GetFileNameWithoutExtension).Order()!;

    public static string Read(string relative) => File.ReadAllText(Path.Combine(Docs, relative));

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Stoat.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException($"Stoat.slnx not found above {AppContext.BaseDirectory}.");
    }
}
