using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Stoat.App.Themes;
using static Stoat.App.Tests.UiTestHelpers;

namespace Stoat.App.Tests;

/// <summary>
/// The contrast rules in design/BRAND.md, checked against the committed generated themes (design/ is not in the
/// repository, so CI has only Themes/Generated). Ratios follow WCAG 2.x relative luminance.
/// </summary>
public sealed class ContrastTests
{
    private const double Text = 4.5;
    private const double NonText = 3.0;

    private static readonly string[] Surfaces =
        ["SurfaceCanvasBrush", "SurfacePanelBrush", "SurfaceHoverBrush", "SurfaceElevatedBrush"];

    private static readonly string[] Syntax =
    [
        "SyntaxKeywordBrush", "SyntaxStringBrush", "SyntaxNumberBrush", "SyntaxFunctionBrush",
        "SyntaxIdentifierBrush", "SyntaxTypeBrush", "SyntaxCommentBrush", "SyntaxOperatorBrush",
    ];

    /// <summary>
    /// BRAND: "Known contrast exceptions, kept on purpose and flagged: Monokai syntax-keyword #f92672 (3.9:1) and
    /// syntax-comment #75715e (3.0:1) on its canvas are canonical." They must still clear the non-text 3:1 floor.
    /// </summary>
    private static readonly HashSet<(string Theme, string Key)> SyntaxExceptions =
    [
        ("monokai", "SyntaxKeywordBrush"),
        ("monokai", "SyntaxCommentBrush"),
    ];

    public static TheoryData<string> Themes() => [.. StoatThemes.All.Select(t => t.Id)];

    [AvaloniaTheory]
    [MemberData(nameof(Themes))]
    public void Text_tokens_meet_4_5_to_1_on_every_surface(string themeId)
    {
        var theme = Theme(themeId);
        foreach (var fg in new[] { "TextPrimaryBrush", "TextEmphasisBrush", "TextMutedBrush" })
        {
            foreach (var bg in Surfaces)
            {
                AssertContrast(theme, fg, bg, Text);
            }
        }
    }

    [AvaloniaTheory]
    [MemberData(nameof(Themes))]
    public void Interactive_and_focus_borders_meet_3_to_1_on_every_surface(string themeId)
    {
        var theme = Theme(themeId);
        foreach (var bg in Surfaces)
        {
            AssertContrast(theme, "BorderDefaultBrush", bg, NonText);
            AssertContrast(theme, "BorderFocusBrush", bg, NonText);
        }
    }

    [AvaloniaTheory]
    [MemberData(nameof(Themes))]
    public void Text_on_accent_and_danger_fills_meets_4_5_to_1(string themeId)
    {
        var theme = Theme(themeId);
        AssertContrast(theme, "OnAccentBrush", "AccentBrush", Text);
        AssertContrast(theme, "OnDangerBrush", "DangerBrush", Text);
    }

    [AvaloniaTheory]
    [MemberData(nameof(Themes))]
    public void Syntax_tokens_meet_4_5_to_1_on_canvas_except_the_flagged_monokai_pair(string themeId)
    {
        var theme = Theme(themeId);
        foreach (var key in Syntax)
        {
            AssertContrast(theme, key, "SurfaceCanvasBrush", SyntaxExceptions.Contains((themeId, key)) ? NonText : Text);
        }
    }

    [AvaloniaTheory]
    [MemberData(nameof(Themes))]
    public void Text_tokens_meet_4_5_to_1_on_the_selection_tint(string themeId)
    {
        // BRAND: selected rows keep their text colour, so muted text (NULL, offsets, types) must stay readable too.
        // The selection token is translucent in some themes: composite it over the canvas and panel it sits on.
        var theme = Theme(themeId);
        var selection = TokenColour(theme, "SurfaceSelectionBrush");
        foreach (var bg in new[] { "SurfaceCanvasBrush", "SurfacePanelBrush" })
        {
            var composite = Over(selection, TokenColour(theme, bg));
            foreach (var fg in new[] { "TextPrimaryBrush", "TextEmphasisBrush", "TextMutedBrush" })
            {
                var ratio = Ratio(TokenColour(theme, fg), composite);
                Assert.True(ratio >= Text, $"{themeId}: {fg} on selection over {bg} is {ratio:F2}:1, needs {Text}:1");
            }
        }
    }

    [Theory]
    [InlineData(0xFF000000u, 0xFFFFFFFFu, 21.0)]
    [InlineData(0xFF777777u, 0xFFFFFFFFu, 4.48)]
    [InlineData(0xFFFFFFFFu, 0xFFFFFFFFu, 1.0)]
    public void Ratio_matches_the_wcag_reference_values(uint a, uint b, double expected)
    {
        Assert.Equal(expected, Ratio(Color.FromUInt32(a), Color.FromUInt32(b)), 2);
    }

    /// <summary>The WCAG 2.x contrast ratio of two opaque colours.</summary>
    internal static double Ratio(Color a, Color b)
    {
        var la = Luminance(a);
        var lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static double Luminance(Color c) =>
        (0.2126 * Channel(c.R)) + (0.7152 * Channel(c.G)) + (0.0722 * Channel(c.B));

    private static double Channel(byte value)
    {
        var s = value / 255.0;
        return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
    }

    private static Color Over(Color top, Color bottom)
    {
        var a = top.A / 255.0;
        return Color.FromRgb(Mix(top.R, bottom.R, a), Mix(top.G, bottom.G, a), Mix(top.B, bottom.B, a));
    }

    private static byte Mix(byte top, byte bottom, double alpha) => (byte)Math.Round((top * alpha) + (bottom * (1 - alpha)));

    private static StoatTheme Theme(string id) => StoatThemes.All.Single(t => t.Id == id);

    private static void AssertContrast(StoatTheme theme, string fg, string bg, double minimum)
    {
        var background = TokenColour(theme, bg);
        Assert.Equal(255, background.A);
        var ratio = Ratio(TokenColour(theme, fg), background);
        Assert.True(ratio >= minimum, $"{theme.Id}: {fg} on {bg} is {ratio:F2}:1, needs {minimum}:1");
    }
}
