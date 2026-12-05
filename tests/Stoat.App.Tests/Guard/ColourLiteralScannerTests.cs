namespace Stoat.App.Tests.Guard;

public sealed class ColourLiteralScannerTests
{
    [Theory]
    [InlineData("var c = \"#fff\";")]
    [InlineData("var c = \"#FFFA\";")]
    [InlineData("var c = \"#0c0c0c\";")]
    [InlineData("var c = \"#FF0C0C0C\";")]
    [InlineData("var c = $\"#{x}\" + \"#abc\";")]
    [InlineData("var c = @\"bg: #123456\";")]
    [InlineData("var c = \"\"\"\n  #a1b2c3\n  \"\"\";")]
    [InlineData("var c = Color.Parse(x);")]
    [InlineData("var c = Color.FromRgb(1, 2, 3);")]
    [InlineData("var c = Color.FromArgb(1, 2, 3, 4);")]
    [InlineData("var c = Color.FromUInt32(0xff000000);")]
    [InlineData("var c = new Color(255, 0, 0, 0);")]
    [InlineData("var c = Colors.Red;")]
    [InlineData("var b = Brushes.Transparent;")]
    public void CSharp_colour_literals_are_found(string source)
    {
        Assert.NotEmpty(ColourLiteralScanner.ScanCSharp(source));
    }

    [Theory]
    [InlineData("#region Layout\n#endregion")]
    [InlineData("#if DEBUG\n#else\n#endif")]
    [InlineData("#nullable enable\n#pragma warning disable CA1000")]
    [InlineData("// see issue #123 and #abcdef")]
    [InlineData("/* #fff */ var x = 1;")]
    [InlineData("var uri = \"avares://Stoat.App/Assets/Fonts#JetBrains Mono\";")]
    [InlineData("var uri = \"avares://Stoat.App/Assets/Fonts#Face\";")]
    [InlineData("var key = \"SurfaceCanvasBrush\"; var c = '#';")]
    [InlineData("var s = \"#abcdefgh\";")]
    [InlineData("var s = \"#12\";")]
    [InlineData("var s = \"&#123;\";")]
    [InlineData("var name = nameof(ColorPaletteResources); var p = MyColors.Count;")]
    public void CSharp_non_colours_are_ignored(string source)
    {
        Assert.Empty(ColourLiteralScanner.ScanCSharp(source));
    }

    [Theory]
    [InlineData("<Border Background=\"#fff\" />")]
    [InlineData("<Border Background=\"#FF0C0C0C\" />")]
    [InlineData("<SolidColorBrush Color=\"#0c0c0c\" />")]
    [InlineData("<Color x:Key=\"X\">#abc</Color>")]
    [InlineData("<Border BorderBrush=\"Red\" />")]
    [InlineData("<Ellipse Fill=\"cornflowerblue\" />")]
    [InlineData("<Setter Property=\"Foreground\" Value=\"White\" />")]
    [InlineData("<LinearGradientBrush><GradientStop Color=\"Black\" /></LinearGradientBrush>")]
    public void Xaml_colour_literals_are_found(string source)
    {
        Assert.NotEmpty(ColourLiteralScanner.ScanXaml(source));
    }

    [Theory]
    [InlineData("<Window xmlns=\"https://github.com/avaloniaui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" />")]
    [InlineData("<Window xmlns:local=\"clr-namespace:Foo#abc;assembly=Bar\" />")]
    [InlineData("<!-- Background=\"#fff\" -->")]
    [InlineData("<FontFamily x:Key=\"FontMono\">avares://Stoat.App/Assets/Fonts#JetBrains Mono</FontFamily>")]
    [InlineData("<TextBlock FontFamily=\"avares://Stoat.App/Assets/Fonts#Face\" />")]
    [InlineData("<Border Background=\"{DynamicResource SurfaceCanvasBrush}\" />")]
    [InlineData("<Border Background=\"Transparent\" />")]
    [InlineData("<TextBlock Text=\"Red\" />")]
    [InlineData("<TextBlock Text=\"Issue &#123;\" />")]
    [InlineData("<Setter Property=\"Text\" Value=\"Black\" />")]
    public void Xaml_non_colours_are_ignored(string source)
    {
        Assert.Empty(ColourLiteralScanner.ScanXaml(source));
    }

    [Fact]
    public void Findings_report_the_line()
    {
        var finding = Assert.Single(ColourLiteralScanner.ScanXaml("<A>\n\n<Border Background=\"#123\" />\n</A>"));
        Assert.Equal(3, finding.Line);
    }
}
