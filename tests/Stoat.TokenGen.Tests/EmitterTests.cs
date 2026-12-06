using System.Xml.Linq;

namespace Stoat.TokenGen.Tests;

public class EmitterTests
{
    private static readonly EmitOptions Options = new("Stoat.App", "Stoat.App.Themes", "Themes/Generated");

    private static IReadOnlyList<GeneratedFile> EmitSample() =>
        Emitter.Emit(TokenLoader.Load(TokenLoaderTests.Sample), Options);

    [Fact]
    public void Emits_one_dictionary_per_theme_plus_shared_files()
    {
        var names = EmitSample().Select(f => f.RelativePath).ToList();
        Assert.Equal(["DarkOne.axaml", "LightOne.axaml", "Tokens.axaml", "TypeStyles.axaml", "StoatThemes.g.cs"], names);
    }

    [Fact]
    public void Axaml_outputs_are_well_formed_xml()
    {
        foreach (var f in EmitSample().Where(f => f.RelativePath.EndsWith(".axaml", StringComparison.Ordinal)))
        {
            _ = XDocument.Parse(f.Content);
        }
    }

    [Fact]
    public void Theme_dictionary_has_colour_and_brush_for_every_token()
    {
        var dark = XDocument.Parse(EmitSample().Single(f => f.RelativePath == "DarkOne.axaml").Content);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var keys = dark.Root!.Elements().Select(e => (string)e.Attribute(x + "Key")!).ToHashSet();
        Assert.Contains("SurfaceCanvasColor", keys);
        Assert.Contains("SurfaceCanvasBrush", keys);
        Assert.Contains("EnvProdBrush", keys);
        Assert.Equal(28, keys.Count);
        Assert.Contains("Color=\"#333B78FF\"", dark.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Tokens_dictionary_exposes_dimensions_families_and_type()
    {
        var tokens = EmitSample().Single(f => f.RelativePath == "Tokens.axaml").Content;
        Assert.Contains("<x:Double x:Key=\"Space1\">4</x:Double>", tokens, StringComparison.Ordinal);
        Assert.Contains("<x:Double x:Key=\"BarH\">24</x:Double>", tokens, StringComparison.Ordinal);
        Assert.Contains("<CornerRadius x:Key=\"RadiusSm\">2</CornerRadius>", tokens, StringComparison.Ordinal);
        Assert.Contains("<FontFamily x:Key=\"FontMono\">JetBrains Mono</FontFamily>", tokens, StringComparison.Ordinal);
        Assert.Contains("<x:Double x:Key=\"CodeEditorLineHeight\">18.85</x:Double>", tokens, StringComparison.Ordinal);
        Assert.Contains("<x:Double x:Key=\"UiLabelLetterSpacing\">0.66</x:Double>", tokens, StringComparison.Ordinal);
    }

    [Fact]
    public void Type_styles_target_textblock_classes()
    {
        var styles = EmitSample().Single(f => f.RelativePath == "TypeStyles.axaml").Content;
        Assert.Contains("Selector=\"TextBlock.ui-label\"", styles, StringComparison.Ordinal);
        Assert.Contains("{StaticResource UiLabelFontSize}", styles, StringComparison.Ordinal);
    }

    [Fact]
    public void Themes_class_infers_base_variant_and_registers_palettes()
    {
        var code = EmitSample().Single(f => f.RelativePath == "StoatThemes.g.cs").Content;
        Assert.Contains("new ThemeVariant(\"dark-one\", ThemeVariant.Dark)", code, StringComparison.Ordinal);
        Assert.Contains("new ThemeVariant(\"light-one\", ThemeVariant.Light)", code, StringComparison.Ordinal);
        Assert.Contains("avares://Stoat.App/Themes/Generated/DarkOne.axaml", code, StringComparison.Ordinal);
        Assert.Contains("Accent = Color.Parse(\"#FF0037DA\")", code, StringComparison.Ordinal);
        Assert.Contains("public static StoatTheme Default => DarkOne;", code, StringComparison.Ordinal);
    }

    [Fact]
    public void Fluent_palettes_use_only_base_variant_slots()
    {
        // FluentTheme.Palettes throws for any key other than Light or Dark.
        var code = EmitSample().Single(f => f.RelativePath == "StoatThemes.g.cs").Content;
        Assert.DoesNotContain("fluent.Palettes[DarkOne.Variant]", code, StringComparison.Ordinal);
        Assert.DoesNotContain("fluent.Palettes[LightOne.Variant]", code, StringComparison.Ordinal);
        Assert.Contains("fluent.Palettes[theme.IsDark ? ThemeVariant.Dark : ThemeVariant.Light] = CreateFluentPalette(theme);", code, StringComparison.Ordinal);
        Assert.Contains("\"dark-one\" => new ColorPaletteResources", code, StringComparison.Ordinal);
        Assert.Contains("\"light-one\" => new ColorPaletteResources", code, StringComparison.Ordinal);
        Assert.Contains("ApplyFluentPalette(fluent, Default);", code, StringComparison.Ordinal);
    }

    [Fact]
    public void Output_is_deterministic()
    {
        var a = EmitSample().Select(f => f.Content);
        var b = EmitSample().Select(f => f.Content);
        Assert.Equal(a, b);
    }

    [Fact]
    public void Invalid_options_or_theme_ids_are_rejected()
    {
        var set = TokenLoader.Load(TokenLoaderTests.Sample);
        Assert.Throws<InvalidDataException>(() => Emitter.Emit(set, new EmitOptions("Bad Assembly", "Stoat.App", "Themes")));
        Assert.Throws<InvalidDataException>(() => Emitter.Emit(set, new EmitOptions("Stoat.App", "Bad Namespace", "Themes")));
        Assert.Throws<InvalidDataException>(() => Emitter.Emit(set, new EmitOptions("Stoat.App", "Stoat.Themes", "../escape")));

        var badThemeJson = TokenLoaderTests.Sample.Replace("\"id\": \"dark-one\"", "\"id\": \"bad id!\"", StringComparison.Ordinal);
        var badSet = TokenLoader.Load(badThemeJson.Replace("\"dark-one\":", "\"bad id!\":", StringComparison.Ordinal));
        Assert.Throws<InvalidDataException>(() => Emitter.Emit(badSet, Options));
    }

    [Fact]
    public void Quotes_and_xml_characters_are_escaped_in_generated_files()
    {
        var quoted = TokenLoaderTests.Sample.Replace("\"name\": \"Dark One\"", "\"name\": \"Dark\\\"<One>\"", StringComparison.Ordinal);
        var set = TokenLoader.Load(quoted);
        var code = Emitter.Emit(set, Options).Single(f => f.RelativePath == "StoatThemes.g.cs").Content;
        Assert.Contains("\"Dark\\\"<One>\"", code, StringComparison.Ordinal);
    }
}
