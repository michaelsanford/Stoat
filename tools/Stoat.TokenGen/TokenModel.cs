namespace Stoat.TokenGen;

/// <summary>A theme declared in the token file.</summary>
public sealed record ThemeDef(string Id, string Name);

/// <summary>A colour token with one raw value per theme (hex, rgba() or a {alias}).</summary>
public sealed record ColorToken(string Name, IReadOnlyDictionary<string, string> Values);

/// <summary>A type style: px sizes resolved, line height in px, letter spacing in px.</summary>
public sealed record TypeStyle(
    string Name,
    string Family,
    double FontSize,
    double LineHeight,
    int FontWeight,
    double LetterSpacing);

/// <summary>A scalar token with a px value (spacing, radius, size).</summary>
public sealed record DimensionToken(string Name, double Pixels);

/// <summary>The whole token file in a form the emitters can consume directly.</summary>
public sealed record TokenSet(
    IReadOnlyList<ThemeDef> Themes,
    IReadOnlyList<ColorToken> Colors,
    IReadOnlyDictionary<string, string> Families,
    IReadOnlyList<TypeStyle> TypeStyles,
    IReadOnlyList<DimensionToken> Spacing,
    IReadOnlyList<DimensionToken> Radii,
    IReadOnlyList<DimensionToken> Sizes);
