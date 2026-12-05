using System.Diagnostics;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Themes.Fluent;
using Stoat.App.Services;
using Stoat.App.Themes;
using Stoat.App.ViewModels;
using Stoat.App.Views;
using Stoat.Core.Settings;

namespace Stoat.App;

public partial class App : Application
{
    private static readonly TimeSpan ExitSaveTimeout = TimeSpan.FromSeconds(2);

    private readonly ISettingsStore _store;
    private readonly Task<UserSettings>? _pendingSettings;

    /// <summary>Used by the designer and headless tests: settings live in memory only.</summary>
    public App()
        : this(new InMemorySettingsStore(), null)
    {
    }

    /// <param name="store">Persistent settings.</param>
    /// <param name="pendingSettings">A load already started off the UI thread, so startup never waits on disk.</param>
    public App(ISettingsStore store, Task<UserSettings>? pendingSettings)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _pendingSettings = pendingSettings;
    }

    /// <summary>The active theme service; created once the framework has initialised.</summary>
    public ThemeService? Themes { get; private set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        var fluent = Styles.OfType<FluentTheme>().Single();
        StoatThemes.Register(Resources, fluent);
        RequestedThemeVariant = StoatThemes.Default.Variant;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var themes = new ThemeService(_store, theme => StoatThemes.Apply(this, theme));
        Themes = themes;
        ApplySavedSettings(themes);

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow(new MainWindowViewModel(themes));
            desktop.Exit += (_, _) => FlushSaves(themes);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void ApplySavedSettings(ThemeService themes)
    {
        if (_pendingSettings is null)
        {
            return;
        }

        if (_pendingSettings.IsCompletedSuccessfully)
        {
            // Usually finished while the framework started, so the first frame already uses the saved theme.
            themes.Initialize(_pendingSettings.Result);
        }
        else
        {
            _ = ApplyWhenLoadedAsync(themes, _pendingSettings);
        }
    }

    private static async Task ApplyWhenLoadedAsync(ThemeService themes, Task<UserSettings> pending)
    {
        try
        {
            // Resumes on the UI thread.
            themes.Initialize(await pending);
        }
        catch (OperationCanceledException)
        {
            // Keep the default theme.
        }
    }

    private static void FlushSaves(ThemeService themes)
    {
        // Writes are atomic, so a save cut short on exit loses only the last change, never the file.
        if (!themes.WhenSavedAsync().Wait(ExitSaveTimeout))
        {
            Trace.TraceWarning("Settings save did not finish before exit.");
        }
    }
}
