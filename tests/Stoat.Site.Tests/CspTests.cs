using System.Text.RegularExpressions;

namespace Stoat.Site.Tests;

/// <summary>
/// The page's CSP allows only same-origin scripts and styles and enforces Trusted Types. These checks keep the
/// page within it: no inline script or style, no handler attributes, no HTML sinks in the scripts.
/// </summary>
public sealed partial class CspTests
{
    private static string Csp =>
        Site.Page.QuerySelector("meta[http-equiv='Content-Security-Policy']")?.GetAttribute("content")
        ?? throw new InvalidOperationException("No CSP meta element.");

    [Fact]
    public void PolicyIsStrict()
    {
        Assert.Contains("default-src 'none'", Csp, StringComparison.Ordinal);
        Assert.Contains("script-src 'self'", Csp, StringComparison.Ordinal);
        Assert.Contains("style-src 'self'", Csp, StringComparison.Ordinal);
        Assert.Contains("require-trusted-types-for 'script'", Csp, StringComparison.Ordinal);
        Assert.DoesNotContain("unsafe-", Csp, StringComparison.Ordinal);
    }

    [Fact]
    public void PolicyComesBeforeAnyResource()
    {
        var head = Site.Page.Head!.Children.ToList();
        var csp = head.FindIndex(e => e.GetAttribute("http-equiv") == "Content-Security-Policy");
        var firstResource = head.FindIndex(e => e.LocalName is "script" or "style" or "link");
        Assert.InRange(csp, 0, firstResource - 1);
    }

    [Fact]
    public void NoInlineScriptOrStyle()
    {
        Assert.Empty(Site.Page.QuerySelectorAll("style"));
        Assert.All(Site.Page.QuerySelectorAll("script"), s => Assert.False(string.IsNullOrEmpty(s.GetAttribute("src")), "inline <script>"));
        Assert.All(Site.Page.QuerySelectorAll("script"), s => Assert.DoesNotContain("//", s.GetAttribute("src")!, StringComparison.Ordinal));
        Assert.Empty(Site.Page.QuerySelectorAll("[style]").Select(e => e.LocalName));
    }

    [Fact]
    public void NoHandlerAttributes()
    {
        var handlers = Site.Page.All.SelectMany(e => e.Attributes)
            .Where(a => a.Name.StartsWith("on", StringComparison.OrdinalIgnoreCase))
            .Select(a => a.Name);
        Assert.Empty(handlers);
    }

    [Theory]
    [InlineData("boot.js")]
    [InlineData("site.js")]
    public void ScriptsUseNoHtmlSinks(string file) => Assert.Empty(Sink().Matches(Site.Read(file)).Select(m => m.Value));

    [GeneratedRegex(@"innerHTML|outerHTML|insertAdjacentHTML|document\.write|\beval\s*\(|new\s+Function|setTimeout\s*\(\s*[""']")]
    private static partial Regex Sink();
}
