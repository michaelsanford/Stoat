using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Stoat.App.Services;
using Stoat.App.Themes;
using Stoat.App.ViewModels;
using Stoat.App.Views;
using Stoat.Core.Settings;

namespace Stoat.App.Tests;

internal static class UiTestHelpers
{
    public static Application CurrentApp => Application.Current ?? throw new InvalidOperationException("No application.");

    public static ThemeService NewThemeService(ISettingsStore? store = null) =>
        new(store ?? new InMemorySettingsStore(), theme => StoatThemes.Apply(CurrentApp, theme));

    /// <summary>Shows a 1280 by 760 main window in <paramref name="theme"/> and lays it out.</summary>
    public static (MainWindow Window, MainWindowViewModel ViewModel) ShowMainWindow(StoatTheme theme, ThemeService? themes = null)
    {
        themes ??= NewThemeService();
        themes.Initialize(new UserSettings(theme.Id));
        var vm = new MainWindowViewModel(themes);
        var window = new MainWindow(vm) { Width = 1280, Height = 760 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, vm);
    }

    public static T Find<T>(Control root, string name)
        where T : Control =>
        root.FindControl<T>(name) ?? throw new InvalidOperationException($"Control '{name}' not found.");

    /// <summary>The colour a theme's dictionary defines for a token brush key.</summary>
    public static Color TokenColour(StoatTheme theme, string key)
    {
        var dict = (IResourceDictionary)CurrentApp.Resources.ThemeDictionaries[theme.Variant];
        Assert.True(dict.TryGetValue(key, out var value), $"{key} missing from {theme.Id}");
        return Assert.IsType<SolidColorBrush>(value).Color;
    }

    public static Color BrushColour(IBrush? brush) => Assert.IsType<SolidColorBrush>(brush, exactMatch: false).Color;
}
