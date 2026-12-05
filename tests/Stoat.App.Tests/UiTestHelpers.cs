using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Stoat.App.Services;
using Stoat.App.Tests.Fakes;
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
        var (window, harness) = ShowHarness(theme, themes: themes);
        return (window, harness.Main);
    }

    /// <summary>
    /// Builds the shell from fakes through the real composition root, shows it at 1280 by 760 in
    /// <paramref name="theme"/>, loads saved connections and lays it out. Dispose the harness after closing.
    /// </summary>
    public static (MainWindow Window, TestHarness Harness) ShowHarness(
        StoatTheme theme,
        Action<TestHarness>? configure = null,
        ThemeService? themes = null,
        Stoat.Core.Aws.AwsConfigSnapshot? snapshot = null)
    {
        themes ??= NewThemeService();
        themes.Initialize(new UserSettings(theme.Id));
        var harness = new TestHarness(new AvaloniaUiDispatcher(), snapshot, configure, themes);
        var vm = harness.Main;
        var window = new MainWindow(vm) { Width = 1280, Height = 760 };
        window.Show();
        Pump(vm.InitializeAsync());
        Dispatcher.UIThread.RunJobs();
        return (window, harness);
    }

    /// <summary>Runs UI jobs until <paramref name="condition"/> holds, so background work can marshal back.</summary>
    public static void PumpUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            Dispatcher.UIThread.RunJobs();
            if (sw.ElapsedMilliseconds > timeoutMs)
            {
                throw new TimeoutException("Condition not met in time.");
            }

            Thread.Sleep(2);
        }

        Dispatcher.UIThread.RunJobs();
    }

    public static void Pump(Task task)
    {
        PumpUntil(() => task.IsCompleted);
        task.GetAwaiter().GetResult();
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
