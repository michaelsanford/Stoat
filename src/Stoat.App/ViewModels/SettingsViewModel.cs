using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stoat.App.Input;
using Stoat.App.Services;
using Stoat.App.Themes;
using Stoat.Core.Settings;

namespace Stoat.App.ViewModels;

/// <summary>A code font choice. <see cref="Family"/> null is the bundled font from the design tokens.</summary>
public sealed record FontOption(string? Family, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// The Settings dialog: theme, code font and size, default results page size, and automatic retry of
/// optimistic-concurrency conflicts. Every change applies at once and is saved through
/// <see cref="SettingsService.Update"/> (the theme through <see cref="ThemeService"/>, which does the same).
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly SettingsService _settings;
    private readonly ThemeService _themes;
    private readonly CodeFontService _fonts;
    private readonly IUiDispatcher _ui;
    private volatile bool _disposed;

    public SettingsViewModel(SettingsService settings, ThemeService themes, CodeFontService fonts, IUiDispatcher ui)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(themes);
        ArgumentNullException.ThrowIfNull(fonts);
        ArgumentNullException.ThrowIfNull(ui);
        _settings = settings;
        _themes = themes;
        _fonts = fonts;
        _ui = ui;

        var current = settings.Current;
        Fonts.Add(Bundled);
        if (current.EffectiveCodeFontFamily is { } custom)
        {
            Fonts.Add(new FontOption(custom, custom));
        }

        _themes.PropertyChanged += OnThemesChanged;
        FontsLoaded = LoadFontsAsync();
    }

    /// <summary>Ctrl+, or Cmd+, opens Settings.</summary>
    public static string OpenKeys { get; } = KeyCaps.Command(",");

    public static FontOption Bundled { get; } = new(null, CodeFontService.BundledFamily + " (bundled)");

    public static IReadOnlyList<StoatTheme> Themes => ThemeService.Themes;

    /// <summary>The bundled font, then the installed monospaced fonts once listed.</summary>
    public ObservableCollection<FontOption> Fonts { get; } = [];

    public static IReadOnlyList<int> FontSizes { get; } =
        [.. Enumerable.Range((int)UserSettings.MinCodeFontSize, (int)(UserSettings.MaxCodeFontSize - UserSettings.MinCodeFontSize) + 1)];

    public static IReadOnlyList<int> PageSizes => UserSettings.PageSizes;

    public static IReadOnlyList<int> RetryAttemptOptions { get; } = [.. Enumerable.Range(1, UserSettings.MaxRetryAttempts)];

    /// <summary>Completes when the installed fonts have been listed, for tests.</summary>
    public Task FontsLoaded { get; }

    public StoatTheme SelectedTheme
    {
        get => _themes.Current;
        set
        {
            if (value is not null && value.Id != _themes.Current.Id)
            {
                _themes.Apply(value);
            }
        }
    }

    public FontOption SelectedFont
    {
        get => _settings.Current.EffectiveCodeFontFamily is { } family
            ? Fonts.FirstOrDefault(f => string.Equals(f.Family, family, StringComparison.OrdinalIgnoreCase)) ?? new FontOption(family, family)
            : Bundled;
        set
        {
            if (value is null)
            {
                return;
            }

            Change(s => s with { CodeFontFamily = value.Family });
        }
    }

    /// <summary>The editor's size in points; the results grid follows it.</summary>
    public int SelectedFontSize
    {
        get => (int)Math.Round(_settings.Current.EffectiveCodeFontSize ?? _fonts.TokenSize);
        set
        {
            if (!FontSizes.Contains(value))
            {
                return;
            }

            // The token size is stored as "default", so a later token change still applies.
            Change(s => s with { CodeFontSize = Math.Abs(value - _fonts.TokenSize) < 0.01 ? null : value });
        }
    }

    public int SelectedPageSize
    {
        get => _settings.Current.EffectivePageSize;
        set
        {
            if (PageSizes.Contains(value))
            {
                Change(s => s with { ResultsPageSize = value });
            }
        }
    }

    public bool AutoRetry
    {
        get => _settings.Current.AutoRetryConflicts;
        set => Change(s => s with { AutoRetryConflicts = value });
    }

    public int RetryAttempts
    {
        get => Math.Clamp(_settings.Current.AutoRetryAttempts ?? UserSettings.DefaultRetryAttempts, 1, UserSettings.MaxRetryAttempts);
        set
        {
            if (RetryAttemptOptions.Contains(value))
            {
                Change(s => s with { AutoRetryAttempts = value });
            }
        }
    }

    public bool SaveHistory
    {
        get => _settings.Current.SaveHistory;
        set => Change(s => s with { SaveHistory = value });
    }

    public bool SaveProdHistory
    {
        get => _settings.Current.SaveProdHistory;
        set => Change(s => s with { SaveProdHistory = value });
    }

    /// <summary>Raised when the dialog should close.</summary>
    public event EventHandler? Closed;

    [RelayCommand]
    public void Close() => Closed?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        _disposed = true;
        _themes.PropertyChanged -= OnThemesChanged;
    }

    private void Change(Func<UserSettings, UserSettings> change)
    {
        _settings.Update(change);

        // Every property reads from the settings, so one notification keeps them all in step.
        OnPropertyChanged(string.Empty);
    }

    private async Task LoadFontsAsync()
    {
        var installed = await _fonts.GetMonospacedFamiliesAsync().ConfigureAwait(false);
        var done = new TaskCompletionSource();
        _ui.Post(() =>
        {
            try
            {
                if (_disposed)
                {
                    return;
                }

                var selected = SelectedFont;
                foreach (var name in installed)
                {
                    if (Fonts.Any(f => string.Equals(f.Family, name, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    Fonts.Add(new FontOption(name, name));
                }

                if (selected.Family is not null && Fonts.Count > 2)
                {
                    // Keep the list sorted after the bundled font, the saved choice included.
                    var sorted = Fonts.Skip(1).OrderBy(f => f.Label, StringComparer.OrdinalIgnoreCase).ToList();
                    for (var i = 0; i < sorted.Count; i++)
                    {
                        var at = Fonts.IndexOf(sorted[i]);
                        if (at != i + 1)
                        {
                            Fonts.Move(at, i + 1);
                        }
                    }
                }

                OnPropertyChanged(nameof(SelectedFont));
            }
            finally
            {
                done.TrySetResult();
            }
        });
        await done.Task.ConfigureAwait(false);
    }

    private void OnThemesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ThemeService.Current))
        {
            OnPropertyChanged(nameof(SelectedTheme));
        }
    }
}
