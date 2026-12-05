using Avalonia;
using Avalonia.Themes.Fluent;

namespace Stoat.App.Themes;

/// <summary>Lookups over the generated theme list. Contains no per-theme code.</summary>
public static partial class StoatThemes
{
    /// <summary>Makes <paramref name="theme"/> the application's active theme, Fluent palette included.</summary>
    public static void Apply(Application application, StoatTheme theme)
    {
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(theme);
        if (application.Styles.OfType<FluentTheme>().FirstOrDefault() is { } fluent)
        {
            ApplyFluentPalette(fluent, theme);
        }

        application.RequestedThemeVariant = theme.Variant;
    }

    /// <summary>Finds a theme by its token id, ignoring case; null when unknown.</summary>
    public static StoatTheme? Find(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : All.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>The theme for an id, or <see cref="Default"/> when the id is missing or unknown.</summary>
    public static StoatTheme FindOrDefault(string? id) => Find(id) ?? Default;

    /// <summary>The theme after <paramref name="theme"/> in token-file order, wrapping round.</summary>
    public static StoatTheme Next(StoatTheme theme)
    {
        ArgumentNullException.ThrowIfNull(theme);
        var index = -1;
        for (var i = 0; i < All.Count; i++)
        {
            if (All[i].Id == theme.Id)
            {
                index = i;
                break;
            }
        }

        return All[(index + 1) % All.Count];
    }
}
