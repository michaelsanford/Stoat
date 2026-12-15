using System.Text.Json.Serialization;

namespace Stoat.Core.Settings;

/// <summary>
/// Per-user preferences. Holds no credentials, tokens or SQL. Every field has a default, so a file written by an older
/// version (or edited by hand) still loads; out-of-range values are clamped by the <c>Effective</c> properties.
/// </summary>
/// <param name="ThemeId">The token theme id, for example "campbell". Null means the default theme.</param>
/// <param name="HiddenProfiles">AWS profile names left out of the profile list. Null or empty hides none.</param>
/// <param name="CodeFontFamily">The font family for SQL and results. Null means the bundled font from the design tokens.</param>
/// <param name="CodeFontSize">The SQL editor's font size in points (the results grid follows it). Null means the token size.</param>
/// <param name="ResultsPageSize">Rows per results page for new result sets. Null means <see cref="DefaultPageSize"/>.</param>
/// <param name="AutoRetryConflicts">Re-run a statement that failed with an optimistic-concurrency conflict (40001) when that is safe.</param>
/// <param name="AutoRetryAttempts">How many automatic retries at most. Null means <see cref="DefaultRetryAttempts"/>.</param>
/// <param name="SaveHistory">Keep each connection's query history on disk. Off keeps it for this session only.</param>
/// <param name="SaveProdHistory">Also keep history on disk for PROD connections. Off by default: PROD statements can hold sensitive values.</param>
public sealed record UserSettings(
    string? ThemeId = null,
    IReadOnlyList<string>? HiddenProfiles = null,
    string? CodeFontFamily = null,
    double? CodeFontSize = null,
    int? ResultsPageSize = null,
    bool AutoRetryConflicts = false,
    int? AutoRetryAttempts = null,
    bool SaveHistory = true,
    bool SaveProdHistory = false)
{
    public const double MinCodeFontSize = 10;

    public const double MaxCodeFontSize = 24;

    public const int DefaultPageSize = 100;

    public const int DefaultRetryAttempts = 3;

    public const int MaxRetryAttempts = 5;

    /// <summary>The page sizes the results grid offers.</summary>
    public static IReadOnlyList<int> PageSizes { get; } = [25, 50, 100, 500];

    /// <summary>Settings used when nothing has been saved or the file cannot be read.</summary>
    public static UserSettings Default { get; } = new();

    /// <summary>The font family to use, or null for the bundled font. Blank names count as null.</summary>
    [JsonIgnore]
    public string? EffectiveCodeFontFamily => string.IsNullOrWhiteSpace(CodeFontFamily) ? null : CodeFontFamily.Trim();

    /// <summary>The font size clamped to <see cref="MinCodeFontSize"/>..<see cref="MaxCodeFontSize"/>, or null for the token size.</summary>
    [JsonIgnore]
    public double? EffectiveCodeFontSize => CodeFontSize is { } size && double.IsFinite(size)
        ? Math.Clamp(Math.Round(size), MinCodeFontSize, MaxCodeFontSize)
        : null;

    /// <summary>One of <see cref="PageSizes"/>; anything else falls back to <see cref="DefaultPageSize"/>.</summary>
    [JsonIgnore]
    public int EffectivePageSize => ResultsPageSize is { } size && PageSizes.Contains(size) ? size : DefaultPageSize;

    /// <summary>Automatic retries allowed: 0 when off, otherwise 1..<see cref="MaxRetryAttempts"/>.</summary>
    [JsonIgnore]
    public int EffectiveRetryAttempts => AutoRetryConflicts
        ? Math.Clamp(AutoRetryAttempts ?? DefaultRetryAttempts, 1, MaxRetryAttempts)
        : 0;

    /// <summary>Whether runs on a connection in <paramref name="isProd"/> environment are written to the history file.</summary>
    public bool PersistsHistory(bool isProd) => SaveHistory && (!isProd || SaveProdHistory);
}
