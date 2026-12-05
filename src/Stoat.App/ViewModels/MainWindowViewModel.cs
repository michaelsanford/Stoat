using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stoat.App.Input;
using Stoat.App.Services;

namespace Stoat.App.ViewModels;

/// <summary>State for the empty three-pane shell: placeholders until connections arrive in M1.</summary>
public sealed partial class MainWindowViewModel : ObservableObject
{
    public MainWindowViewModel(ThemeService themes)
    {
        ArgumentNullException.ThrowIfNull(themes);
        Themes = themes;
        Themes.PropertyChanged += OnThemesChanged;
    }

    public ThemeService Themes { get; }

    /// <summary>Name of the active theme, shown on the status bar button that cycles themes.</summary>
    public string ThemeName => Themes.Current.Name;

    public static string ProfileText => "No profile";

    public static string RegionText => "No region";

    public static string ClusterText => "Not connected";

    public static string TokenText => "No token";

    public static string CursorText => "Ln 1, Col 1";

    public static string RunKeys { get; } = KeyCaps.Command("Enter");

    public static string ExplainKeys { get; } = KeyCaps.Command("Shift+E");

    public static string CompleteKeys { get; } = KeyCaps.Control("Space");

    public static string PaletteKeys { get; } = KeyCaps.Command("K");

    public static string PaletteToolTip { get; } = $"Command palette ({PaletteKeys})";

    /// <summary>Selected tab in the results pane: 0 Results, 1 Messages, 2 Plan, 3 History.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsResultsTab), nameof(IsMessagesTab), nameof(IsPlanTab), nameof(IsHistoryTab))]
    public partial int ResultsTabIndex { get; set; }

    public bool IsResultsTab => ResultsTabIndex == 0;

    public bool IsMessagesTab => ResultsTabIndex == 1;

    public bool IsPlanTab => ResultsTabIndex == 2;

    public bool IsHistoryTab => ResultsTabIndex == 3;

    [RelayCommand]
    private void CycleTheme() => Themes.ApplyNext();

    /// <summary>How many times the command palette was requested; the palette itself arrives in M3.</summary>
    public int PaletteRequestCount { get; private set; }

    /// <summary>Placeholder: the command palette arrives in M3.</summary>
    [RelayCommand]
    private void OpenCommandPalette() => PaletteRequestCount++;

    private void OnThemesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ThemeService.Current))
        {
            OnPropertyChanged(nameof(ThemeName));
        }
    }
}
