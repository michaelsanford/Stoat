using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using Stoat.App.Themes;
using Stoat.Core.Settings;

namespace Stoat.App.Services;

/// <summary>
/// Owns the active theme. Applying a theme switches the UI at once and saves the
/// choice in the background; saves run in order on the thread pool, so the UI thread never waits on disk.
/// </summary>
public sealed partial class ThemeService : ObservableObject
{
    private readonly ISettingsStore _store;
    private readonly Action<StoatTheme> _applyTheme;
    private readonly Lock _saveLock = new();
    private Task _saves = Task.CompletedTask;
    private UserSettings _settings = UserSettings.Default;

    /// <param name="store">Where the choice is persisted.</param>
    /// <param name="applyTheme">Applies a theme to the UI, normally <see cref="StoatThemes.Apply"/>.</param>
    public ThemeService(ISettingsStore store, Action<StoatTheme> applyTheme)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(applyTheme);
        _store = store;
        _applyTheme = applyTheme;
        Current = StoatThemes.Default;
    }

    /// <summary>Every available theme, in token-file order.</summary>
    public static IReadOnlyList<StoatTheme> Themes => StoatThemes.All;

    /// <summary>The theme in use.</summary>
    [ObservableProperty]
    public partial StoatTheme Current { get; private set; }

    /// <summary>Applies previously saved settings without saving them again. Unknown ids fall back to the default.</summary>
    public void Initialize(UserSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
        var theme = StoatThemes.FindOrDefault(settings.ThemeId);
        Current = theme;
        _applyTheme(theme);
    }

    /// <summary>Loads saved settings off the UI thread, then applies them on the caller's context.</summary>
    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        var settings = await _store.LoadAsync(cancellationToken);
        Initialize(settings);
    }

    /// <summary>Switches to <paramref name="theme"/> and saves the choice in the background.</summary>
    public void Apply(StoatTheme theme)
    {
        ArgumentNullException.ThrowIfNull(theme);
        Current = theme;
        _applyTheme(theme);
        _settings = _settings with { ThemeId = theme.Id };
        Persist(_settings);
    }

    /// <summary>Switches to the next theme in token-file order.</summary>
    public void ApplyNext() => Apply(StoatThemes.Next(Current));

    /// <summary>Completes when every save requested so far has finished.</summary>
    public Task WhenSavedAsync()
    {
        lock (_saveLock)
        {
            return _saves;
        }
    }

    private void Persist(UserSettings settings)
    {
        lock (_saveLock)
        {
            _saves = _saves.ContinueWith(
                _ => SaveAsync(settings),
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default).Unwrap();
        }
    }

    private async Task SaveAsync(UserSettings settings)
    {
        try
        {
            await _store.SaveAsync(settings).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The theme still applies for this session; only persistence failed.
            Trace.TraceWarning("Could not save settings: {0}", ex.GetType().Name);
        }
    }
}
