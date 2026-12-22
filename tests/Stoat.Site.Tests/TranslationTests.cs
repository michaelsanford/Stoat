using System.Text.Json;
using System.Text.RegularExpressions;

namespace Stoat.Site.Tests;

/// <summary>
/// Each translation file must cover exactly the page's keys. A string for a data-i18n element uses {0}..{n-1}
/// once each, n being the element's child elements, because site.js moves those children back in by number.
/// </summary>
public sealed partial class TranslationTests
{
    public static TheoryData<string> Locales => [.. Site.Locales];

    /// <summary>Key to the number of placeholders its string must use.</summary>
    private static readonly Dictionary<string, int> Keys = ReadKeys();

    [Fact]
    public void SiteHasTheThreeTranslations() => Assert.Equal(["de", "fr-CA", "sv"], Site.Locales);

    [Theory]
    [MemberData(nameof(Locales))]
    public void CoversExactlyThePageKeys(string locale)
    {
        var strings = Load(locale);
        Assert.Empty(Keys.Keys.Except(strings.Keys).Order());
        Assert.Empty(strings.Keys.Except(Keys.Keys).Order());
    }

    [Theory]
    [MemberData(nameof(Locales))]
    public void UsesEachPlaceholderOnce(string locale)
    {
        foreach (var (key, value) in Load(locale).Where(s => Keys.ContainsKey(s.Key)))
        {
            var used = Placeholder().Matches(value).Select(m => int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)).Order();
            Assert.True(used.SequenceEqual(Enumerable.Range(0, Keys[key])), $"{locale} {key}: expected {{0}}..{{{Keys[key] - 1}}} once each");
        }
    }

    [Theory]
    [MemberData(nameof(Locales))]
    public void HasNoMarkupOrEmDashes(string locale)
    {
        foreach (var (key, value) in Load(locale))
        {
            Assert.False(string.IsNullOrWhiteSpace(value), $"{locale} {key} is empty");
            Assert.DoesNotContain('<', value);
            Assert.DoesNotContain('>', value);
            Assert.DoesNotContain('—', value);
        }
    }

    [Fact]
    public void EveryLanguageLinkHasItsFile()
    {
        var boot = Site.Read("boot.js");
        var site = Site.Read("site.js");
        foreach (var link in Site.Page.QuerySelectorAll(".langs a"))
        {
            var lang = link.GetAttribute("data-lang")!;
            var tag = link.GetAttribute("hreflang")!;
            Assert.Equal(tag, link.GetAttribute("lang"));
            Assert.Contains($"{lang}: \"{tag}\"", boot, StringComparison.Ordinal);
            if (lang != "en")
            {
                Assert.Contains(tag, Site.Locales);
                Assert.Contains($"file: \"{tag}.json\"", site, StringComparison.Ordinal);
            }
        }
    }

    private static Dictionary<string, int> ReadKeys()
    {
        var keys = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var el in Site.Page.QuerySelectorAll("[data-i18n]"))
        {
            keys.Add(el.GetAttribute("data-i18n")!, el.Children.Length);
        }

        foreach (var (el, spec) in Site.Page.QuerySelectorAll("[data-i18n-attr]")
                     .SelectMany(el => el.GetAttribute("data-i18n-attr")!.Split(';').Select(spec => (el, spec))))
        {
            var parts = spec.Split(':');
            Assert.True(el.HasAttribute(parts[0]), $"{parts[1]}: element has no {parts[0]} attribute");
            keys.Add(parts[1], 0);
        }

        return keys;
    }

    private static Dictionary<string, string> Load(string locale) =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(Site.Read(Path.Join("i18n", locale + ".json")))!;

    [Fact]
    public void ScriptsGuardAgainstPrototypePropertyLookups()
    {
        var boot = Site.Read("boot.js");
        var site = Site.Read("site.js");
        Assert.Contains("Object.create(null)", boot, StringComparison.Ordinal);
        Assert.Contains("Object.hasOwn(langs,", boot, StringComparison.Ordinal);
        Assert.Contains("Object.create(null)", site, StringComparison.Ordinal);
        Assert.Contains("Object.hasOwn(LANGS,", site, StringComparison.Ordinal);
        Assert.Contains("langReq", site, StringComparison.Ordinal);
    }

    [Fact]
    public void MonokaiThemeOverridesLinkColourForContrast()
    {
        var css = Site.Read("site.css");
        Assert.Contains("--link: var(--accent);", css, StringComparison.Ordinal);
    }

    [Fact]
    public void DownloadButtonHasVersionAndHiddenReleaseDate()
    {
        Assert.NotNull(Site.Page.QuerySelector("#dl-btn"));
        Assert.NotNull(Site.Page.QuerySelector("#dl-btn .dl-label #latest-version"));
        var dateWrap = Site.Page.QuerySelector("#latest-date-wrap");
        Assert.NotNull(dateWrap);
        Assert.True(dateWrap.HasAttribute("hidden"));
        var dateEl = dateWrap.QuerySelector("time#latest-date");
        Assert.NotNull(dateEl);

        var css = Site.Read("site.css");
        Assert.Contains(".dl-label", css, StringComparison.Ordinal);
        Assert.Contains("align-items: baseline", css, StringComparison.Ordinal);

        var site = Site.Read("site.js");
        Assert.Contains("published_at", site, StringComparison.Ordinal);
        Assert.Contains("publishedAt", site, StringComparison.Ordinal);
        Assert.Contains("getFullYear", site, StringComparison.Ordinal);
        Assert.Contains("latest-date", site, StringComparison.Ordinal);
    }

    [Fact]
    public void DocsContainNoFolioReferences()
    {
        Assert.DoesNotContain("folio", Site.Read("index.html"), StringComparison.OrdinalIgnoreCase);
        foreach (var locale in Site.Locales)
        {
            Assert.DoesNotContain("folio", Site.Read(Path.Join("i18n", locale + ".json")), StringComparison.OrdinalIgnoreCase);
        }
    }

    [GeneratedRegex(@"\{(\d+)\}")]
    private static partial Regex Placeholder();
}
