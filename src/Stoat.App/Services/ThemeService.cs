using CommunityToolkit.Mvvm.ComponentModel;
using Stoat.App.Themes;
using Stoat.Core.Settings;

namespace Stoat.App.Services;

/// <summary>
/// Owns the active theme. Applying a theme switches the UI at once and saves the choice in the background through
/// <see cref="SettingsService"/>, so the UI thread never waits on disk.
/// </summary>
public sealed partial class ThemeService : ObservableObject
{
    private readonly SettingsService _settings;
    private readonly Action<StoatTheme> _applyTheme;

    /// <summary>Creates a theme service backed by a settings store.</summary>
    /// <param name="store">Where the choice is persisted.</param>
    /// <param name="applyTheme">Applies a theme to the UI, normally <see cref="StoatThemes.Apply"/>.</param>
    public ThemeService(ISettingsStore store, Action<StoatTheme> applyTheme)
        : this(new SettingsService(store), applyTheme)
    {
    }

    /// <summary>Creates a theme service backed by the shared <see cref="SettingsService"/>.</summary>
    /// <param name="settings">The shared settings, saved with every other preference.</param>
    /// <param name="applyTheme">Applies a theme to the UI, normally <see cref="StoatThemes.Apply"/>.</param>
    public ThemeService(SettingsService settings, Action<StoatTheme> applyTheme)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(applyTheme);
        _settings = settings;
        _applyTheme = applyTheme;
        Current = StoatThemes.Default;
    }

    /// <summary>Every available theme, in token-file order.</summary>
    public static IReadOnlyList<StoatTheme> Themes => StoatThemes.All;

    /// <summary>The theme in use.</summary>
    [ObservableProperty]
    public partial StoatTheme Current { get; private set; }

    /// <summary>
    /// Applies previously saved settings (all of them, through <see cref="SettingsService.Initialize"/>) without saving
    /// them again. Unknown theme ids fall back to the default.
    /// </summary>
    public void Initialize(UserSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings.Initialize(settings);
        var theme = StoatThemes.FindOrDefault(settings.ThemeId);
        Current = theme;
        _applyTheme(theme);
    }

    /// <summary>The saved settings could not be read: keep the default theme, and never save defaults over them.</summary>
    public void InitializeFailed() => _settings.MarkLoadFailed();

    /// <summary>Loads saved settings off the UI thread, then applies them on the caller's context.</summary>
    public async Task LoadAsync(CancellationToken cancellationToken = default) =>
        Initialize(await _settings.ReadAsync(cancellationToken));

    /// <summary>Switches to <paramref name="theme"/> and saves the choice in the background.</summary>
    public void Apply(StoatTheme theme)
    {
        ArgumentNullException.ThrowIfNull(theme);
        Current = theme;
        _applyTheme(theme);
        _settings.Update(s => s with { ThemeId = theme.Id });
    }

    /// <summary>
    /// Shows <paramref name="theme"/> without saving it, while the theme picker moves through the list. Follow with
    /// <see cref="Apply"/> to keep it, or preview the earlier theme again to go back.
    /// </summary>
    public void Preview(StoatTheme theme)
    {
        ArgumentNullException.ThrowIfNull(theme);
        if (theme == Current)
        {
            return;
        }

        Current = theme;
        _applyTheme(theme);
    }

    /// <summary>Switches to the next theme in token-file order.</summary>
    public void ApplyNext() => Apply(StoatThemes.Next(Current));

    /// <summary>Completes when every save requested so far has finished.</summary>
    public Task WhenSavedAsync() => _settings.WhenSavedAsync();
}
