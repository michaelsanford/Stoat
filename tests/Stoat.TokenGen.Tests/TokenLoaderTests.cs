namespace Stoat.TokenGen.Tests;

public class TokenLoaderTests
{
    internal const string Sample = """
    {
      "color": {
        "themes": [ { "id": "dark-one", "name": "Dark One" }, { "id": "light-one", "name": "Light One" } ],
        "tokens": [
          { "name": "surface-canvas", "value": { "dark-one": "#0c0c0c", "light-one": "#fafafa" } },
          { "name": "surface-panel", "value": { "dark-one": "#141414", "light-one": "#f3f3f3" } },
          { "name": "surface-hover", "value": { "dark-one": "#1c1c1c", "light-one": "#e9e9e9" } },
          { "name": "surface-elevated", "value": { "dark-one": "#1f1f1f", "light-one": "#ffffff" } },
          { "name": "surface-selection", "value": { "dark-one": "#3b78ff33", "light-one": "#0037da1f" } },
          { "name": "border-subtle", "value": { "dark-one": "#262626", "light-one": "#e3e3e3" } },
          { "name": "border-default", "value": { "dark-one": "#6e6e6e", "light-one": "#858585" } },
          { "name": "text-primary", "value": { "dark-one": "#cccccc", "light-one": "#262626" } },
          { "name": "text-emphasis", "value": { "dark-one": "#f2f2f2", "light-one": "#0c0c0c" } },
          { "name": "text-muted", "value": { "dark-one": "#8f8f8f", "light-one": "#636363" } },
          { "name": "accent", "value": { "dark-one": "#0037da", "light-one": "#0037da" } },
          { "name": "status-error", "value": { "dark-one": "#ea5a66", "light-one": "#c50f1f" } },
          { "name": "env-prod", "value": { "dark-one": "{status-error}", "light-one": "{status-error}" } },
          { "name": "scrim", "value": { "dark-one": "rgba(0, 0, 0, 0.55)", "light-one": "rgba(12, 12, 12, 0.32)" } }
        ]
      },
      "type": {
        "families": { "sans": "\"Segoe UI\", system-ui, sans-serif", "mono": "\"JetBrains Mono\", monospace" },
        "groups": [
          { "name": "Interface", "family": "sans", "styles": [
            { "name": "ui-label", "fontSize": "11px", "lineHeight": "14px", "fontWeight": 600, "letterSpacing": "0.06em" } ] },
          { "name": "Code", "family": "mono", "styles": [
            { "name": "code-editor", "fontSize": "13px", "lineHeight": 1.45, "fontWeight": 400 } ] }
        ]
      },
      "spacing": { "tokens": [ { "name": "space-1", "value": "4px" } ] },
      "radius": { "tokens": [ { "name": "radius-sm", "value": "2px" } ] },
      "size": { "tokens": [ { "name": "bar-h", "value": "24px" } ] }
    }
    """;

    [Fact]
    public void Loads_themes_colours_type_and_dimensions()
    {
        var set = TokenLoader.Load(Sample);
        Assert.Equal(["dark-one", "light-one"], set.Themes.Select(t => t.Id));
        Assert.Equal(14, set.Colors.Count);
        Assert.Equal("Segoe UI", set.Families["sans"]);

        var label = set.TypeStyles.Single(s => s.Name == "ui-label");
        Assert.Equal(11, label.FontSize);
        Assert.Equal(14, label.LineHeight);
        Assert.Equal(600, label.FontWeight);
        Assert.Equal(0.66, label.LetterSpacing);

        var editor = set.TypeStyles.Single(s => s.Name == "code-editor");
        Assert.Equal(18.85, editor.LineHeight);
        Assert.Equal("mono", editor.Family);

        Assert.Equal(4, set.Spacing.Single().Pixels);
        Assert.Equal(2, set.Radii.Single().Pixels);
        Assert.Equal(24, set.Sizes.Single().Pixels);
    }

    [Fact]
    public void Resolves_aliases_per_theme()
    {
        var set = TokenLoader.Load(Sample);
        Assert.Equal("#FFEA5A66", TokenLoader.ResolveColors(set, "dark-one")["env-prod"]);
        Assert.Equal("#FFC50F1F", TokenLoader.ResolveColors(set, "light-one")["env-prod"]);
        Assert.Equal("#8C000000", TokenLoader.ResolveColors(set, "dark-one")["scrim"]);
    }

    [Fact]
    public void Alias_cycle_fails()
    {
        var json = Sample.Replace("\"{status-error}\", \"light-one\"", "\"{env-prod}\", \"light-one\"", StringComparison.Ordinal);
        var set = TokenLoader.Load(json);
        var ex = Assert.Throws<InvalidDataException>(() => TokenLoader.ResolveColors(set, "dark-one"));
        Assert.Contains("cycle", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Unknown_alias_fails()
    {
        var set = TokenLoader.Load(Sample.Replace("{status-error}", "{nope}", StringComparison.Ordinal));
        Assert.Throws<InvalidDataException>(() => TokenLoader.ResolveColors(set, "dark-one"));
    }

    [Fact]
    public void Missing_theme_value_fails()
    {
        var set = TokenLoader.Load(Sample.Replace(", \"light-one\": \"#f3f3f3\"", string.Empty, StringComparison.Ordinal));
        var ex = Assert.Throws<InvalidDataException>(() => TokenLoader.ResolveColors(set, "light-one"));
        Assert.Contains("surface-panel", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Unknown_family_fails() =>
        Assert.Throws<InvalidDataException>(() => TokenLoader.Load(Sample.Replace("\"family\": \"mono\"", "\"family\": \"serif\"", StringComparison.Ordinal)));

    [Fact]
    public void Duplicate_theme_or_colour_fails()
    {
        var dupTheme = Sample.Replace("\"id\": \"light-one\"", "\"id\": \"dark-one\"", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => TokenLoader.Load(dupTheme));

        var dupColor = Sample.Replace("\"name\": \"surface-panel\"", "\"name\": \"surface-canvas\"", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => TokenLoader.Load(dupColor));
    }

    [Fact]
    public void Non_finite_dimension_fails()
    {
        var nan = Sample.Replace("\"4px\"", "\"NaNpx\"", StringComparison.Ordinal);
        Assert.Throws<FormatException>(() => TokenLoader.Load(nan));
    }
}
