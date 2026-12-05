namespace Stoat.Core.Settings;

/// <summary>Per-user preferences. Holds no credentials, tokens or SQL.</summary>
/// <param name="ThemeId">The token theme id, for example "campbell". Null means the default theme.</param>
/// <param name="HiddenProfiles">AWS profile names left out of the profile list. Null or empty hides none.</param>
public sealed record UserSettings(string? ThemeId = null, IReadOnlyList<string>? HiddenProfiles = null)
{
    /// <summary>Settings used when nothing has been saved or the file cannot be read.</summary>
    public static UserSettings Default { get; } = new();
}
