namespace Stoat.TokenGen.Tests;

public class ValuesTests
{
    [Theory]
    [InlineData("#0c0c0c", "#FF0C0C0C")]
    [InlineData("#3b78ff33", "#333B78FF")]
    [InlineData("#fff", "#FFFFFFFF")]
    [InlineData("#f008", "#88FF0000")]
    [InlineData("rgba(0, 0, 0, 0.55)", "#8C000000")]
    [InlineData("rgba(12, 12, 12, 0.32)", "#520C0C0C")]
    [InlineData("rgb(255, 0, 128)", "#FFFF0080")]
    [InlineData("rgba(0,0,0,50%)", "#80000000")]
    public void ToArgbHex_converts_css_colours(string css, string expected) =>
        Assert.Equal(expected, Values.ToArgbHex(css));

    [Theory]
    [InlineData("#12345")]
    [InlineData("#ggg")]
    [InlineData("rgba(0,0,0,2)")]
    [InlineData("rgb(300,0,0)")]
    [InlineData("blue")]
    public void ToArgbHex_rejects_invalid(string css) =>
        Assert.Throws<FormatException>(() => Values.ToArgbHex(css));

    [Theory]
    [InlineData("{status-error}", "status-error")]
    [InlineData(" { env } ", "env")]
    [InlineData("#ffffff", null)]
    [InlineData("{}", null)]
    public void AliasTarget_detects_references(string raw, string? expected) =>
        Assert.Equal(expected, Values.AliasTarget(raw));

    [Fact]
    public void Line_height_multiplier_resolves_against_font_size() =>
        Assert.Equal(18.85, Values.ResolveLineHeight("1.45", 13, isBareNumber: true));

    [Fact]
    public void Line_height_px_is_absolute() =>
        Assert.Equal(18, Values.ResolveLineHeight("18px", 13, isBareNumber: false));

    [Theory]
    [InlineData("0.06em", 11, 0.66)]
    [InlineData("1px", 11, 1)]
    [InlineData(null, 11, 0)]
    public void Letter_spacing_resolves_to_px(string? value, double size, double expected) =>
        Assert.Equal(expected, Values.ResolveLetterSpacing(value, size));

    [Fact]
    public void Font_stack_drops_css_generics_and_maps_embedded_fonts()
    {
        var embedded = new Dictionary<string, string> { ["JetBrains Mono"] = "avares://A/Fonts#JetBrains Mono" };
        var result = Values.ToFontFamily("\"JetBrains Mono\", \"Cascadia Code\", -apple-system, Menlo, monospace", embedded);
        Assert.Equal("avares://A/Fonts#JetBrains Mono, Cascadia Code, Menlo", result);
    }

    [Theory]
    [InlineData("surface-canvas", "SurfaceCanvas")]
    [InlineData("space-1", "Space1")]
    [InlineData("one-half-dark", "OneHalfDark")]
    [InlineData("bar-h", "BarH")]
    public void ToPascal_converts_kebab(string input, string expected) =>
        Assert.Equal(expected, Values.ToPascal(input));

    [Fact]
    public void Luminance_separates_dark_and_light()
    {
        Assert.True(Values.RelativeLuminance("#FF0C0C0C") < 0.01);
        Assert.True(Values.RelativeLuminance("#FFFAFAFA") > 0.9);
    }
}
