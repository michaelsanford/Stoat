using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Stoat.App.Input;
using static Stoat.App.Tests.UiTestHelpers;

namespace Stoat.App.Tests;

public sealed class ResourceTests
{
    [AvaloniaTheory]
    [InlineData("FontMono")]
    [InlineData("CodeEditorFontFamily")]
    [InlineData("CodeGridFontFamily")]
    public void Mono_font_resolves_to_bundled_jetbrains_mono(string key)
    {
        var family = Assert.IsType<FontFamily>(CurrentApp.FindResource(key));

        Assert.True(FontManager.Current.TryGetGlyphTypeface(new Typeface(family), out var glyphs));
        Assert.Equal("JetBrains Mono", glyphs.FamilyName);
    }

    [AvaloniaTheory]
    [InlineData(FontWeight.Normal, FontStyle.Normal)]
    [InlineData(FontWeight.SemiBold, FontStyle.Normal)]
    [InlineData(FontWeight.Bold, FontStyle.Normal)]
    [InlineData(FontWeight.Normal, FontStyle.Italic)]
    public void Bundled_faces_cover_the_weights_in_use(FontWeight weight, FontStyle style)
    {
        var family = Assert.IsType<FontFamily>(CurrentApp.FindResource("FontMono"));

        Assert.True(FontManager.Current.TryGetGlyphTypeface(new Typeface(family, style, weight), out var glyphs));
        // Non-regular static faces carry legacy family names such as "JetBrains Mono SemiBold".
        Assert.StartsWith("JetBrains Mono", glyphs.FamilyName, StringComparison.Ordinal);
        Assert.Equal(weight, glyphs.Weight);
        Assert.Equal(style, glyphs.Style);
        Assert.Equal(FontSimulations.None, glyphs.FontSimulations);
    }

    [AvaloniaFact]
    public void Every_icon_geometry_parses_and_fits_the_16px_grid()
    {
        var dict = (ResourceDictionary)Avalonia.Markup.Xaml.AvaloniaXamlLoader.Load(
            new Uri("avares://Stoat.App/Controls/Icons.axaml"));
        Assert.NotEmpty(dict.Keys);
        foreach (var key in dict.Keys.Cast<string>())
        {
            Assert.StartsWith("Icon", key, StringComparison.Ordinal);
            var geometry = Assert.IsType<StreamGeometry>(dict[key]);
            var bounds = geometry.Bounds;
            Assert.True(bounds.Width > 0 || bounds.Height > 0, $"{key} is empty");
            Assert.True(bounds.X >= 0 && bounds.Y >= 0 && bounds.Right <= 16 && bounds.Bottom <= 16, $"{key} leaves the grid: {bounds}");
        }
    }

    [Theory]
    [InlineData(false, "K", "Ctrl+K")]
    [InlineData(true, "K", "Cmd+K")]
    [InlineData(false, "Shift+E", "Ctrl+Shift+E")]
    [InlineData(true, "Enter", "Cmd+Enter")]
    public void Key_caps_use_the_platform_command_modifier(bool isMacOS, string keys, string expected)
    {
        Assert.Equal(expected, KeyCaps.Command(keys, isMacOS));
    }
}
