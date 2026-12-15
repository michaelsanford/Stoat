using System.Diagnostics;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Themes.Fluent;
using Microsoft.Extensions.DependencyInjection;
using Stoat.App.Composition;
using Stoat.App.Services;
using Stoat.App.Themes;
using Stoat.App.ViewModels;
using Stoat.App.Views;
using Stoat.Core.Settings;

namespace Stoat.App;

public partial class App : Application
{
    private static readonly TimeSpan ExitSaveTimeout = TimeSpan.FromSeconds(2);

    private readonly IServiceProvider _services;
    private readonly Task<UserSettings>? _pendingSettings;

    /// <summary>Used by the designer and headless tests: settings live in memory and backends are unbound.</summary>
    public App()
        : this(CreateDesignServices(), null)
    {
    }

    /// <summary>Creates the application with the configured service provider and optional preloaded settings.</summary>
    /// <param name="services">The composition root; see <see cref="ServiceCollectionExtensions"/>.</param>
    /// <param name="pendingSettings">A load already started off the UI thread, so startup never waits on disk.</param>
    public App(IServiceProvider services, Task<UserSettings>? pendingSettings)
    {
        ArgumentNullException.ThrowIfNull(services);
        _services = services;
        _pendingSettings = pendingSettings;
    }

    /// <summary>The active theme service; created once the framework has initialised.</summary>
    public ThemeService? Themes { get; private set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        Stoat.App.Controls.AutomationNameChanges.Install();
        var fluent = Styles.OfType<FluentTheme>().Single();
        StoatThemes.Register(Resources, fluent);
        RequestedThemeVariant = StoatThemes.Default.Variant;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var themes = _services.GetRequiredService<ThemeService>();
            Themes = themes;
            ApplySavedSettings(themes);

            var vm = _services.GetRequiredService<MainWindowViewModel>();
            desktop.MainWindow = new MainWindow(vm);
            _ = StartAsync(vm);
            desktop.Exit += (_, _) => Shutdown(vm, themes);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static ServiceProvider CreateDesignServices() =>
        new ServiceCollection()
            .AddSingleton<ISettingsStore>(new InMemorySettingsStore())
            .AddStoatUi()
            .AddStoatUnboundBackends()
            .BuildServiceProvider();

    private static async Task StartAsync(MainWindowViewModel vm)
    {
        try
        {
            // Crash reports from an earlier run; the banner shows when there is one.
            _ = vm.Crash.LoadAsync();
            await vm.InitializeAsync();
        }
        catch (OperationCanceledException)
        {
            // Closing during startup.
        }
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Locked or unreadable: keep the default theme, and never save defaults over the file.
            themes.InitializeFailed();
        }
    }

    private static void Shutdown(MainWindowViewModel vm, ThemeService themes)
    {
        // Writes are atomic, so a save cut short on exit loses only the last change, never the file.
        if (!Task.WhenAll(themes.WhenSavedAsync(), vm.ShutdownAsync()).Wait(ExitSaveTimeout))
        {
            Trace.TraceWarning("Settings save or session shutdown did not finish before exit.");
        }
    }
}
